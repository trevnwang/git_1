using System;
using System.Collections.Generic;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

internal sealed class InMemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);

    public bool FailWrites { get; set; }

    public Action<string, string>? BeforeWrite { get; set; }
    public Action<string>? BeforeDelete { get; set; }

    public IReadOnlyDictionary<string, string> Entries
    {
        get
        {
            lock (_entries)
                return new Dictionary<string, string>(_entries, StringComparer.Ordinal);
        }
    }

    public bool TryRead(string target, out string? secret)
    {
        lock (_entries)
            _entries.TryGetValue(target, out secret);
        return true;
    }

    public bool TryWrite(string target, string secret)
    {
        if (FailWrites)
            return false;
        BeforeWrite?.Invoke(target, secret);
        lock (_entries)
            _entries[target] = secret;
        return true;
    }

    public bool TryDelete(string target)
    {
        BeforeDelete?.Invoke(target);
        lock (_entries)
            _entries.Remove(target);
        return true;
    }
}
