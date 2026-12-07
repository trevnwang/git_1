using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace MbdGitTool.Host.Services;

public sealed partial record AppConfig
{
    private static AppConfig LoadCredentialAware(
        string? configPath,
        Func<string, string?> environment,
        Func<string?> tokenReader,
        ICredentialStore credentialStore)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(tokenReader);
        ArgumentNullException.ThrowIfNull(credentialStore);
        var path = Path.GetFullPath(configPath ?? DefaultConfigPath);
        if (Normalize(environment("MBD_GITEA_TOKEN")) is not null || !File.Exists(path))
            return Load(path, environment, tokenReader);

        try
        {
            using var transactionLock = AcquireCredentialConfigLock(path);
            return LoadCredentialAwareLocked(path, environment, tokenReader, credentialStore);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Load(path, environment, tokenReader) with
            {
                GiteaToken = null,
                LoadError = $"无法安全锁定凭据配置（{ex.GetType().Name}）；本次未启用凭据。"
            };
        }
    }

    private static AppConfig LoadCredentialAwareLocked(
        string path,
        Func<string, string?> environment,
        Func<string?> tokenReader,
        ICredentialStore credentialStore)
    {
        var loaded = Load(path, environment, tokenReader);
        if (Normalize(environment("MBD_GITEA_TOKEN")) is not null || !File.Exists(path))
            return loaded;

        string originalJson;
        ConfigFile file;
        try
        {
            originalJson = File.ReadAllText(path);
            file = JsonSerializer.Deserialize<ConfigFile>(originalJson, CredentialJsonOptions())
                ?? new ConfigFile();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return loaded with { GiteaToken = null, LoadError = $"配置凭据读取失败（{ex.GetType().Name}）。" };
        }

        var gitea = file.Gitea;
        if (gitea?.HasCredentialTarget == true)
        {
            var target = Normalize(gitea.CredentialTarget);
            if (target is null
                || Normalize(gitea.Token) is not null
                || !string.IsNullOrEmpty(gitea.ProtectedToken))
                return loaded with
                {
                    GiteaToken = null,
                    CredentialScopeMismatch = true,
                    LoadError = "配置中同时存在凭据引用和旧凭据数据；为避免使用冲突凭据，已禁用 Token。"
                };
            if (!GiteaCredentialReference.Matches(target, gitea.BaseUrl, gitea.Org))
                return loaded with
                {
                    GiteaToken = null,
                    CredentialScopeMismatch = true,
                    LoadError = "保存的凭据不属于当前 Gitea 地址/组织；为防止凭据跨服务发送，已禁用该 Token。"
                };
            if (!GiteaCredentialReference.Matches(target, loaded.GiteaBaseUrl, loaded.GiteaOrg))
                return loaded with
                {
                    GiteaToken = null,
                    LoadError = "环境变量覆盖的 Gitea 地址/组织与保存的凭据范围不同；为防止凭据跨服务发送，已禁用该 Token。"
                };

            if (!credentialStore.TryRead(target, out var storedToken))
                return loaded with { GiteaToken = null, LoadError = "无法读取 Windows Credential Manager 中的 Gitea 凭据。" };
            if (string.IsNullOrWhiteSpace(storedToken))
                return loaded with { GiteaToken = null, LoadError = "Windows Credential Manager 中未找到配置引用的 Gitea 凭据，请重新设置。" };
            if (gitea.LegacyCredentialCleanup is { Length: > 0 } cleanupMarker
                && CleanupLegacyCredentialIfCurrent(path, originalJson, cleanupMarker) is { } storedCleanupError)
            {
                HostLog.Warn(storedCleanupError);
                return loaded with { GiteaToken = storedToken.Trim(), LoadError = storedCleanupError };
            }
            return loaded with { GiteaToken = storedToken.Trim() };
        }

        var legacyToken = Normalize(loaded.GiteaToken);
        if (legacyToken is null)
            return loaded;

        var savedBaseUrl = Normalize(gitea?.BaseUrl);
        var savedOrg = Normalize(gitea?.Org);
        if (savedBaseUrl is null || savedOrg is null)
            return loaded with { GiteaToken = null, LoadError = "旧版 Gitea 凭据没有可验证的服务器/组织范围，未迁移；请重新设置 Token。" };

        string targetReference;
        try
        {
            targetReference = GiteaCredentialReference.Create(savedBaseUrl, savedOrg);
        }
        catch (ArgumentException)
        {
            return loaded with { GiteaToken = null, LoadError = "旧版 Gitea 凭据的服务器范围无效，未迁移；请检查配置。" };
        }

        if (!credentialStore.TryWrite(targetReference, legacyToken)
            || !credentialStore.TryRead(targetReference, out var verified)
            || !string.Equals(verified, legacyToken, StringComparison.Ordinal))
        {
            _ = credentialStore.TryDelete(targetReference);
            return loaded with { GiteaToken = null, LoadError = "旧版凭据迁移到 Windows Credential Manager 失败；原配置仍保留，请重试或重新设置 Token。" };
        }

        string? legacyFingerprint;
        try
        {
            legacyFingerprint = CaptureLegacyFingerprint(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            if (!credentialStore.TryDelete(targetReference))
                HostLog.Warn("无法读取旧凭据身份，且新建 Credential Manager 条目清理失败。");
            return loaded with { GiteaToken = null, LoadError = "无法安全识别旧版凭据文件；旧配置已保留，请人工核对。" };
        }

        gitea ??= new GiteaConfig();
        file.Gitea = gitea;
        gitea.CredentialTarget = targetReference;
        gitea.ProtectedToken = null;
        gitea.Token = null;
        if (legacyFingerprint is not null)
            gitea.LegacyCredentialCleanup = legacyFingerprint;
        var migratedJson = JsonSerializer.Serialize(
            file,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        if (!TryCommitConfigMigration(path, originalJson, migratedJson, out var migrationMayHaveCommitted))
        {
            if (!migrationMayHaveCommitted && !credentialStore.TryDelete(targetReference))
                HostLog.Warn("旧版凭据迁移未提交配置，且孤立 Credential Manager 条目清理失败。");
            return loaded with { GiteaToken = null, LoadError = "旧版凭据引用无法安全写入配置；原凭据保留，请重新加载后重试。" };
        }

        if (!GiteaCredentialReference.Matches(targetReference, loaded.GiteaBaseUrl, loaded.GiteaOrg))
            return loaded with
            {
                GiteaToken = null,
                CredentialScopeMismatch = true,
                LoadError = "当前 Gitea 环境覆盖与已迁移凭据范围不同；为防止凭据跨服务发送，未启用该 Token。"
            };

        if (legacyFingerprint is not null
            && CleanupLegacyCredentialIfCurrent(path, migratedJson, legacyFingerprint) is { } cleanupError)
        {
            HostLog.Warn(cleanupError);
            return loaded with { GiteaToken = legacyToken, LoadError = cleanupError };
        }

        return loaded with { GiteaToken = legacyToken, LoadError = loaded.LoadError };
    }

    private static bool SaveWithCredentialStore(
        AppConfig config,
        string? token,
        bool clearToken,
        string? configPath,
        bool preserveExistingSettings,
        ConfigFileOverrides preservedOverrides,
        Func<string?>? tokenReader,
        Action<string, string>? atomicReplace,
        ICredentialStore credentialStore)
    {
        ArgumentNullException.ThrowIfNull(config);
        string? stagedPath = null;
        var newTarget = (string?)null;
        var oldTarget = (string?)null;
        var oldBaseUrl = (string?)null;
        var oldOrg = (string?)null;
        var credentialTarget = (string?)null;
        var attemptedPath = (string?)null;
        var stagedJson = (string?)null;
        var legacyFingerprint = (string?)null;
        var committed = false;
        var exactCommit = false;
        var replaceAttempted = false;
        var phase = "initialize";
        try
        {
            var path = Path.GetFullPath(configPath ?? DefaultConfigPath);
            phase = "lock";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var transactionLock = AcquireCredentialConfigLock(path);
            phase = "read-config";
            var fileExists = File.Exists(path);
            if (!fileExists && LegacyCredentialExists(path))
                return false;

            string? originalJson = null;
            ConfigFile file;
            if (fileExists)
            {
                originalJson = File.ReadAllText(path);
                file = JsonSerializer.Deserialize<ConfigFile>(originalJson, CredentialJsonOptions()) ?? new ConfigFile();
            }
            else
            {
                file = new ConfigFile();
            }
            var originalGitea = file.Gitea;
            oldBaseUrl = Normalize(originalGitea?.BaseUrl);
            oldOrg = Normalize(originalGitea?.Org);
            oldTarget = Normalize(originalGitea?.CredentialTarget);
            var oldProtectedToken = originalGitea?.ProtectedToken;
            var oldPlaintextToken = Normalize(originalGitea?.Token);

            legacyFingerprint = CaptureLegacyFingerprint(path);
            if (!fileExists && legacyFingerprint is not null)
                return false;

            if ((preservedOverrides & ConfigFileOverrides.WorkspaceRoot) == 0)
                file.WorkspaceRoot = Normalize(config.WorkspaceRoot);

            file.Gitea ??= new GiteaConfig();
            if ((preservedOverrides & ConfigFileOverrides.GiteaBaseUrl) == 0)
                file.Gitea.BaseUrl = Normalize(config.GiteaBaseUrl);
            if (!preserveExistingSettings || file.Gitea.Aliases is null)
                file.Gitea.Aliases = config.GiteaAliases.ToArray();
            if ((preservedOverrides & ConfigFileOverrides.GiteaOrg) == 0)
                file.Gitea.Org = Normalize(config.GiteaOrg);
            if ((preservedOverrides & ConfigFileOverrides.AllowInsecureHttp) == 0)
                file.Gitea.AllowInsecureHttp = config.AllowInsecureHttp;
            if (!preserveExistingSettings)
            {
                file.AuditRetentionDays = ClampDays(config.AuditRetentionDays, DefaultAuditRetentionDays, 90, 3650);
                file.BackupRetentionDays = ClampDays(config.BackupRetentionDays, DefaultBackupRetentionDays, 7, 90);
            }

            var newBaseUrl = Normalize(file.Gitea.BaseUrl);
            var newOrg = Normalize(file.Gitea.Org);
            string? tokenToStore = null;

            if (!clearToken)
            {
                phase = "read-credential";
                tokenToStore = Normalize(token);
                if (tokenToStore is null && oldTarget is not null)
                {
                    if (!GiteaCredentialReference.Matches(oldTarget, oldBaseUrl, oldOrg)
                        || ((newBaseUrl is not null || newOrg is not null)
                            && !GiteaCredentialReference.Matches(oldTarget, newBaseUrl, newOrg)))
                        return false;
                    if (!credentialStore.TryRead(oldTarget, out tokenToStore) || string.IsNullOrWhiteSpace(tokenToStore))
                        return false;
                    credentialTarget = oldTarget;
                }
                else if (tokenToStore is null)
                {
                    tokenToStore = Normalize(oldProtectedToken is null
                        ? null
                        : TokenStore.Unprotect(oldProtectedToken));
                    tokenToStore ??= oldPlaintextToken;
                    if (tokenToStore is null && fileExists)
                        tokenToStore = Normalize((tokenReader ?? (() => TokenStore.LoadForConfig(path)))());

                    if (tokenToStore is not null
                        && (!SameCredentialScope(oldBaseUrl, oldOrg, newBaseUrl, newOrg)))
                        return false;
                }

                if (tokenToStore is not null && credentialTarget is null)
                {
                    phase = "write-credential";
                    if (newBaseUrl is null || newOrg is null)
                        return false;
                    newTarget = GiteaCredentialReference.Create(newBaseUrl, newOrg);
                    if (!credentialStore.TryWrite(newTarget, tokenToStore)
                        || !credentialStore.TryRead(newTarget, out var verified)
                        || !string.Equals(verified, tokenToStore, StringComparison.Ordinal))
                        return false;
                    credentialTarget = newTarget;
                }
            }

            file.Gitea.CredentialTarget = credentialTarget;
            file.Gitea.ProtectedToken = null;
            file.Gitea.Token = null;
            file.Gitea.LegacyCredentialCleanup = legacyFingerprint;
            phase = "stage-config";
            var json = JsonSerializer.Serialize(file, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            attemptedPath = path;
            stagedJson = json;
            stagedPath = path + "." + Guid.NewGuid().ToString("N") + ".new";
            using (var stream = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            if (fileExists)
            {
                phase = "replace-config";
                using var originalGuard = OpenConfigGuard(path);
                if (!string.Equals(ReadGuardedConfig(originalGuard), originalJson, StringComparison.Ordinal))
                    return false;
                replaceAttempted = true;
                if (atomicReplace is null)
                    File.Replace(stagedPath, path, null);
                else
                    atomicReplace(stagedPath, path);
            }
            else
            {
                phase = "create-config";
                if (File.Exists(path))
                    return false;
                replaceAttempted = true;
                if (atomicReplace is null)
                    File.Move(stagedPath, path);
                else
                    atomicReplace(stagedPath, path);
            }

            phase = "verify-config";
            using var committedGuard = OpenConfigGuard(path);
            var committedJson = ReadGuardedConfig(committedGuard);
            committed = string.Equals(committedJson, json, StringComparison.Ordinal);
            exactCommit = committed;
            if (!committed)
            {
                if (newTarget is not null && ConfigReferencesCredentialTarget(committedJson, newTarget))
                    committed = true;
                else
                    return false;
                HostLog.Warn("凭据配置在保存期间被外部修改；保留相关 Credential Manager 条目供人工核对。");
                return false;
            }

            if (legacyFingerprint is not null && CleanupLegacyCredential(path, json, legacyFingerprint) is { } cleanupError)
            {
                HostLog.Warn(cleanupError);
                return false;
            }

            if (oldTarget is not null && !string.Equals(oldTarget, credentialTarget, StringComparison.Ordinal)
                && GiteaCredentialReference.Matches(oldTarget, oldBaseUrl, oldOrg))
            {
                if (!string.Equals(ReadGuardedConfig(committedGuard), json, StringComparison.Ordinal))
                {
                    HostLog.Warn("配置在凭据清理前发生变化；为避免破坏新配置引用，保留旧 Credential Manager 条目。");
                    return false;
                }
                if (!credentialStore.TryDelete(oldTarget))
                {
                    HostLog.Warn("配置已提交，但旧的 Windows Credential Manager 条目未能清理。");
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (replaceAttempted && attemptedPath is not null && stagedJson is not null)
            {
                try
                {
                    using var guard = OpenConfigGuard(attemptedPath);
                    var currentJson = ReadGuardedConfig(guard);
                    exactCommit = string.Equals(currentJson, stagedJson, StringComparison.Ordinal);
                    committed = exactCommit
                        || (newTarget is not null && ConfigReferencesCredentialTarget(currentJson, newTarget));
                    if (exactCommit)
                    {
                        if (legacyFingerprint is not null
                            && CleanupLegacyCredential(attemptedPath, stagedJson, legacyFingerprint) is { } cleanupError)
                            HostLog.Warn(cleanupError);

                        if (oldTarget is not null
                            && !string.Equals(oldTarget, credentialTarget, StringComparison.Ordinal)
                            && GiteaCredentialReference.Matches(oldTarget, oldBaseUrl, oldOrg)
                            && !credentialStore.TryDelete(oldTarget))
                            HostLog.Warn("配置已提交，但旧的 Windows Credential Manager 条目未能清理。");
                    }
                }
                catch (Exception readError) when (readError is IOException or UnauthorizedAccessException)
                {
                    committed = newTarget is not null;
                    HostLog.Warn($"无法核实凭据配置是否已提交（{readError.GetType().Name}：{readError.Message}）。");
                }
            }

            if (committed)
            {
                HostLog.Warn($"凭据配置已提交，但后续清理失败（{phase}，{ex.GetType().Name}：{ex.Message}）。");
                if (!exactCommit)
                    HostLog.Warn("配置已被外部修改；为避免破坏其凭据引用，保留了相关 Credential Manager 条目。");
            }
            else
                HostLog.Warn($"Windows Credential Manager 配置保存失败（{phase}，{ex.GetType().Name}：{ex.Message}）。");
            return false;
        }
        finally
        {
            if (stagedPath is not null)
            {
                try { File.Delete(stagedPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    HostLog.Warn($"临时凭据配置文件清理失败（{ex.GetType().Name}）。");
                }
            }

            if (!committed && newTarget is not null && !credentialStore.TryDelete(newTarget))
                HostLog.Warn("凭据配置未提交，且新建 Credential Manager 条目清理失败。");
        }
    }

    private static bool TryCommitConfigMigration(
        string path,
        string expectedJson,
        string migratedJson,
        out bool mayHaveCommitted)
    {
        mayHaveCommitted = false;
        var stagedPath = path + "." + Guid.NewGuid().ToString("N") + ".new";
        var replaceAttempted = false;
        try
        {
            using (var stream = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(migratedJson);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            using var configGuard = OpenConfigGuard(path);
            if (!string.Equals(ReadGuardedConfig(configGuard), expectedJson, StringComparison.Ordinal))
                return false;
            replaceAttempted = true;
            File.Replace(stagedPath, path, null);
            mayHaveCommitted = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (replaceAttempted)
            {
                try
                {
                    using var configGuard = OpenConfigGuard(path);
                    if (string.Equals(ReadGuardedConfig(configGuard), migratedJson, StringComparison.Ordinal))
                    {
                        mayHaveCommitted = true;
                        return true;
                    }
                }
                catch (Exception readError) when (readError is IOException or UnauthorizedAccessException)
                {
                    mayHaveCommitted = true;
                }
            }
            HostLog.Warn($"凭据配置迁移失败（{ex.GetType().Name}）。");
            return false;
        }
        finally
        {
            try { File.Delete(stagedPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HostLog.Warn($"凭据配置迁移临时文件清理失败（{ex.GetType().Name}）。");
            }
        }
    }

    private static JsonSerializerOptions CredentialJsonOptions() => new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static FileStream AcquireCredentialConfigLock(string path)
    {
        var lockPath = path + ".credential.lock";
        const int attempts = 400;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < attempts - 1)
            {
                Thread.Sleep(25);
            }
        }

        throw new IOException("Timed out waiting for the per-user credential configuration lock.");
    }

    private static FileStream OpenConfigGuard(string path) =>
        OpenGuardedConfigFile(path);

    private static string ReadGuardedConfig(FileStream stream)
    {
        stream.Position = 0;
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static FileStream OpenGuardedConfigFile(string path)
    {
        const uint genericRead = 0x80000000;
        const uint delete = 0x00010000;
        const uint shareRead = 0x00000001;
        const uint shareDelete = 0x00000004;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        var handle = CreateFile(path, genericRead | delete, shareRead | shareDelete,
            IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Unable to lock the configuration file (error={error}).");
        }

        try
        {
            var info = GetLegacyFileInformation(handle);
            if ((info.FileAttributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The configuration file cannot be a directory or reparse point.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string? CleanupLegacyCredentialIfCurrent(string path, string expectedJson, string fingerprint)
    {
        try
        {
            using var guard = OpenConfigGuard(path);
            if (!string.Equals(ReadGuardedConfig(guard), expectedJson, StringComparison.Ordinal))
                return "配置已变化，旧版加密凭据未清理；请重新加载配置。";
            return CleanupLegacyCredential(path, expectedJson, fingerprint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"无法锁定旧版凭据配置（{ex.GetType().Name}）；未清理旧凭据。";
        }
    }

    private static bool ConfigReferencesCredentialTarget(string json, string target)
    {
        try
        {
            var file = JsonSerializer.Deserialize<ConfigFile>(json, CredentialJsonOptions());
            return string.Equals(file?.Gitea?.CredentialTarget, target, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool SameCredentialScope(string? oldBaseUrl, string? oldOrg, string? newBaseUrl, string? newOrg)
    {
        if (oldBaseUrl is null || oldOrg is null)
            return false;
        try
        {
            return GiteaCredentialReference.Matches(
                GiteaCredentialReference.Create(oldBaseUrl, oldOrg),
                newBaseUrl,
                newOrg);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
