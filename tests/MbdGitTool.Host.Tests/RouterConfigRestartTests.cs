using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;
using MbdGitTool.Host.Bridge;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host.Tests;

[Collection("Restart process isolation")]
public sealed class RouterConfigRestartTests
{
    [Theory]
    [InlineData("runRepoAction")]
    [InlineData("restoreBackupRef")]
    public async Task CanceledWrite_WarnsThatResultNeedsManualVerification(string method)
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        using var router = new HostCommandRouter(sandbox.Config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await router.DispatchAsync(method, JsonSerializer.SerializeToElement(new
        {
            componentId = "CF100A_Demo",
            repoType = "IMPL",
            action = "COMMIT",
            confirm = true,
            @ref = "refs/backup/sync/20200101000000/IMPL"
        }), cancellation.Token);

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Timeout, result.Error!.Code);
        Assert.Contains("请求已取消", result.Error.Message, StringComparison.Ordinal);
        Assert.Contains("结果可能未知，请先人工核对", result.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanceledCleanupBeforeDeletion_PreservesTrashAndWarnsThatResultNeedsManualVerification()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        using var router = new HostCommandRouter(sandbox.Config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        var oldTrash = Path.Combine(sandbox.Workspace, ".trash", "20200101000000", "old.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTrash)!);
        File.WriteAllText(oldTrash, "fixture");
        Directory.CreateDirectory(Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl", ".git"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await router.DispatchAsync("cleanupRetention",
            JsonSerializer.SerializeToElement(new { }), cancellation.Token);

        Assert.True(File.Exists(oldTrash));
        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Timeout, result.Error!.Code);
        Assert.Contains("请求已取消", result.Error.Message, StringComparison.Ordinal);
        Assert.Contains("结果可能未知，请先人工核对", result.Error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("runRepoAction", true)]
    [InlineData("refresh", false)]
    public async Task TimedOutRequest_PreservesCodeAndWarnsOnlyForWrites(string method, bool isWrite)
    {
        var field = typeof(HostCommandRouter).GetField("Timeouts", BindingFlags.NonPublic | BindingFlags.Static);
        var timeouts = Assert.IsType<Dictionary<string, TimeSpan>>(field!.GetValue(null));
        var previousTimeout = timeouts[method];
        using var sandbox = new Sandbox();
        var git = new BlockingGit();
        git.AllowExit.SetResult();
        using var snapshots = new SnapshotService(sandbox.Config, new LocalScanner(git));
        using var router = new HostCommandRouter(sandbox.Config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        Directory.CreateDirectory(Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl", ".git"));
        try
        {
            timeouts[method] = TimeSpan.FromSeconds(1);
            var request = router.DispatchAsync(method, JsonSerializer.SerializeToElement(new
            {
                componentId = "CF100A_Demo",
                repoType = "IMPL",
                action = "COMMIT"
            }), CancellationToken.None);
            await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var result = await request.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(result.Ok);
            Assert.Equal(BridgeErrorCodes.Timeout, result.Error!.Code);
            Assert.StartsWith($"请求超时：{method}", result.Error.Message, StringComparison.Ordinal);
            if (isWrite)
                Assert.Contains("结果可能未知，请先人工核对", result.Error.Message, StringComparison.Ordinal);
            else
                Assert.Equal($"请求超时：{method}", result.Error.Message);
        }
        finally
        {
            timeouts[method] = previousTimeout;
        }
    }

    [Fact]
    public async Task CanceledReadOnlyRequest_KeepsItsOriginalMessage()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        using var router = new HostCommandRouter(sandbox.Config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await router.DispatchAsync("refresh", JsonSerializer.SerializeToElement(new { }), cancellation.Token);

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.Timeout, result.Error!.Code);
        Assert.Equal("请求已取消", result.Error.Message);
    }

    [Fact]
    public async Task FailedStartupRecovery_SkipsAutomaticRetentionBeforeAnyRequest()
    {
        using var sandbox = new Sandbox();
        var oldTrash = Path.Combine(sandbox.Workspace, ".trash", "20200101000000", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldTrash)!);
        File.WriteAllText(oldTrash, "fixture");
        Directory.CreateDirectory(sandbox.Config.JournalRoot!);
        File.WriteAllText(Path.Combine(sandbox.Config.JournalRoot!, "operations.jsonl"), "{\"id\":");
        using var snapshots = new SnapshotService(sandbox.Config);
        using var router = new HostCommandRouter(sandbox.Config, snapshots);

        await Assert.ThrowsAsync<IOException>(() => router.StartupReconcile);
        await router.StartupRetention;

        Assert.True(File.Exists(oldTrash));
    }

    [Fact]
    public async Task ChangedSave_StartsRestartWithoutASecondBridgeRequest()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, environment: _ => null, tokenReader: () => null);
        var calls = 0;
        using var router = CreateRouter(sandbox.Config, snapshots, editor, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(false);
        });
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);

        var result = await Call(router, "saveConfig", new { workspaceRoot = sandbox.NewWorkspace });

        Assert.Equal(1, calls);
        Assert.False(result.Ok);
        Assert.Contains("已保存", result.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("重启失败", result.Error.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(sandbox.ConfigPath));
    }

    [Fact]
    public async Task UnchangedSave_DoesNotRequestRestart()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, environment: _ => null, tokenReader: () => null);
        var calls = 0;
        using var router = CreateRouter(sandbox.Config, snapshots, editor, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(true);
        });
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);

        var result = await Call(router, "saveConfig", new { workspaceRoot = sandbox.Workspace });

        Assert.True(result.Ok, result.Error?.Message);
        Assert.False(JsonSerializer.SerializeToElement(result.Data).GetProperty("restartRequired").GetBoolean());
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task TestGitea_RejectsHttpCredentialBeforeSendingAnyRequest()
    {
        using var sandbox = new Sandbox();
        var config = sandbox.Config with
        {
            GiteaBaseUrl = "http://example.invalid",
            GiteaOrg = "org",
            GiteaToken = "fake-active-credential"
        };
        using var snapshots = new SnapshotService(config);
        using var router = new HostCommandRouter(config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);

        var result = await Call(router, "testGitea", new { });

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.GiteaInsecureHttp, result.Error!.Code);
    }

    [Fact]
    public async Task TestGitea_EnvironmentDisallowCannotBeOverriddenByTheForm()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, environment: name =>
            name == "MBD_GITEA_ALLOW_INSECURE_HTTP" ? "false" : null, tokenReader: () => null);
        using var router = CreateRouter(sandbox.Config, snapshots, editor, _ => Task.FromResult(false));
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);

        var result = await Call(router, "testGitea", new
        {
            giteaBaseUrl = "http://127.0.0.1:0",
            giteaOrg = "org",
            token = "fake-test-credential",
            allowInsecureHttp = true
        });

        Assert.False(result.Ok);
        Assert.Equal(BridgeErrorCodes.GiteaInsecureHttp, result.Error!.Code);
    }

    [Fact]
    public async Task CancellationWhileSaveIsWriting_DoesNotCancelItsAutomaticRestart()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        using var releaseWrite = new ManualResetEventSlim();
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, token =>
        {
            writeEntered.TrySetResult();
            releaseWrite.Wait(TimeSpan.FromSeconds(5));
            return TokenStore.Protect(token);
        }, _ => null, () => null);
        var calls = 0;
        var restartCanceled = true;
        using var router = CreateRouter(sandbox.Config, snapshots, editor, token =>
        {
            Interlocked.Increment(ref calls);
            restartCanceled = token.IsCancellationRequested;
            return Task.FromResult(false);
        });
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        using var cancellation = new CancellationTokenSource();
        var request = Task.Run(() => router.DispatchAsync("saveConfig", JsonSerializer.SerializeToElement(new
        {
            workspaceRoot = sandbox.NewWorkspace,
            token = "fake-new-credential"
        }), cancellation.Token));
        try
        {
            await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
        }
        finally
        {
            releaseWrite.Set();
        }

        await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls);
        Assert.False(restartCanceled);
    }

    [Fact]
    public async Task CompetingSave_IsCancelledBeforeTheFirstSaveDrainsAndRestarts()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        using var releaseFirst = new ManualResetEventSlim();
        var firstWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, token =>
        {
            if (token == "fake-first-credential")
            {
                firstWriting.TrySetResult();
                releaseFirst.Wait(TimeSpan.FromSeconds(5));
            }
            return TokenStore.Protect(token);
        }, _ => null, () => null);
        var restartCalls = 0;
        HostCommandRouter? router = null;
        router = CreateRouter(sandbox.Config, snapshots, editor, async cancellationToken =>
        {
            Interlocked.Increment(ref restartCalls);
            return await router!.PrepareForRestartAsync(cancellationToken);
        });
        using (router)
        {
            await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
            var first = Task.Run(() => Call(router, "saveConfig", new
            {
                workspaceRoot = sandbox.NewWorkspace,
                token = "fake-first-credential"
            }));
            Task<CommandResult>? second = null;
            try
            {
                await firstWriting.Task.WaitAsync(TimeSpan.FromSeconds(5));
                second = Task.Run(() =>
                {
                    secondStarted.TrySetResult();
                    return Call(router, "saveConfig", new
                    {
                        workspaceRoot = sandbox.Workspace,
                        token = "fake-second-credential"
                    });
                });
                await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { releaseFirst.Set(); }

            var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(5));
            var secondResult = await second!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(firstResult.Ok, firstResult.Error?.Message);
            Assert.False(secondResult.Ok);
            Assert.Equal(1, restartCalls);
            var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => null);
            Assert.Equal(sandbox.NewWorkspace, loaded.WorkspaceRoot);
            Assert.True(loaded.GiteaToken == "fake-first-credential");
        }
    }

    [Fact]
    public async Task CancelledCompetingSave_DoesNotCommitOrRequestAnotherRestart()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        using var releaseFirst = new ManualResetEventSlim();
        var firstWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, token =>
        {
            if (token == "fake-first-credential")
            {
                firstWriting.TrySetResult();
                releaseFirst.Wait(TimeSpan.FromSeconds(5));
            }
            return TokenStore.Protect(token);
        }, _ => null, () => null);
        var restartCalls = 0;
        using var router = CreateRouter(sandbox.Config, snapshots, editor, _ =>
        {
            Interlocked.Increment(ref restartCalls);
            return Task.FromResult(false);
        });
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        var first = Task.Run(() => Call(router, "saveConfig", new
        {
            workspaceRoot = sandbox.NewWorkspace,
            token = "fake-first-credential"
        }));
        using var cancellation = new CancellationTokenSource();
        Task<CommandResult>? second = null;
        try
        {
            await firstWriting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = router.DispatchAsync("saveConfig", JsonSerializer.SerializeToElement(new
            {
                workspaceRoot = sandbox.Workspace,
                token = "fake-second-credential"
            }), cancellation.Token);
            cancellation.Cancel();
            Assert.False((await second.WaitAsync(TimeSpan.FromSeconds(5))).Ok);
        }
        finally { releaseFirst.Set(); }
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, restartCalls);
        var loaded = AppConfig.Load(sandbox.ConfigPath, _ => null, () => null);
        Assert.True(loaded.GiteaToken == "fake-first-credential");
    }

    [Fact]
    public async Task CancelledReplyWhileRestartRuns_DoesNotCancelHostHandoff()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, environment: _ => null, tokenReader: () => null);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var router = CreateRouter(sandbox.Config, snapshots, editor, async token =>
        {
            started.TrySetResult(token);
            await release.Task;
            return false;
        });
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        using var cancellation = new CancellationTokenSource();
        var request = router.DispatchAsync("saveConfig", JsonSerializer.SerializeToElement(new
        {
            workspaceRoot = sandbox.NewWorkspace
        }), cancellation.Token);
        try
        {
            var restartToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            Assert.False(restartToken.IsCancellationRequested);
        }
        finally { release.TrySetResult(); }
        var result = await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Ok);
        Assert.Contains("已保存", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TimedOutPreparation_DoesNotResumeWhileCancelledRequestStillRuns()
    {
        using var sandbox = new Sandbox();
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(sandbox.Config, new LocalScanner(git));
        using var router = new HostCommandRouter(sandbox.Config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        Directory.CreateDirectory(Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl", ".git"));
        var request = Call(router, "refresh", new { });
        try
        {
            await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            Assert.False(await router.PrepareForRestartAsync(timeout.Token).WaitAsync(TimeSpan.FromSeconds(5)));
            await git.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            router.ResumeAfterRestartFailure();

            var whileRunning = await Call(router, "getHostInfo", new { });
            Assert.False(whileRunning.Ok);
        }
        finally
        {
            git.AllowExit.TrySetResult();
            await request.WaitAsync(TimeSpan.FromSeconds(5));
        }
        CommandResult? resumed = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            resumed = await Call(router, "getHostInfo", new { });
            if (resumed.Ok) break;
            await Task.Delay(20);
        }
        Assert.True(resumed!.Ok, resumed.Error?.Message);
    }

    [Fact]
    public async Task SaveUsesEffectiveConfigUntilRestartAndLaunchFailureKeepsRouterUsable()
    {
        using var sandbox = new Sandbox();
        using var snapshots = new SnapshotService(sandbox.Config);
        var editor = new ConfigEditService(sandbox.Config, sandbox.ConfigPath, environment: _ => null, tokenReader: () => null);
        var calls = 0;
        using var router = CreateRouter(sandbox.Config, snapshots, editor, _ =>
        {
            calls++;
            return Task.FromResult(false);
        });
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);

        var saved = await Call(router, "saveConfig", new { workspaceRoot = sandbox.NewWorkspace });
        Assert.False(saved.Ok);
        Assert.Contains("已保存", saved.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("重启失败", saved.Error.Message, StringComparison.Ordinal);
        var active = await Call(router, "getConfig", new { });
        Assert.Equal(sandbox.Workspace, JsonSerializer.SerializeToElement(active.Data).GetProperty("workspaceRoot").GetString());
        Assert.Equal(1, calls);

        var restart = await Call(router, "restartApp", new { });
        Assert.False(restart.Ok);
        Assert.Contains("未响应", restart.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("暂不可用", restart.Error.Message, StringComparison.Ordinal);
        Assert.Equal(2, calls);
        Assert.True((await Call(router, "getConfig", new { })).Ok);
    }

    [Fact]
    public async Task RestartPreparationCancelsInFlightRequestsAndRejectsNewWorkUntilResumed()
    {
        using var sandbox = new Sandbox();
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(sandbox.Config, new LocalScanner(git));
        using var router = new HostCommandRouter(sandbox.Config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        Directory.CreateDirectory(Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl", ".git"));
        using var requestCancellation = new CancellationTokenSource();
        var request = router.DispatchAsync("refresh", JsonSerializer.SerializeToElement(new { }), requestCancellation.Token);
        try
        {
            await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var prepare = Prepare(router);
            await git.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var rejected = await Call(router, "getHostInfo", new { });
            Assert.False(rejected.Ok);
            Assert.Contains("未响应", rejected.Error!.Message, StringComparison.Ordinal);
            Assert.False(prepare.IsCompleted);
            git.AllowExit.SetResult();
            Assert.True(await prepare.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False((await request).Ok);

            Resume(router);
            Assert.True((await Call(router, "getHostInfo", new { })).Ok);
        }
        finally
        {
            requestCancellation.Cancel();
            git.AllowExit.TrySetResult();
            await request.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RestartCancellation_RemainsCancellationEvenIfPreparationTimesOutAndRouterResumes()
    {
        using var sandbox = new Sandbox();
        var git = new BlockingGit();
        using var snapshots = new SnapshotService(sandbox.Config, new LocalScanner(git));
        using var router = new HostCommandRouter(sandbox.Config, snapshots);
        await Task.WhenAll(router.StartupRetention, router.StartupReconcile);
        Directory.CreateDirectory(Path.Combine(sandbox.Workspace, "CF100A_Demo_Impl", ".git"));
        using var requestCancellation = new CancellationTokenSource();
        var request = router.DispatchAsync("refresh", JsonSerializer.SerializeToElement(new { }), requestCancellation.Token);
        try
        {
            await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var preparation = router.PrepareForRestartAsync(timeout.Token);
            await git.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await preparation.WaitAsync(TimeSpan.FromSeconds(5)));
            router.ResumeAfterRestartFailure();
            git.AllowExit.SetResult();

            var result = await request.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Ok);
            Assert.Contains("取消", result.Error!.Message, StringComparison.Ordinal);
        }
        finally
        {
            requestCancellation.Cancel();
            git.AllowExit.TrySetResult();
            await request.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static HostCommandRouter CreateRouter(AppConfig config, SnapshotService snapshots,
        ConfigEditService editor, Func<CancellationToken, Task<bool>> restart)
    {
        var constructor = typeof(HostCommandRouter).GetConstructor(new[]
        {
            typeof(AppConfig), typeof(SnapshotService), typeof(IProcessLauncher), typeof(string),
            typeof(ConfigEditService), typeof(Func<CancellationToken, Task<bool>>)
        });
        Assert.NotNull(constructor);
        return Assert.IsType<HostCommandRouter>(constructor!.Invoke(new object?[] { config, snapshots, null, null, editor, restart }));
    }

    private static Task<bool> Prepare(HostCommandRouter router)
    {
        var method = typeof(HostCommandRouter).GetMethod("PrepareForRestartAsync", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task<bool>>(method!.Invoke(router, new object[] { CancellationToken.None }));
    }

    private static void Resume(HostCommandRouter router)
    {
        var method = typeof(HostCommandRouter).GetMethod("ResumeAfterRestartFailure", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(method);
        method!.Invoke(router, null);
    }

    private static Task<CommandResult> Call(HostCommandRouter router, string method, object parameters) =>
        router.DispatchAsync(method, JsonSerializer.SerializeToElement(parameters), CancellationToken.None);

    private sealed class BlockingGit : GitCli
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? extraEnvironment = null)
        {
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException)
            {
                Canceled.TrySetResult();
                await AllowExit.Task;
                return GitResult.Cancelled();
            }
            throw new InvalidOperationException("The controlled Git operation unexpectedly completed.");
        }
    }

    private sealed class Sandbox : IDisposable
    {
        public Sandbox()
        {
            DirectoryPath = Path.Combine(Environment.CurrentDirectory, "router-restart-tests", Guid.NewGuid().ToString("N"));
            Workspace = Path.Combine(DirectoryPath, "workspace");
            NewWorkspace = Path.Combine(DirectoryPath, "new-workspace");
            Directory.CreateDirectory(Workspace);
            Directory.CreateDirectory(NewWorkspace);
            File.WriteAllText(Path.Combine(DirectoryPath, "no-database"), "fixture");
            ConfigPath = Path.Combine(DirectoryPath, "config.json");
            Config = new AppConfig
            {
                WorkspaceRoot = Workspace,
                AuditRoot = Path.Combine(DirectoryPath, "audit"),
                JobsRoot = Path.Combine(DirectoryPath, "jobs"),
                DatabasePath = Path.Combine(DirectoryPath, "no-database", "test.db"),
                JournalRoot = Path.Combine(DirectoryPath, "journal"),
                ExportsRoot = Path.Combine(DirectoryPath, "exports")
            };
        }

        public string DirectoryPath { get; }
        public string Workspace { get; }
        public string NewWorkspace { get; }
        public string ConfigPath { get; }
        public AppConfig Config { get; }
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
