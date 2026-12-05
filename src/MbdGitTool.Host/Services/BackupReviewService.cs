using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Security;

namespace MbdGitTool.Host.Services;

internal sealed record BackupReviewDto(
    string Id,
    string Action,
    string? ComponentId,
    string? RepoType,
    string? LocalPath,
    string StartedAt,
    string? JobId);

/// <summary>Durable, explicit review of operations whose backups may still be needed.</summary>
internal sealed class BackupReviewService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AppConfig _config;
    private readonly OperationJournal _journal;
    private readonly JobStore _jobs;
    private readonly string _directory;
    private readonly string _pendingPath;
    private readonly string _pendingMarkerPath;

    internal BackupReviewService(AppConfig config, OperationJournal? journal = null)
    {
        _config = config;
        _journal = journal ?? new OperationJournal(config);
        _jobs = new JobStore(config);
        _directory = Path.Combine(_journal.DirectoryPath, "backup-reviews");
        _pendingPath = Path.Combine(_directory, "pending.json");
        _pendingMarkerPath = Path.Combine(_journal.DirectoryPath, "backup-reviews.present");
    }

    internal async Task<IReadOnlyList<BackupReviewDto>> GetReviewsAsync(CancellationToken cancellationToken)
    {
        using var guard = await _journal.AcquireBackupGuardAsync(cancellationToken).ConfigureAwait(false);
        return ReadUnderGuard().Pending
            .Where(item => !item.Active)
            .Select(item => item.Display)
            .OrderByDescending(item => item.StartedAt, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
    }

    internal async Task ConfirmAsync(string id, CancellationToken cancellationToken)
    {
        using var guard = await _journal.AcquireBackupGuardAsync(cancellationToken).ConfigureAwait(false);
        var item = ReadUnderGuard().Pending.FirstOrDefault(entry => entry.Display.Id == id);
        if (item is null)
            throw new CommandException(BridgeErrorCodes.NotFound, "待核对的备份操作不存在");
        if (item.Active || _journal.IsActive(id))
            throw new CommandException(BridgeErrorCodes.ActionNotAllowed, "操作仍在执行，结束后才能确认备份已核对");

        cancellationToken.ThrowIfCancellationRequested();
        var record = new ReviewConfirmation(id, true,
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), Environment.UserName);
        WriteAtomic(ConfirmationPath(id), JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions));
    }

    // The caller holds the journal's backup guard through both this snapshot and every deletion.
    internal BackupReviewState ReadUnderGuard(string? excludeId = null)
    {
        using var snapshot = _journal.AcquireSnapshotLock();
        var groups = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        foreach (var entry in _journal.ReadAll())
        {
            if (entry.Id == excludeId) continue;
            if (!groups.TryGetValue(entry.Id, out var candidate))
                groups.Add(entry.Id, candidate = new Candidate());
            candidate.Entries.Add(entry);
        }

        var registrations = ReadRegistrations();
        foreach (var registration in registrations.Values)
        {
            if (registration.Entry.Id == excludeId) continue;
            if (!groups.TryGetValue(registration.Entry.Id, out var candidate))
                groups.Add(registration.Entry.Id, candidate = new Candidate());
            if (candidate.Entries.Count == 0) candidate.Entries.Add(registration.Entry);
            candidate.ForcedReview = true;
            candidate.Associations.AddRange(registration.Associations);
        }

        if (!_jobs.TryLoad(out var jobs))
            throw new IOException("无法读取作业历史，不能安全清理备份");

        foreach (var job in jobs)
        {
            if (job is null || string.IsNullOrWhiteSpace(job.Id) || job.Items is null)
                throw new IOException("作业历史缺少备份关联信息");
            if (job.DryRun && job.Arguments?.DryRun != false) continue;
            for (var index = 0; index < job.Items.Count; index++)
            {
                var item = job.Items[index];
                if (item is null) throw new IOException("作业历史中的仓库项无效");
                if (item.Preview || item.State == JobItemStates.Preview) continue;

                var itemId = job.Id + ":" + (index + 1).ToString(CultureInfo.InvariantCulture);
                var matches = groups.Values.Where(candidate => candidate.Entries.Any(entry =>
                    string.Equals(entry.JobId, job.Id, StringComparison.Ordinal)
                    && (string.Equals(entry.JobItemId, itemId, StringComparison.Ordinal)
                        || (string.IsNullOrWhiteSpace(entry.JobItemId)
                            && SameIdentity(entry, item))))).ToArray();
                var legacyMaybeStarted = MayCreateBackup(job.Kind)
                    && string.IsNullOrWhiteSpace(job.SourceWorkspaceRoot)
                    && string.IsNullOrWhiteSpace(item.StartedAt)
                    && ((item.State == JobItemStates.Pending
                            && job.State is JobStates.Pending or JobStates.Running)
                        || (item.State == JobItemStates.Canceled
                            && JobStore.IsRestartMessage(item.Message)));
                var running = item.State == JobItemStates.Running
                    || (legacyMaybeStarted && item.State == JobItemStates.Pending);
                var abnormal = JobEngine.RequiresOutcomeConfirmation(item.State, item.StartedAt, item.ErrorCode, item.Message)
                    || (item.State == JobItemStates.Failed && MayCreateBackup(job.Kind))
                    || legacyMaybeStarted;
                if (matches.Length == 0 && (running || abnormal))
                {
                    var entry = LegacyEntry(job, item, itemId);
                    if (!groups.TryGetValue(entry.Id, out var candidate))
                        groups.Add(entry.Id, candidate = new Candidate());
                    if (candidate.Entries.Count == 0) candidate.Entries.Add(entry);
                    matches = new[] { candidate };
                }

                var association = new ReviewAssociation(job.SourceWorkspaceRoot, item.RepoName);
                foreach (var candidate in matches)
                {
                    candidate.Associations.Add(association);
                    candidate.ActiveJob |= running;
                    candidate.ForcedReview |= abnormal;
                }
            }
        }

        var changed = false;
        var pending = new List<PendingReview>();
        foreach (var candidate in groups.Values)
        {
            var first = candidate.Entries[0];
            var latest = candidate.Entries[^1];
            var active = _journal.IsActive(first.Id) || candidate.ActiveJob;
            if (!candidate.Entries.Any(entry => HasBackupSemantics(entry.Action))) continue;
            var needsReview = active || candidate.ForcedReview
                || latest.Status == OperationJournal.StatusStarted || candidate.Entries.Any(RequiresReview);
            if (!needsReview) continue;

            var associations = candidate.Associations.Distinct().ToArray();
            if (!active && associations.Length > 0)
            {
                var registration = new ReviewRegistration(first, associations);
                if (registrations.TryGetValue(first.Id, out var previous))
                {
                    var combined = previous.Associations.Concat(associations).Distinct().ToArray();
                    if (combined.Length != previous.Associations.Count)
                    {
                        registrations[first.Id] = previous with { Associations = combined };
                        changed = true;
                    }
                }
                else
                {
                    registrations.Add(first.Id, registration);
                    changed = true;
                }
            }

            if (IsConfirmed(first.Id)) continue;
            var display = new BackupReviewDto(
                first.Id,
                FirstText(candidate.Entries.Select(entry => entry.Action)) ?? "UNKNOWN",
                FirstText(candidate.Entries.Select(entry => entry.ComponentId)),
                FirstText(candidate.Entries.Select(entry => entry.RepoType)),
                FirstText(candidate.Entries.Select(entry => entry.LocalPath)) ?? AssociationPath(associations),
                FirstText(candidate.Entries.Select(entry => entry.Ts)) ?? string.Empty,
                FirstText(candidate.Entries.Select(entry => entry.JobId)));
            pending.Add(new PendingReview(display, candidate.Entries.ToArray(), associations, active));
        }

        if (changed) WriteRegistrations(registrations.Values);
        return new BackupReviewState(pending, new BackupProtectionSnapshot(pending, _config.WorkspaceRoot));
    }

    private static bool SameIdentity(JournalEntry entry, StoredJobItem item) =>
        !string.IsNullOrWhiteSpace(entry.ComponentId)
        && string.Equals(entry.ComponentId, item.ComponentId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.RepoType, item.RepoType, StringComparison.OrdinalIgnoreCase);

    private static bool RequiresReview(JournalEntry entry) =>
        (entry.Status == OperationJournal.StatusReconciled
            && entry.ReconcileStatus is JournalReconciler.UnknownApplied or JournalReconciler.NotApplied)
        || (entry.Status == OperationJournal.StatusFailed
            && MayCreateBackup(entry.Action)
            && !string.Equals(entry.ErrorCode, JobItemStates.Skipped, StringComparison.Ordinal));

    internal static bool MayCreateBackup(string? action) =>
        HasBackupSemantics(action)
        && !string.Equals(action, "CLEANUP_RETENTION", StringComparison.OrdinalIgnoreCase);

    private static bool HasBackupSemantics(string? action) =>
        action?.ToUpperInvariant() is not ("FETCH" or "PULL" or "CHKOUT" or "COMMIT"
            or "PUSH" or "CLONE" or "TAG" or "FIX_UPSTREAM" or "FIX_DETACHED");

    private JournalEntry LegacyEntry(StoredJob job, StoredJobItem item, string itemId)
    {
        var id = "legacy-" + Hash(job.Id + "\n" + itemId);
        var association = new ReviewAssociation(job.SourceWorkspaceRoot, item.RepoName);
        return new JournalEntry(id, item.StartedAt ?? job.StartedAt ?? job.CreatedAt ?? string.Empty,
            string.IsNullOrWhiteSpace(job.Kind) ? "UNKNOWN" : job.Kind,
            item.ComponentId, item.RepoType, item.PreHead, OperationJournal.StatusReconciled,
            AssociationPath(new[] { association }), job.Id, itemId,
            ReconcileStatus: JournalReconciler.UnknownApplied);
    }

    private string? AssociationPath(IEnumerable<ReviewAssociation> associations)
    {
        foreach (var association in associations)
        {
            if (!BatchOperationService.IsSafeDirectoryName(association.RepoName)) continue;
            var root = association.WorkspaceRoot;
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) continue;
            try { return Path.GetFullPath(Path.Combine(root, association.RepoName!)); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        }
        return null;
    }

    private Dictionary<string, ReviewRegistration> ReadRegistrations()
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(_pendingPath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (PendingMarkerExists() || PendingWitnessRequired())
                throw new IOException("备份待核对记录丢失，无法安全清理", ex);
            return new Dictionary<string, ReviewRegistration>(StringComparer.Ordinal);
        }

        try
        {
            var data = JsonSerializer.Deserialize<ReviewRegistration[]>(bytes, JsonOptions)
                ?? throw new JsonException();
            var result = new Dictionary<string, ReviewRegistration>(StringComparer.Ordinal);
            foreach (var registration in data)
            {
                if (registration?.Entry is null || string.IsNullOrWhiteSpace(registration.Entry.Id)
                    || registration.Associations is null || registration.Associations.Any(item => item is null)
                    || !result.TryAdd(registration.Entry.Id, registration))
                    throw new JsonException();
            }
            ValidatePendingWitness(bytes, data.Length);
            return result;
        }
        catch (JsonException ex) { throw new IOException("备份待核对记录损坏，无法安全清理", ex); }
    }

    private void WriteRegistrations(IEnumerable<ReviewRegistration> registrations)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(registrations, JsonOptions);
        WriteAtomic(_pendingPath, bytes);
        WritePendingWitness(bytes);
        if (!PendingWitnessRequired())
            WriteAtomic(PendingWitnessRequiredPath, Encoding.UTF8.GetBytes("v1"));
    }

    private bool PendingMarkerExists()
    {
        try
        {
            var attributes = File.GetAttributes(_pendingMarkerPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("备份待核对标记无效");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private void ValidatePendingWitness(byte[] bytes, int count)
    {
        var required = PendingWitnessRequired();
        if (!PendingMarkerExists())
        {
            if (required) throw new IOException("备份待核对完整性标记丢失");
            if (count == 0) throw new IOException("旧备份待核对记录为空，无法确认是否被截断");
            WritePendingWitness(bytes);
            WriteAtomic(PendingWitnessRequiredPath, Encoding.UTF8.GetBytes("v1"));
            return;
        }
        var text = File.ReadAllText(_pendingMarkerPath, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (required || count == 0)
                throw new IOException("旧备份待核对记录不完整");
            WritePendingWitness(bytes);
            WriteAtomic(PendingWitnessRequiredPath, Encoding.UTF8.GetBytes("v1"));
            return;
        }
        if (!required) throw new IOException("备份待核对完整性见证丢失");
        PendingWitness? witness;
        try { witness = JsonSerializer.Deserialize<PendingWitness>(text, JsonOptions); }
        catch (JsonException ex) { throw new IOException("备份待核对完整性标记损坏", ex); }
        if (witness is null || witness.Version != 1 || witness.Length != bytes.LongLength
            || !string.Equals(witness.Sha256, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.Ordinal))
            throw new IOException("备份待核对完整性校验失败");
    }

    private void WritePendingWitness(byte[] bytes) =>
        WriteAtomic(_pendingMarkerPath, JsonSerializer.SerializeToUtf8Bytes(
            new PendingWitness(1, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes))), JsonOptions));

    private string PendingWitnessRequiredPath => _pendingMarkerPath + ".integrity-required";

    private bool PendingWitnessRequired()
    {
        try
        {
            var attributes = File.GetAttributes(PendingWitnessRequiredPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || !string.Equals(File.ReadAllText(PendingWitnessRequiredPath, Encoding.UTF8), "v1",
                    StringComparison.Ordinal))
                throw new IOException("备份待核对完整性见证无效");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private bool IsConfirmed(string id)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(ConfirmationPath(id)); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        try
        {
            var confirmation = JsonSerializer.Deserialize<ReviewConfirmation>(bytes, JsonOptions);
            if (confirmation is null || confirmation.Id != id || !confirmation.Reviewed
                || string.IsNullOrWhiteSpace(confirmation.ReviewedBy)
                || !DateTimeOffset.TryParse(confirmation.ReviewedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out _))
                throw new JsonException();
            return true;
        }
        catch (JsonException ex) { throw new IOException("备份核对确认记录损坏，无法安全清理", ex); }
    }

    private void WriteAtomic(string target, byte[] bytes)
    {
        Directory.CreateDirectory(_directory);
        if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("备份核对目录不能是重解析点");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, target, overwrite: true);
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
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private string ConfirmationPath(string id) => Path.Combine(_directory, "reviewed-" + Hash(id) + ".json");

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string? FirstText(IEnumerable<string?> values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private sealed class Candidate
    {
        internal List<JournalEntry> Entries { get; } = new();
        internal List<ReviewAssociation> Associations { get; } = new();
        internal bool ForcedReview { get; set; }
        internal bool ActiveJob { get; set; }
    }

    private sealed record ReviewRegistration(JournalEntry Entry, IReadOnlyList<ReviewAssociation> Associations);
    private sealed record ReviewConfirmation(string Id, bool Reviewed, string ReviewedAt, string ReviewedBy);
    private sealed record PendingWitness(int Version, long Length, string Sha256);
}

internal sealed record ReviewAssociation(string? WorkspaceRoot, string? RepoName);
internal sealed record PendingReview(
    BackupReviewDto Display,
    IReadOnlyList<JournalEntry> Entries,
    IReadOnlyList<ReviewAssociation> Associations,
    bool Active);
internal sealed record BackupReviewState(IReadOnlyList<PendingReview> Pending, BackupProtectionSnapshot Protection);

/// <summary>Conservative matching of pending operations to trash and Git's shared ref storage.</summary>
internal sealed class BackupProtectionSnapshot
{
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<DirectoryIdentity> _commonGitDirs = new();
    private readonly HashSet<string> _unresolvedPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _allTrash;
    private bool _allRefs;

    internal BackupProtectionSnapshot(IEnumerable<PendingReview> reviews, string? workspaceRoot)
    {
        var workspace = CanonicalPath(workspaceRoot);
        foreach (var review in reviews)
        {
            var foreignWorkspace = IsKnownForeignWorkspace(review, workspace);
            var hasIdentity = false;
            var hasJournalPath = false;
            var hasInvalidPath = false;
            foreach (var entry in review.Entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.LocalPath))
                {
                    var path = entry.LocalPath.Length >= 1024 ? null : CanonicalPath(entry.LocalPath);
                    if (path is null) hasInvalidPath = true;
                    else
                    {
                        hasIdentity = true;
                        hasJournalPath = true;
                        AddPath(path, includeName: !foreignWorkspace, requireExisting: true);
                    }
                }
                if (!string.IsNullOrWhiteSpace(entry.ComponentId))
                {
                    foreach (var type in Types(entry.RepoType))
                    {
                        var name = BatchOperationService.RepoNameFor(null, entry.ComponentId, type);
                        if (!BatchOperationService.IsSafeDirectoryName(name)) continue;
                        if (!foreignWorkspace)
                        {
                            _names.Add(name);
                            if (workspace is not null) AddPath(Path.Combine(workspace, name));
                        }
                    }
                }
            }

            foreach (var association in review.Associations)
            {
                if (!BatchOperationService.IsSafeDirectoryName(association.RepoName)) continue;
                if (!foreignWorkspace) _names.Add(association.RepoName!);
                hasIdentity = true;
                var associatedRoot = CanonicalPath(association.WorkspaceRoot);
                if (associatedRoot is null && !hasJournalPath) _allRefs = true;
                var root = associatedRoot ?? (foreignWorkspace ? null : workspace);
                if (root is not null) AddPath(Path.Combine(root, association.RepoName!),
                    includeName: !foreignWorkspace, requireExisting: !hasJournalPath);
            }

            if (!hasIdentity || hasInvalidPath || review.Entries.Any(entry => IsUnrecognizedAction(entry.Action)))
            {
                if (!foreignWorkspace) _allTrash = true;
                _allRefs = true;
            }
            else if (review.Entries.Any(entry =>
                         (!string.IsNullOrWhiteSpace(entry.JobId) && IsTrashAction(entry.Action))
                         || MayUseAlternateTrashName(entry.Action))
                     && (review.Associations.Count == 0
                         || review.Associations.Any(association =>
                             !BatchOperationService.IsSafeDirectoryName(association.RepoName))))
            {
                if (!foreignWorkspace) _allTrash = true;
                _allRefs = true;
            }
        }
        ProtectMovedWorktrees(workspaceRoot);
        ResolveMissingWorktreePaths(workspaceRoot);
        if (_unresolvedPaths.Count > 0) _allRefs = true;
    }

    internal bool ProtectTrash(string name)
    {
        if (_allTrash) return true;
        foreach (var candidate in _names)
        {
            if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase)
                || name.Equals(candidate + ".repair-backup", StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.Length == candidate.Length + 9
                && name.StartsWith(candidate + "-", StringComparison.OrdinalIgnoreCase)
                && name.AsSpan(candidate.Length + 1).ToString().All(Uri.IsHexDigit))
                return true;
        }
        return false;
    }

    internal bool ProtectRefs(string path)
    {
        if (_allRefs) return true;
        var canonical = CanonicalPath(path);
        if (canonical is null) return true;
        if (_paths.Contains(canonical) || _names.Contains(Path.GetFileName(canonical))) return true;
        if (_paths.Count == 0) return false;
        var common = GitCommonDirectory(canonical, out var invalid);
        if (invalid || common is null) return true;
        var identity = GetDirectoryIdentity(common);
        if (identity is null || _commonGitDirs.Contains(identity.Value)) return true;
        return HasMatchingWorktreeBacklink(common);
    }

    private bool HasMatchingWorktreeBacklink(string common)
    {
        var root = Path.Combine(common, "worktrees");
        try
        {
            var attributes = File.GetAttributes(root);
            if ((attributes & FileAttributes.Directory) == 0
                || (attributes & FileAttributes.ReparsePoint) != 0) return true;
            foreach (var worktree in Directory.EnumerateDirectories(root))
            {
                if ((File.GetAttributes(worktree) & FileAttributes.ReparsePoint) != 0) return true;
                var target = File.ReadAllText(Path.Combine(worktree, "gitdir")).Trim();
                if (string.IsNullOrWhiteSpace(target)) return true;
                var gitFile = Path.GetFullPath(Path.IsPathFullyQualified(target)
                    ? target : Path.Combine(worktree, target));
                if (!string.Equals(Path.GetFileName(gitFile), ".git", StringComparison.OrdinalIgnoreCase))
                    return true;
                var linkedPath = CanonicalPath(Path.GetDirectoryName(gitFile));
                if (linkedPath is null || _paths.Contains(linkedPath)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Directory.Exists(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private void AddPath(string path, bool includeName = true, bool requireExisting = false)
    {
        var canonical = CanonicalPath(path);
        if (canonical is null) { _allTrash = true; _allRefs = true; return; }
        _paths.Add(canonical);
        var name = Path.GetFileName(canonical);
        if (includeName && BatchOperationService.IsSafeDirectoryName(name)) _names.Add(name);
        var common = GitCommonDirectory(canonical, out var invalid);
        if (invalid) _allRefs = true;
        if (common is null)
        {
            if (requireExisting) _unresolvedPaths.Add(canonical);
            return;
        }
        var identity = GetDirectoryIdentity(common);
        if (identity is null) _allRefs = true;
        else _commonGitDirs.Add(identity.Value);
    }

    private void ProtectMovedWorktrees(string? workspaceRoot)
    {
        if (_allRefs || _names.Count == 0 || string.IsNullOrWhiteSpace(workspaceRoot)) return;
        var root = Path.Combine(workspaceRoot, BatchOperationService.TrashDirectoryName);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(root); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            _allRefs = true;
            return;
        }
        try
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0
                || (attributes & FileAttributes.Directory) == 0)
            {
                _allRefs = true;
                return;
            }
            foreach (var stamp in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(stamp);
                if (name.Length != 14 || !name.All(char.IsAsciiDigit)) continue;
                if ((File.GetAttributes(stamp) & FileAttributes.ReparsePoint) != 0)
                {
                    _allRefs = true;
                    return;
                }
                foreach (var child in Directory.EnumerateDirectories(stamp))
                {
                    if (!ProtectTrash(Path.GetFileName(child))) continue;
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        _allRefs = true;
                        return;
                    }
                    AddPath(child);
                }

            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            _allRefs = true;
        }
    }

    private void ResolveMissingWorktreePaths(string? workspaceRoot)
    {
        if (_allRefs || _unresolvedPaths.Count == 0 || string.IsNullOrWhiteSpace(workspaceRoot)) return;
        try
        {
            foreach (var repo in Directory.EnumerateDirectories(workspaceRoot))
            {
                if ((File.GetAttributes(repo) & FileAttributes.ReparsePoint) != 0) continue;
                var common = GitCommonDirectory(repo, out var invalid);
                if (invalid) { _allRefs = true; return; }
                if (common is null) continue;
                var worktrees = Path.Combine(common, "worktrees");
                if (!Directory.Exists(worktrees)) continue;
                if ((File.GetAttributes(worktrees) & FileAttributes.ReparsePoint) != 0)
                {
                    _allRefs = true;
                    return;
                }
                foreach (var worktree in Directory.EnumerateDirectories(worktrees))
                {
                    if ((File.GetAttributes(worktree) & FileAttributes.ReparsePoint) != 0)
                    {
                        _allRefs = true;
                        return;
                    }
                    var target = File.ReadAllText(Path.Combine(worktree, "gitdir")).Trim();
                    var gitFile = Path.GetFullPath(Path.IsPathFullyQualified(target)
                        ? target : Path.Combine(worktree, target));
                    if (!string.Equals(Path.GetFileName(gitFile), ".git", StringComparison.OrdinalIgnoreCase))
                    {
                        _allRefs = true;
                        return;
                    }
                    var linked = CanonicalPath(Path.GetDirectoryName(gitFile));
                    if (linked is not null) _unresolvedPaths.Remove(linked);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            _allRefs = true;
        }
    }

    private static string? GitCommonDirectory(string repository, out bool invalid)
    {
        invalid = false;
        var dotGit = Path.Combine(repository, ".git");
        try
        {
            string gitDir;
            FileAttributes attributes;
            try
            {
                if ((File.GetAttributes(repository) & FileAttributes.ReparsePoint) != 0)
                {
                    invalid = true;
                    return null;
                }
                attributes = File.GetAttributes(dotGit);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                invalid = true;
                return null;
            }
            if ((attributes & FileAttributes.Directory) != 0) gitDir = dotGit;
            else
            {
                var content = File.ReadAllText(dotGit).Trim();
                if (!content.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    invalid = true;
                    return null;
                }
                var target = content["gitdir:".Length..].Trim();
                gitDir = Path.GetFullPath(Path.IsPathFullyQualified(target)
                    ? target : Path.Combine(repository, target));
                if (!Directory.Exists(gitDir))
                {
                    invalid = true;
                    return null;
                }
            }
            var commonFile = Path.Combine(gitDir, "commondir");
            if (File.Exists(commonFile))
            {
                var target = File.ReadAllText(commonFile).Trim();
                gitDir = Path.GetFullPath(Path.IsPathFullyQualified(target)
                    ? target : Path.Combine(gitDir, target));
            }
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitDir));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            invalid = true;
            return null;
        }
    }

    private static string? CanonicalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        return PathPolicy.TryCanonicalize(path);
    }

    private static bool IsKnownForeignWorkspace(PendingReview review, string? workspace)
    {
        if (workspace is null) return false;
        var workspaceIdentity = GetDirectoryIdentity(workspace);
        if (workspaceIdentity is null) return false;
        var known = false;
        foreach (var entry in review.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.LocalPath)) continue;
            var path = entry.LocalPath.Length >= 1024 ? null : CanonicalPath(entry.LocalPath);
            if (path is null) return false;
            known = true;
            if (IsWithin(workspace, path)) return false;
            var within = IsPhysicallyWithin(path, workspaceIdentity.Value);
            if (within != false) return false;
        }
        foreach (var association in review.Associations)
        {
            if (string.IsNullOrWhiteSpace(association.WorkspaceRoot)) continue;
            var root = CanonicalPath(association.WorkspaceRoot);
            if (root is null) return false;
            known = true;
            if (string.Equals(root, workspace, StringComparison.OrdinalIgnoreCase)) return false;
            var identity = GetDirectoryIdentity(root);
            if (identity is null || identity == workspaceIdentity) return false;
        }
        return known;
    }

    private static bool? IsPhysicallyWithin(string path, DirectoryIdentity workspace)
    {
        try
        {
            var current = path;
            while (true)
            {
                var identity = GetDirectoryIdentity(current);
                if (identity is null) return null;
                if (identity == workspace) return true;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrWhiteSpace(parent) || parent == current) return false;
                current = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static DirectoryIdentity? GetDirectoryIdentity(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        const uint shareAll = 1 | 2 | 4;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var handle = CreateFile(path, 0, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var information)
            || (information.Attributes & (uint)FileAttributes.Directory) == 0
            || (information.IndexHigh == 0 && information.IndexLow == 0))
            return null;
        return new DirectoryIdentity(information.Volume, information.IndexHigh, information.IndexLow);
    }

    private readonly record struct DirectoryIdentity(uint Volume, uint IndexHigh, uint IndexLow);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentityInformation
    {
        internal uint Attributes;
        internal uint CreationTimeLow;
        internal uint CreationTimeHigh;
        internal uint LastAccessTimeLow;
        internal uint LastAccessTimeHigh;
        internal uint LastWriteTimeLow;
        internal uint LastWriteTimeHigh;
        internal uint Volume;
        internal uint SizeHigh;
        internal uint SizeLow;
        internal uint LinkCount;
        internal uint IndexHigh;
        internal uint IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileIdentityInformation information);

    private static bool IsWithin(string root, string path) =>
        string.Equals(root, path, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Types(string? type) =>
        RepoResolver.TryNormalizeRepoType(type, out var normalized)
            ? new[] { normalized }
            : new[] { "DESIGN", "IMPL", "MIL", "SIL" };

    private static bool IsTrashAction(string? action) =>
        action?.ToUpperInvariant() is "DELETE" or "REPAIR" or "RECLONE" or "RESTORE";

    private static bool MayUseAlternateTrashName(string? action) =>
        action?.ToUpperInvariant() is not ("DELETE" or "RESTORE" or "SYNC"
            or "RESTORE_BACKUP" or "CREATE" or "CREATE_UNDO");

    private static bool IsUnrecognizedAction(string? action) =>
        action?.ToUpperInvariant() is not ("DELETE" or "REPAIR" or "RECLONE" or "RESTORE"
            or "RESTORE_BACKUP" or "SYNC" or "CREATE" or "CREATE_UNDO" or "CLEANUP_RETENTION"
            or "FETCH" or "PULL" or "CHKOUT" or "COMMIT" or "PUSH" or "CLONE" or "TAG"
            or "FIX_UPSTREAM" or "FIX_DETACHED");
}
