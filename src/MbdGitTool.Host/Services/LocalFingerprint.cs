using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using MbdGitTool.Core.Domain;

namespace MbdGitTool.Host.Services;

internal sealed class LocalFingerprintTarget
{
    private LocalFingerprintTarget(
        string repository, string gitDirectory, string commonDirectory, string? headRef, string? upstreamRef)
    {
        Repository = repository;
        GitDirectory = gitDirectory;
        CommonDirectory = commonDirectory;
        HeadRef = headRef;
        UpstreamRef = upstreamRef;
        IsWorktree = !string.Equals(
            gitDirectory, Path.Combine(repository, ".git"), StringComparison.OrdinalIgnoreCase);
        TagDirectories = IsWorktree ? FindTagDirectories(commonDirectory) : Array.Empty<string>();
        HeadRefTargets = IsWorktree ? FindSymbolicRefTargets(gitDirectory, commonDirectory, headRef) : Array.Empty<string>();
        UpstreamRefTargets = IsWorktree ? FindSymbolicRefTargets(gitDirectory, commonDirectory, upstreamRef) : Array.Empty<string>();
        CommonReftable = IsWorktree && Directory.Exists(Path.Combine(commonDirectory, "reftable"))
            ? Path.Combine(commonDirectory, "reftable", "tables.list") : null;
        WorktreeReftable = IsWorktree && Directory.Exists(Path.Combine(gitDirectory, "reftable"))
            ? Path.Combine(gitDirectory, "reftable", "tables.list") : null;
    }

    public string Repository { get; }
    public string GitDirectory { get; }
    public string CommonDirectory { get; }
    public string? HeadRef { get; }
    public string? UpstreamRef { get; }
    public string? EffectiveHeadRef => HeadRefTargets.Count == 0 ? HeadRef : HeadRefTargets[^1];
    public bool IsWorktree { get; }
    private IReadOnlyList<string> TagDirectories { get; }
    private IReadOnlyList<string> HeadRefTargets { get; }
    private IReadOnlyList<string> UpstreamRefTargets { get; }
    private string? CommonReftable { get; }
    private string? WorktreeReftable { get; }

    public static LocalFingerprintTarget Create(string repository) => Create(repository, null);

    public static LocalFingerprintTarget Create(string repository, RepoFacts? facts)
    {
        var gitDirectory = LocalScanner.ResolveGitDirectory(repository) ?? Path.Combine(repository, ".git");
        var commonDirectory = gitDirectory;
        var commonFile = Path.Combine(gitDirectory, "commondir");
        if (File.Exists(commonFile))
        {
            var value = File.ReadAllText(commonFile).Trim();
            if (value.Length > 0)
            {
                commonDirectory = Path.GetFullPath(Path.Combine(gitDirectory, value));
            }
        }

        string? headRef = null;
        var headFile = Path.Combine(gitDirectory, "HEAD");
        if (File.Exists(headFile))
        {
            var head = File.ReadAllText(headFile).Trim();
            if (head.StartsWith("ref: refs/", StringComparison.Ordinal))
            {
                headRef = ResolveRef(gitDirectory, commonDirectory, head["ref: ".Length..]);
            }
        }

        var upstream = facts?.UpstreamRef;
        if (upstream is null && !string.IsNullOrWhiteSpace(facts?.Branch))
        {
            upstream = $"refs/remotes/origin/{facts.Branch}";
        }

        return new LocalFingerprintTarget(
            repository, gitDirectory, commonDirectory, headRef, ResolveRef(gitDirectory, commonDirectory, upstream));
    }

    public LocalFingerprint Read() => new(
        FileStamp.ReadFile(Path.Combine(GitDirectory, "HEAD")),
        FileStamp.ReadFile(Path.Combine(GitDirectory, "index")),
        FileStamp.ReadDirectory(Path.Combine(CommonDirectory, "refs")),
        FileStamp.ReadFile(Path.Combine(CommonDirectory, "packed-refs")),
        FileStamp.ReadFile(Path.Combine(GitDirectory, "logs", "HEAD")),
        FileStamp.ReadFile(Path.Combine(GitDirectory, "FETCH_HEAD")));

    public LocalWorktreeFingerprint ReadWorktreeSupplement() => new(
        FileStamp.ReadFile(Path.Combine(CommonDirectory, "config")),
        FileStamp.ReadFile(Path.Combine(GitDirectory, "config.worktree")),
        FileStamp.ReadFile(Path.Combine(CommonDirectory, "FETCH_HEAD")),
        FileStamp.ReadDirectory(GitDirectory),
        FileStamp.ReadFile(HeadRef),
        FileStamp.ReadFile(UpstreamRef),
        FileStamp.ReadFile(Path.Combine(CommonDirectory, "refs", "stash")),
        FileStamp.ReadDirectory(Path.Combine(CommonDirectory, "refs", "heads")),
        FileStamp.ReadDirectory(Path.Combine(CommonDirectory, "refs", "remotes")),
        DirectoryStamps.Read(TagDirectories),
        SymbolicRefStamps.Read(HeadRefTargets.Concat(UpstreamRefTargets)
            .Distinct(StringComparer.OrdinalIgnoreCase)),
        FileStamp.ReadFile(CommonReftable),
        FileStamp.ReadFile(WorktreeReftable));

    public LocalFingerprintTarget RefreshWorktreeMetadata() =>
        IsWorktree
            ? new LocalFingerprintTarget(Repository, GitDirectory, CommonDirectory, HeadRef, UpstreamRef)
            : this;

    private static IReadOnlyList<string> FindTagDirectories(string commonDirectory)
    {
        var root = Path.Combine(commonDirectory, "refs", "tags");
        var directories = new List<string> { root };
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
        {
            return directories;
        }
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var parent))
        {
            foreach (var child in Directory.EnumerateDirectories(parent))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                directories.Add(child);
                pending.Push(child);
            }
        }

        directories.Sort(StringComparer.OrdinalIgnoreCase);
        return directories;
    }

    private static string? ResolveRef(string gitDirectory, string commonDirectory, string? value)
    {
        if (value is null || !value.StartsWith("refs/", StringComparison.Ordinal)) return null;
        try
        {
            var privateRef = value.StartsWith("refs/worktree/", StringComparison.Ordinal)
                || value.StartsWith("refs/bisect/", StringComparison.Ordinal)
                || value.StartsWith("refs/rewritten/", StringComparison.Ordinal);
            var directory = privateRef ? gitDirectory : commonDirectory;
            var relative = value.Replace('/', Path.DirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.Combine(directory, relative));
            var prefix = Path.Combine(directory, "refs") + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? candidate : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> FindSymbolicRefTargets(
        string gitDirectory, string commonDirectory, string? first)
    {
        var targets = new List<string>();
        if (first is null) return targets;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { first };
        var current = first;
        while (targets.Count < 16)
        {
            string? line;
            try
            {
                using var reader = File.OpenText(current);
                line = reader.ReadLine();
            }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }

            if (line is null || !line.StartsWith("ref: ", StringComparison.Ordinal)) break;
            var target = ResolveRef(gitDirectory, commonDirectory, line["ref: ".Length..].Trim());
            if (target is null || !seen.Add(target)) break;
            targets.Add(target);
            current = target;
        }

        return targets;
    }
}

internal readonly record struct LocalFingerprint(
    FileStamp Head,
    FileStamp Index,
    FileStamp Refs,
    FileStamp PackedRefs,
    FileStamp HeadLog,
    FileStamp FetchHead);

internal readonly record struct LocalWorktreeFingerprint(
    FileStamp Config,
    FileStamp WorktreeConfig,
    FileStamp CommonFetchHead,
    FileStamp GitDirectory,
    FileStamp HeadRef,
    FileStamp UpstreamRef,
    FileStamp StashRef,
    FileStamp HeadsDirectory,
    FileStamp RemotesDirectory,
    DirectoryStamps TagDirectories,
    SymbolicRefStamps SymbolicRefs,
    FileStamp CommonReftable,
    FileStamp WorktreeReftable);

internal readonly record struct SymbolicRefStamps(ulong Hash, int Count)
{
    public static SymbolicRefStamps Read(IEnumerable<string> paths)
    {
        const ulong prime = 1099511628211;
        var hash = 14695981039346656037UL;
        var count = 0;
        unchecked
        {
            foreach (var path in paths)
            {
                foreach (var character in path)
                {
                    hash = (hash ^ char.ToUpperInvariant(character)) * prime;
                }

                var stamp = FileStamp.ReadFile(path);
                hash = (hash ^ (ulong)stamp.LastWriteTicks) * prime;
                hash = (hash ^ (ulong)stamp.Length) * prime;
                hash = (hash ^ (ulong)stamp.Attributes) * prime;
                count++;
            }
        }

        return new SymbolicRefStamps(hash, count);
    }
}

internal readonly record struct DirectoryStamps(ulong Hash, int Count)
{
    public static DirectoryStamps Read(IReadOnlyList<string> paths)
    {
        const ulong prime = 1099511628211;
        var hash = 14695981039346656037UL;
        unchecked
        {
            foreach (var path in paths)
            {
                foreach (var character in path)
                {
                    hash = (hash ^ char.ToUpperInvariant(character)) * prime;
                }

                var stamp = FileStamp.ReadDirectory(path);
                hash = (hash ^ (ulong)stamp.LastWriteTicks) * prime;
                hash = (hash ^ (ulong)stamp.Attributes) * prime;
            }
        }

        return new DirectoryStamps(hash, paths.Count);
    }
}

internal readonly record struct FileStamp(long LastWriteTicks, long Length, FileAttributes Attributes)
{
    private static readonly Meter Meter = new("MbdGitTool.LocalFreshness");
    private static readonly Counter<long> StatReads =
        Meter.CreateCounter<long>("local.fingerprint.stat_reads");

    public static FileStamp ReadFile(string? path)
    {
        if (path is null) return default;
        var info = new FileInfo(path);
        StatReads.Add(1);
        info.Refresh();
        return info.Exists ? new FileStamp(info.LastWriteTimeUtc.Ticks, info.Length, info.Attributes) : default;
    }

    public static FileStamp ReadDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        StatReads.Add(1);
        info.Refresh();
        return info.Exists ? new FileStamp(info.LastWriteTimeUtc.Ticks, 0, info.Attributes) : default;
    }
}
