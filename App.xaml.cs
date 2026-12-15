using System.Diagnostics;
using System.Windows;
using FFXIVSimpleLauncher.Services;
using FFXIVSimpleLauncher.Views;

namespace FFXIVSimpleLauncher;

/// <summary>
/// Application entry point. The published launcher can also run as its own updater.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (LauncherUpdateService.TryApplyUpdateFromCommandLine(e.Args, out var exitCode, out var failure))
        {
            if (failure != null)
                ReportUpdateFailure(failure);
            Shutdown(exitCode);
            return;
        }

        DownloadHttpClientFactory.Provider = new SettingsService().Load().DownloadDns;
        if (GitHubRouteElevation.TryHandle(e.Args, out var routeExitCode))
        {
            Shutdown(routeExitCode);
            return;
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static void ReportUpdateFailure(LauncherUpdateFailure failure)
    {
        MessageBox.Show(failure.Message, "啟動器更新失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (failure.LauncherToReopen == null)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(failure.LauncherToReopen)
            {
                WorkingDirectory = System.IO.Path.GetDirectoryName(failure.LauncherToReopen),
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"無法重新開啟啟動器，請手動開啟：\n{failure.LauncherToReopen}\n\n{ex.Message}",
                "啟動器更新失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
