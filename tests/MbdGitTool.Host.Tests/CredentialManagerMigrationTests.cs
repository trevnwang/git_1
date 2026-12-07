using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class CredentialManagerMigrationTests
{
    [Fact]
    public void Save_StoresOnlyCredentialReferenceInConfig()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        var config = new AppConfig
        {
            WorkspaceRoot = root,
            GiteaBaseUrl = "https://gitea.example.test",
            GiteaOrg = "RTCRepos"
        };
        try
        {
            Assert.True(AppConfig.Save(
                config,
                "fixture-only-token",
                configPath: configPath,
                credentialStore: store));

            using var json = JsonDocument.Parse(File.ReadAllText(configPath));
            var gitea = json.RootElement.GetProperty("gitea");
            Assert.False(gitea.TryGetProperty("protectedToken", out _));
            Assert.False(gitea.TryGetProperty("token", out _));
            Assert.True(gitea.TryGetProperty("credentialTarget", out var target));
            Assert.False(string.IsNullOrWhiteSpace(target.GetString()));
            Assert.Equal("fixture-only-token", store.Entries[target.GetString()!]);

            var reloaded = AppConfig.Load(configPath, _ => null, () => null, store);
            Assert.Equal("fixture-only-token", reloaded.GiteaToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_MigratesLegacyDpapiCredentialBeforeRemovingItFromConfig()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var protectedToken = TokenStore.Protect("legacy-fixture-token");
        Assert.NotNull(protectedToken);
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            workspaceRoot = root,
            gitea = new
            {
                baseUrl = "https://gitea.example.test",
                org = "RTCRepos",
                protectedToken
            }
        }));
        var store = new InMemoryCredentialStore();

        try
        {
            var loaded = AppConfig.Load(configPath, _ => null, () => null, store);

            Assert.Equal("legacy-fixture-token", loaded.GiteaToken);
            using var json = JsonDocument.Parse(File.ReadAllText(configPath));
            var gitea = json.RootElement.GetProperty("gitea");
            Assert.False(gitea.TryGetProperty("protectedToken", out _));
            Assert.True(gitea.TryGetProperty("credentialTarget", out var target));
            Assert.Equal("legacy-fixture-token", store.Entries[target.GetString()!]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_DoesNotUseCredentialWhenEnvironmentChangesItsScope()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            Assert.True(AppConfig.Save(
                new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" },
                "scope-fixture-token",
                configPath: configPath,
                credentialStore: store));

            var loaded = AppConfig.Load(
                configPath,
                name => name == "MBD_GITEA_URL" ? "https://other.example.test" : null,
                () => null,
                store);

            Assert.Null(loaded.GiteaToken);
            Assert.Contains("防止凭据跨服务发送", loaded.LoadError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_UsesCurrentCredentialWhenLegacyCleanupIsUncertain()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            Assert.True(AppConfig.Save(
                new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" },
                "current-fixture-token",
                configPath: configPath,
                credentialStore: store));

            var file = JsonNode.Parse(File.ReadAllText(configPath))!;
            file["gitea"]!["legacyCredentialCleanup"] = "unverified-legacy-identity";
            File.WriteAllText(configPath, file.ToJsonString());
            File.WriteAllBytes(TokenStore.LegacyPathForConfig(configPath), new byte[] { 1, 2, 3 });

            var loaded = AppConfig.Load(configPath, _ => null, () => null, store);

            Assert.Equal("current-fixture-token", loaded.GiteaToken);
            Assert.Contains("未清理", loaded.LoadError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_UsesMigratedCredentialWhenLegacyCleanupCannotFinish()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-migration-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var protectedToken = TokenStore.Protect("migrated-fixture-token");
        Assert.NotNull(protectedToken);
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            workspaceRoot = root,
            gitea = new
            {
                baseUrl = "https://gitea.example.test",
                org = "RTCRepos",
                protectedToken
            }
        }));
        var legacyPath = TokenStore.LegacyPathForConfig(configPath);
        File.WriteAllBytes(legacyPath, new byte[] { 1, 2, 3 });
        var store = new InMemoryCredentialStore();

        try
        {
            using var legacyFileLock = new FileStream(
                legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var loaded = AppConfig.Load(configPath, _ => null, () => null, store);

            Assert.Equal("migrated-fixture-token", loaded.GiteaToken);
            Assert.Contains("未清理", loaded.LoadError, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(File.ReadAllText(configPath));
            var gitea = json.RootElement.GetProperty("gitea");
            Assert.False(gitea.TryGetProperty("protectedToken", out _));
            var target = gitea.GetProperty("credentialTarget").GetString()!;
            Assert.Equal("migrated-fixture-token", store.Entries[target]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_DoesNotUseMigratedCredentialForEnvironmentOverrideWhenCleanupFails()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-migration-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var protectedToken = TokenStore.Protect("scoped-migration-fixture-token");
        Assert.NotNull(protectedToken);
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            workspaceRoot = root,
            gitea = new
            {
                baseUrl = "https://gitea.example.test",
                org = "RTCRepos",
                protectedToken
            }
        }));
        var legacyPath = TokenStore.LegacyPathForConfig(configPath);
        File.WriteAllBytes(legacyPath, new byte[] { 1, 2, 3 });
        var store = new InMemoryCredentialStore();

        try
        {
            using var legacyFileLock = new FileStream(
                legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var loaded = AppConfig.Load(
                configPath,
                name => name == "MBD_GITEA_URL" ? "https://other.example.test" : null,
                () => null,
                store);

            Assert.Null(loaded.GiteaToken);
            Assert.True(loaded.CredentialScopeMismatch);
            Assert.Contains("防止凭据跨服务发送", loaded.LoadError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_InvalidPersistedEndpointFailsClosedInsteadOfThrowing()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-invalid-endpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            Assert.True(AppConfig.Save(
                new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" },
                "invalid-scope-token",
                configPath: configPath,
                credentialStore: store));
            var file = JsonNode.Parse(File.ReadAllText(configPath))!;
            file["gitea"]!["baseUrl"] = "file:///unexpected";
            File.WriteAllText(configPath, file.ToJsonString());

            var loaded = AppConfig.Load(configPath, _ => null, () => null, store);

            Assert.Null(loaded.GiteaToken);
            Assert.True(loaded.CredentialScopeMismatch);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_UnidentifiableLegacyCredentialFileFailsClosedWithoutThrowing()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-legacy-file-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var protectedToken = TokenStore.Protect("legacy-file-fixture-token");
        Assert.NotNull(protectedToken);
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            workspaceRoot = root,
            gitea = new
            {
                baseUrl = "https://gitea.example.test",
                org = "RTCRepos",
                protectedToken
            }
        }));
        Directory.CreateDirectory(TokenStore.LegacyPathForConfig(configPath));
        var store = new InMemoryCredentialStore();
        try
        {
            var loaded = AppConfig.Load(configPath, _ => null, () => null, store);

            Assert.Null(loaded.GiteaToken);
            Assert.Contains("旧版凭据文件", loaded.LoadError, StringComparison.Ordinal);
            Assert.True(JsonDocument.Parse(File.ReadAllText(configPath)).RootElement
                .GetProperty("gitea").TryGetProperty("protectedToken", out _));
            Assert.Empty(store.Entries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_CredentialWriteFailurePreservesExistingConfigAndCredential()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-failure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            var config = new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" };
            Assert.True(AppConfig.Save(config, "original-token", configPath: configPath, credentialStore: store));
            var originalConfig = File.ReadAllText(configPath);
            var originalReference = JsonNode.Parse(originalConfig)!["gitea"]!["credentialTarget"]!.GetValue<string>();
            store.FailWrites = true;

            Assert.False(AppConfig.Save(config, "replacement-token", configPath: configPath, credentialStore: store));

            Assert.Equal(originalConfig, File.ReadAllText(configPath));
            Assert.Equal("original-token", store.Entries[originalReference]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_MissingCredentialReferenceFailsClosed()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            Assert.True(AppConfig.Save(
                new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" },
                "missing-fixture-token",
                configPath: configPath,
                credentialStore: store));
            var target = JsonNode.Parse(File.ReadAllText(configPath))!["gitea"]!["credentialTarget"]!.GetValue<string>();
            Assert.True(store.TryDelete(target));

            var loaded = AppConfig.Load(configPath, _ => null, () => null, store);

            Assert.Null(loaded.GiteaToken);
            Assert.Contains("未找到配置引用", loaded.LoadError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_ClearTokenRemovesReferenceBeforeDeletingStoredCredential()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            var config = new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" };
            Assert.True(AppConfig.Save(config, "clear-fixture-token", configPath: configPath, credentialStore: store));
            Assert.Single(store.Entries);

            Assert.True(AppConfig.Save(config, null, clearToken: true, configPath: configPath, credentialStore: store));

            using var json = JsonDocument.Parse(File.ReadAllText(configPath));
            Assert.False(json.RootElement.GetProperty("gitea").TryGetProperty("credentialTarget", out _));
            Assert.Empty(store.Entries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_ConfigReplacementExceptionAfterCommitKeepsReferencedCredential()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-after-replace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            var saved = AppConfig.Save(
                new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" },
                "after-replace-token",
                configPath: configPath,
                atomicReplace: (staged, target) =>
                {
                    File.Move(staged, target, overwrite: true);
                    throw new IOException("injected post-replacement failure");
                },
                credentialStore: store);

            Assert.False(saved);
            Assert.Equal("after-replace-token", AppConfig.Load(configPath, _ => null, () => null, store).GiteaToken);
            Assert.Single(store.Entries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_ReplacementDoesNotDeleteCredentialOutsideTheOldConfigScope()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-foreign-ref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        const string foreignTarget = "OtherApplication:shared-credential";
        var store = new InMemoryCredentialStore();
        Assert.True(store.TryWrite(foreignTarget, "leave-untouched"));
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            workspaceRoot = root,
            gitea = new
            {
                baseUrl = "https://gitea.example.test",
                org = "RTCRepos",
                credentialTarget = foreignTarget
            }
        }));
        try
        {
            Assert.True(AppConfig.Save(
                new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" },
                "replacement-token",
                configPath: configPath,
                credentialStore: store));

            Assert.Equal("leave-untouched", store.Entries[foreignTarget]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_ClearDoesNotDeleteCredentialOutsideTheOldConfigScope()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-foreign-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        const string foreignTarget = "OtherApplication:shared-credential";
        var store = new InMemoryCredentialStore();
        Assert.True(store.TryWrite(foreignTarget, "leave-untouched"));
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            workspaceRoot = root,
            gitea = new
            {
                baseUrl = "https://gitea.example.test",
                org = "RTCRepos",
                credentialTarget = foreignTarget
            }
        }));
        try
        {
            Assert.True(AppConfig.Save(
                new AppConfig { WorkspaceRoot = root, GiteaBaseUrl = "https://gitea.example.test", GiteaOrg = "RTCRepos" },
                null,
                clearToken: true,
                configPath: configPath,
                credentialStore: store));

            Assert.Equal("leave-untouched", store.Entries[foreignTarget]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Save_ConcurrentUpdatesCannotDeleteTheCredentialLeftByTheOtherWriter()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-concurrent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        using var waitingWriterAtReplace = new ManualResetEventSlim();
        using var releaseWaitingWriter = new ManualResetEventSlim();
        using var replacementCredentialWrite = new ManualResetEventSlim();
        try
        {
            var config = new AppConfig
            {
                WorkspaceRoot = root,
                GiteaBaseUrl = "https://gitea.example.test",
                GiteaOrg = "RTCRepos"
            };
            Assert.True(AppConfig.Save(config, "original-token", configPath: configPath, credentialStore: store));

            var settingsWriter = Task.Run(() => AppConfig.Save(
                config with { WorkspaceRoot = root + "\\settings" },
                null,
                configPath: configPath,
                atomicReplace: (staged, target) =>
                {
                    waitingWriterAtReplace.Set();
                    if (!releaseWaitingWriter.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Timed out waiting to commit the settings-only writer.");
                    File.Replace(staged, target, null);
                },
                credentialStore: store));
            Assert.True(waitingWriterAtReplace.Wait(TimeSpan.FromSeconds(5)));

            store.BeforeWrite = (_, secret) =>
            {
                if (secret == "replacement-token")
                    replacementCredentialWrite.Set();
            };
            var credentialWriter = Task.Run(() => AppConfig.Save(
                config,
                "replacement-token",
                configPath: configPath,
                credentialStore: store));

            var secondWriterReachedCredentialStore = replacementCredentialWrite.Wait(TimeSpan.FromMilliseconds(150));
            releaseWaitingWriter.Set();
            var saves = await Task.WhenAll(settingsWriter, credentialWriter).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(secondWriterReachedCredentialStore);
            Assert.All(saves, Assert.True);
            Assert.Equal("replacement-token", AppConfig.Load(configPath, _ => null, () => null, store).GiteaToken);
        }
        finally
        {
            releaseWaitingWriter.Set();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_PreventsExternalConfigRewriteWhileRetiringOldCredential()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbd-credential-cleanup-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var store = new InMemoryCredentialStore();
        try
        {
            var config = new AppConfig
            {
                WorkspaceRoot = root,
                GiteaBaseUrl = "https://gitea.example.test",
                GiteaOrg = "RTCRepos"
            };
            Assert.True(AppConfig.Save(config, "original-token", configPath: configPath, credentialStore: store));
            var oldTarget = JsonNode.Parse(File.ReadAllText(configPath))!["gitea"]!["credentialTarget"]!.GetValue<string>();
            var externalReplacement = JsonNode.Parse(File.ReadAllText(configPath))!;
            externalReplacement["gitea"]!["credentialTarget"] = oldTarget;
            var externalJson = externalReplacement.ToJsonString();
            var blockedWrite = false;
            store.BeforeDelete = target =>
            {
                if (target != oldTarget) return;
                try
                {
                    File.WriteAllText(configPath, externalJson);
                }
                catch (IOException)
                {
                    blockedWrite = true;
                }
                catch (UnauthorizedAccessException)
                {
                    blockedWrite = true;
                }
            };

            Assert.True(AppConfig.Save(config, "replacement-token", configPath: configPath, credentialStore: store));

            Assert.True(blockedWrite);
            Assert.NotEqual(oldTarget, JsonNode.Parse(File.ReadAllText(configPath))!["gitea"]!["credentialTarget"]!.GetValue<string>());
            Assert.Equal("replacement-token", AppConfig.Load(configPath, _ => null, () => null, store).GiteaToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
