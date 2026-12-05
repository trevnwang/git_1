using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace MbdGitTool.Host.Services;

internal interface ILocalGitEnvironment
{
    string? GetGitEnvironmentVariable(string name);
}

internal sealed class LocalGitIgnoreDependencies(GitCli git)
{
    private readonly SemaphoreSlim _rootsGate = new(1, 1);
    private ConfigurationRoots? _configurationRoots;

    public async Task<LocalGitIgnoreTarget> ResolveAsync(
        string repository, LocalFingerprintTarget fingerprintTarget, CancellationToken cancellationToken)
    {
        var roots = await GetConfigurationRootsAsync(repository, cancellationToken).ConfigureAwait(false);
        var known = roots.Paths.Select(path => ResolvePath(repository, path)).Concat(new[]
        {
            Path.Combine(fingerprintTarget.CommonDirectory, "config"),
            Path.Combine(fingerprintTarget.GitDirectory, "config.worktree")
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var knownBefore = ReadFiles(known, new LocalGitFileCache());

        var first = await ReadConfigurationAsync(repository, cancellationToken).ConfigureAwait(false);
        var firstTarget = CreateTarget(repository, fingerprintTarget, roots, known, first);
        var before = firstTarget.Read(new LocalGitFileCache());
        var second = await ReadConfigurationAsync(repository, cancellationToken).ConfigureAwait(false);
        var secondTarget = CreateTarget(repository, fingerprintTarget, roots, known, second);
        var after = secondTarget.Read(new LocalGitFileCache());
        if (!string.Equals(first, second, StringComparison.Ordinal)
            || !firstTarget.SamePaths(secondTarget)
            || !before.SameAs(after)
            || !knownBefore.SequenceEqual(ReadFiles(known, new LocalGitFileCache())))
        {
            throw new IOException("Git configuration changed during freshness verification.");
        }

        return secondTarget;
    }

    private async Task<ConfigurationRoots> GetConfigurationRootsAsync(
        string repository, CancellationToken cancellationToken)
    {
        await _rootsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configurationRoots is not null) return _configurationRoots;
            var result = await git.RunAsync(repository, new[] { "var", "-l" }, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.Success) throw new IOException("Git configuration sources could not be determined.");

            var lines = result.Stdout.Split('\n')
                .Select(line => line.TrimEnd('\r'))
                .Where(line => line.StartsWith("GIT_CONFIG_GLOBAL=", StringComparison.Ordinal)
                    || line.StartsWith("GIT_CONFIG_SYSTEM=", StringComparison.Ordinal))
                .ToArray();
            var paths = lines.Select(line => line[(line.IndexOf('=') + 1)..])
                .Where(path => path.Length > 0).ToList();
            var globalKnown = lines.Any(line => line.StartsWith("GIT_CONFIG_GLOBAL=", StringComparison.Ordinal));
            var systemKnown = lines.Any(line => line.StartsWith("GIT_CONFIG_SYSTEM=", StringComparison.Ordinal));
            if (!globalKnown && GetEnvironment("GIT_CONFIG_GLOBAL") is { } global)
            {
                globalKnown = true;
                if (global.Length > 0) paths.Add(global);
            }
            if (!systemKnown && GetEnvironment("GIT_CONFIG_SYSTEM") is { } system)
            {
                systemKnown = true;
                if (system.Length > 0) paths.Add(system);
            }
            if (!systemKnown && IsEnabled(GetEnvironment("GIT_CONFIG_NOSYSTEM"))) systemKnown = true;

            _configurationRoots = new ConfigurationRoots(
                paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), globalKnown, systemKnown);
            return _configurationRoots;
        }
        finally
        {
            _rootsGate.Release();
        }
    }

    private async Task<string> ReadConfigurationAsync(string repository, CancellationToken cancellationToken)
    {
        var result = await git.RunAsync(repository, new[]
        {
            "-c", "mbdlocalfreshness.home=~/.gitconfig", "config",
            "--includes", "--null", "--show-scope", "--show-origin", "--type=path", "--list"
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Success) throw new IOException("Git configuration could not be verified.");
        return result.Stdout;
    }

    private LocalGitIgnoreTarget CreateTarget(
        string repository, LocalFingerprintTarget fingerprintTarget, ConfigurationRoots roots,
        IReadOnlyList<string> known, string output)
    {
        var configFiles = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        var fields = output.Split('\0');
        if (fields.Length < 4 || fields[^1].Length != 0 || (fields.Length - 1) % 3 != 0)
            throw new IOException("Git returned an incomplete configuration listing.");

        string? homeMarker = null;
        string? excludes = null;
        var configuredExcludes = false;
        var hasConditionalIncludes = false;
        var systemSourceKnown = roots.SystemKnown;
        for (var index = 0; index < fields.Length - 1; index += 3)
        {
            var scope = fields[index];
            var origin = fields[index + 1];
            var entry = fields[index + 2];
            var separator = entry.IndexOf('\n');
            var key = separator < 0 ? entry : entry[..separator];
            var value = separator < 0 ? "" : entry[(separator + 1)..];
            string? source = null;
            if (origin.StartsWith("file:", StringComparison.Ordinal))
            {
                source = ResolvePath(repository, origin["file:".Length..]);
                configFiles.Add(source);
                if (scope.Equals("system", StringComparison.Ordinal)) systemSourceKnown = true;
            }
            else if (!origin.Equals("command line:", StringComparison.Ordinal))
            {
                throw new IOException("Git reported an unsupported configuration source.");
            }

            if (key.Equals("mbdlocalfreshness.home", StringComparison.OrdinalIgnoreCase))
                homeMarker = value;
            if (key.Equals("core.excludesfile", StringComparison.OrdinalIgnoreCase))
            {
                configuredExcludes = true;
                excludes = value;
            }

            var conditionalInclude = key.StartsWith("includeif.", StringComparison.OrdinalIgnoreCase)
                && key.EndsWith(".path", StringComparison.OrdinalIgnoreCase);
            hasConditionalIncludes |= conditionalInclude;
            if (key.Equals("include.path", StringComparison.OrdinalIgnoreCase) || conditionalInclude)
            {
                if (value.Length == 0) throw new IOException("Git reported an empty include path.");
                var baseDirectory = source is null ? repository : Path.GetDirectoryName(source)!;
                configFiles.Add(ResolvePath(baseDirectory, value));
            }
        }

        if (string.IsNullOrEmpty(homeMarker) || homeMarker.StartsWith('~'))
            throw new IOException("Git home could not be determined.");
        if (!systemSourceKnown)
            throw new IOException("Git system configuration source could not be determined.");

        var home = Path.GetDirectoryName(ResolvePath(repository, homeMarker))!;
        var xdgHome = GetEnvironment("XDG_CONFIG_HOME");
        var xdg = string.IsNullOrEmpty(xdgHome) ? Path.Combine(home, ".config") : xdgHome;
        if (!roots.GlobalKnown)
        {
            configFiles.Add(Path.Combine(home, ".gitconfig"));
            configFiles.Add(ResolvePath(repository, Path.Combine(xdg, "git", "config")));
        }

        var excludeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(fingerprintTarget.CommonDirectory, "info", "exclude")
        };
        if (configuredExcludes)
        {
            if (!string.IsNullOrEmpty(excludes)) excludeFiles.Add(ResolvePath(repository, excludes));
        }
        else
        {
            excludeFiles.Add(ResolvePath(repository, Path.Combine(xdg, "git", "ignore")));
        }

        return new LocalGitIgnoreTarget(configFiles, excludeFiles, hasConditionalIncludes);
    }

    private string? GetEnvironment(string name) =>
        git is ILocalGitEnvironment provider
            ? provider.GetGitEnvironmentVariable(name)
            : Environment.GetEnvironmentVariable(name);

    private static bool IsEnabled(string? value) =>
        value is not null && (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("on", StringComparison.OrdinalIgnoreCase)
            || (long.TryParse(value, out var number) && number != 0));

    private static string ResolvePath(string baseDirectory, string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith('~'))
            throw new IOException("Git reported an unsupported path.");
        try
        {
            return Path.GetFullPath(path, baseDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            throw new IOException("Git reported an invalid path.", ex);
        }
    }

    private static LocalGitFileStamp[] ReadFiles(IEnumerable<string> paths, LocalGitFileCache cache) =>
        paths.Select(cache.Read).ToArray();

    private sealed record ConfigurationRoots(IReadOnlyList<string> Paths, bool GlobalKnown, bool SystemKnown);
}

internal sealed class LocalGitIgnoreTarget
{
    private readonly string[] _configurationFiles;
    private readonly string[] _excludeFiles;

    public LocalGitIgnoreTarget(
        IEnumerable<string> configurationFiles, IEnumerable<string> excludeFiles, bool hasConditionalIncludes)
    {
        _configurationFiles = configurationFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        _excludeFiles = excludeFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        HasConditionalIncludes = hasConditionalIncludes;
    }

    public bool HasConditionalIncludes { get; }

    public LocalGitIgnoreFingerprint Read(LocalGitFileCache cache) => new(
        _configurationFiles.Select(cache.Read).ToArray(),
        _excludeFiles.Select(cache.Read).ToArray());

    public bool ConfigurationChanged(LocalGitIgnoreFingerprint baseline, LocalGitFileCache cache) =>
        !_configurationFiles.Select(cache.Read).SequenceEqual(baseline.Configuration);

    public bool DependenciesChanged(LocalGitIgnoreFingerprint baseline, LocalGitFileCache cache) =>
        ConfigurationChanged(baseline, cache) || !_excludeFiles.Select(cache.Read).SequenceEqual(baseline.Excludes);

    public bool SamePaths(LocalGitIgnoreTarget other) =>
        HasConditionalIncludes == other.HasConditionalIncludes
        && _configurationFiles.SequenceEqual(other._configurationFiles, StringComparer.OrdinalIgnoreCase)
        && _excludeFiles.SequenceEqual(other._excludeFiles, StringComparer.OrdinalIgnoreCase);

}

internal sealed record LocalGitIgnoreFingerprint(
    LocalGitFileStamp[] Configuration, LocalGitFileStamp[] Excludes)
{
    public bool SameAs(LocalGitIgnoreFingerprint other) =>
        Configuration.SequenceEqual(other.Configuration) && Excludes.SequenceEqual(other.Excludes);
}

internal readonly record struct LocalGitFileStamp(bool Exists, string? Digest);

internal sealed class LocalGitFileCache
{
    private readonly ConcurrentDictionary<string, Lazy<LocalGitFileStamp>> _files =
        new(StringComparer.OrdinalIgnoreCase);

    public LocalGitFileStamp Read(string path) =>
        _files.GetOrAdd(path, static item => new Lazy<LocalGitFileStamp>(() => ReadFile(item))).Value;

    private static LocalGitFileStamp ReadFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var before = new FileInfo(path);
            before.Refresh();
            if (!before.Exists) throw new IOException("Git dependency is not readable.");
            var length = before.Length;
            var modified = before.LastWriteTimeUtc;
            var digest = SHA256.HashData(stream);
            var after = new FileInfo(path);
            after.Refresh();
            if (!after.Exists || after.Length != length || after.LastWriteTimeUtc != modified)
                throw new IOException("Git dependency changed while being read.");
            return new LocalGitFileStamp(true, Convert.ToHexString(digest));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }
    }
}
