using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

public sealed class ConfigRestartTests
{
    [Theory]
    [InlineData("protect-fails")]
    [InlineData("protect-throws")]
    [InlineData("move-fails")]
    public void InterruptedCredentialUpdate_NeverPairsNewCredentialWithOldEndpoint(string failure)
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """
            {"gitea":{"baseUrl":"https://old.invalid","org":"org"}}
            """);
        string? storedCredential = "fake-old-credential";
        using var fileLock = failure == "move-fails"
            ? new FileStream(sandbox.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read)
            : null;

        var saved = AppConfig.Save(
            sandbox.Active with { GiteaBaseUrl = "https://new.invalid" },
            "fake-new-credential",
            configPath: sandbox.ConfigPath,
            tokenProtector: value =>
            {
                if (failure == "protect-throws") throw new IOException("injected failure");
                return failure == "protect-fails" ? null : TokenStore.Protect(value);
            },
            tokenReader: () => storedCredential);

        Assert.False(saved);
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => storedCredential);
        Assert.False(loaded.GiteaBaseUrl == "https://old.invalid"
            && loaded.GiteaToken == "fake-new-credential",
            "An interrupted update must never pair a new credential with the old endpoint.");
    }

    [Fact]
    public void ClearToken_FailedReplacementPreservesLegacyCredential()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var protectedToken = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(protectedToken!));

        var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath,
            atomicReplace: (_, _) => throw new IOException("injected replacement failure"));

        Assert.False(saved);
        Assert.True(File.Exists(legacyPath));
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.Equal("https://old.invalid", loaded.GiteaBaseUrl);
        Assert.Equal("fake-old-credential", loaded.GiteaToken);
    }

    [Fact]
    public void ClearToken_ReportsLegacyCleanupFailureAfterCommittingEmptyCredential()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var protectedToken = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(protectedToken!));
        using var held = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath);

        Assert.False(saved);
        Assert.True(File.Exists(legacyPath));
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.Equal("https://example.invalid", loaded.GiteaBaseUrl);
        Assert.Null(loaded.GiteaToken);
    }

    [Fact]
    public void ClearedCredential_ReloadReportsCleanupFailureAndRetriesLater()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
        string configJson;

        using (var held = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath));
            configJson = File.ReadAllText(sandbox.ConfigPath);
            var failed = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
            Assert.Null(failed.GiteaToken);
            Assert.Contains("清理", failed.LoadError, StringComparison.Ordinal);
            Assert.True(File.Exists(legacyPath));
            Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
        }

        var retried = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.Null(retried.GiteaToken);
        Assert.Null(retried.LoadError);
        Assert.False(File.Exists(legacyPath));
        Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
    }

    [Fact]
    public void ClearedCredential_DoesNotReportCleanupCompleteWhileAnotherReaderHoldsTheFile()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));

        using (var held = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath);
            Assert.False(saved);
            Assert.True(File.Exists(legacyPath));
        }

        var reloaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.Null(reloaded.GiteaToken);
        Assert.Null(reloaded.LoadError);
        Assert.False(File.Exists(legacyPath));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("json-null")]
    [InlineData("legacy")]
    [InlineData("null-protected")]
    [InlineData("invalid-protected")]
    [InlineData("invalid-protected-with-override")]
    [InlineData("conflicting-plaintext")]
    [InlineData("invalid-alias")]
    public void Reload_DoesNotDeleteLegacyCredentialWithoutAuthoritativeConfiguration(string scenario)
    {
        using var sandbox = new ConfigSandbox();
        var configJson = scenario switch
        {
            "missing" => null,
            "malformed" => """{"gitea":""",
            "json-null" => "null",
            "legacy" => """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""",
            "null-protected" => """{"gitea":{"protectedToken":null}}""",
            "invalid-protected" or "invalid-protected-with-override" => """{"gitea":{"protectedToken":"not-valid-base64!"}}""",
            "conflicting-plaintext" => """{"gitea":{"protectedToken":"","token":"fake-plaintext-credential"}}""",
            "invalid-alias" => """{"gitea":{"baseUrl":"https://example.invalid","aliases":["http://alias.invalid"],"protectedToken":""}}""",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        if (configJson is not null) File.WriteAllText(sandbox.ConfigPath, configJson);
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var legacyBytes = Convert.FromBase64String(oldProtected!);
        File.WriteAllBytes(legacyPath, legacyBytes);

        var loaded = AppConfig.Load(sandbox.ConfigPath,
            name => scenario == "invalid-protected-with-override" && name == "MBD_GITEA_TOKEN"
                ? "fake-environment-credential" : null,
            () => TokenStore.LoadForConfig(sandbox.ConfigPath));

        Assert.True(File.Exists(legacyPath));
        Assert.Equal(legacyBytes, File.ReadAllBytes(legacyPath));
        if (configJson is not null) Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
        if (scenario == "legacy") Assert.Equal("fake-old-credential", loaded.GiteaToken);
        if (scenario == "invalid-protected-with-override")
            Assert.Equal("fake-environment-credential", loaded.GiteaToken);
        if (scenario is "null-protected" or "invalid-protected" or "invalid-protected-with-override"
            or "conflicting-plaintext" or "invalid-alias")
            Assert.Contains("未清理", loaded.LoadError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reload_ValidProtectedCredentialMakesLegacyFileObsoleteEvenWithOverride(bool environmentOverride)
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
        using (var held = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(AppConfig.Save(sandbox.Active, "fake-new-credential", configPath: sandbox.ConfigPath));
        var configJson = File.ReadAllText(sandbox.ConfigPath);

        var loaded = AppConfig.Load(sandbox.ConfigPath,
            name => environmentOverride && name == "MBD_GITEA_TOKEN" ? "fake-environment-credential" : null,
            () => TokenStore.LoadForConfig(sandbox.ConfigPath));

        Assert.Equal(environmentOverride ? "fake-environment-credential" : "fake-new-credential", loaded.GiteaToken);
        Assert.Null(loaded.LoadError);
        Assert.False(File.Exists(legacyPath));
        Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
    }

    [Fact]
    public void Reload_ConfigReplacedWithLegacyVersionDoesNotDeleteItsCredential()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"protectedToken":""}}""");
        const string legacyConfig = """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""";
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
        var replaced = false;

        var loaded = AppConfig.Load(sandbox.ConfigPath, name =>
        {
            if (!replaced && name == "MBD_WORKSPACE_ROOT")
            {
                File.WriteAllText(sandbox.ConfigPath, legacyConfig);
                replaced = true;
            }
            return null;
        }, () => TokenStore.LoadForConfig(sandbox.ConfigPath));

        Assert.True(replaced);
        Assert.Equal(legacyConfig, File.ReadAllText(sandbox.ConfigPath));
        Assert.True(File.Exists(legacyPath));
        Assert.NotNull(loaded.LoadError);
        Assert.Equal("fake-old-credential", AppConfig.Load(sandbox.ConfigPath, _ => null,
            () => TokenStore.LoadForConfig(sandbox.ConfigPath)).GiteaToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reload_LegacyCredentialReplacedDuringLoadIsNotDeleted(bool initiallyMissing)
    {
        using var sandbox = new ConfigSandbox();
        var oldProtected = TokenStore.Protect("fake-old-credential");
        var newProtected = TokenStore.Protect("fake-replacement-credential");
        Assert.NotNull(oldProtected);
        Assert.NotNull(newProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        if (initiallyMissing)
        {
            File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"protectedToken":""}}""");
        }
        else
        {
            File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
            File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
            using var held = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.False(AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath));
        }
        var replacement = Convert.FromBase64String(newProtected!);
        var replaced = false;

        var loaded = AppConfig.Load(sandbox.ConfigPath, name =>
        {
            if (!replaced && name == "MBD_WORKSPACE_ROOT")
            {
                File.WriteAllBytes(legacyPath, replacement);
                File.SetLastWriteTimeUtc(legacyPath, File.GetLastWriteTimeUtc(sandbox.ConfigPath).AddMinutes(-1));
                replaced = true;
            }
            return null;
        }, () => TokenStore.LoadForConfig(sandbox.ConfigPath));

        Assert.True(replaced);
        Assert.True(File.Exists(legacyPath), "A newly replaced credential must not be deleted as stale.");
        Assert.Equal(replacement, File.ReadAllBytes(legacyPath));
        Assert.Contains("未清理", loaded.LoadError, StringComparison.Ordinal);
        var retried = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.True(File.Exists(legacyPath));
        Assert.Contains("未清理", retried.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void Reload_NewerLegacyCredentialIsNotAssumedObsolete()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"protectedToken":""}}""");
        var protectedToken = TokenStore.Protect("fake-newer-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var bytes = Convert.FromBase64String(protectedToken!);
        File.WriteAllBytes(legacyPath, bytes);
        File.SetLastWriteTimeUtc(legacyPath, File.GetLastWriteTimeUtc(sandbox.ConfigPath).AddSeconds(5));

        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));

        Assert.True(File.Exists(legacyPath), "A newer credential cannot be assumed obsolete.");
        Assert.Equal(bytes, File.ReadAllBytes(legacyPath));
        Assert.Contains("未清理", loaded.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void Reload_UnmarkedOlderLegacyCredentialIsNotAssumedObsolete()
    {
        using var sandbox = new ConfigSandbox();
        const string configJson = """{"gitea":{"protectedToken":""}}""";
        File.WriteAllText(sandbox.ConfigPath, configJson);
        var protectedToken = TokenStore.Protect("fake-unmarked-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var bytes = Convert.FromBase64String(protectedToken!);
        File.WriteAllBytes(legacyPath, bytes);
        File.SetLastWriteTimeUtc(legacyPath, File.GetLastWriteTimeUtc(sandbox.ConfigPath).AddMinutes(-1));

        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));

        Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
        Assert.Null(loaded.GiteaToken);
        Assert.True(File.Exists(legacyPath), "A timestamp alone cannot establish that the credential is obsolete.");
        Assert.Equal(bytes, File.ReadAllBytes(legacyPath));
        Assert.Contains("未清理", loaded.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void Reload_UnverifiableConfigPreservesLegacyCredentialAndReportsFailure()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
        using (var legacyHeld = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath));
        var configJson = File.ReadAllText(sandbox.ConfigPath);
        FileStream? held = null;
        try
        {
            var loaded = AppConfig.Load(sandbox.ConfigPath, name =>
            {
                if (held is null && name == "MBD_WORKSPACE_ROOT")
                    held = new FileStream(sandbox.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.None);
                return null;
            }, () => TokenStore.LoadForConfig(sandbox.ConfigPath));

            Assert.NotNull(held);
            Assert.Contains("清理", loaded.LoadError, StringComparison.Ordinal);
            Assert.True(File.Exists(legacyPath));
        }
        finally
        {
            held?.Dispose();
        }

        Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
        var retried = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.Null(retried.LoadError);
        Assert.False(File.Exists(legacyPath));
    }

    [Fact]
    public void ClearToken_ConfigReplacedAfterCommitDoesNotDeleteRequiredLegacyCredential()
    {
        using var sandbox = new ConfigSandbox();
        const string legacyConfig = """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""";
        File.WriteAllText(sandbox.ConfigPath, legacyConfig);
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));

        var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath,
            atomicReplace: (source, destination) =>
            {
                File.Move(source, destination, overwrite: true);
                File.WriteAllText(destination, legacyConfig);
            });

        Assert.Equal(legacyConfig, File.ReadAllText(sandbox.ConfigPath));
        Assert.True(File.Exists(legacyPath), "A different legacy configuration still needs this credential.");
        Assert.False(saved);
        Assert.Equal("fake-old-credential", AppConfig.Load(sandbox.ConfigPath, _ => null,
            () => TokenStore.LoadForConfig(sandbox.ConfigPath)).GiteaToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearToken_LegacyCredentialReplacedAfterCommitIsNotDeleted(bool initiallyMissing)
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var oldProtected = TokenStore.Protect("fake-old-credential");
        var newProtected = TokenStore.Protect("fake-replacement-credential");
        Assert.NotNull(oldProtected);
        Assert.NotNull(newProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        if (!initiallyMissing) File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
        var replacement = Convert.FromBase64String(newProtected!);

        var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath,
            atomicReplace: (source, destination) =>
            {
                File.Move(source, destination, overwrite: true);
                File.WriteAllBytes(legacyPath, replacement);
                File.SetLastWriteTimeUtc(legacyPath, File.GetLastWriteTimeUtc(destination).AddMinutes(-1));
            });

        Assert.True(File.Exists(legacyPath), "A newly replaced credential must not be deleted as stale.");
        Assert.Equal(replacement, File.ReadAllBytes(legacyPath));
        Assert.False(saved);
        var reloaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.True(File.Exists(legacyPath));
        Assert.Contains("未清理", reloaded.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void ClearToken_IdenticalLegacyFileReplacedAfterCommitIsNotDeletedOnRetry()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var protectedToken = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var bytes = Convert.FromBase64String(protectedToken!);
        File.WriteAllBytes(legacyPath, bytes);
        var replacementPath = Path.Combine(sandbox.DirectoryPath, "replacement.bin");
        File.Copy(legacyPath, replacementPath);
        File.SetLastWriteTimeUtc(replacementPath, File.GetLastWriteTimeUtc(legacyPath));

        var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath,
            atomicReplace: (source, destination) =>
            {
                File.Move(source, destination, overwrite: true);
                File.Move(replacementPath, legacyPath, overwrite: true);
            });

        Assert.False(saved);
        Assert.True(File.Exists(legacyPath));
        Assert.Equal(bytes, File.ReadAllBytes(legacyPath));
        var reloaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.True(File.Exists(legacyPath), "An identical replacement is not the committed legacy file.");
        Assert.Contains("未清理", reloaded.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void ClearToken_IdenticalLegacyFileRewrittenAfterCommitIsNotDeletedOnRetry()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var protectedToken = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var bytes = Convert.FromBase64String(protectedToken!);
        File.WriteAllBytes(legacyPath, bytes);
        var lastWrite = File.GetLastWriteTimeUtc(legacyPath);

        var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath,
            atomicReplace: (source, destination) =>
            {
                File.Move(source, destination, overwrite: true);
                Thread.Sleep(30);
                File.WriteAllBytes(legacyPath, bytes);
                File.SetLastWriteTimeUtc(legacyPath, lastWrite);
            });

        Assert.False(saved);
        Assert.Equal(bytes, File.ReadAllBytes(legacyPath));
        var reloaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.True(File.Exists(legacyPath));
        Assert.Contains("未清理", reloaded.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_DoesNotAdoptAChangedLegacyFileAfterAnIncompleteCleanup()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var oldProtected = TokenStore.Protect("fake-old-credential");
        var newProtected = TokenStore.Protect("fake-replacement-credential");
        Assert.NotNull(oldProtected);
        Assert.NotNull(newProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
        var replacement = Convert.FromBase64String(newProtected!);
        Assert.False(AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath,
            atomicReplace: (source, destination) =>
            {
                File.Move(source, destination, overwrite: true);
                File.WriteAllBytes(legacyPath, replacement);
            }));
        var committedJson = File.ReadAllText(sandbox.ConfigPath);

        var savedAgain = AppConfig.Save(sandbox.Active, null, configPath: sandbox.ConfigPath);

        Assert.False(savedAgain);
        Assert.Equal(committedJson, File.ReadAllText(sandbox.ConfigPath));
        Assert.Equal(replacement, File.ReadAllBytes(legacyPath));
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.Contains("未清理", loaded.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_DoesNotAdoptAnUnmarkedLegacyFileForDeletion()
    {
        using var sandbox = new ConfigSandbox();
        const string configJson = """{"gitea":{"baseUrl":"https://example.invalid","org":"org","protectedToken":""}}""";
        File.WriteAllText(sandbox.ConfigPath, configJson);
        var protectedToken = TokenStore.Protect("fake-unmarked-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var bytes = Convert.FromBase64String(protectedToken!);
        File.WriteAllBytes(legacyPath, bytes);

        var saved = AppConfig.Save(sandbox.Active, null, configPath: sandbox.ConfigPath);

        Assert.False(saved);
        Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
        Assert.Equal(bytes, File.ReadAllBytes(legacyPath));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"gitea":null}""")]
    public void Save_DoesNotRetireLegacyCredentialWithoutAGiteaConfiguration(string configJson)
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, configJson);
        var protectedToken = TokenStore.Protect("fake-unbound-credential");
        Assert.NotNull(protectedToken);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var bytes = Convert.FromBase64String(protectedToken!);
        File.WriteAllBytes(legacyPath, bytes);

        var saved = AppConfig.Save(sandbox.Active, null, clearToken: true, configPath: sandbox.ConfigPath);

        Assert.False(saved);
        Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
        Assert.Equal(bytes, File.ReadAllBytes(legacyPath));
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("clear")]
    [InlineData("replace")]
    public void Save_MissingConfigDoesNotDeleteUnboundLegacyCredential(string action)
    {
        using var sandbox = new ConfigSandbox();
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var legacyBytes = Convert.FromBase64String(oldProtected!);
        File.WriteAllBytes(legacyPath, legacyBytes);

        var saved = AppConfig.Save(sandbox.Active, action == "replace" ? "fake-new-credential" : null,
            clearToken: action == "clear", configPath: sandbox.ConfigPath);

        Assert.False(saved);
        Assert.False(File.Exists(sandbox.ConfigPath));
        Assert.Equal(legacyBytes, File.ReadAllBytes(legacyPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-valid-base64!")]
    public void Save_UnusableProtectedCredentialDoesNotOverwriteConfigOrDeleteLegacy(string? protectedToken)
    {
        using var sandbox = new ConfigSandbox();
        var configJson = JsonSerializer.Serialize(new
        {
            gitea = new { baseUrl = "https://old.invalid", org = "org", protectedToken }
        });
        File.WriteAllText(sandbox.ConfigPath, configJson);
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var legacyBytes = Convert.FromBase64String(oldProtected!);
        File.WriteAllBytes(legacyPath, legacyBytes);

        var saved = AppConfig.Save(sandbox.Active, null, configPath: sandbox.ConfigPath);

        Assert.Equal(configJson, File.ReadAllText(sandbox.ConfigPath));
        Assert.True(File.Exists(legacyPath));
        Assert.Equal(legacyBytes, File.ReadAllBytes(legacyPath));
        Assert.False(saved);
    }

    [Fact]
    public void UpdatedCredential_ReportsLegacyCleanupFailureAfterCommit()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var oldProtected = TokenStore.Protect("fake-old-credential");
        Assert.NotNull(oldProtected);
        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        File.WriteAllBytes(legacyPath, Convert.FromBase64String(oldProtected!));
        using var held = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var saved = AppConfig.Save(sandbox.Active, "fake-new-credential", configPath: sandbox.ConfigPath);

        Assert.False(saved);
        Assert.True(File.Exists(legacyPath));
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        Assert.Equal("fake-new-credential", loaded.GiteaToken);
        Assert.Contains("清理", loaded.LoadError, StringComparison.Ordinal);
    }

    [Fact]
    public void BlankTokenAfterFailedRestart_RejectsDisablingHttpProtectionForPersistedCredential()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """
            {"gitea":{"baseUrl":"http://example.invalid","org":"old-org",
                      "token":"fake-persisted-credential","allowInsecureHttp":true}}
            """);
        var active = sandbox.Active with
        {
            GiteaBaseUrl = "http://example.invalid",
            GiteaAliases = Array.Empty<string>(),
            AllowInsecureHttp = true
        };
        var editor = CreateEditor(active, sandbox.ConfigPath);

        var result = Save(editor, sandbox.Input with
        {
            GiteaBaseUrl = "http://example.invalid",
            AllowInsecureHttp = false
        });

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.GiteaInsecureHttp, result.Error!.Code);
    }

    [Fact]
    public void BlankTokenAfterFailedRestart_StillRequiresRestartForPersistedCredential()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """
            {"gitea":{"baseUrl":"https://example.invalid","org":"old-org",
                      "token":"fake-persisted-credential"}}
            """);
        var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath);

        var result = Save(editor, sandbox.Input);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
    }

    [Fact]
    public void MissingConfig_DoesNotImplicitlyAttachLegacyCredentialToNewHttpEndpoint()
    {
        using var sandbox = new ConfigSandbox();
        var active = sandbox.Active with
        {
            GiteaBaseUrl = "http://example.invalid",
            GiteaAliases = Array.Empty<string>()
        };
        var editor = CreateEditor(active, sandbox.ConfigPath, tokenReader: () => "fake-legacy-credential");

        var result = Save(editor, sandbox.Input with { GiteaBaseUrl = "http://example.invalid" });

        if (result.Ok)
        {
            var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => "fake-legacy-credential");
            Assert.False(loaded.GiteaBaseUrl == "http://example.invalid"
                && loaded.GiteaToken is not null && !loaded.AllowInsecureHttp);
        }
    }

    [Fact]
    public void EnvironmentHttpAndCredential_AreRejectedByClientBeforeAnyRequest()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """{"gitea":{"baseUrl":"https://example.invalid","org":"org"}}""");
        var config = AppConfig.Load(sandbox.ConfigPath, name => name switch
        {
            "MBD_GITEA_URL" => "http://example.invalid",
            "MBD_GITEA_TOKEN" => "fake-environment-credential",
            "MBD_GITEA_ALLOW_INSECURE_HTTP" => "false",
            _ => null
        }, () => null);

        Assert.Throws<ArgumentException>(() =>
            new GiteaClient(config.GiteaBaseUrl!, config.GiteaOrg!, config.GiteaToken));
    }

    [Fact]
    public void EnvironmentHttpOverride_ValidatesPersistedCredentialRatherThanActiveToken()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """
            {"gitea":{"baseUrl":"https://example.invalid","org":"old-org","token":"fake-persisted-credential"}}
            """);
        var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath, environment: name =>
            name == "MBD_GITEA_URL" ? "http://example.invalid" : null);

        var result = Save(editor, sandbox.Input);

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.GiteaInsecureHttp, result.Error!.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuccessfulSave_AtomicallyCarriesCredentialWithEndpointIncludingLegacyMigration(bool legacy)
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, legacy
            ? """{"gitea":{"baseUrl":"https://old.invalid","org":"org","token":"fake-legacy-credential"}}"""
            : """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        var saved = AppConfig.Save(
            sandbox.Active with { GiteaBaseUrl = "https://new.invalid" },
            legacy ? null : "fake-new-credential",
            configPath: sandbox.ConfigPath,
            tokenReader: () => null);

        Assert.True(saved);
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => null);
        Assert.Equal("https://new.invalid", loaded.GiteaBaseUrl);
        Assert.True(loaded.GiteaToken == (legacy ? "fake-legacy-credential" : "fake-new-credential"));
        Assert.DoesNotContain("fake-", File.ReadAllText(sandbox.ConfigPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("before-protect", false, false)]
    [InlineData("after-protect", false, false)]
    [InlineData("during-stage", false, false)]
    [InlineData("before-replace", false, false)]
    [InlineData("after-replace", false, false)]
    [InlineData("before-replace", true, false)]
    [InlineData("after-replace", true, false)]
    [InlineData("before-replace", false, true)]
    [InlineData("after-replace", false, true)]
    public async Task AbruptProcessExit_LeavesOnlyAnEndpointMatchedCredential(string phase, bool plaintextLegacy, bool clear)
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, plaintextLegacy
            ? """{"gitea":{"baseUrl":"https://old.invalid","org":"org","token":"fake-old-credential"}}"""
            : """{"gitea":{"baseUrl":"https://old.invalid","org":"org"}}""");
        if (!plaintextLegacy)
        {
            var oldProtected = TokenStore.Protect("fake-old-credential");
            Assert.NotNull(oldProtected);
            File.WriteAllBytes(Path.Combine(sandbox.DirectoryPath, "token.bin"), Convert.FromBase64String(oldProtected!));
        }

        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
        {
            "test", TestProjectPath(), "--no-build", "--no-restore", "--output",
            AppContext.BaseDirectory, "--filter", "FullyQualifiedName~ConfigSaveCrashChild", "--verbosity", "quiet"
        })
            start.ArgumentList.Add(argument);
        start.Environment["MBD_CONFIG_CRASH_CHILD_PATH"] = sandbox.ConfigPath;
        start.Environment["MBD_CONFIG_CRASH_CHILD_PHASE"] = phase;
        start.Environment["MBD_CONFIG_CRASH_CHILD_CLEAR"] = clear ? "1" : "0";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await Task.WhenAll(output, error);
            Assert.NotEqual(0, process.ExitCode);
            Assert.True(File.Exists(sandbox.ConfigPath + ".phase"),
                $"Crash child did not reach {phase}.{Environment.NewLine}{await output}{await error}");
            Assert.Equal(phase, File.ReadAllText(sandbox.ConfigPath + ".phase"));
            if (phase is "before-replace" or "during-stage")
                Assert.Single(Directory.GetFiles(sandbox.DirectoryPath, "config.json.*.new"));
            else if (phase == "after-replace")
                Assert.Empty(Directory.GetFiles(sandbox.DirectoryPath, "config.json.*.new"));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        var legacyPath = Path.Combine(sandbox.DirectoryPath, "token.bin");
        var clearedAfterCommit = phase == "after-replace" && clear && !plaintextLegacy;
        var committedJson = clearedAfterCommit ? File.ReadAllText(sandbox.ConfigPath) : null;
        if (clearedAfterCommit)
            Assert.True(File.Exists(legacyPath), "The crash must precede legacy credential cleanup.");

        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => TokenStore.LoadForConfig(sandbox.ConfigPath));
        if (phase == "after-replace")
        {
            Assert.Equal("https://new.invalid", loaded.GiteaBaseUrl);
            Assert.True(clear ? loaded.GiteaToken is null : loaded.GiteaToken == "fake-new-credential");
            if (clearedAfterCommit)
            {
                Assert.False(File.Exists(legacyPath), "Reload must remove the obsolete legacy credential.");
                Assert.Equal(committedJson, File.ReadAllText(sandbox.ConfigPath));
                Assert.Null(AppConfig.Load(sandbox.ConfigPath, _ => null,
                    () => TokenStore.LoadForConfig(sandbox.ConfigPath)).GiteaToken);
            }
        }
        else
        {
            Assert.Equal("https://old.invalid", loaded.GiteaBaseUrl);
            Assert.Equal("fake-old-credential", loaded.GiteaToken);
        }
    }

    [Fact]
    public void ConfigSaveCrashChild()
    {
        var path = Environment.GetEnvironmentVariable("MBD_CONFIG_CRASH_CHILD_PATH");
        if (string.IsNullOrWhiteSpace(path)) return;
        var phase = Environment.GetEnvironmentVariable("MBD_CONFIG_CRASH_CHILD_PHASE");
        var clear = Environment.GetEnvironmentVariable("MBD_CONFIG_CRASH_CHILD_CLEAR") == "1";
        var config = new AppConfig { GiteaBaseUrl = "https://new.invalid", GiteaOrg = "org" };
        void StopAt(string expected, int exitCode)
        {
            if (phase != expected) return;
            File.WriteAllText(path + ".phase", expected);
            Environment.Exit(exitCode);
        }
        AppConfig.Save(config, clear ? null : "fake-new-credential", clearToken: clear, configPath: path, tokenProtector: token =>
        {
            StopAt("before-protect", 81);
            var protectedToken = TokenStore.Protect(token);
            StopAt("after-protect", 82);
            return protectedToken;
        }, tokenReader: () => null, atomicReplace: (source, destination) =>
        {
            if (phase == "during-stage")
            {
                using var stream = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.None);
                stream.SetLength(Math.Max(1, stream.Length / 2));
                stream.Flush(flushToDisk: true);
                StopAt("during-stage", 85);
            }
            StopAt("before-replace", 83);
            File.Move(source, destination, overwrite: true);
            StopAt("after-replace", 84);
        });
        throw new InvalidOperationException("The crash phase was not reached.");
    }

    [Fact]
    public void FailureAfterAtomicReplacement_ReportsCommittedConfiguration()
    {
        using var sandbox = new ConfigSandbox();
        File.WriteAllText(sandbox.ConfigPath, """
            {"gitea":{"baseUrl":"https://old.invalid","org":"org","token":"fake-old-credential"}}
            """);

        var saved = AppConfig.Save(sandbox.Active with { GiteaBaseUrl = "https://new.invalid" },
            "fake-new-credential", configPath: sandbox.ConfigPath, tokenReader: () => null,
            atomicReplace: (source, destination) =>
            {
                File.Move(source, destination, overwrite: true);
                throw new IOException("injected post-replacement failure");
            });

        Assert.True(saved);
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => null);
        Assert.Equal("https://new.invalid", loaded.GiteaBaseUrl);
        Assert.True(loaded.GiteaToken == "fake-new-credential");
    }

    private static string TestProjectPath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "MbdGitTool.Host.Tests.csproj");

    [Fact]
    public async Task ExplicitInsecureHttpOptIn_AllowsOnlyTheRequestedClientToSendCredential()
    {
        var constructor = typeof(GiteaClient).GetConstructor(new[]
        {
            typeof(string), typeof(string), typeof(string), typeof(HttpClient), typeof(bool)
        });
        Assert.NotNull(constructor);
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var client = Assert.IsType<GiteaClient>(constructor!.Invoke(new object?[]
        {
            "http://example.invalid", "org", "fake-client-credential", http, true
        }));

        await client.GetOwnerReposAsync();

        Assert.Equal(1, handler.Calls);
        Assert.True(handler.SawCredential);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool SawCredential { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            SawCredential = request.Headers.Authorization is not null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]")
            });
        }
    }

    [Fact]
    public void SaveConnectionSettings_PreservesExistingUneditedSettings()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "config-restart-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "config.json");
            File.WriteAllText(path, """
                {
                  "workspaceRoot": "C:\\old-workspace",
                  "gitea": {
                    "baseUrl": "https://example.invalid",
                    "org": "old-org",
                    "aliases": ["https://alias.invalid"],
                    "customOption": "keep"
                  },
                  "auditRetentionDays": 321,
                  "backupRetentionDays": 42,
                  "display": { "density": "compact" }
                }
                """);

            var updated = new AppConfig
            {
                WorkspaceRoot = @"C:\new-workspace",
                GiteaBaseUrl = "https://example.invalid",
                GiteaOrg = "new-org",
                GiteaAliases = new[] { "https://alias.invalid" },
                AuditRetentionDays = 321,
                BackupRetentionDays = 42
            };
            Assert.True(AppConfig.Save(updated, null, configPath: path));

            using var saved = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(321, saved.RootElement.GetProperty("auditRetentionDays").GetInt32());
            Assert.Equal(42, saved.RootElement.GetProperty("backupRetentionDays").GetInt32());
            Assert.Equal("compact", saved.RootElement.GetProperty("display").GetProperty("density").GetString());
            Assert.Equal("keep", saved.RootElement.GetProperty("gitea").GetProperty("customOption").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

        [Fact]
        public void ChangedConnection_RestartsAndPreservesSettingsNotEditedByTheForm()
        {
            using var sandbox = new ConfigSandbox();
            File.WriteAllText(sandbox.ConfigPath, """
                {
                  "auditRetentionDays": 365,
                  "backupRetentionDays": 45,
                  "display": { "density": "compact" },
                  "gitea": { "aliases": ["https://alias.invalid"], "customOption": "keep" }
                }
                """);
            var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath);
            var result = Save(editor, sandbox.Input with { GiteaOrg = "new-org" });

            Assert.True(result.Ok, result.Error?.Message);
            Assert.True(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
            using var saved = JsonDocument.Parse(File.ReadAllText(sandbox.ConfigPath));
            Assert.Equal(365, saved.RootElement.GetProperty("auditRetentionDays").GetInt32());
            Assert.Equal(45, saved.RootElement.GetProperty("backupRetentionDays").GetInt32());
            Assert.Equal("compact", saved.RootElement.GetProperty("display").GetProperty("density").GetString());
            Assert.Equal("keep", saved.RootElement.GetProperty("gitea").GetProperty("customOption").GetString());
            Assert.Equal("https://alias.invalid", saved.RootElement.GetProperty("gitea").GetProperty("aliases")[0].GetString());
        }

        [Fact]
        public void UnchangedConnection_DoesNotRequireRestart()
        {
            using var sandbox = new ConfigSandbox();
            var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath);
            var result = Save(editor, sandbox.Input);

            Assert.True(result.Ok, result.Error?.Message);
            Assert.False(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
        }

        [Fact]
        public void BaseUrlPathCaseChange_RequiresRestart()
        {
            using var sandbox = new ConfigSandbox();
            var active = sandbox.Active with { GiteaBaseUrl = "https://example.invalid/Team", GiteaAliases = Array.Empty<string>() };
            var editor = CreateEditor(active, sandbox.ConfigPath);
            var result = Save(editor, sandbox.Input with { GiteaBaseUrl = "https://example.invalid/team" });

            Assert.True(result.Ok, result.Error?.Message);
            Assert.True(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
        }

        [Fact]
        public void DisabledConnection_PreservesAliasesWithoutAConfigurationError()
        {
            using var sandbox = new ConfigSandbox();
            File.WriteAllText(sandbox.ConfigPath, """
                {"gitea":{"baseUrl":"https://example.invalid","org":"old-org","aliases":["https://alias.invalid"]}}
                """);
            var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath);
            var result = Save(editor, sandbox.Input with { GiteaBaseUrl = null, GiteaOrg = null });
            Assert.True(result.Ok, result.Error?.Message);

            var load = typeof(AppConfig).GetMethod("Load", new[]
            {
                typeof(string), typeof(Func<string, string>), typeof(Func<string>)
            });
            Assert.NotNull(load);
            var loaded = Assert.IsType<AppConfig>(load!.Invoke(null, new object[]
            {
                sandbox.ConfigPath, (Func<string, string?>)(_ => null), (Func<string?>)(() => null)
            }));
            Assert.False(loaded.GiteaEnabled);
            Assert.Equal(new[] { "https://alias.invalid" }, loaded.GiteaAliases);
            Assert.Null(loaded.LoadError);
        }

        [Fact]
        public void ClearingAnExistingCredential_RequiresRestart()
        {
            using var sandbox = new ConfigSandbox();
            var active = sandbox.Active with { GiteaToken = "fixture-value" };
            var editor = CreateEditor(active, sandbox.ConfigPath, tokenReader: () => active.GiteaToken);
            var result = Save(editor, sandbox.Input with { ClearToken = true });

            Assert.True(result.Ok, result.Error?.Message);
            Assert.True(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
            Assert.Null(AppConfig.Load(sandbox.ConfigPath, _ => null, () => active.GiteaToken).GiteaToken);
        }

        [Fact]
        public void CredentialWriteFailure_ReportsPossiblePartialSaveAndOldActiveConfiguration()
        {
            using var sandbox = new ConfigSandbox();
            var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath, _ => null);
            var result = Save(editor, sandbox.Input with { GiteaOrg = "new-org", Token = "fixture-value" });

            Assert.False(result.Ok);
            Assert.Contains("保存失败", result.Error!.Message, StringComparison.Ordinal);
            Assert.Contains("旧配置", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("部分", result.Error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ConcurrentSaves_DoNotMixTheConfigurationAndCredentialFromDifferentEdits()
        {
            using var sandbox = new ConfigSandbox();
            using var releaseFirst = new ManualResetEventSlim();
            var firstWriterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondWriterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondProtected = false;
            var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath, value =>
            {
                if (value == "fixture-a")
                {
                    firstWriterEntered.SetResult();
                    releaseFirst.Wait();
                }
                else secondWriterEntered.TrySetResult();
                var protectedValue = TokenStore.Protect(value);
                if (value == "fixture-b") secondProtected = protectedValue is not null;
                return protectedValue;
            });
            var first = Task.Run(() => Save(editor, sandbox.Input with { GiteaOrg = "org-a", Token = "fixture-a" }));
            Task<CommandResult>? second = null;
            try
            {
                await firstWriterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                second = Task.Run(() =>
                {
                    secondAttempted.SetResult();
                    return Save(editor, sandbox.Input with { GiteaOrg = "org-b", Token = "fixture-b" });
                });
                await secondAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.WhenAny(secondWriterEntered.Task, Task.Delay(250));
                Assert.False(secondWriterEntered.Task.IsCompleted);
            }
            finally
            {
                releaseFirst.Set();
                await first.WaitAsync(TimeSpan.FromSeconds(5));
                if (second is not null) await second.WaitAsync(TimeSpan.FromSeconds(5));
            }

            var firstResult = await first;
            var secondResult = await second!;
            Assert.True(firstResult.Ok, firstResult.Error?.Message);
            var persisted = AppConfig.Load(sandbox.ConfigPath, _ => null, () => null);
            Assert.True(secondResult.Ok, $"{secondResult.Error?.Message}; "
                + $"protectorEntered={secondWriterEntered.Task.IsCompleted}; protectorSucceeded={secondProtected}; "
                + $"committedOrg={persisted.GiteaOrg}; requestedCredentialCommitted={persisted.GiteaToken == "fixture-b"}; "
                + $"loadError={persisted.LoadError}");
            using var saved = JsonDocument.Parse(File.ReadAllText(sandbox.ConfigPath));
            Assert.Equal("org-b", saved.RootElement.GetProperty("gitea").GetProperty("org").GetString());
            Assert.Null(persisted.LoadError);
            Assert.True(persisted.GiteaToken == "fixture-b");
        }

        [Fact]
        public void EnvironmentOverride_RejectsChangesThatWouldNotTakeEffectAfterRestart()
        {
            using var sandbox = new ConfigSandbox();
            var anotherWorkspace = Path.Combine(sandbox.DirectoryPath, "another-workspace");
            Directory.CreateDirectory(anotherWorkspace);
            var editor = CreateEditor(sandbox.Active, sandbox.ConfigPath, environment: name =>
                name == "MBD_WORKSPACE_ROOT" ? sandbox.Workspace : null);
            var result = Save(editor, sandbox.Input with { WorkspaceRoot = anotherWorkspace });

            Assert.False(result.Ok);
            Assert.Contains("MBD_WORKSPACE_ROOT", result.Error!.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(sandbox.ConfigPath));
        }

        [Fact]
        public void SavingAnotherSetting_PreservesFileValuesHiddenByEnvironmentOverrides()
        {
            using var sandbox = new ConfigSandbox();
            var hiddenWorkspace = Path.Combine(sandbox.DirectoryPath, "file-workspace");
            File.WriteAllText(sandbox.ConfigPath, JsonSerializer.Serialize(new
            {
                workspaceRoot = hiddenWorkspace,
                gitea = new
                {
                    baseUrl = "https://file.invalid",
                    org = "file-org",
                    allowInsecureHttp = false
                }
            }));
            var active = sandbox.Active with { AllowInsecureHttp = true };
            var editor = CreateEditor(active, sandbox.ConfigPath, environment: name => name switch
            {
                "MBD_WORKSPACE_ROOT" => sandbox.Workspace,
                "MBD_GITEA_URL" => active.GiteaBaseUrl,
                "MBD_GITEA_ORG" => active.GiteaOrg,
                "MBD_GITEA_ALLOW_INSECURE_HTTP" => "true",
                _ => null
            });
            var result = Save(editor, sandbox.Input with { Token = "fixture-value", AllowInsecureHttp = true });

            Assert.True(result.Ok, result.Error?.Message);
            Assert.True(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
            using var saved = JsonDocument.Parse(File.ReadAllText(sandbox.ConfigPath));
            Assert.Equal(hiddenWorkspace, saved.RootElement.GetProperty("workspaceRoot").GetString());
            var gitea = saved.RootElement.GetProperty("gitea");
            Assert.Equal("https://file.invalid", gitea.GetProperty("baseUrl").GetString());
            Assert.Equal("file-org", gitea.GetProperty("org").GetString());
            Assert.False(gitea.GetProperty("allowInsecureHttp").GetBoolean());
        }

        [Fact]
        public void UnchangedEnvironmentCredential_DoesNotOverwriteStoredCredential()
        {
            using var sandbox = new ConfigSandbox();
            var active = sandbox.Active with { GiteaToken = "fixture-env" };
            var credentialWritten = false;
            var editor = CreateEditor(active, sandbox.ConfigPath, value => { credentialWritten = true; return TokenStore.Protect(value); },
                name => name == "MBD_GITEA_TOKEN" ? "fixture-env" : null);
            var result = Save(editor, sandbox.Input with { Token = "fixture-env" });

            Assert.True(result.Ok, result.Error?.Message);
            Assert.False(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
            Assert.False(credentialWritten);
        }

        private static object CreateEditor(
            AppConfig active,
            string path,
            Func<string, string?>? tokenProtector = null,
            Func<string, string?>? environment = null,
            Func<string?>? tokenReader = null)
        {
            var type = typeof(AppConfig).Assembly.GetType("MbdGitTool.Host.Services.ConfigEditService");
            Assert.NotNull(type);
            return Activator.CreateInstance(type!, active, path, tokenProtector, environment ?? (_ => null),
                tokenReader ?? (() => null))!;
        }

        private static CommandResult Save(object editor, SaveConfigParams parameters)
        {
            var method = editor.GetType().GetMethod("Save", BindingFlags.Instance | BindingFlags.Public);
            Assert.NotNull(method);
            return Assert.IsType<CommandResult>(method!.Invoke(editor, new object[] { parameters }));
        }

        private sealed class ConfigSandbox : IDisposable
        {
            public ConfigSandbox()
            {
                DirectoryPath = Path.Combine(Environment.CurrentDirectory, "config-restart-tests", Guid.NewGuid().ToString("N"));
                Workspace = Path.Combine(DirectoryPath, "workspace");
                Directory.CreateDirectory(Workspace);
                ConfigPath = Path.Combine(DirectoryPath, "config.json");
                Active = new AppConfig
                {
                    WorkspaceRoot = Workspace,
                    GiteaBaseUrl = "https://example.invalid",
                    GiteaOrg = "old-org",
                    GiteaAliases = new[] { "https://alias.invalid" }
                };
                Input = new SaveConfigParams(Workspace, "https://example.invalid", "old-org");
            }

            public string DirectoryPath { get; }
            public string Workspace { get; }
            public string ConfigPath { get; }
            public AppConfig Active { get; }
            public SaveConfigParams Input { get; }

            public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
