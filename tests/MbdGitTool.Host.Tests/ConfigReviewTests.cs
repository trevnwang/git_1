using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class ConfigReviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkspaceOnlySave_PreservesStoredConnectionAndCredential(bool deserializeBridgeRequest)
    {
        using var fixture = new ConfigFixture();
        var input = deserializeBridgeRequest
            ? JsonSerializer.Deserialize<SaveConfigParams>(
                JsonSerializer.Serialize(new { workspaceRoot = fixture.NewWorkspace }),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            : new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace);

        var result = fixture.Editor.Save(input);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
        using var json = JsonDocument.Parse(File.ReadAllText(fixture.ConfigPath));
        var gitea = json.RootElement.GetProperty("gitea");
        Assert.Equal("http://example.invalid", gitea.GetProperty("baseUrl").GetString());
        Assert.Equal("team", gitea.GetProperty("org").GetString());
        Assert.True(gitea.GetProperty("allowInsecureHttp").GetBoolean());
        Assert.Equal(fixture.CredentialTarget, gitea.GetProperty("credentialTarget").GetString());
        Assert.Equal("http://alias.invalid", gitea.GetProperty("aliases")[0].GetString());
        Assert.Equal("keep", gitea.GetProperty("customOption").GetString());
        var reloaded = fixture.Load();
        Assert.Equal(fixture.NewWorkspace, reloaded.WorkspaceRoot);
        Assert.Equal(ConfigFixture.Token, reloaded.GiteaToken);
    }

    [Fact]
    public void WorkspaceOnlySave_PreservesValuesHiddenByEnvironmentOverrides()
    {
        using var fixture = new ConfigFixture();
        fixture.ChangeConnection("https://example.invalid", "team",
            new[] { "https://alias.invalid" });
        string? EnvironmentValue(string name) => name switch
        {
            "MBD_GITEA_URL" => "https://override.invalid",
            "MBD_GITEA_ORG" => "override-team",
            "MBD_GITEA_ALLOW_INSECURE_HTTP" => "false",
            _ => null
        };
        var active = fixture.Load(EnvironmentValue);
        var editor = new ConfigEditService(active, fixture.ConfigPath, tokenProtector: null, environment: EnvironmentValue,
            tokenReader: () => null, credentialStore: fixture.CredentialStore);

        var result = editor.Save(new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace));

        Assert.True(result.Ok, result.Error?.Message);
        using var json = JsonDocument.Parse(File.ReadAllText(fixture.ConfigPath));
        var gitea = json.RootElement.GetProperty("gitea");
        Assert.Equal("https://example.invalid", gitea.GetProperty("baseUrl").GetString());
        Assert.Equal("team", gitea.GetProperty("org").GetString());
        Assert.True(gitea.GetProperty("allowInsecureHttp").GetBoolean());
        Assert.Equal(fixture.CredentialTarget, gitea.GetProperty("credentialTarget").GetString());
    }

    [Fact]
    public void SerializedWorkspaceOnlySave_PreservesUnspecifiedConnectionFields()
    {
        using var fixture = new ConfigFixture();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace);
        var input = JsonSerializer.Deserialize<SaveConfigParams>(JsonSerializer.Serialize(request, options), options)!;

        var result = fixture.Editor.Save(input);

        Assert.True(result.Ok, result.Error?.Message);
        var reloaded = fixture.Load();
        Assert.Equal("http://example.invalid", reloaded.GiteaBaseUrl);
        Assert.Equal("team", reloaded.GiteaOrg);
        Assert.True(reloaded.AllowInsecureHttp);
        Assert.Equal(ConfigFixture.Token, reloaded.GiteaToken);
    }

    [Fact]
    public void SerializedExplicitNullConnection_ClearsBothFields()
    {
        using var fixture = new ConfigFixture();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = new SaveConfigParams(fixture.Workspace, null, null);
        var input = JsonSerializer.Deserialize<SaveConfigParams>(JsonSerializer.Serialize(request, options), options)!;

        var result = fixture.Editor.Save(input);

        Assert.True(result.Ok, result.Error?.Message);
        var reloaded = fixture.Load();
        Assert.Null(reloaded.GiteaBaseUrl);
        Assert.Null(reloaded.GiteaOrg);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitNullConnection_ClearsBothFields(bool deserializeBridgeRequest)
    {
        using var fixture = new ConfigFixture();
        var input = deserializeBridgeRequest
            ? JsonSerializer.Deserialize<SaveConfigParams>(
                JsonSerializer.Serialize(new { workspaceRoot = fixture.Workspace, giteaBaseUrl = (string?)null, giteaOrg = (string?)null }),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            : new SaveConfigParams(fixture.Workspace, null, null);

        var result = fixture.Editor.Save(input);

        Assert.True(result.Ok, result.Error?.Message);
        var reloaded = fixture.Load();
        Assert.Null(reloaded.GiteaBaseUrl);
        Assert.Null(reloaded.GiteaOrg);
        Assert.Null(reloaded.GiteaToken);
    }

    [Fact]
    public void ExplicitInsecureHttpChange_DoesNotClearOmittedConnectionFields()
    {
        using var fixture = new ConfigFixture();
        var input = JsonSerializer.Deserialize<SaveConfigParams>(
            JsonSerializer.Serialize(new { workspaceRoot = fixture.Workspace, allowInsecureHttp = false, clearToken = true }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var result = fixture.Editor.Save(input);

        Assert.True(result.Ok, result.Error?.Message);
        var reloaded = fixture.Load();
        Assert.Equal("http://example.invalid", reloaded.GiteaBaseUrl);
        Assert.Equal("team", reloaded.GiteaOrg);
        Assert.False(reloaded.AllowInsecureHttp);
        Assert.Null(reloaded.GiteaToken);
    }

    [Fact]
    public void OrganizationChange_RequiresCredentialForTheNewScope()
    {
        using var fixture = new ConfigFixture();
        var original = File.ReadAllText(fixture.ConfigPath);
        var result = fixture.Editor.Save(new SaveConfigParams(
            WorkspaceRoot: fixture.Workspace, GiteaOrg: "new-team"));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.CredentialScope, result.Error!.Code);
        Assert.Contains("重新输入", result.Error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(fixture.ConfigPath));
    }

    [Fact]
    public void ClearingOnlyOneConnectionField_IsRejectedWithoutChangingTheFile()
    {
        using var fixture = new ConfigFixture();
        var original = File.ReadAllText(fixture.ConfigPath);
        var result = fixture.Editor.Save(new SaveConfigParams(
            WorkspaceRoot: fixture.Workspace, GiteaBaseUrl: null));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.GiteaConfigInvalid, result.Error!.Code);
        Assert.Equal(original, File.ReadAllText(fixture.ConfigPath));
    }

    [Fact]
    public void DisablingHttpOptInWhileKeepingCredential_IsRejectedWithoutChangingTheFile()
    {
        using var fixture = new ConfigFixture();
        var original = File.ReadAllText(fixture.ConfigPath);
        var result = fixture.Editor.Save(new SaveConfigParams(
            WorkspaceRoot: fixture.Workspace, AllowInsecureHttp: false));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.GiteaInsecureHttp, result.Error!.Code);
        Assert.Equal(original, File.ReadAllText(fixture.ConfigPath));
    }

    [Fact]
    public void WorkspaceOnlySave_RejectsPersistedSettingsWithMismatchedCredentialScope()
    {
        using var fixture = new ConfigFixture();
        File.WriteAllText(fixture.ConfigPath, File.ReadAllText(fixture.ConfigPath)
            .Replace("example.invalid", "newer.invalid", StringComparison.Ordinal)
            .Replace("\"team\"", "\"newer-team\"", StringComparison.Ordinal));
        var modified = File.ReadAllText(fixture.ConfigPath);

        var result = fixture.Editor.Save(new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.CredentialScope, result.Error!.Code);
        Assert.Equal(modified, File.ReadAllText(fixture.ConfigPath));
    }

    [Fact]
    public void WorkspaceOnlySave_ValidatesNewerPersistedAliases()
    {
        using var fixture = new ConfigFixture();
        fixture.ChangeConnection("https://example.invalid", "team",
            new[] { "https://alias.invalid" });

        var result = fixture.Editor.Save(new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace));

        Assert.True(result.Ok, result.Error?.Message);
        var reloaded = fixture.Load();
        Assert.Equal("https://example.invalid", reloaded.GiteaBaseUrl);
        Assert.Equal(new[] { "https://alias.invalid" }, reloaded.GiteaAliases);
        Assert.Equal(ConfigFixture.Token, reloaded.GiteaToken);
    }

    [Fact]
    public void WorkspaceOnlySave_DoesNotResurrectRemovedAliases()
    {
        using var fixture = new ConfigFixture();
        var json = JsonNode.Parse(File.ReadAllText(fixture.ConfigPath))!.AsObject();
        json["gitea"]!.AsObject().Remove("aliases");
        File.WriteAllText(fixture.ConfigPath, json.ToJsonString());

        var result = fixture.Editor.Save(new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace));

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(fixture.Load().GiteaAliases);
    }

    [Fact]
    public void WorkspaceOnlySave_RejectsIncompatibleNewerAliasesWithoutChangingTheFile()
    {
        using var fixture = new ConfigFixture();
        var original = File.ReadAllText(fixture.ConfigPath)
            .Replace("http://alias.invalid", "https://alias.invalid", StringComparison.Ordinal);
        File.WriteAllText(fixture.ConfigPath, original);

        var result = fixture.Editor.Save(new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.GiteaConfigInvalid, result.Error!.Code);
        Assert.Equal(original, File.ReadAllText(fixture.ConfigPath));
    }

    [Fact]
    public void WorkspaceOnlySave_PreservesActiveSettingsIfTheFileDisappeared()
    {
        using var fixture = new ConfigFixture();
        File.Delete(fixture.ConfigPath);

        var result = fixture.Editor.Save(new SaveConfigParams(WorkspaceRoot: fixture.NewWorkspace));

        Assert.True(result.Ok, result.Error?.Message);
        var reloaded = fixture.Load();
        Assert.Equal("http://example.invalid", reloaded.GiteaBaseUrl);
        Assert.Equal("team", reloaded.GiteaOrg);
        Assert.True(reloaded.AllowInsecureHttp);
        Assert.Equal(ConfigFixture.Token, reloaded.GiteaToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserProfileRoot_IsRejectedWithoutChangingConfiguration(bool withDotSuffix)
    {
        using var fixture = new ConfigFixture();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(Directory.Exists(profile), "This test requires an existing user profile directory.");
        using var snapshots = new SnapshotService(new AppConfig { WorkspaceRoot = profile });
        var snapshot = await snapshots.GetSnapshotAsync();
        Assert.Equal("mock", snapshot.Source);
        Assert.Contains("用户目录根", snapshot.Error, StringComparison.Ordinal);
        var original = File.ReadAllText(fixture.ConfigPath);
        var inputPath = withDotSuffix ? Path.Combine(profile, ".") : profile;

        var result = fixture.Editor.Save(new SaveConfigParams(
            inputPath, "http://example.invalid", "team", AllowInsecureHttp: true));

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.PathInvalid, result.Error!.Code);
        Assert.Contains("用户目录", result.Error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(fixture.ConfigPath));
    }

    private sealed class ConfigFixture : IDisposable
    {
        public const string Token = "fake-config-review-token";
        private readonly string _directory;

        public ConfigFixture()
        {
            _directory = Path.Combine(AppContext.BaseDirectory, "config-review-fixtures", Guid.NewGuid().ToString("N"));
            Workspace = Path.Combine(_directory, "old-workspace");
            NewWorkspace = Path.Combine(_directory, "new-workspace");
            Directory.CreateDirectory(Workspace);
            Directory.CreateDirectory(NewWorkspace);
            ConfigPath = Path.Combine(_directory, "config.json");
            ProtectedToken = TokenStore.Protect(Token) ?? throw new InvalidOperationException("Could not protect fixture credential.");
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(new
            {
                workspaceRoot = Workspace,
                gitea = new
                {
                    baseUrl = "http://example.invalid",
                    org = "team",
                    aliases = new[] { "http://alias.invalid" },
                    allowInsecureHttp = true,
                    protectedToken = ProtectedToken,
                    customOption = "keep"
                }
            }));
            CredentialStore = new InMemoryCredentialStore();
            var active = AppConfig.Load(ConfigPath, _ => null, () => null, CredentialStore);
            Editor = new ConfigEditService(active, ConfigPath, tokenProtector: null, environment: _ => null, tokenReader: () => null,
                credentialStore: CredentialStore);
        }

        public string Workspace { get; }
        public string NewWorkspace { get; }
        public string ConfigPath { get; }
        public string ProtectedToken { get; }
        public InMemoryCredentialStore CredentialStore { get; }
        public ConfigEditService Editor { get; }

        public string CredentialTarget
        {
            get
            {
                using var json = JsonDocument.Parse(File.ReadAllText(ConfigPath));
                return json.RootElement.GetProperty("gitea").GetProperty("credentialTarget").GetString()!;
            }
        }

        public AppConfig Load(Func<string, string?>? environment = null) =>
            AppConfig.Load(ConfigPath, environment ?? (_ => null), () => null, CredentialStore);

        public void ChangeConnection(string baseUrl, string org, string[] aliases)
        {
            Assert.True(AppConfig.Save(new AppConfig
            {
                WorkspaceRoot = Workspace,
                GiteaBaseUrl = baseUrl,
                GiteaOrg = org,
                GiteaAliases = aliases,
                AllowInsecureHttp = true
            }, Token, configPath: ConfigPath, credentialStore: CredentialStore));
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
