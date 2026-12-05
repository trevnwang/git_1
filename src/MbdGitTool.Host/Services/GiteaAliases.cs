using System;
using System.Collections.Generic;

namespace MbdGitTool.Host.Services;

internal static class GiteaAliasScope
{
    public static bool TryGetBases(Uri primary, IReadOnlyList<string> aliases, out List<Uri> bases)
    {
        bases = new List<Uri> { primary };
        foreach (var alias in aliases)
        {
            if (!Uri.TryCreate(alias?.Trim(), UriKind.Absolute, out var uri)
                || !uri.Scheme.Equals(primary.Scheme, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(uri.Host)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment)
                || !uri.AbsolutePath.TrimEnd('/').Equals(primary.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal))
            {
                return false;
            }

            if (!bases.Exists(x => Uri.Compare(x, uri, UriComponents.SchemeAndServer | UriComponents.Path,
                    UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0))
                bases.Add(uri);
        }
        return true;
    }
}
