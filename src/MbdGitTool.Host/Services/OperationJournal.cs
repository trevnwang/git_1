using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;

namespace MbdGitTool.Host.Services;

/// <summary>
/// 写前 journal（FR-SAFE-04 / ADR D-026 M2b-2b）：任何 git 写操作在执行前先追加一条
/// <c>status=STARTED</c> 的 JSONL；执行结束后追加 <c>DONE</c>（含 postHead）或 <c>FAILED</c>（含 errorCode）。
/// <para>落点：<c>%LOCALAPPDATA%\MbdGitTool\journal\operations.jsonl</c>
/// （<see cref="AppConfig.JournalRoot"/> 可注入；仅注入 <see cref="AppConfig.AuditRoot"/> 时落在其
/// <c>journal</c> 子目录，保证单测隔离）。</para>
/// <para><b>崩溃语义</b>：STARTED 行先于 git 写落盘；进程被杀时不会补 DONE/FAILED，重启后由
/// <see cref="JournalReconciler"/> 读取当前 HEAD 供核对；仅凭 HEAD 无法证明操作未执行，
/// 未收口条目标记为 <c>UNKNOWN_APPLIED</c>，绝不猜测成功。reconcile 结果以
/// <c>status=RECONCILED</c> 追加，结果未知的关联作业可在后续启动时重放回写。</para>
/// <para>写前登记失败时调用方必须停止写操作；收口失败时保留 STARTED 供下次恢复。
/// 字段只含元数据（动作/组件/仓类型/HEAD/状态/错误码/job 关联），绝不写 token/output。</para>
/// </summary>
public sealed class OperationJournal
{
    /// <summary>journal 文件名（固定）。</summary>
    public const string JournalFileName = "operations.jsonl";

    /// <summary>默认 journal 子目录名（SRS 12.7 数据落点）。</summary>
    public const string JournalDirectoryName = "journal";

    /// <summary>STARTED：git 写前落盘。</summary>
    public const string StatusStarted = "STARTED";

    /// <summary>DONE：git 写成功结束（含 postHead）。</summary>
    public const string StatusDone = "DONE";

    /// <summary>FAILED：git 写确定失败（含 errorCode）。</summary>
    public const string StatusFailed = "FAILED";

    /// <summary>RECONCILED：启动 reconcile 已判定该 STARTED 条目的结果（不重复判定）。</summary>
    public const string StatusReconciled = "RECONCILED";

    internal const string ClosureFailureMessage =
        "操作日志收口失败，操作可能已部分应用；请先人工核对，并检查日志目录后再重试";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // 同一进程内不同实例/并发线程写同一文件时串行化（与 OperationAuditService 同一策略）。
    private static readonly ConcurrentDictionary<string, object> FileLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, JournalCoordination> Coordinators =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sync;
    private readonly JournalCoordination _coordination;

    /// <summary>按配置创建（<see cref="AppConfig.JournalRoot"/> 可注入；隔离规则见类注释）。</summary>
    public OperationJournal(AppConfig? config = null)
        : this(ResolveDirectory(config))
    {
    }

    /// <summary>按显式目录创建（测试注入临时目录；目录不存在时首次写入前自动创建）。</summary>
    public OperationJournal(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        DirectoryPath = Path.GetFullPath(directory);
        FilePath = Path.Combine(DirectoryPath, JournalFileName);
        _sync = FileLocks.GetOrAdd(FilePath, _ => new object());
        _coordination = Coordinators.GetOrAdd(FilePath, _ => new JournalCoordination());
    }

    /// <summary>journal 目录（绝对路径）。</summary>
    public string DirectoryPath { get; }

    /// <summary>journal 文件（绝对路径）。</summary>
    public string FilePath { get; }

    /// <summary>默认 journal 目录：<c>%LOCALAPPDATA%\MbdGitTool\journal</c>。</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MbdGitTool",
        JournalDirectoryName);

    /// <summary>默认 journal 文件：<c>%LOCALAPPDATA%\MbdGitTool\journal\operations.jsonl</c>。</summary>
    public static string DefaultFilePath => Path.Combine(DefaultDirectory, JournalFileName);

    /// <summary>
    /// 目录解析：显式 <see cref="AppConfig.JournalRoot"/> 优先；仅注入 <see cref="AppConfig.AuditRoot"/> 时
    /// 落在审计目录的 <c>journal</c> 子目录（单测隔离，避免写真实 <c>%LOCALAPPDATA%</c>）；否则默认目录。
    /// </summary>
    public static string ResolveDirectory(AppConfig? config)
    {
        if (!string.IsNullOrWhiteSpace(config?.JournalRoot))
        {
            return config!.JournalRoot!.Trim();
        }

        if (!string.IsNullOrWhiteSpace(config?.AuditRoot))
        {
            return Path.Combine(config!.AuditRoot!.Trim(), JournalDirectoryName);
        }

        return DefaultDirectory;
    }

    /// <summary>
    /// 写前登记一条 STARTED（必须在 git 写之前调用）；写入失败返回 null，调用方不得继续写操作。
    /// <paramref name="localPath"/> 为仓库/目标路径，供崩溃 reconcile 直接读取当前 HEAD。
    /// </summary>
    public JournalEntry? Begin(
        string? action,
        string? componentId,
        string? repoType,
        string? preHead,
        string? localPath = null,
        string? jobId = null,
        string? jobItemId = null)
    {
        using var guard = AcquireBackupGuard();
        return BeginUnderGuard(action, componentId, repoType, preHead, localPath, jobId, jobItemId);
    }

    internal async Task<JournalEntry?> BeginAsync(
        string? action,
        string? componentId,
        string? repoType,
        string? preHead,
        string? localPath,
        string? jobId,
        string? jobItemId,
        CancellationToken cancellationToken)
    {
        using var guard = await AcquireBackupGuardAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return BeginUnderGuard(action, componentId, repoType, preHead, localPath, jobId, jobItemId);
    }

    internal JournalEntry? BeginUnderGuard(
        string? action,
        string? componentId,
        string? repoType,
        string? preHead,
        string? localPath = null,
        string? jobId = null,
        string? jobItemId = null)
    {
        var entry = new JournalEntry(
            Id: Guid.NewGuid().ToString("N"),
            Ts: DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Action: string.IsNullOrWhiteSpace(action) ? "UNKNOWN" : action.Trim().ToUpperInvariant(),
            ComponentId: Sanitize(componentId),
            RepoType: Sanitize(repoType),
            PreHead: Sanitize(preHead),
            Status: StatusStarted,
            LocalPath: SanitizePath(localPath),
            JobId: Sanitize(jobId),
            JobItemId: Sanitize(jobItemId));

        if (!Append(entry)) return null;
        _coordination.Active.TryAdd(entry.Id, 0);
        return entry;
    }

    /// <summary>git 写成功收口：追加 1 行 DONE（含 postHead），写入失败返回 false。</summary>
    public bool Complete(JournalEntry? entry, string? postHead)
    {
        if (entry is null)
        {
            return true;
        }

        lock (_sync)
        {
            try
            {
                // A visible terminal row is not proof that its flush succeeded.
                if (!WriteClosingWitness(entry)) return false;
                return Append(entry with { Status = StatusDone, PostHead = Sanitize(postHead) })
                    && RemoveClosingWitness(entry.Id);
            }
            finally
            {
                _coordination.Active.TryRemove(entry.Id, out _);
            }
        }
    }

    /// <summary>git 写确定失败时追加 1 行 FAILED（含 errorCode），写入失败返回 false。</summary>
    public bool Fail(JournalEntry? entry, string? errorCode)
    {
        if (entry is null)
        {
            return true;
        }

        lock (_sync)
        {
            try
            {
                if (!WriteClosingWitness(entry)) return false;
                return Append(entry with { Status = StatusFailed, ErrorCode = Sanitize(errorCode) })
                    && RemoveClosingWitness(entry.Id);
            }
            finally
            {
                _coordination.Active.TryRemove(entry.Id, out _);
            }
        }
    }

    /// <summary>启动 reconcile 收口：追加 1 行 RECONCILED（含判定结果与当前 HEAD）。失败返回 false。</summary>
    public bool Reconcile(JournalEntry entry, string reconcileStatus, string? currentHead, string? errorCode = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Append(entry with
        {
            Status = StatusReconciled,
            ReconcileStatus = Sanitize(reconcileStatus),
            CurrentHead = Sanitize(currentHead),
            ErrorCode = Sanitize(errorCode),
            AuditRecorded = false
        });
    }

    internal bool MarkReconcileAuditRecorded(JournalEntry entry) =>
        Append(entry with { Status = StatusReconciled, AuditRecorded = true });

    /// <summary>写操作被中断、超时或异常结束时保守记录结果未知。</summary>
    public bool MarkUnknown(JournalEntry? entry, string? currentHead = null)
    {
        if (entry is null) return false;
        lock (_sync)
        {
            try
            {
                return Reconcile(entry, JournalReconciler.UnknownApplied, currentHead, BridgeErrorCodes.ReconcileUnknown);
            }
            finally
            {
                _coordination.Active.TryRemove(entry.Id, out _);
            }
        }
    }

    internal bool IsActive(string id) => _coordination.Active.ContainsKey(id);

    internal IDisposable AcquireSnapshotLock()
    {
        // Review snapshots take this after the backup guard and before the job-store lock.
        Monitor.Enter(_sync);
        return new SnapshotLockLease(_sync);
    }

    internal IDisposable AcquireBackupGuard(CancellationToken cancellationToken = default)
    {
        _coordination.Gate.Wait(cancellationToken);
        return new BackupGuardLease(_coordination.Gate);
    }

    internal async Task<IDisposable> AcquireBackupGuardAsync(CancellationToken cancellationToken)
    {
        await _coordination.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new BackupGuardLease(_coordination.Gate);
    }

    private sealed class JournalCoordination
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.Ordinal);
    }

    private sealed class BackupGuardLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    private sealed class SnapshotLockLease(object sync) : IDisposable
    {
        private object? _sync = sync;
        public void Dispose()
        {
            var held = Interlocked.Exchange(ref _sync, null);
            if (held is not null) Monitor.Exit(held);
        }
    }

    /// <summary>
    /// 扫描 journal，返回“STARTED 但尚未收口（无 DONE/FAILED/RECONCILED）”的条目（按首次出现顺序）。
    /// 非空损坏行会阻止恢复，避免遗漏结果未知的操作。
    /// </summary>
    public IReadOnlyList<JournalEntry> ReadUnresolved()
    {
        var entries = new List<JournalEntry>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lines = ReadAllLines();
        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var parsed = Parse(lines[lineIndex], lineIndex + 1);
            if (parsed is null)
            {
                continue;
            }

            if (parsed.Status == StatusStarted)
            {
                if (!index.ContainsKey(parsed.Id))
                {
                    index[parsed.Id] = entries.Count;
                    entries.Add(parsed);
                }

                continue;
            }

            if (parsed.Status is StatusDone or StatusFailed or StatusReconciled
                && index.Remove(parsed.Id, out var position))
            {
                entries.RemoveAt(position);
                // 重新编号后续索引（journal 很小，线性修复成本可忽略）。
                for (var cursor = position; cursor < entries.Count; cursor++)
                {
                    index[entries[cursor].Id] = cursor;
                }
            }
        }

        return entries;
    }

    /// <summary>未收口的 STARTED 条目数（诊断/测试用）。</summary>
    public int CountUnresolved() => ReadUnresolved().Count;

    /// <summary>journal 总行数（诊断/测试用；文件缺失返回 0）。</summary>
    public int CountLines() => ReadAllLines().Count;

    /// <summary>按文件顺序读取 journal；非空损坏行会导致读取失败。</summary>
    public IReadOnlyList<JournalEntry> ReadAll()
    {
        lock (_sync)
        {
            var entries = new List<JournalEntry>();
            var lines = ReadAllLines();
            for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
            {
                var parsed = Parse(lines[lineIndex], lineIndex + 1);
                if (parsed is not null)
                {
                    entries.Add(parsed);
                }
            }

            foreach (var witness in ReadClosingWitnesses())
            {
                var latest = entries.FindLast(entry => entry.Id == witness.Id);
                if (latest?.Status == StatusReconciled
                    && latest.ReconcileStatus == JournalReconciler.UnknownApplied)
                    continue;
                entries.Add(witness with
                {
                    Status = StatusReconciled,
                    ReconcileStatus = JournalReconciler.UnknownApplied,
                    ErrorCode = BridgeErrorCodes.ReconcileUnknown,
                    AuditRecorded = latest?.AuditRecorded == true
                });
            }
            return entries;
        }
    }

    // ------------------------------------------------------------------ JSONL helpers

    private bool Append(JournalEntry entry)
    {
        string line;
        try
        {
            line = JsonSerializer.Serialize(ToLine(entry), JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            HostLog.Warn($"写前 journal 序列化失败（{ex.GetType().Name}）：{FilePath}");
            return false;
        }

        try
        {
            lock (_sync)
            {
                Directory.CreateDirectory(DirectoryPath);
                _ = ReadAllLines();
                if (!File.Exists(FilePath))
                {
                    using var initial = new FileStream(
                        FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                    initial.Flush(flushToDisk: true);
                    InitializeIntegrityWitness(Array.Empty<byte>());
                }
                var previous = File.ReadAllBytes(FilePath);
                using var stream = new FileStream(
                    FilePath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite,
                    bufferSize: 4096,
                    FileOptions.None);
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
                var updated = new byte[checked(previous.Length + bytes.Length)];
                Buffer.BlockCopy(previous, 0, updated, 0, previous.Length);
                Buffer.BlockCopy(bytes, 0, updated, previous.Length, bytes.Length);
                WriteIntegrityWitness(updated);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException
            or System.Security.SecurityException)
        {
            HostLog.Warn($"写前 journal 写入失败（{ex.GetType().Name}）：{FilePath}");
            return false;
        }
    }

    private IReadOnlyList<string> ReadAllLines()
    {
        try
        {
            lock (_sync)
            {
                var bytes = File.ReadAllBytes(FilePath);
                var lines = DecodeLines(bytes);
                for (var index = 0; index < lines.Count; index++)
                    _ = Parse(lines[index], index + 1);
                ValidateIntegrityWitness(bytes);
                return lines;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (PresenceMarkerExists() || RequiredMarkerExists())
                throw new IOException("写前 journal 文件丢失，无法安全清理备份", ex);
            return Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException)
        {
            HostLog.Warn($"写前 journal 读取失败（{ex.GetType().Name}）：{FilePath}");
            throw;
        }
    }

    private string PresenceMarkerPath => FilePath + ".present";

    private bool PresenceMarkerExists()
    {
        try
        {
            var attributes = File.GetAttributes(PresenceMarkerPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("写前 journal 存在标记无效");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private void ValidateIntegrityWitness(byte[] bytes)
    {
        var required = RequiredMarkerExists();
        if (!PresenceMarkerExists())
        {
            if (required) throw new IOException("写前 journal 完整性标记丢失");
            InitializeIntegrityWitness(bytes);
            return;
        }

        var text = File.ReadAllText(PresenceMarkerPath, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (required || bytes.Length == 0)
                throw new IOException("旧写前 journal 为空，无法确认是否被截断");
            InitializeIntegrityWitness(bytes);
            return;
        }
        if (!required) throw new IOException("写前 journal 完整性见证丢失");

        IntegrityWitness? witness;
        try { witness = JsonSerializer.Deserialize<IntegrityWitness>(text, JsonOptions); }
        catch (JsonException ex) { throw new IOException("写前 journal 完整性标记损坏", ex); }
        if (witness is null || witness.Version != 1 || witness.Length < 0
            || witness.Length > bytes.LongLength || witness.Sha256 is null
            || !string.Equals(
                Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, checked((int)witness.Length)))),
                witness.Sha256, StringComparison.Ordinal))
            throw new IOException("写前 journal 完整性校验失败");

        if (witness.Length == bytes.LongLength) return;
        var closingIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ReadClosingWitnesses()) closingIds.Add(entry.Id);
        var tail = DecodeLines(bytes.AsSpan(checked((int)witness.Length)).ToArray());
        var rows = 0;
        for (var index = 0; index < tail.Count; index++)
        {
            var entry = Parse(tail[index], index + 1);
            if (entry is null) continue;
            if (entry.Status is not (StatusDone or StatusFailed) || !closingIds.Contains(entry.Id))
                throw new IOException("写前 journal 存在无法确认的尾部记录");
            rows++;
        }
        if (rows == 0) throw new IOException("写前 journal 存在无法确认的尾部数据");
        using (var stream = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            stream.Flush(flushToDisk: true);
        WriteIntegrityWitness(bytes);
    }

    private void WriteIntegrityWitness(byte[] bytes)
    {
        var witness = new IntegrityWitness(1, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)));
        WriteAtomic(PresenceMarkerPath, JsonSerializer.SerializeToUtf8Bytes(witness, JsonOptions), overwrite: true);
    }

    private void InitializeIntegrityWitness(byte[] bytes)
    {
        WriteIntegrityWitness(bytes);
        WriteAtomic(RequiredMarkerPath, Encoding.UTF8.GetBytes("v1"), overwrite: false);
    }

    private string RequiredMarkerPath => FilePath + ".integrity-required";

    private bool RequiredMarkerExists()
    {
        try
        {
            var attributes = File.GetAttributes(RequiredMarkerPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || !string.Equals(File.ReadAllText(RequiredMarkerPath, Encoding.UTF8), "v1", StringComparison.Ordinal))
                throw new IOException("写前 journal 完整性见证无效");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private bool WriteClosingWitness(JournalEntry entry)
    {
        try
        {
            var directory = ClosingWitnessDirectory;
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("写前 journal 收口标记目录无效");
            WriteAtomic(ClosingWitnessPath(entry.Id),
                JsonSerializer.SerializeToUtf8Bytes(ToLine(entry), JsonOptions), overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            HostLog.Warn($"写前 journal 收口标记失败（{ex.GetType().Name}）：{FilePath}");
            return false;
        }
    }

    private bool RemoveClosingWitness(string id)
    {
        try
        {
            File.Delete(ClosingWitnessPath(id));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            HostLog.Warn($"写前 journal 收口标记无法移除（{ex.GetType().Name}）：{FilePath}");
            return false;
        }
    }

    private IReadOnlyList<JournalEntry> ReadClosingWitnesses()
    {
        try
        {
            var attributes = File.GetAttributes(ClosingWitnessDirectory);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("写前 journal 收口标记目录无效");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Array.Empty<JournalEntry>();
        }

        var witnesses = new List<JournalEntry>();
        foreach (var file in Directory.EnumerateFiles(ClosingWitnessDirectory, "*.json"))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("写前 journal 收口标记无效");
            var entry = Parse(File.ReadAllText(file, Encoding.UTF8), 1);
            if (entry is null || entry.Status != StatusStarted
                || !string.Equals(file, ClosingWitnessPath(entry.Id), StringComparison.OrdinalIgnoreCase))
                throw new IOException("写前 journal 收口标记损坏");
            witnesses.Add(entry);
        }
        return witnesses;
    }

    private string ClosingWitnessDirectory => FilePath + ".closing";

    private string ClosingWitnessPath(string id) => Path.Combine(ClosingWitnessDirectory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + ".json");

    private static IReadOnlyList<string> DecodeLines(byte[] bytes)
    {
        using var source = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    private static void WriteAtomic(string path, byte[] bytes, bool overwrite)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite);
                    break;
                }
                catch (Exception ex) when (attempt < 9 && OperatingSystem.IsWindows()
                    && (ex is IOException or UnauthorizedAccessException)
                    && (ex.HResult & 0xFFFF) is 5 or 32 or 33)
                {
                    Thread.Sleep(25);
                }
            }
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record IntegrityWitness(int Version, long Length, string? Sha256);

    private static JournalLine ToLine(JournalEntry entry) => new()
    {
        Id = entry.Id,
        Ts = entry.Ts,
        Action = entry.Action,
        ComponentId = entry.ComponentId,
        RepoType = entry.RepoType,
        PreHead = entry.PreHead,
        Status = entry.Status,
        LocalPath = entry.LocalPath,
        JobId = entry.JobId,
        JobItemId = entry.JobItemId,
        PostHead = entry.PostHead,
        ErrorCode = entry.ErrorCode,
        ReconcileStatus = entry.ReconcileStatus,
        CurrentHead = entry.CurrentHead,
        AuditRecorded = entry.AuditRecorded
    };

    private static JournalEntry? Parse(string line, int lineNumber)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw CorruptLine(lineNumber);
            }

            var id = GetString(root, "id", lineNumber);
            var status = GetString(root, "status", lineNumber);
            var reconcileStatus = GetString(root, "reconcileStatus", lineNumber);
            if (string.IsNullOrWhiteSpace(id)
                || status is not (StatusStarted or StatusDone or StatusFailed or StatusReconciled)
                || (status == StatusReconciled
                    && reconcileStatus is not (JournalReconciler.NotApplied or JournalReconciler.UnknownApplied)))
            {
                throw CorruptLine(lineNumber);
            }

            return new JournalEntry(
                Id: id!,
                Ts: GetString(root, "ts", lineNumber) ?? string.Empty,
                Action: GetString(root, "action", lineNumber) ?? "UNKNOWN",
                ComponentId: GetString(root, "componentId", lineNumber),
                RepoType: GetString(root, "repoType", lineNumber),
                PreHead: GetString(root, "preHead", lineNumber),
                Status: status!,
                LocalPath: GetString(root, "localPath", lineNumber),
                JobId: GetString(root, "jobId", lineNumber),
                JobItemId: GetString(root, "jobItemId", lineNumber),
                PostHead: GetString(root, "postHead", lineNumber),
                ErrorCode: GetString(root, "errorCode", lineNumber),
                ReconcileStatus: reconcileStatus,
                CurrentHead: GetString(root, "currentHead", lineNumber),
                AuditRecorded: GetBoolean(root, "auditRecorded", lineNumber));
        }
        catch (JsonException ex)
        {
            throw CorruptLine(lineNumber, ex);
        }
    }

    private static IOException CorruptLine(int lineNumber, Exception? inner = null)
    {
        HostLog.Warn($"写前 journal 第 {lineNumber} 行损坏，启动恢复已停止");
        return new IOException($"写前 journal 第 {lineNumber} 行损坏", inner);
    }

    private static string? GetString(JsonElement root, string name, int lineNumber)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String) throw CorruptLine(lineNumber);
        return value.GetString();
    }

    private static bool GetBoolean(JsonElement root, string name, int lineNumber)
    {
        if (!root.TryGetProperty(name, out var value)) return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw CorruptLine(lineNumber);
        return value.GetBoolean();
    }

    /// <summary>单行字段长度上限（防异常输入膨胀 journal；不改变字段存在性）。</summary>
    private static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= 512 ? trimmed : trimmed[..512];
    }

    /// <summary>路径字段上限更宽（Windows 长路径）；只保留绝对路径字符，避免写入任意文本。</summary>
    private static string? SanitizePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= 1024 ? trimmed : trimmed[..1024];
    }

    /// <summary>
    /// journal 行序列化形状：<c>{id,ts,action,componentId,repoType,preHead,status[,localPath,jobId,jobItemId,
    /// postHead,errorCode,reconcileStatus,currentHead]}</c>；可选键仅在非 null 时输出。
    /// </summary>
    private sealed class JournalLine
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("ts")]
        public required string Ts { get; init; }

        [JsonPropertyName("action")]
        public required string Action { get; init; }

        [JsonPropertyName("componentId")]
        public string? ComponentId { get; init; }

        [JsonPropertyName("repoType")]
        public string? RepoType { get; init; }

        [JsonPropertyName("preHead")]
        public string? PreHead { get; init; }

        [JsonPropertyName("status")]
        public required string Status { get; init; }

        [JsonPropertyName("localPath")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LocalPath { get; init; }

        [JsonPropertyName("jobId")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? JobId { get; init; }

        [JsonPropertyName("jobItemId")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? JobItemId { get; init; }

        [JsonPropertyName("postHead")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PostHead { get; init; }

        [JsonPropertyName("errorCode")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ErrorCode { get; init; }

        [JsonPropertyName("reconcileStatus")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReconcileStatus { get; init; }

        [JsonPropertyName("currentHead")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CurrentHead { get; init; }

        [JsonPropertyName("auditRecorded")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool AuditRecorded { get; init; }
    }
}

/// <summary>
/// journal 条目（不可变）：STARTED 时 <see cref="PostHead"/>/<see cref="ErrorCode"/> 为 null；
/// DONE 带 <see cref="PostHead"/>；FAILED 带 <see cref="ErrorCode"/>；RECONCILED 带
/// <see cref="ReconcileStatus"/>/<see cref="CurrentHead"/>。
/// </summary>
public sealed record JournalEntry(
    string Id,
    string Ts,
    string Action,
    string? ComponentId,
    string? RepoType,
    string? PreHead,
    string Status,
    string? LocalPath = null,
    string? JobId = null,
    string? JobItemId = null,
    string? PostHead = null,
    string? ErrorCode = null,
    string? ReconcileStatus = null,
    string? CurrentHead = null,
    bool AuditRecorded = false);
