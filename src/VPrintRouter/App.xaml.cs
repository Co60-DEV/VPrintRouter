using System.Windows;
using VPrintRouter.Services;

namespace VPrintRouter;

public partial class App : Application
{
    private AppController? _controller;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var openSettings = e.Args.Any(arg =>
            string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "/settings", StringComparison.OrdinalIgnoreCase));

        _controller = new AppController();
        if (!_controller.Start(openSettings))
        {
            // Another copy is already running (it was asked to show settings) or startup failed.
            _controller.Dispose();
            _controller = null;
            Shutdown(0);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _controller?.Dispose();
        _controller = null;
        base.OnExit(e);
    }
}
