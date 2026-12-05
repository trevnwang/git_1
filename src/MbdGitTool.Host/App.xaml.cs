using System;
using System.Threading;
using System.Windows;
using MbdGitTool.Host.Services;

namespace MbdGitTool.Host;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static StartupInstanceLease? _instanceLease;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var authorization = await RestartBootstrap.AuthorizeWithInstanceGuardAsync(
                e.Args, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(45),
                RestartBootstrap.InstanceGuardPath, CancellationToken.None);
            if (authorization.Lease is null)
            {
                var message = authorization.Disposition switch
                {
                    StartupDisposition.AlreadyRunning =>
                        "应用启动保护锁被占用，可能有实例正在运行或正在退出；请稍后重试。",
                    StartupDisposition.GuardUnavailable =>
                        "无法获取应用启动保护锁，请检查用户数据目录权限；应用未启动。",
                    _ => "新实例启动失败或原进程未能退出。配置已保存；原进程若仍在运行，仍使用旧配置。"
                };
                MessageBox.Show(message, "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(-1);
                return;
            }

            _instanceLease = authorization.Lease;
            var window = new MainWindow();
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HostLog.Warn($"应用启动失败（{ex.GetType().Name}）");
            MessageBox.Show("应用启动失败。配置可能已保存；若原进程仍在运行，它仍使用旧配置。",
                "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }
}

