using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class GiteaAliasesTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task AllConfiguredAddressesWorkAsPrimaryAndRemote(int primary, int remote)
    {
        using var ws = new TempWorkspace();
        var repo = ws.Dir("AR050A_NvMProxy_Impl");
        TestGit.InitRepo(repo);
        var addresses = new[] { "http://192.0.2.1:3000", "http://short.example:3000", "http://long.example:3000" };
        TestGit.Run(repo, "remote", "add", "origin", addresses[remote] + "/team/AR050A_NvMProxy_Impl.git");
        var config = new AppConfig
        {
            GiteaBaseUrl = addresses[primary], GiteaAliases = addresses,
            GiteaOrg = "team", GiteaToken = "test-token", AllowInsecureHttp = true
        };
        var scan = await new LocalScanner().ScanAsync(ws.Root, config);
        Assert.True(Assert.Single(scan.Repos).Facts.IsValidRepo);
        var (failure, environment) = await new RepoActionService(config: config).PrepareCredentialEnvironmentAsync(repo, "FETCH", CancellationToken.None);
        Assert.Null(failure);
        Assert.Contains(environment!, pair => pair.Value == "http." + addresses[remote] + "/.extraHeader");
    }

    [Fact]
    public async Task ConfiguredAliasRecognizedByScannerAndCredentialScope()
    {
        using var ws = new TempWorkspace();
        var repo = ws.Dir("AR050A_NvMProxy_Impl");
        TestGit.InitRepo(repo);
        TestGit.Run(repo, "remote", "add", "origin", "http://alias.example:3000/team/AR050A_NvMProxy_Impl.git");
        var configPath = ws.CreateFile("config.json", JsonSerializer.Serialize(new
        {
            workspaceRoot = ws.Root,
            gitea = new { baseUrl = "http://primary.example:3000", org = "team", aliases = new[] { "http://alias.example:3000" }, allowInsecureHttp = true }
        }));
        var config = AppConfig.Load(configPath) with { GiteaToken = "test-token" };
        var scan = await new LocalScanner().ScanAsync(ws.Root, config);
        Assert.Contains(scan.Repos, x => x.FullName == "AR050A_NvMProxy_Impl" && x.Facts.IsValidRepo);
        var service = new RepoActionService(config: config);
        var (failure, environment) = await service.PrepareCredentialEnvironmentAsync(repo, "FETCH", CancellationToken.None);
        Assert.Null(failure);
        Assert.Contains(environment!, pair => pair.Key.StartsWith("GIT_CONFIG_KEY_", StringComparison.Ordinal) &&
            pair.Value == "http.http://alias.example:3000/.extraHeader");
    }

    [Fact]
    public async Task AliasDoesNotPermitOtherPortsOrUnconfiguredPushUrl()
    {
        using var ws = new TempWorkspace();
        var repo = ws.Dir("AR050A_NvMProxy_Impl");
        TestGit.InitRepo(repo);
        TestGit.Run(repo, "remote", "add", "origin", "http://alias.example:3001/team/AR050A_NvMProxy_Impl.git");
        var path = ws.CreateFile("config.json", JsonSerializer.Serialize(new
        {
            gitea = new { baseUrl = "http://primary.example:3000", org = "team", aliases = new[] { "http://alias.example:3000" }, allowInsecureHttp = true }
        }));
        var config = AppConfig.Load(path) with { GiteaToken = "test-token" };
        var (failure, environment) = await new RepoActionService(config: config).PrepareCredentialEnvironmentAsync(repo, "FETCH", CancellationToken.None);
        Assert.Equal(BridgeErrorCodes.CredentialScope, failure?.Error?.Code);
        Assert.Null(environment);
    }

    [Theory]
    [InlineData("http://alias.example:3000/team/AR050A_NvMProxy_Impl.git", true)]
    [InlineData("http://primary.example:3000/team/AR050A_NvMProxy_Impl.git", true)]
    [InlineData("http://alias.example:3000//team/AR050A_NvMProxy_Impl.git", true)]
    [InlineData("http://alias.example:3001/team/AR050A_NvMProxy_Impl.git", false)]
    [InlineData("http://unknown.example:3000/team/AR050A_NvMProxy_Impl.git", false)]
    [InlineData("https://alias.example:3000/team/AR050A_NvMProxy_Impl.git", false)]
    [InlineData("http://alias.example:3000/other/AR050A_NvMProxy_Impl.git", false)]
    [InlineData("http://alias.example:3000/team/Other_Impl.git", false)]
    public async Task ScannerRequiresExactConfiguredHttpServiceAndRepository(string origin, bool valid)
    {
        using var ws = new TempWorkspace();
        var repo = ws.Dir("AR050A_NvMProxy_Impl");
        TestGit.InitRepo(repo);
        TestGit.Run(repo, "remote", "add", "origin", origin);
        var path = ws.CreateFile("config.json", JsonSerializer.Serialize(new
        {
            gitea = new { baseUrl = "http://primary.example:3000", org = "team", aliases = new[] { "http://alias.example:3000" } }
        }));
        var result = await new LocalScanner().ScanAsync(ws.Root, AppConfig.Load(path));
        Assert.Equal(valid, Assert.Single(result.Repos).Facts.IsValidRepo);
    }

    [Fact]
    public void ConfigSaveAndLoadPreservesAliases()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "config.json");
        var config = new AppConfig
        {
            GiteaBaseUrl = "http://primary.example:3000",
            GiteaOrg = "team",
            GiteaAliases = new[] { "http://alias.example:3000" }
        };
        Assert.True(AppConfig.Save(config, null, configPath: path));
        Assert.Equal(config.GiteaAliases, AppConfig.Load(path).GiteaAliases);
    }

    [Theory]
    [InlineData("https://alias.example:3000")]
    [InlineData("http://user@alias.example:3000")]
    [InlineData("http://alias.example:3000/other")]
    [InlineData("http://alias.example:3000/?q=1")]
    public async Task InvalidAliasFailsClosed(string alias)
    {
        using var ws = new TempWorkspace();
        var repo = ws.Dir("AR050A_NvMProxy_Impl");
        TestGit.InitRepo(repo);
        var path = ws.CreateFile("config.json", JsonSerializer.Serialize(new
        {
            gitea = new { baseUrl = "http://primary.example:3000", org = "team", aliases = new[] { alias }, allowInsecureHttp = true }
        }));
        var config = AppConfig.Load(path) with { GiteaToken = "test-token" };
        Assert.NotNull(config.LoadError);
        var (failure, environment) = await new RepoActionService(config: config).PrepareCredentialEnvironmentAsync(repo, "FETCH", CancellationToken.None);
        Assert.Equal(BridgeErrorCodes.GiteaConfigInvalid, failure?.Error?.Code);
        Assert.Null(environment);
    }
}
