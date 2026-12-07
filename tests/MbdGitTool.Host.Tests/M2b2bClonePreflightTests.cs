using System.IO;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;
using MbdGitTool.Core.Security;
using MbdGitTool.Host.Services;
using Xunit;

namespace MbdGitTool.Host.Tests;

/// <summary>AC-OP-02/05：Clone 预检（目标已存在/长路径）在网络前零写阻断。</summary>
public sealed class M2b2bClonePreflightTests
{
    [Fact]
    public async Task Clone_DiskSpaceLowInjection_ReturnsDiskFull()
    {
        using var workspace = new TempWorkspace();
        var config = new AppConfig
        {
            WorkspaceRoot = workspace.Root,
            AuditRoot = TestAudit.NewRoot(),
            JobsRoot = TestAudit.NewJobsRoot(),
            DatabasePath = TestAudit.NewDatabasePath(),
            ExportsRoot = TestAudit.NewExportsRoot(),
            GiteaBaseUrl = "https://example.test",
            GiteaOrg = "RTCRepos",
        };
        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));
        Environment.SetEnvironmentVariable("MBD_FAULT_INJECT", "DISK_SPACE_LOW");
        try
        {
            var result = await batch.CloneAsync(null, "CF212A_Disk", "IMPL", CancellationToken.None);
            Assert.Equal(JobItemStates.Failed, result.State);
            Assert.Equal(BridgeErrorCodes.DiskFull, result.ErrorCode);
            Assert.False(Directory.Exists(Path.Combine(workspace.Root, "CF212A_Disk_IMPL")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MBD_FAULT_INJECT", null);
        }
    }

    [Theory]
    [InlineData("GIT_NET_404", "E_REMOTE_NOT_FOUND")]
    [InlineData("GIT_NET_TIMEOUT", "E_NETWORK")]
    public async Task Clone_NetInjection_ClassifiesError(string fault, string expectedCode)
    {
        using var workspace = new TempWorkspace();
        var config = new AppConfig
        {
            WorkspaceRoot = workspace.Root,
            AuditRoot = TestAudit.NewRoot(),
            JobsRoot = TestAudit.NewJobsRoot(),
            DatabasePath = TestAudit.NewDatabasePath(),
            ExportsRoot = TestAudit.NewExportsRoot(),
            GiteaBaseUrl = "https://example.test",
            GiteaOrg = "RTCRepos",
        };
        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));
        Environment.SetEnvironmentVariable("MBD_FAULT_INJECT", fault);
        try
        {
            var result = await batch.CloneAsync(null, "CF212A_Net", "IMPL", CancellationToken.None);
            Assert.Equal(JobItemStates.Failed, result.State);
            Assert.Equal(expectedCode, result.ErrorCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MBD_FAULT_INJECT", null);
        }
    }
    [Fact]
    public async Task Clone_NetAuth401Injection_ReturnsAuthFailed()
    {
        using var workspace = new TempWorkspace();
        var config = new AppConfig
        {
            WorkspaceRoot = workspace.Root,
            AuditRoot = TestAudit.NewRoot(),
            JobsRoot = TestAudit.NewJobsRoot(),
            DatabasePath = TestAudit.NewDatabasePath(),
            ExportsRoot = TestAudit.NewExportsRoot(),
            GiteaBaseUrl = "https://example.test",
            GiteaOrg = "RTCRepos",
        };
        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));
        Environment.SetEnvironmentVariable("MBD_FAULT_INJECT", "GIT_NET_AUTH_401");
        try
        {
            var result = await batch.CloneAsync(null, "CF212A_Auth", "IMPL", CancellationToken.None);
            Assert.Equal(JobItemStates.Failed, result.State);
            Assert.Equal(BridgeErrorCodes.AuthFailed, result.ErrorCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MBD_FAULT_INJECT", null);
        }
    }
    [Fact]
    public async Task Clone_UnmanagedTargetDirectoryReturnsConflictWithoutOverwrite()
    {
        using var workspace = new TempWorkspace();
        var config = TestAudit.NewConfig(workspace.Root);
        var target = Path.Combine(workspace.Root, "CF900A_Demo_IMPL");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");

        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));
        var result = await batch.CloneAsync(null, "CF900A_Demo", "IMPL", CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal("E_TARGET_CONFLICT", result.ErrorCode);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));

        var preview = await batch.PreviewAsync(
            "CLONE",
            null,
            "CF900A_Demo",
            "IMPL",
            new StoredJobArguments(null, null, null, false, true, false, false, false, false, null),
            CancellationToken.None);
        Assert.Equal(JobItemStates.Preview, preview.State);
        Assert.Contains("E_TARGET_CONFLICT", preview.Message, StringComparison.Ordinal);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    public async Task Clone_TargetFileReturnsConflictWithoutStartingGit()
    {
        using var workspace = new TempWorkspace();
        var target = Path.Combine(workspace.Root, "CF901A_Demo_IMPL");
        File.WriteAllText(target, "keep");
        var config = TestAudit.NewConfig(workspace.Root) with
        {
            GiteaBaseUrl = "https://example.test",
            GiteaOrg = "RTCRepos"
        };
        var git = new NoNetworkGit();
        var batch = new BatchOperationService(
            config,
            new RepoActionService(config: config),
            git,
            new PathPolicy(workspace.Root));

        var result = await batch.CloneAsync(null, "CF901A_Demo", "IMPL", CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal("E_TARGET_CONFLICT", result.ErrorCode);
        Assert.Equal("keep", File.ReadAllText(target));
        Assert.Equal(0, git.Calls);
    }

    [Fact]
    public async Task Clone_ExistingGitRepositoryWithMatchingOriginIsSkippedWithoutMutation()
    {
        using var workspace = new TempWorkspace();
        var repoName = "CF902A_Demo_IMPL";
        var target = Path.Combine(workspace.Root, repoName);
        TestGit.InitRepo(target);
        var expectedOrigin = "https://example.test/RTCRepos/" + repoName + ".git";
        TestGit.Run(target, "remote", "add", "origin", expectedOrigin);
        var config = TestAudit.NewConfig(workspace.Root) with
        {
            GiteaBaseUrl = "https://example.test",
            GiteaOrg = "RTCRepos"
        };
        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));

        var result = await batch.CloneAsync(null, "CF902A_Demo", "IMPL", CancellationToken.None);

        Assert.Equal(JobItemStates.Skipped, result.State);
        Assert.Equal(expectedOrigin, TestGit.Capture(target, "remote", "get-url", "origin"));
    }

    [Fact]
    public async Task Clone_ExistingGitRepositoryWithMismatchedOriginIsConflict()
    {
        using var workspace = new TempWorkspace();
        var repoName = "CF903A_Demo_IMPL";
        var target = Path.Combine(workspace.Root, repoName);
        TestGit.InitRepo(target);
        TestGit.Run(target, "remote", "add", "origin", "https://other.example.test/RTCRepos/" + repoName + ".git");
        var config = TestAudit.NewConfig(workspace.Root) with
        {
            GiteaBaseUrl = "https://example.test",
            GiteaOrg = "RTCRepos"
        };
        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));

        var result = await batch.CloneAsync(null, "CF903A_Demo", "IMPL", CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal("E_TARGET_CONFLICT", result.ErrorCode);
        Assert.Equal("https://other.example.test/RTCRepos/" + repoName + ".git",
            TestGit.Capture(target, "remote", "get-url", "origin"));
    }

    [Fact]
    public async Task Clone_ExistingSshOriginWithUnverifiablePortIsConflict()
    {
        using var workspace = new TempWorkspace();
        var repoName = "CF904A_Demo_IMPL";
        var target = Path.Combine(workspace.Root, repoName);
        TestGit.InitRepo(target);
        TestGit.Run(target, "remote", "add", "origin",
            "ssh://git@example.test:2222/RTCRepos/" + repoName + ".git");
        var config = TestAudit.NewConfig(workspace.Root) with
        {
            GiteaBaseUrl = "https://example.test:3000/proxy",
            GiteaOrg = "RTCRepos"
        };
        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));

        var result = await batch.CloneAsync(null, "CF904A_Demo", "IMPL", CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal("E_TARGET_CONFLICT", result.ErrorCode);
        Assert.Equal("ssh://git@example.test:2222/RTCRepos/" + repoName + ".git",
            TestGit.Capture(target, "remote", "get-url", "origin"));
    }

    [Fact]
    public async Task Clone_TargetAppearingDuringRemotePreflightIsNotPopulated()
    {
        using var workspace = new TempWorkspace();
        var target = Path.Combine(workspace.Root, "CF905A_Demo_IMPL");
        var config = TestAudit.NewConfig(workspace.Root) with
        {
            GiteaBaseUrl = "https://example.test",
            GiteaOrg = "RTCRepos"
        };
        var git = new TargetAppearingGit(target);
        var batch = new BatchOperationService(
            config,
            new RepoActionService(config: config),
            git,
            new PathPolicy(workspace.Root));

        var result = await batch.CloneAsync(null, "CF905A_Demo", "IMPL", CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal("E_TARGET_CONFLICT", result.ErrorCode);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "user.txt")));
        Assert.Equal(0, git.CloneCalls);
    }

    [Fact]
    public async Task Clone_TooLongTargetPath_IsRejectedBeforeNetwork()
    {
        using var workspace = new TempWorkspace();
        var config = new AppConfig
        {
            WorkspaceRoot = workspace.Root,
            AuditRoot = TestAudit.NewRoot(),
            JobsRoot = TestAudit.NewJobsRoot(),
            DatabasePath = TestAudit.NewDatabasePath(),
            ExportsRoot = TestAudit.NewExportsRoot(),
            GiteaBaseUrl = "http://localhost:1",
            GiteaOrg = "org",
        };
        var componentId = new string('A', 230);
        var batch = new BatchOperationService(config, new RepoActionService(config: config), paths: new PathPolicy(workspace.Root));

        var result = await batch.CloneAsync(null, componentId, "IMPL", CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.PathTooLong, result.ErrorCode);
        Assert.False(Directory.Exists(Path.Combine(workspace.Root, componentId + "_IMPL")));
    }

    private sealed class NoNetworkGit : GitCli
    {
        public int Calls { get; private set; }

        public override Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            Calls++;
            return Task.FromResult(GitResult.Fail("network Git call should not occur"));
        }
    }

    private sealed class TargetAppearingGit(string targetPath) : GitCli
    {
        public int CloneCalls { get; private set; }

        public override Task<GitResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            if (arguments.Count > 0 && arguments[0] == "ls-remote")
            {
                Directory.CreateDirectory(targetPath);
                File.WriteAllText(Path.Combine(targetPath, "user.txt"), "keep");
                return Task.FromResult(new GitResult(0, string.Empty, string.Empty));
            }
            if (arguments.Count > 0 && arguments[0] == "clone")
                CloneCalls++;
            return Task.FromResult(GitResult.Fail("unexpected Git command"));
        }
    }
}
