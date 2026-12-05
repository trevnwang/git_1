using System;
using System.IO;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

[CollectionDefinition("HostLog isolation", DisableParallelization = true)]
public sealed class HostLogIsolationCollection;

[Collection("HostLog isolation")]
public sealed class HostLogIsolationTests
{
#if DEBUG
    [Fact]
    public void DebugTestLogRoot_RedirectsWritesToIsolatedDirectory()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Dir("logs");
        var previous = Environment.GetEnvironmentVariable("MBD_TEST_LOG_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("MBD_TEST_LOG_ROOT", root);
            Assert.Equal(root, HostLog.LogDirectory);
            var marker = "isolated-" + Guid.NewGuid().ToString("N");
            HostLog.Info(marker);
            Assert.Contains(marker, File.ReadAllText(Path.Combine(root, "host.log")), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MBD_TEST_LOG_ROOT", previous);
        }
    }
#endif
}
