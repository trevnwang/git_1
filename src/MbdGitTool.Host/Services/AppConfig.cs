using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace MbdGitTool.Host.Services;

[Flags]
public enum ConfigFileOverrides
{
    None = 0,
    WorkspaceRoot = 1,
    GiteaBaseUrl = 2,
    GiteaOrg = 4,
    AllowInsecureHttp = 8
}

/// <summary>
/// 应用配置（M1，SRS §9.1 / 附录 D）。
/// <para>配置文件：<c>%LOCALAPPDATA%\MbdGitTool\config.json</c>，字段 <c>workspaceRoot</c> / <c>gitea.baseUrl</c> / <c>gitea.aliases</c> / <c>gitea.org</c> / Credential Manager 凭据目标引用；不保存 Token 或其 DPAPI 密文。</para>
/// <para>兼容读取旧版 DPAPI <c>gitea.protectedToken</c>、明文 <c>gitea.token</c> 或同目录 <c>token.bin</c>，成功迁移后清理旧副本。</para>
/// <para>环境变量覆盖：<c>MBD_WORKSPACE_ROOT</c> / <c>MBD_GITEA_URL</c> / <c>MBD_GITEA_ORG</c> / <c>MBD_GITEA_TOKEN</c>；</para>
/// <para><b>安全约束：token 禁止写入日志</b>（<see cref="ToString"/> 已脱敏，调用方也不得打印原值）。</para>
/// </summary>
public sealed partial record AppConfig
{
    public string? WorkspaceRoot { get; init; }

    public string? GiteaBaseUrl { get; init; }

    public IReadOnlyList<string> GiteaAliases { get; init; } = Array.Empty<string>();

    public string? GiteaOrg { get; init; }

    /// <summary>PAT；可为空（Gitea 公开组织只读接口）。禁止日志/诊断包明文输出。</summary>
    public string? GiteaToken { get; init; }

    /// <summary>
    /// 是否显式允许对 <c>http://</c> 的 Gitea 注入 PAT（P1-4 显式配置）。
    /// <para>默认 <c>false</c>：token 非空且 base 为 http 时网络 git 动作拒绝（<c>E_GITEA_INSECURE_HTTP</c>），
    /// 避免 <c>Authorization: Basic</c> 明文外发。</para>
    /// <para>开启方式：config.json <c>gitea.allowInsecureHttp=true</c>，或环境变量 <c>MBD_GITEA_ALLOW_INSECURE_HTTP=true</c>。</para>
    /// </summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>
    /// 审计-lite（G-P0-2/AC-OP-33）目录；为空时使用默认
    /// <c>%LOCALAPPDATA%\MbdGitTool\audit</c>（文件 <c>operations.jsonl</c>）。
    /// <para>仅供测试/诊断注入临时目录，不写入 token 等敏感信息。</para>
    /// </summary>
    public string? AuditRoot { get; init; }

    /// <summary>
    /// M2b 作业持久化目录；为空时使用默认 <c>%LOCALAPPDATA%\MbdGitTool\jobs</c>（文件 <c>jobs.json</c>）。
    /// <para>仅供测试注入临时目录（避免单测污染真实用户数据）。</para>
    /// </summary>
    public string? JobsRoot { get; init; }

    /// <summary>
    /// M2b-2 SQLite 审计库文件；为空时使用默认 <c>%LOCALAPPDATA%\MbdGitTool\db\mbd.db</c>。
    /// <para>仅供测试注入临时路径（避免单测污染真实用户数据）。</para>
    /// </summary>
    public string? DatabasePath { get; init; }

    /// <summary>
    /// M2b-2 审计导出目录；为空时使用默认 <c>%LOCALAPPDATA%\MbdGitTool\exports</c>。
    /// <para>仅供测试注入临时目录（避免单测污染真实用户数据）。</para>
    /// </summary>
    public string? ExportsRoot { get; init; }

    /// <summary>
    /// M2b-2b 写前 journal 目录（FR-SAFE-04；文件 <c>operations.jsonl</c>）；为空时使用默认
    /// <c>%LOCALAPPDATA%\MbdGitTool\journal</c>；仅注入 <see cref="AuditRoot"/> 时落在其 <c>journal</c> 子目录。
    /// <para>仅供测试注入临时目录（避免单测污染真实用户数据）。</para>
    /// </summary>
    public string? JournalRoot { get; init; }

    /// <summary>
    /// 审计保留天数（<c>audit.keepDays</c> / config.json <c>auditRetentionDays</c>，默认 90，范围 1–3650）：
    /// <c>operation_log</c> / JSONL 中早于该天数的行由保留清理任务删除（SRS FR-OP-09 要求 ≥90 天）。
    /// </summary>
    public int AuditRetentionDays { get; init; } = DefaultAuditRetentionDays;

    /// <summary>
    /// 备份 ref 保留天数（<c>backup.retentionDays</c>，默认 30，SRS 附录 D 范围 7–90）：
    /// <c>refs/backup/sync/*</c> 超期由本地保留清理任务回收（仅本地 ref，不触碰远端；D-017/H-05）。
    /// </summary>
    public int BackupRetentionDays { get; init; } = DefaultBackupRetentionDays;

    /// <summary>审计保留天数默认值（SRS FR-OP-09：≥90 天）。</summary>
    public const int DefaultAuditRetentionDays = 90;

    /// <summary>备份 ref 保留天数默认值（SRS 附录 D / D-017：30 天）。</summary>
    public const int DefaultBackupRetentionDays = 30;

    /// <summary>配置加载问题（文件缺失/JSON 非法等）；不影响环境变量覆盖后的可用配置。</summary>
    public string? LoadError { get; init; }

    [JsonIgnore]
    public bool CredentialScopeMismatch { get; init; }

    /// <summary>规范化审计保留天数（缺省/越界回落到默认；读取方也应按范围夹取）。</summary>
    public int EffectiveAuditRetentionDays => ClampDays(AuditRetentionDays, DefaultAuditRetentionDays, min: 90, max: 3650);

    /// <summary>规范化备份 ref 保留天数（附录 D：7–90；缺省/越界回落到默认）。</summary>
    public int EffectiveBackupRetentionDays => ClampDays(BackupRetentionDays, DefaultBackupRetentionDays, min: 7, max: 90);

    /// <summary>Gitea 只读同步是否可用（baseUrl + org 均非空）。</summary>
    [JsonIgnore]
    public bool GiteaEnabled =>
        !string.IsNullOrWhiteSpace(GiteaBaseUrl) && !string.IsNullOrWhiteSpace(GiteaOrg);

    /// <summary>是否配置了工作区根目录。</summary>
    [JsonIgnore]
    public bool HasWorkspace => !string.IsNullOrWhiteSpace(WorkspaceRoot);

    /// <summary>默认配置文件路径（12.7 数据落点）。</summary>
    public static string DefaultConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MbdGitTool",
        "config.json");

    /// <summary>
    /// 加载配置：先读 JSON 文件（可选），再用环境变量覆盖。任何 IO/解析失败都不抛异常。
    /// 仅清理由当前配置提交标记且身份未变化的旧凭据；失败通过 <see cref="LoadError"/> 报告。
    /// 无标记或已变化的旧凭据将保留，需人工核对。
    /// </summary>
    public static AppConfig Load(string? configPath = null)
    {
        var path = configPath ?? DefaultConfigPath;
        return Load(path, Environment.GetEnvironmentVariable, () => TokenStore.LoadForConfig(path),
            WindowsCredentialStore.Instance);
    }

    public static AppConfig Load(string? configPath, Func<string, string?> environment, Func<string?> tokenReader)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(tokenReader);
        var path = configPath ?? DefaultConfigPath;
        var file = new ConfigFile();
        string? loadError = null;
        string? loadedJson = null;
        var fileLoaded = false;

        try
        {
            if (File.Exists(path))
            {
                loadedJson = File.ReadAllText(path);
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };
                file = JsonSerializer.Deserialize<ConfigFile>(loadedJson, options) ?? new ConfigFile();
                fileLoaded = true;
            }
            else
            {
                loadError = $"未找到配置文件：{path}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 不记录文件内容；仅记录异常类型（token 不落日志）。
            loadError = $"配置文件读取失败（{ex.GetType().Name}）：{path}";
        }

        var workspaceRoot = Override("MBD_WORKSPACE_ROOT", file.WorkspaceRoot, environment);
        var baseUrl = Override("MBD_GITEA_URL", file.Gitea?.BaseUrl, environment);
        var aliases = file.Gitea?.Aliases ?? Array.Empty<string>();
        if (aliases.Length > 0 && !string.IsNullOrWhiteSpace(baseUrl)
            && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var aliasBase)
            || (aliasBase.Scheme != Uri.UriSchemeHttp && aliasBase.Scheme != Uri.UriSchemeHttps)
            || !GiteaAliasScope.TryGetBases(aliasBase, aliases, out _)))
            loadError = "Gitea 地址别名无效：请检查 gitea.aliases 的协议、路径和 URL 格式。";
        var org = Override("MBD_GITEA_ORG", file.Gitea?.Org, environment);
        var token = Normalize(environment("MBD_GITEA_TOKEN"));
        if (token is null && fileLoaded && file.Gitea?.HasProtectedToken == true)
        {
            var protectedToken = file.Gitea.ProtectedToken;
            if (!string.IsNullOrEmpty(protectedToken))
            {
                token = TokenStore.Unprotect(protectedToken);
                if (token is null)
                    loadError = "无法读取已加密的 Gitea 凭据，请重新设置。";
            }
            else if (protectedToken is null)
            {
                loadError = "已加密的 Gitea 凭据无效，请重新设置。";
            }
        }
        else if (token is null && fileLoaded)
            token = Normalize(file.Gitea?.Token) ?? tokenReader();
        var allowInsecure = ParseBool(environment("MBD_GITEA_ALLOW_INSECURE_HTTP"))
            ?? file.Gitea?.AllowInsecureHttp
            ?? false;
        var auditRetention = ParseInt(environment("MBD_AUDIT_RETENTION_DAYS"))
            ?? file.AuditRetentionDays
            ?? DefaultAuditRetentionDays;
        var backupRetention = ParseInt(environment("MBD_BACKUP_RETENTION_DAYS"))
            ?? file.BackupRetentionDays
            ?? DefaultBackupRetentionDays;
        if (fileLoaded && file.Gitea?.HasProtectedToken == true)
        {
            if (loadError is null)
                loadError = HasAuthoritativeCredential(file.Gitea)
                    ? CleanupLegacyCredential(path, loadedJson!, file.Gitea.LegacyCredentialCleanup)
                    : "配置中的 Gitea 凭据无效或存在冲突，旧版加密凭据未清理。";
            else if (File.Exists(TokenStore.LegacyPathForConfig(path)))
                loadError += " 旧版加密凭据未清理。";
        }

        return new AppConfig
        {
            WorkspaceRoot = Normalize(workspaceRoot),
            GiteaBaseUrl = Normalize(baseUrl),
            GiteaAliases = aliases,
            GiteaOrg = Normalize(org),
            GiteaToken = string.IsNullOrWhiteSpace(token) ? null : token.Trim(),
            AllowInsecureHttp = allowInsecure,
            AuditRetentionDays = ClampDays(auditRetention, DefaultAuditRetentionDays, min: 90, max: 3650),
            BackupRetentionDays = ClampDays(backupRetention, DefaultBackupRetentionDays, min: 7, max: 90),
            LoadError = loadError
        };
    }

    public static AppConfig Load(
        string? configPath,
        Func<string, string?> environment,
        Func<string?> tokenReader,
        ICredentialStore credentialStore) =>
        LoadCredentialAware(configPath, environment, tokenReader, credentialStore);

    /// <summary>
    /// 原子保存用户配置及凭据引用；传入 Credential Manager 时 Token 不写入配置文件。
    /// 不传凭据存储时保留旧版 DPAPI 兼容路径，仅供遗留调用迁移。
    /// <para><paramref name="token"/> 为 null/空且 <paramref name="clearToken"/>=false 时保留已有 Token。</para>
    /// <para>旧凭据无法安全清理时返回 false；配置可能已提交。</para>
    /// </summary>
    public static bool Save(
        AppConfig config,
        string? token,
        bool clearToken = false,
        string? configPath = null,
        Func<string, string?>? tokenProtector = null,
        bool preserveExistingSettings = false,
        ConfigFileOverrides preservedOverrides = ConfigFileOverrides.None,
        Func<string?>? tokenReader = null,
        Action<string, string>? atomicReplace = null,
        ICredentialStore? credentialStore = null)
    {
        if (credentialStore is not null)
            return SaveWithCredentialStore(config, token, clearToken, configPath, preserveExistingSettings,
                preservedOverrides, tokenReader, atomicReplace, credentialStore);

        string? stagedPath = null;
        string? attemptedPath = null;
        string? stagedJson = null;
        string? legacyFingerprint = null;
        var replaceAttempted = false;
        try
        {
            var path = Path.GetFullPath(configPath ?? DefaultConfigPath);
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            var fileExists = PathExists(path);
            if (!fileExists && LegacyCredentialExists(path))
                return false;
            var file = fileExists
                ? JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(path), options) ?? new ConfigFile()
                : new ConfigFile();
            legacyFingerprint = CaptureLegacyFingerprint(path);
            if (!fileExists && legacyFingerprint is not null) return false;
            if (legacyFingerprint is not null && !CanRetireLegacyCredential(file.Gitea, legacyFingerprint))
            {
                HostLog.Warn("无法确认旧版加密凭据已过时，未保存配置；请先人工核对。");
                return false;
            }
            if ((preservedOverrides & ConfigFileOverrides.WorkspaceRoot) == 0)
                file.WorkspaceRoot = Normalize(config.WorkspaceRoot);
            file.Gitea ??= new GiteaConfig();
            var legacyToken = Normalize(file.Gitea.Token);
            if (!clearToken && string.IsNullOrWhiteSpace(token)
                && file.Gitea.HasProtectedToken && legacyToken is not null)
                return false;
            if ((preservedOverrides & ConfigFileOverrides.GiteaBaseUrl) == 0)
                file.Gitea.BaseUrl = Normalize(config.GiteaBaseUrl);
            if (!preserveExistingSettings || file.Gitea.Aliases is null)
                file.Gitea.Aliases = config.GiteaAliases.ToArray();
            if ((preservedOverrides & ConfigFileOverrides.GiteaOrg) == 0)
                file.Gitea.Org = Normalize(config.GiteaOrg);
            if ((preservedOverrides & ConfigFileOverrides.AllowInsecureHttp) == 0)
                file.Gitea.AllowInsecureHttp = config.AllowInsecureHttp;
            if (!preserveExistingSettings)
            {
                file.AuditRetentionDays = ClampDays(config.AuditRetentionDays, DefaultAuditRetentionDays, 90, 3650);
                file.BackupRetentionDays = ClampDays(config.BackupRetentionDays, DefaultBackupRetentionDays, 7, 90);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var protector = tokenProtector ?? TokenStore.Protect;
            if (clearToken)
            {
                file.Gitea.ProtectedToken = "";
            }
            else if (!string.IsNullOrWhiteSpace(token))
            {
                file.Gitea.ProtectedToken = protector(token.Trim());
                if (string.IsNullOrEmpty(file.Gitea.ProtectedToken)) return false;
            }
            else if (!file.Gitea.HasProtectedToken)
            {
                if (fileExists)
                    legacyToken ??= Normalize((tokenReader ?? (() => TokenStore.LoadForConfig(path)))());
                if (fileExists && legacyToken is null && LegacyCredentialExists(path))
                    return false;
                file.Gitea.ProtectedToken = legacyToken is null ? "" : protector(legacyToken);
                if (legacyToken is not null && string.IsNullOrEmpty(file.Gitea.ProtectedToken)) return false;
            }

            file.Gitea.Token = null;
            if (!HasAuthoritativeCredential(file.Gitea)) return false;
            // The marker is committed with the new credential so crash recovery can identify the old file.
            file.Gitea.LegacyCredentialCleanup = legacyFingerprint;
            var json = JsonSerializer.Serialize(file, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            attemptedPath = path;
            stagedJson = json;
            stagedPath = path + "." + Guid.NewGuid().ToString("N") + ".new";
            using (var stream = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            replaceAttempted = true;
            if (atomicReplace is null)
                File.Move(stagedPath, path, overwrite: true);
            else
                atomicReplace(stagedPath, path);
            return FinishLegacyCleanup(path, json, legacyFingerprint);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (replaceAttempted && stagedPath is not null && attemptedPath is not null && stagedJson is not null)
            {
                try
                {
                    if (!File.Exists(stagedPath) && File.ReadAllText(attemptedPath) == stagedJson)
                    {
                        return FinishLegacyCleanup(attemptedPath, stagedJson, legacyFingerprint);
                    }
                }

                catch (Exception readError) when (readError is IOException or UnauthorizedAccessException) { }
            }
            return false;
        }
        finally
        {
            if (stagedPath is not null)
            {
                try { File.Delete(stagedPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
    private static bool HasAuthoritativeCredential(GiteaConfig file)
    {
        if (!file.HasProtectedToken || file.ProtectedToken is null || Normalize(file.Token) is not null)
            return false;
        return file.ProtectedToken.Length == 0
            || !string.IsNullOrWhiteSpace(TokenStore.Unprotect(file.ProtectedToken));
    }

    private static bool CanRetireLegacyCredential(GiteaConfig? file, string legacyFingerprint)
    {
        if (file is null) return false;
        if (!file.HasProtectedToken)
            return Normalize(file.Token) is null;
        return HasAuthoritativeCredential(file)
            && string.Equals(file.LegacyCredentialCleanup, legacyFingerprint, StringComparison.Ordinal);
    }

    private static bool LegacyCredentialExists(string path) =>
        PathExists(TokenStore.LegacyPathForConfig(path));

    private static bool PathExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string? CaptureLegacyFingerprint(string path)
    {
        using var legacy = OpenLegacyCredential(path, forDeletion: false);
        return legacy is null ? null : FingerprintLegacyCredential(legacy);
    }

    private static FileStream? OpenLegacyCredential(string path, bool forDeletion)
    {
        const uint genericRead = 0x80000000;
        const uint delete = 0x00010000;
        const uint shareRead = 0x00000001;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        // Exclusive cleanup prevents delete-on-close from being deferred by another reader.
        var handle = CreateFile(TokenStore.LegacyPathForConfig(path), genericRead | (forDeletion ? delete : 0),
            forDeletion ? 0 : shareRead, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is 2 or 3) return null;
            throw new IOException("Unable to open the legacy credential.");
        }

        try
        {
            var info = GetLegacyFileInformation(handle);
            if ((info.FileAttributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || (info.FileIndexHigh == 0 && info.FileIndexLow == 0))
                throw new IOException("The legacy credential does not have a safe file identity.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string FingerprintLegacyCredential(FileStream stream)
    {
        var before = LegacyIdentity(stream.SafeFileHandle);
        var digest = Convert.ToHexString(SHA256.HashData(stream));
        var after = LegacyIdentity(stream.SafeFileHandle);
        if (!string.Equals(before, after, StringComparison.Ordinal))
            throw new IOException("The legacy credential changed while reading.");
        return before + ":" + digest;
    }

    private static string LegacyIdentity(SafeFileHandle handle)
    {
        var info = GetLegacyFileInformation(handle);
        const int fileBasicInfo = 0;
        if (!GetFileInformationByHandleEx(handle, fileBasicInfo, out var basic,
                (uint)Marshal.SizeOf<LegacyFileBasicInformation>()))
            throw new IOException("Unable to identify changes to the legacy credential.");
        return $"v1:{info.VolumeSerialNumber:X8}{info.FileIndexHigh:X8}{info.FileIndexLow:X8}"
            + $"{info.CreationTimeHigh:X8}{info.CreationTimeLow:X8}"
            + $"{info.LastWriteTimeHigh:X8}{info.LastWriteTimeLow:X8}"
            + $"{info.FileSizeHigh:X8}{info.FileSizeLow:X8}{info.NumberOfLinks:X8}{basic.ChangeTime:X16}";
    }

    private static LegacyFileInformation GetLegacyFileInformation(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("Unable to identify the legacy credential.");
        return info;
    }

    private static bool FinishLegacyCleanup(string path, string expectedJson, string? legacyFingerprint)
    {
        var error = CleanupLegacyCredential(path, expectedJson, legacyFingerprint);
        if (error is null) return true;
        HostLog.Warn(error);
        return false;
    }

    private static string? CleanupLegacyCredential(string path, string expectedJson, string? legacyFingerprint)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(stream);
            if (!string.Equals(reader.ReadToEnd(), expectedJson, StringComparison.Ordinal))
                return "配置已变化，旧版加密凭据未清理；请重新加载配置。";
            using var legacy = OpenLegacyCredential(path, forDeletion: true);
            if (legacy is null) return null;
            if (legacyFingerprint is null
                || !string.Equals(legacyFingerprint, FingerprintLegacyCredential(legacy), StringComparison.Ordinal))
                return "无法确认旧版加密凭据已过时或凭据已变化，未清理；请先人工核对。";

            // Delete the verified handle while it denies replacement, never a path that could have changed.
            const int fileDispositionInfo = 4;
            var disposition = new LegacyFileDisposition { DeleteFile = 1 };
            if (!SetFileInformationByHandle(legacy.SafeFileHandle, fileDispositionInfo, ref disposition,
                    (uint)Marshal.SizeOf<LegacyFileDisposition>()))
                return "无法清理旧版加密凭据文件，请检查权限后重试。";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            return "无法确认配置状态，旧版加密凭据未清理；请重新加载配置。";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyFileDisposition
    {
        public byte DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyFileBasicInformation
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out LegacyFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out LegacyFileBasicInformation information, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref LegacyFileDisposition information, uint bufferSize);

    /// <summary>脱敏描述（禁止包含 token 明文，FR-CFG-03/FR-SAFE-03）。</summary>
    public override string ToString()
    {
        var tokenState = string.IsNullOrEmpty(GiteaToken) ? "<empty>" : "<redacted>";

        return $"AppConfig {{ WorkspaceRoot = {WorkspaceRoot ?? "<unset>"}, GiteaBaseUrl = {GiteaBaseUrl ?? "<unset>"}, "
            + $"GiteaOrg = {GiteaOrg ?? "<unset>"}, GiteaToken = {tokenState}, AllowInsecureHttp = {AllowInsecureHttp} }}";
    }

    private static bool? ParseBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => null
        };
    }

    private static int? ParseInt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static int ClampDays(int value, int fallback, int min, int max)
    {
        if (value <= 0)
        {
            value = fallback;
        }

        return Math.Clamp(value, min, max);
    }

    private static string? Override(string environmentVariable, string? currentValue, Func<string, string?> environment)
    {
        var value = environment(environmentVariable);
        return value ?? currentValue;
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>config.json 的原始结构（只用于反序列化）。</summary>
    private sealed class ConfigFile
    {
        public string? WorkspaceRoot { get; set; }

        public GiteaConfig? Gitea { get; set; }

        /// <summary>审计保留天数（SRS <c>audit.keepDays</c>；默认 90）。</summary>
        public int? AuditRetentionDays { get; set; }

        /// <summary>备份 ref 保留天数（SRS <c>backup.retentionDays</c>；默认 30）。</summary>
        public int? BackupRetentionDays { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Additional { get; set; }
    }

    private sealed class GiteaConfig
    {
        private string? _protectedToken;
        private string? _credentialTarget;

        public string? BaseUrl { get; set; }

        public string[]? Aliases { get; set; }

        public string? Org { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Token { get; set; }

        [JsonIgnore]
        public bool HasProtectedToken { get; private set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ProtectedToken
        {
            get => _protectedToken;
            set
            {
                _protectedToken = value;
                HasProtectedToken = true;
            }
        }

        [JsonIgnore]
        public bool HasCredentialTarget { get; private set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CredentialTarget
        {
            get => _credentialTarget;
            set
            {
                _credentialTarget = value;
                HasCredentialTarget = true;
            }
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LegacyCredentialCleanup { get; set; }

        public bool? AllowInsecureHttp { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Additional { get; set; }
    }
}
