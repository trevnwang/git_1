using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MbdGitTool.Host.Services;

internal static class GitIgnoredFileGuard
{
    public static async Task<(GitResult? Failure, bool Overlap)> CheckAsync(
        GitCli git, string localPath, IEnumerable<string[]> pathQueries, CancellationToken cancellationToken)
    {
        var ignored = await git.RunAsync(localPath,
            new[] { "ls-files", "--others", "--ignored", "--exclude-standard", "-z" }, cancellationToken)
            .ConfigureAwait(false);
        if (!ignored.Success) return (ignored, false);
        var ignoredPaths = ignored.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (ignoredPaths.Length == 0) return (null, false);

        foreach (var query in pathQueries)
        {
            var touched = await git.RunAsync(localPath, query, cancellationToken).ConfigureAwait(false);
            if (!touched.Success) return (touched, false);
            foreach (var path in touched.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (ignoredPaths.Any(ignoredPath =>
                    path.Equals(ignoredPath, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(ignoredPath + "/", StringComparison.OrdinalIgnoreCase)
                    || ignoredPath.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)))
                    return (null, true);
            }
        }
        return (null, false);
    }
}
