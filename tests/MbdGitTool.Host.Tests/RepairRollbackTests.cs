using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Core.Domain;
using MbdGitTool.Core.Security;
using MbdGitTool.Host.Services;
using Xunit;

namespace MbdGitTool.Host.Tests;

public sealed class RepairRollbackTests
{
    [Fact]
    public async Task Repair_RollbackCollisionReportsBackupWithoutClaimingSuccess()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Dir("CF100A_Test_Impl");
        File.WriteAllText(Path.Combine(path, "note.txt"), "original");
        var config = Config(workspace.Root);
        var git = new FailingGit((directory, arguments) =>
        {
            Assert.Equal("init", arguments[0]);
            File.WriteAllText(Path.Combine(directory, "note.txt"), "new file");
            return GitResult.Fail("init failed");
        });
        var service = Service(config, git);

        var result = await service.RepairAsync(Repo(path), "CF100A_Test", "IMPL", Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.RepairFailed, result.ErrorCode);
        Assert.DoesNotContain("已回滚", result.Message, StringComparison.Ordinal);
        Assert.Contains("备份", result.Message, StringComparison.Ordinal);
        Assert.Contains("人工", result.Message, StringComparison.Ordinal);
        Assert.Equal("new file", File.ReadAllText(Path.Combine(path, "note.txt")));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(workspace.Root, ".trash"), "note.txt", SearchOption.AllDirectories));
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Contains(Path.GetDirectoryName(backup)!, result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Repair_RollbackDirectoryCollisionDoesNotMergeAndDeleteBackup()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Dir("CF100A_Test_Impl");
        Directory.CreateDirectory(Path.Combine(path, "subdirectory"));
        File.WriteAllText(Path.Combine(path, "subdirectory", "original.txt"), "original");
        var config = Config(workspace.Root);
        var git = new FailingGit((directory, arguments) =>
        {
            Assert.Equal("init", arguments[0]);
            Directory.CreateDirectory(Path.Combine(directory, "subdirectory"));
            File.WriteAllText(Path.Combine(directory, "subdirectory", "partial.txt"), "partial");
            return GitResult.Fail("init failed");
        });

        var result = await Service(config, git).RepairAsync(
            Repo(path), "CF100A_Test", "IMPL", Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Contains("人工", result.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(path, "subdirectory", "original.txt")));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(workspace.Root, ".trash"), "original.txt", SearchOption.AllDirectories));
        Assert.Equal("original", File.ReadAllText(backup));
    }

    [Fact]
    public async Task Reclone_PartialCloneKeepsOriginalBackupAndReportsIncompleteRollback()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Dir("CF100A_Test_Impl");
        File.WriteAllText(Path.Combine(path, "original.txt"), "original");
        var config = Config(workspace.Root);
        var git = new FailingGit((_, arguments) =>
        {
            if (arguments[0] == "clone")
            {
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "partial.txt"), "partial clone");
                return GitResult.Fail("clone failed");
            }
            return Preflight(arguments);
        });

        var result = await Service(config, git).RecloneAsync(
            Repo(path), "CF100A_Test", "IMPL", Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.RecloneFailed, result.ErrorCode);
        Assert.DoesNotContain("已回滚", result.Message, StringComparison.Ordinal);
        Assert.Contains("备份", result.Message, StringComparison.Ordinal);
        Assert.Contains("人工", result.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(path, "partial.txt")));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(workspace.Root, ".trash"), "original.txt", SearchOption.AllDirectories));
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Contains(Path.GetDirectoryName(backup)!, result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Reclone_UnknownUpstreamDoesNotMoveOriginalDirectory()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Dir("CF100A_Test_Impl");
        File.WriteAllText(Path.Combine(path, "original.txt"), "original");
        var config = Config(workspace.Root);
        var git = new FailingGit((_, arguments) =>
            arguments.Contains("@{upstream}") ? GitResult.Fail("no upstream") : Preflight(arguments));

        var result = await Service(config, git).RecloneAsync(
            Repo(path), "CF100A_Test", "IMPL", Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Equal(BridgeErrorCodes.ActionNotAllowed, result.ErrorCode);
        Assert.Contains("无法确认", result.Message, StringComparison.Ordinal);
        Assert.Equal("original", File.ReadAllText(Path.Combine(path, "original.txt")));
        Assert.False(Directory.Exists(Path.Combine(workspace.Root, ".trash")));
    }

    [Fact]
    public async Task Reclone_FailedCloneWithoutPartialDirectoryRestoresOriginal()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Dir("CF100A_Test_Impl");
        File.WriteAllText(Path.Combine(path, "original.txt"), "original");
        var config = Config(workspace.Root);
        var git = new FailingGit((_, arguments) =>
            arguments[0] == "clone" ? GitResult.Fail("clone failed") : Preflight(arguments));

        var result = await Service(config, git).RecloneAsync(
            Repo(path), "CF100A_Test", "IMPL", Arguments(), CancellationToken.None);

        Assert.Equal(JobItemStates.Failed, result.State);
        Assert.Contains("已回滚", result.Message, StringComparison.Ordinal);
        Assert.Equal("original", File.ReadAllText(Path.Combine(path, "original.txt")));
    }

    private static AppConfig Config(string root) => new()
    {
        WorkspaceRoot = root,
        GiteaBaseUrl = "https://example.test",
        GiteaOrg = "example"
    };

    private static BatchOperationService Service(AppConfig config, GitCli git) =>
        new(config, new RepoActionService(config: config), git, new PathPolicy(config.WorkspaceRoot!));

    private static StoredJobArguments Arguments() =>
        new(null, null, null, true, false, false, false, false, false, null, "CF100A_Test");

    private static RepoRef Repo(string path)
    {
        var repo = new RepoDto("IMPL", "INVALID", null, "main", null, 0, 0, 0, 0, true,
            path, Array.Empty<string>(), RepoName: Path.GetFileName(path));
        var component = new ComponentDto("CF100A_Test", "INVALID", 0, "main", null, false,
            Array.Empty<string>(), new[] { repo });
        return new RepoRef(component.ComponentId, component, repo);
    }

    private static GitResult Preflight(IReadOnlyList<string> args) => args[0] switch
    {
        "status" => new GitResult(0, "", ""),
        "rev-list" => new GitResult(0, "0", ""),
        "rev-parse" when args.Contains("@{upstream}") => new GitResult(0, "head", ""),
        "rev-parse" when args.Contains("refs/stash") => GitResult.Fail("no stash"),
        _ => throw new InvalidOperationException("Unexpected git command: " + string.Join(" ", args))
    };

    private sealed class FailingGit(Func<string, IReadOnlyList<string>, GitResult> execute) : GitCli
    {
        public override Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null) =>
            Task.FromResult(execute(workingDirectory, arguments));
    }
}
