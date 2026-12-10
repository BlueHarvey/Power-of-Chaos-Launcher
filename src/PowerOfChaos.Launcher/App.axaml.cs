using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using PowerOfChaos.Launcher.Core.Storage;
using PowerOfChaos.Launcher.Views;

namespace PowerOfChaos.Launcher;

public partial class App : Application
{
    private const int MaximumReportedErrors = 5;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            var reported = 0;
            Dispatcher.UIThread.UnhandledException += (_, error) =>
            {
                LauncherLog.Write("error", error.Exception);
                // One stray error must not close the launcher under a running game: its session is still being
                // tracked and its profile restored at exit. An error that keeps recurring is left to end the process.
                if (++reported > MaximumReportedErrors) return;
                error.Handled = true;
                window.ReportUnexpectedError();
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
