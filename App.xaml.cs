using System.Windows;

namespace XBOXTool;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, a) =>
        {
            MessageBox.Show(a.Exception.Message, "XBOXTool", MessageBoxButton.OK, MessageBoxImage.Error);
            a.Handled = true;
        };
        if (e.Args.Length > 0 && e.Args[0] == Core.GamingProbe.Arg)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Task.Run(Core.GamingProbe.Child));
            return;
        }
        if (e.Args.Length > 0 && e.Args[0] == "--store")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Task.Run(() => Core.UserHelper.ChildAsync(e.Args)));
            return;
        }
#if DEBUG
        if (e.Args.Length > 1 && e.Args[0] == "--selftest")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await Task.Run(() => Core.SelfTest.RunAsync(e.Args[1])));
            return;
        }
#endif
        new MainWindow(e.Args).Show();
    }
}
