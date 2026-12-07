using System;
using System.IO;
using System.Text.Json.Serialization;
using MbdGitTool.Core.Contracts;

namespace MbdGitTool.Host.Services;

internal sealed record ConfigSaveResult(
    [property: JsonPropertyName("saved")] bool Saved,
    [property: JsonPropertyName("restartRequired")] bool RestartRequired,
    [property: JsonPropertyName("configPath")] string ConfigPath,
    [property: JsonPropertyName("restarting")] bool Restarting = false);

/// <summary>Validates edits against the effective persisted credential and the active service graph.</summary>
public sealed class ConfigEditService
{
    private readonly AppConfig _active;
    private readonly string _configPath;
    private readonly Func<string, string?>? _tokenProtector;
    private readonly Func<string?> _tokenReader;
    private readonly Func<string, string?> _environment;
    private readonly ICredentialStore? _credentialStore;
    private readonly object _saveSync = new();

    public ConfigEditService(
        AppConfig active,
        string? configPath = null,
        Func<string, string?>? tokenProtector = null,
        Func<string, string?>? environment = null,
        Func<string?>? tokenReader = null)
        : this(active, configPath, tokenProtector, environment, tokenReader, credentialStore: null)
    {
    }

    public ConfigEditService(
        AppConfig active,
        string? configPath,
        Func<string, string?>? tokenProtector,
        Func<string, string?>? environment,
        Func<string?>? tokenReader,
        ICredentialStore? credentialStore)
    {
        _active = active ?? throw new ArgumentNullException(nameof(active));
        _configPath = configPath ?? AppConfig.DefaultConfigPath;
        _tokenProtector = tokenProtector;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _tokenReader = tokenReader ?? (() => TokenStore.LoadForConfig(_configPath));
        _credentialStore = credentialStore;
    }

    public CommandResult Save(SaveConfigParams input)
    {
        lock (_saveSync) return SaveCore(input);
    }

    internal bool EffectiveAllowInsecureHttp(bool requested) =>
        ParseBooleanOverride(_environment("MBD_GITEA_ALLOW_INSECURE_HTTP")) ?? requested;

    private CommandResult SaveCore(SaveConfigParams input)
    {
        var workspace = input.WorkspaceRoot?.Trim();
        if (string.IsNullOrWhiteSpace(workspace))
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "请填写本地工作区根目录");
        string fullWorkspace;
        try { fullWorkspace = Path.GetFullPath(workspace); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return CommandResult.Failure(BridgeErrorCodes.PathInvalid, "工作区路径非法"); }
        if (!Directory.Exists(fullWorkspace))
            return CommandResult.Failure(BridgeErrorCodes.PathInvalid, "工作区目录不存在");
        var root = Path.GetPathRoot(fullWorkspace);
        if (string.Equals(fullWorkspace.TrimEnd('\\', '/'), root?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return CommandResult.Failure(BridgeErrorCodes.PathInvalid, "工作区不能是磁盘根目录");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile) && SameWorkspace(fullWorkspace, userProfile))
            return CommandResult.Failure(BridgeErrorCodes.PathInvalid, "工作区不能是用户目录根");

        var configFileExists = File.Exists(_configPath);
        var persisted = _credentialStore is null
            ? AppConfig.Load(_configPath, _environment, _tokenReader)
            : AppConfig.Load(_configPath, _environment, _tokenReader, _credentialStore);
        var previousBaseUrl = configFileExists ? persisted.GiteaBaseUrl : _active.GiteaBaseUrl;
        var previousOrg = configFileExists ? persisted.GiteaOrg : _active.GiteaOrg;
        var previousInsecure = configFileExists ? persisted.AllowInsecureHttp : _active.AllowInsecureHttp;
        var aliases = configFileExists ? persisted.GiteaAliases : _active.GiteaAliases;
        var baseUrl = Normalize(input.GiteaBaseUrlSpecified ? input.GiteaBaseUrl : previousBaseUrl)?.TrimEnd('/');
        var org = Normalize(input.GiteaOrgSpecified ? input.GiteaOrg : previousOrg);
        var allowInsecure = input.AllowInsecureHttp ?? previousInsecure;
        if ((baseUrl is null) != (org is null))
            return CommandResult.Failure(BridgeErrorCodes.GiteaConfigInvalid, "Gitea 地址与组织必须同时填写或同时留空");
        Uri? uri = null;
        if (baseUrl is not null)
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrWhiteSpace(uri.Host)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
                return CommandResult.Failure(BridgeErrorCodes.GiteaConfigInvalid, "Gitea 地址必须是无凭据的 http/https URL");
            if (!GiteaAliasScope.TryGetBases(uri, aliases, out _))
                return CommandResult.Failure(BridgeErrorCodes.GiteaConfigInvalid, "Gitea 地址与已保存的别名不兼容，请先检查别名配置");
        }

        var workspaceOverride = _environment("MBD_WORKSPACE_ROOT") is not null;
        var urlOverride = _environment("MBD_GITEA_URL") is not null;
        var orgOverride = _environment("MBD_GITEA_ORG") is not null;
        var environmentToken = Normalize(_environment("MBD_GITEA_TOKEN"));
        var tokenOverride = environmentToken is not null;
        var insecureOverride = IsBooleanOverride(_environment("MBD_GITEA_ALLOW_INSECURE_HTTP"));
        var providedToken = Normalize(input.Token);
        if (_credentialStore is not null && persisted.CredentialScopeMismatch
            && providedToken is null && !input.ClearToken && !tokenOverride)
            return CommandResult.Failure(BridgeErrorCodes.CredentialScope,
                "当前凭据与 Gitea 地址/组织不匹配；请重新输入目标服务的 Token，或清除凭据后再保存。");
        var overridden = !SameWorkspace(fullWorkspace, _active.WorkspaceRoot) && workspaceOverride ? "MBD_WORKSPACE_ROOT"
            : input.GiteaBaseUrlSpecified && !SameBaseUrl(baseUrl, Normalize(_active.GiteaBaseUrl)?.TrimEnd('/')) && urlOverride ? "MBD_GITEA_URL"
            : input.GiteaOrgSpecified && !string.Equals(org, Normalize(_active.GiteaOrg), StringComparison.Ordinal) && orgOverride ? "MBD_GITEA_ORG"
            : tokenOverride && (input.ClearToken || (providedToken is not null
                && !string.Equals(providedToken, environmentToken, StringComparison.Ordinal))) ? "MBD_GITEA_TOKEN"
            : input.AllowInsecureHttp.HasValue && allowInsecure != _active.AllowInsecureHttp && insecureOverride ? "MBD_GITEA_ALLOW_INSECURE_HTTP"
            : null;
        if (overridden is not null)
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, $"该设置被环境变量 {overridden} 覆盖；请先调整环境变量再修改配置");

        var effectiveWorkspace = workspaceOverride ? persisted.WorkspaceRoot : fullWorkspace;
        var effectiveBaseUrl = urlOverride ? Normalize(persisted.GiteaBaseUrl)?.TrimEnd('/') : baseUrl;
        var effectiveOrg = orgOverride ? Normalize(persisted.GiteaOrg) : org;
        var effectiveInsecure = insecureOverride ? persisted.AllowInsecureHttp : allowInsecure;
        var nextToken = tokenOverride ? environmentToken
            : input.ClearToken ? null
            : providedToken ?? Normalize(configFileExists ? persisted.GiteaToken : _active.GiteaToken);
        var connectionScopeChanged = !SameBaseUrl(baseUrl, previousBaseUrl)
            || !string.Equals(org, previousOrg, StringComparison.Ordinal);
        if (_credentialStore is not null && connectionScopeChanged && (baseUrl is not null || org is not null)
            && nextToken is not null && providedToken is null && !input.ClearToken && !tokenOverride)
            return CommandResult.Failure(BridgeErrorCodes.CredentialScope,
                "Gitea 地址或组织已变更；请重新输入该目标服务的 Token，或清除凭据后再保存。");
        uri = null;
        if (effectiveBaseUrl is not null && !Uri.TryCreate(effectiveBaseUrl, UriKind.Absolute, out uri))
            return CommandResult.Failure(BridgeErrorCodes.GiteaConfigInvalid, "生效的 Gitea 地址无效，请检查环境变量");
        if (uri?.Scheme == Uri.UriSchemeHttp && !effectiveInsecure && nextToken is not null)
            return CommandResult.Failure(BridgeErrorCodes.GiteaInsecureHttp, "HTTP Gitea 必须显式勾选“允许不安全 HTTP”，否则拒绝发送 Token");

        var workspaceChanged = !SameWorkspace(effectiveWorkspace ?? "", _active.WorkspaceRoot);
        var urlChanged = !SameBaseUrl(effectiveBaseUrl, Normalize(_active.GiteaBaseUrl)?.TrimEnd('/'));
        var orgChanged = !string.Equals(effectiveOrg, Normalize(_active.GiteaOrg), StringComparison.Ordinal);
        var tokenChanged = !string.Equals(nextToken, Normalize(_active.GiteaToken), StringComparison.Ordinal);
        var insecureChanged = effectiveInsecure != _active.AllowInsecureHttp;
        var updated = _active with
        {
            WorkspaceRoot = fullWorkspace,
            GiteaBaseUrl = baseUrl,
            GiteaAliases = aliases,
            GiteaOrg = org,
            AllowInsecureHttp = allowInsecure
        };
        var preserved = (workspaceOverride ? ConfigFileOverrides.WorkspaceRoot : ConfigFileOverrides.None)
            | (urlOverride || (configFileExists && !input.GiteaBaseUrlSpecified) ? ConfigFileOverrides.GiteaBaseUrl : ConfigFileOverrides.None)
            | (orgOverride || (configFileExists && !input.GiteaOrgSpecified) ? ConfigFileOverrides.GiteaOrg : ConfigFileOverrides.None)
            | (insecureOverride || (configFileExists && !input.AllowInsecureHttp.HasValue) ? ConfigFileOverrides.AllowInsecureHttp : ConfigFileOverrides.None);
        var tokenToSave = tokenOverride ? null
            : !configFileExists && providedToken is null && !input.ClearToken ? _active.GiteaToken
            : input.Token;
        if (!AppConfig.Save(updated, tokenToSave, tokenOverride ? false : input.ClearToken,
                _configPath, _tokenProtector, preserveExistingSettings: true, preservedOverrides: preserved,
                tokenReader: _tokenReader, credentialStore: _credentialStore))
            return CommandResult.Failure(BridgeErrorCodes.Internal, "配置保存失败，配置或凭据可能已部分保存；当前进程仍使用旧配置，请检查后重试");

        var restartRequired = workspaceChanged || urlChanged || orgChanged || tokenChanged || insecureChanged;
        HostLog.Info($"配置已保存，连接设置变更={restartRequired}");
        return CommandResult.Success(new ConfigSaveResult(true, restartRequired, _configPath));
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool SameBaseUrl(string? left, string? right)
    {
        if (left is null || right is null) return left == right;
        if (!Uri.TryCreate(left, UriKind.Absolute, out var first)
            || !Uri.TryCreate(right, UriKind.Absolute, out var second))
            return string.Equals(left, right, StringComparison.Ordinal);
        return Uri.Compare(first, second, UriComponents.SchemeAndServer, UriFormat.UriEscaped,
                StringComparison.OrdinalIgnoreCase) == 0
            && string.Equals(first.AbsolutePath.TrimEnd('/'), second.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
    }

    private static bool SameWorkspace(string left, string? right)
    {
        if (string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(left.TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsBooleanOverride(string? value) => ParseBooleanOverride(value).HasValue;

    private static bool? ParseBooleanOverride(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => null
    };
}
