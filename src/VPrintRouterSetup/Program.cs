using System.Windows.Forms;

namespace VPrintRouterSetup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var silent = args.Any(IsSwitch("S", "silent"));
        var uninstall = args.Any(IsSwitch("uninstall"));
        var launch = args.Any(IsSwitch("launch"));

        if (silent)
        {
            return RunSilent(uninstall, launch);
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm(startUninstall: uninstall));
        return 0;
    }

    private static Func<string, bool> IsSwitch(params string[] names) => arg =>
    {
        var trimmed = arg.TrimStart('-', '/');
        return names.Any(n => string.Equals(trimmed, n, StringComparison.OrdinalIgnoreCase));
    };

    private static int RunSilent(bool uninstall, bool launch)
    {
        try
        {
            SetupLog.Start();
            var engine = new InstallerEngine(
                (_, status) => SetupLog.Write(status),
                SetupLog.Write);
            if (uninstall)
            {
                engine.Uninstall();
                InstallerEngine.ScheduleSelfCleanupIfNeeded();
            }
            else
            {
                engine.Install();
                if (launch)
                {
                    InstallerEngine.LaunchApp();
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            SetupLog.Write("ОШИБКА: " + ex.Message);
            return 1;
        }
    }
}
