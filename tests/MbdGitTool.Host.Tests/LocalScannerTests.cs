using System;
using System.IO;
using System.Threading.Tasks;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class LocalScannerTests
{
    [Fact]
    public async Task Scan_SshOriginRequiresExactOrganizationPath()
    {
        using var workspace = new TempWorkspace();
        var correct = workspace.Dir("CF100A_Demo_Impl");
        var nestedWrong = workspace.Dir("CF100A_Demo_Design");
        TestGit.InitRepo(correct);
        TestGit.InitRepo(nestedWrong);
        TestGit.Run(correct, "remote", "add", "origin", "git@gitea.test:RTCRepos/CF100A_Demo_Impl.git");
        TestGit.Run(nestedWrong, "remote", "add", "origin",
            "git@gitea.test:OtherOrg/RTCRepos/CF100A_Demo_Design.git");
        var config = TestAudit.NewConfig(workspace.Root) with
        {
            GiteaBaseUrl = "https://gitea.test",
            GiteaOrg = "RTCRepos"
        };

        var result = await new LocalScanner().ScanAsync(workspace.Root, config);

        Assert.Contains(result.Repos, repo => repo.FullName == "CF100A_Demo_Impl" && repo.Facts.IsValidRepo);
        Assert.Contains(result.Repos, repo => repo.FullName == "CF100A_Demo_Design" && !repo.Facts.IsValidRepo);
    }

    [Fact]
    public async Task Scan_SkipsDirectDirectoryWithoutGitEvenWhenWorkspaceIsRepository()
    {
        using var workspace = new TempWorkspace();
        TestGit.InitRepo(workspace.Root);
        workspace.Dir("AR005A_NxtrIoHwAbMgr_Impl");
        var repo = workspace.Dir("AR050A_NvMProxy_Impl");
        TestGit.InitRepo(repo);
        TestGit.Run(repo, "remote", "add", "origin", "https://example.test/team/AR050A_NvMProxy_Impl.git");

        var result = await new LocalScanner().ScanAsync(workspace.Root, TestAudit.NewConfig(workspace.Root));

        Assert.DoesNotContain(result.Repos, r => r.FullName == "AR005A_NxtrIoHwAbMgr_Impl");
        Assert.Contains(result.Issues, issue => issue.Contains("AR005A_NxtrIoHwAbMgr_Impl", StringComparison.Ordinal));
        Assert.Contains(result.Repos, r => r.FullName == "AR050A_NvMProxy_Impl" && r.Facts.IsValidRepo);
    }

    [Fact]
    public async Task Scan_IncludesValidWorktreeWithDotGitFile()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.Dir("source");
        TestGit.InitRepo(source);
        File.WriteAllText(Path.Combine(source, "file.txt"), "test");
        TestGit.CommitAll(source, "initial");
        TestGit.Run(source, "remote", "add", "origin", "https://example.test/team/AR100A_NxtrMath_Impl.git");
        var worktree = Path.Combine(workspace.Root, "AR100A_NxtrMath_Impl");
        TestGit.Run(source, "worktree", "add", "-b", "worktree-test", worktree);

        var result = await new LocalScanner().ScanAsync(workspace.Root, TestAudit.NewConfig(workspace.Root));

        Assert.True(File.Exists(Path.Combine(worktree, ".git")));
        Assert.Contains(result.Repos, r => r.FullName == "AR100A_NxtrMath_Impl" && r.Facts.IsValidRepo);
    }

    [Fact]
    public async Task Snapshot_ExcludesNonRepositoryFromLocalComponents()
    {
        using var workspace = new TempWorkspace();
        TestGit.InitRepo(workspace.Root);
        workspace.Dir("AR005A_NxtrIoHwAbMgr_Impl");
        var repo = workspace.Dir("AR050A_NvMProxy_Impl");
        TestGit.InitRepo(repo);
        TestGit.Run(repo, "remote", "add", "origin", "https://example.test/team/AR050A_NvMProxy_Impl.git");
        using var snapshots = new SnapshotService(TestAudit.NewConfig(workspace.Root));

        var snapshot = await snapshots.GetSnapshotAsync();

        Assert.Equal("local", snapshot.Source);
        Assert.DoesNotContain(snapshot.Components, component => component.ComponentId == "AR005A_NxtrIoHwAbMgr");
        Assert.Contains(snapshot.Components, component => component.ComponentId == "AR050A_NvMProxy");
    }
}
