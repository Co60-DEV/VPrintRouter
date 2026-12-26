using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VPrintRouter.Models;
using VPrintRouter.Services;
using VPrintRouter.Shared;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace VPrintRouter;

/// <summary>Owns the tray icon, watches the queue and shows the printer chooser.</summary>
public sealed class AppController : IDisposable
{
    private const string MutexName = @"Local\VPrintRouter.SingleInstance";
    private const string ShowSettingsEventName = @"Local\VPrintRouter.ShowSettings";
    private const int WmSysColorChange = 0x0015;
    private const int WmSettingChange = 0x001A;
    private const int WmThemeChanged = 0x031A;

    private Mutex? _mutex;
    private bool _ownsMutex;
    private System.Windows.Threading.Dispatcher? _uiDispatcher;
    private EventWaitHandle? _showSettingsEvent;
    private RegisteredWaitHandle? _showSettingsWait;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _themeDarkItem;
    private WinForms.ToolStripMenuItem? _themeLightItem;
    private WinForms.ToolStripMenuItem? _themeSystemItem;
    private HwndSource? _themeWatcher;
    private DispatcherTimer? _timer;
    private AppSettings _settings = new();
    private readonly string _queueDir;
    private bool _scanning;
    private bool _printing;
    private bool _exiting;
    private bool _disposed;
    private JobEntry? _currentJob;
    private PrintJobWindow? _currentWindow;
    private SettingsWindow? _settingsWindow;

    public AppController()
    {
        _queueDir = AppPaths.QueueDirectory;
    }

    public bool Start(bool openSettings = false)
    {
        _uiDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        try
        {
            _mutex = new Mutex(true, MutexName, out var createdNew);
            if (!createdNew)
            {
                _mutex.Dispose();
                _mutex = null;
                if (openSettings)
                {
                    SignalShowSettings();
                }
                return false;
            }
            _ownsMutex = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Single-instance mutex failed: {ex.Message}");
        }

        try
        {
            var uiDispatcher = _uiDispatcher!;
            _showSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsEventName);
            _showSettingsWait = ThreadPool.RegisterWaitForSingleObject(
                _showSettingsEvent,
                (_, _) => uiDispatcher.BeginInvoke(new Action(ShowSettings)),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not create the settings activation event: {ex.Message}");
        }

        _settings = SettingsService.Load();
        ThemeManager.Apply(_settings.Theme);
        EnsureDefaultPrinter();

        try
        {
            Directory.CreateDirectory(_queueDir);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not create queue directory '{_queueDir}': {ex.Message}");
        }

        try
        {
            InitializeTray();
            InitializeThemeWatcher();
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not initialize tray icon.", ex);
            return false;
        }

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _timer.Tick += OnTimerTick;
        _timer.Start();

        var menuSelection = _settings.VisiblePrinters == null
            ? "all"
            : string.Join(", ", _settings.VisiblePrinters);
        var themeLog = _settings.Theme == ThemeManager.System
            ? $"{_settings.Theme} (applied: {ThemeManager.EffectiveTheme})"
            : _settings.Theme;
        AppLog.Info(
            $"VPrint Router {ProductInfo.Version} {ProductInfo.Edition} started. Queue='{_queueDir}', DPI={_settings.RenderDpi}, Theme={themeLog}, " +
            $"DefaultPrinter='{_settings.DefaultPrinter ?? "(none)"}', AutoPrintEnabled={_settings.AutoPrintEnabled}, " +
            $"AutoPrintSeconds={_settings.AutoPrintSeconds}, Paper={_settings.PaperSize}, " +
            $"Orientation={_settings.PaperOrientation}, Duplex={_settings.DuplexMode}, " +
            $"PassThroughPrintSettings={_settings.PassThroughPrintSettings}, VisiblePrinters=[{menuSelection}]");
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(
            new Action(async () => await ScanQueueAsync()),
            DispatcherPriority.ApplicationIdle);
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(
            new Action(async () => await ApplyVirtualPrinterDefaultsAsync()),
            DispatcherPriority.ApplicationIdle);

        if (openSettings)
        {
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(ShowSettings), DispatcherPriority.ApplicationIdle);
        }
        return true;
    }

    private async Task ApplyVirtualPrinterDefaultsAsync()
    {
        try
        {
            var result = await VirtualPrinterSettingsService.ApplyAsync(_settings);
            if (result.Status is VirtualPrinterApplyStatus.Applied or VirtualPrinterApplyStatus.Skipped)
            {
                AppLog.Info("Virtual printer defaults: " + result.Message);
            }
            else
            {
                AppLog.Warn("Virtual printer defaults: " + result.Message);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not apply virtual printer defaults: {ex.Message}");
        }
    }

    private static void SignalShowSettings()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowSettingsEventName);
                ev.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(100);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Could not signal the running instance: {ex.Message}");
                return;
            }
        }
    }

    /// <summary>On first run use the Windows default printer as the configured default
    /// (unless it is the virtual printer itself).</summary>
    private void EnsureDefaultPrinter()
    {
        if (!string.IsNullOrWhiteSpace(_settings.DefaultPrinter))
        {
            return;
        }

        try
        {
            var systemDefault = PrinterEnumerator.GetSystemDefaultPrinter();
            if (!string.IsNullOrWhiteSpace(systemDefault) &&
                !string.Equals(systemDefault, AppPaths.VirtualPrinterName, StringComparison.OrdinalIgnoreCase))
            {
                _settings.DefaultPrinter = systemDefault;
                SettingsService.Save(_settings);
                AppLog.Info($"Default printer initialized from the Windows default: '{systemDefault}'.");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not resolve the Windows default printer: {ex.Message}");
        }
    }

    private void InitializeTray()
    {
        var icon = Drawing.SystemIcons.Application;
        try
        {
            var executable = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(executable))
            {
                var extracted = Drawing.Icon.ExtractAssociatedIcon(executable);
                if (extracted != null)
                {
                    icon = extracted;
                }
            }
        }
        catch
        {
            // Default icon is fine.
        }

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Открыть папку очереди", null, (_, _) => OpenQueueFolder());
        menu.Items.Add("Проверить очередь", null, async (_, _) => await ScanQueueAsync());
        menu.Items.Add("Журнал работы", null, (_, _) => OpenLog());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        var settingsItem = new WinForms.ToolStripMenuItem("Настройки…");
        settingsItem.Click += (_, _) => ShowSettings();
        menu.Items.Add(settingsItem);

        var themeMenu = new WinForms.ToolStripMenuItem("Тема");
        _themeDarkItem = new WinForms.ToolStripMenuItem("Тёмная");
        _themeLightItem = new WinForms.ToolStripMenuItem("Светлая");
        _themeSystemItem = new WinForms.ToolStripMenuItem("Системная (авто)");
        _themeDarkItem.Click += (_, _) => SetTheme(ThemeManager.Dark);
        _themeLightItem.Click += (_, _) => SetTheme(ThemeManager.Light);
        _themeSystemItem.Click += (_, _) => SetTheme(ThemeManager.System);
        themeMenu.DropDownItems.Add(_themeDarkItem);
        themeMenu.DropDownItems.Add(_themeLightItem);
        themeMenu.DropDownItems.Add(_themeSystemItem);
        menu.Items.Add(themeMenu);

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => RequestExit());
        UpdateThemeMenu();

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = icon,
            Text = "VPrint Router — перенаправление печати",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => OpenQueueFolder();
    }

    private void UpdateThemeMenu()
    {
        var current = ThemeManager.Normalize(_settings.Theme);
        if (_themeDarkItem != null)
        {
            _themeDarkItem.Checked = current == ThemeManager.Dark;
        }
        if (_themeLightItem != null)
        {
            _themeLightItem.Checked = current == ThemeManager.Light;
        }
        if (_themeSystemItem != null)
        {
            _themeSystemItem.Checked = current == ThemeManager.System;
        }
    }

    /// <summary>Hidden top-level window used only to receive Windows theme-change broadcasts
    /// (WM_SETTINGCHANGE / WM_THEMECHANGED / WM_SYSCOLORCHANGE) while the System theme is active.</summary>
    private void InitializeThemeWatcher()
    {
        try
        {
            var parameters = new HwndSourceParameters("VPrintRouterThemeWatcher")
            {
                Width = 0,
                Height = 0,
                PositionX = 0,
                PositionY = 0,
                WindowStyle = 0,
                ExtendedWindowStyle = 0,
                ParentWindow = IntPtr.Zero
            };
            _themeWatcher = new HwndSource(parameters);
            _themeWatcher.AddHook(ThemeWatcherHook);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not start the Windows theme watcher: {ex.Message}");
        }
    }

    private IntPtr ThemeWatcherHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is WmSettingChange or WmThemeChanged or WmSysColorChange)
        {
            if (ThemeManager.RefreshSystemTheme())
            {
                AppLog.Info($"Windows theme changed; applied {ThemeManager.EffectiveTheme} (System/auto).");
            }
        }
        return IntPtr.Zero;
    }

    private void SetTheme(string theme)
    {
        var normalized = ThemeManager.Normalize(theme);
        if (!string.Equals(_settings.Theme, normalized, StringComparison.Ordinal))
        {
            _settings.Theme = normalized;
            SettingsService.Save(_settings);
            AppLog.Info($"Theme changed to {normalized}.");
        }
        ThemeManager.Apply(normalized);
        UpdateThemeMenu();
        _settingsWindow?.RefreshThemeSelection();
    }

    private void ShowSettings()
    {
        if (_exiting || _disposed)
        {
            return;
        }

        if (_settingsWindow != null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }
            _settingsWindow.Activate();
            _settingsWindow.Focus();
            return;
        }

        var window = new SettingsWindow(_settings);
        _settingsWindow = window;
        window.SettingsChanged += OnSettingsChanged;
        window.Closed += OnSettingsWindowClosed;
        window.Show();
        window.Activate();
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_uiDispatcher != null && !_uiDispatcher.CheckAccess())
        {
            _uiDispatcher.BeginInvoke(new Action(() => OnSettingsChanged(sender, e)));
            return;
        }
        UpdateThemeMenu();
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (sender is SettingsWindow window)
        {
            window.SettingsChanged -= OnSettingsChanged;
            window.Closed -= OnSettingsWindowClosed;
        }
        if (ReferenceEquals(sender, _settingsWindow))
        {
            _settingsWindow = null;
        }
    }

    private async void OnTimerTick(object? sender, EventArgs e)
    {
        await ScanQueueAsync();
    }

    private async Task ScanQueueAsync()
    {
        if (_scanning || _printing || _exiting || _disposed || _currentWindow != null)
        {
            return;
        }

        _scanning = true;
        try
        {
            if (!Directory.Exists(_queueDir))
            {
                return;
            }

            var jobs = Directory.GetFiles(_queueDir, "*.job")
                .Where(path => path.EndsWith(".job", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (jobs.Length == 0)
            {
                return;
            }

            Array.Sort(jobs, StringComparer.OrdinalIgnoreCase);

            foreach (var jobPath in jobs)
            {
                if (_exiting || _disposed)
                {
                    return;
                }

                var metaPath = Path.ChangeExtension(jobPath, ".json");
                if (!File.Exists(metaPath))
                {
                    AppLog.Warn($"Orphan job without metadata: '{jobPath}'");
                    MoveToFailed(jobPath, null);
                    continue;
                }

                var metadata = JobMetadata.TryLoad(metaPath);
                if (metadata == null)
                {
                    MoveToFailed(jobPath, metaPath);
                    continue;
                }

                var jobInfo = await JobRenderService.TryInspectAsync(jobPath);
                if (jobInfo == null)
                {
                    AppLog.Warn($"Captured file is not a readable print job (PDF/XPS) (job {metadata.JobId}): '{jobPath}'");
                    MoveToFailed(jobPath, metaPath);
                    continue;
                }

                if (_exiting || _disposed)
                {
                    return;
                }

                _currentJob = new JobEntry
                {
                    JobPath = jobPath,
                    MetaPath = metaPath,
                    Metadata = metadata,
                    Job = jobInfo
                };
                ShowJobWindow(_currentJob, Math.Max(0, jobs.Length - 1));
                return;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Queue scan failed.", ex);
        }
        finally
        {
            _scanning = false;
        }
    }

    private void ShowJobWindow(JobEntry job, int remaining)
    {
        var window = new PrintJobWindow(job, remaining, _settings);
        _currentWindow = window;
        window.PrintRequested += OnPrintRequested;
        window.Closed += OnJobWindowClosed;
        window.Show();
        window.Activate();
        window.BringToForeground();
    }

    private async void OnPrintRequested(object? sender, PrintRequestedEventArgs e)
    {
        if (_printing || _currentJob == null || _currentWindow == null)
        {
            return;
        }

        _printing = true;
        var job = _currentJob;
        var window = _currentWindow;
        var printer = e.Printer;
        window.SetBusy(true, printer.Name);

        try
        {
            await JobRenderService.PrintAsync(
                job.JobPath, printer.Name, job.Metadata.SafeDocumentName, _settings.RenderDpi, job.Job.PrintOptions);

            _settings.LastPrinter = printer.Name;
            SettingsService.Save(_settings);
            var suffix = e.Automatic ? " (автопечать по таймеру)" : string.Empty;
            AppLog.Info($"Job {job.Metadata.JobId} ('{job.Metadata.SafeDocumentName}') -> '{printer.Name}'{suffix}.");
            window.MarkCompleted();
        }
        catch (Exception ex)
        {
            AppLog.Error($"Printing job {job.Metadata.JobId} to '{printer.Name}' failed.", ex);
            if (ReferenceEquals(_currentWindow, window))
            {
                window.SetBusy(false);
                window.ShowError("Не удалось отправить задание: " + DescribeError(ex));
            }
        }
        finally
        {
            _printing = false;
        }
    }

    private void OnJobWindowClosed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _currentWindow))
        {
            return;
        }

        var window = _currentWindow!;
        window.PrintRequested -= OnPrintRequested;
        window.Closed -= OnJobWindowClosed;
        _currentWindow = null;

        var job = _currentJob;
        _currentJob = null;
        if (job == null || _exiting)
        {
            // On application exit an unfinished job stays in the queue for the next start.
            return;
        }

        if (window.Completed)
        {
            AppLog.Info($"Job {job.Metadata.JobId} finished.");
        }
        else
        {
            AppLog.Info($"Job {job.Metadata.JobId} cancelled by user.");
        }

        TryRemoveJob(job);
    }

    private static string DescribeError(Exception exception)
    {
        var message = exception.Message;
        var inner = exception.InnerException;
        while (inner != null)
        {
            if (!string.IsNullOrWhiteSpace(inner.Message) &&
                !message.Contains(inner.Message, StringComparison.Ordinal))
            {
                message += " (" + inner.Message + ")";
            }
            inner = inner.InnerException;
        }
        return message;
    }

    private void RequestExit()
    {
        if (_exiting || _disposed)
        {
            return;
        }
        if (_printing)
        {
            _trayIcon?.ShowBalloonTip(
                2500, "VPrint Router",
                "Идёт отправка задания на печать. Дождитесь завершения.",
                WinForms.ToolTipIcon.Info);
            return;
        }

        _exiting = true;
        _timer?.Stop();
        try
        {
            _currentWindow?.Close();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not close job window on exit: {ex.Message}");
        }
        try
        {
            _settingsWindow?.Close();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not close settings window on exit: {ex.Message}");
        }
        ExitNow();
    }

    private void ExitNow()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _timer?.Stop();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        Application.Current?.Shutdown();
    }

    private void OpenQueueFolder()
    {
        try
        {
            Directory.CreateDirectory(_queueDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_queueDir}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not open queue folder: {ex.Message}");
        }
    }

    private void OpenLog()
    {
        try
        {
            if (File.Exists(AppLog.FilePath))
            {
                Process.Start(new ProcessStartInfo(AppLog.FilePath) { UseShellExecute = true });
            }
            else
            {
                var folder = Path.GetDirectoryName(AppLog.FilePath)!;
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not open log: {ex.Message}");
        }
    }

    private void MoveToFailed(string jobPath, string? metaPath)
    {
        try
        {
            var failedDir = Path.Combine(_queueDir, "Failed");
            Directory.CreateDirectory(failedDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            MoveOne(jobPath, Path.Combine(failedDir, stamp + "_" + Path.GetFileName(jobPath)));
            if (metaPath != null)
            {
                MoveOne(metaPath, Path.Combine(failedDir, stamp + "_" + Path.GetFileName(metaPath)));
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not move an invalid job to Failed.", ex);
            TryDeleteFile(jobPath, jobPath + ".done");
            if (metaPath != null)
            {
                TryDeleteFile(metaPath, metaPath + ".done");
            }
        }
    }

    private static void MoveOne(string source, string destination)
    {
        if (File.Exists(source))
        {
            File.Move(source, destination, true);
        }
    }

    private static void TryRemoveJob(JobEntry job)
    {
        TryDeleteFile(job.JobPath, job.JobPath + ".done");
        TryDeleteFile(job.MetaPath, job.MetaPath + ".done");
    }

    private static void TryDeleteFile(string path, string fallbackPath)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            return;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not delete '{path}': {ex.Message}");
        }

        try
        {
            if (File.Exists(path))
            {
                File.Move(path, fallbackPath, true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"Could not move '{path}' out of the way.", ex);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer?.Stop();
        _timer = null;

        try
        {
            _showSettingsWait?.Unregister(null);
        }
        catch
        {
            // Shutting down.
        }
        _showSettingsWait = null;
        _showSettingsEvent?.Dispose();
        _showSettingsEvent = null;

        if (_currentWindow != null)
        {
            try
            {
                _currentWindow.Closed -= OnJobWindowClosed;
                _currentWindow.Close();
            }
            catch
            {
                // Shutting down.
            }
            _currentWindow = null;
        }

        if (_settingsWindow != null)
        {
            try
            {
                _settingsWindow.SettingsChanged -= OnSettingsChanged;
                _settingsWindow.Closed -= OnSettingsWindowClosed;
                _settingsWindow.Close();
            }
            catch
            {
                // Shutting down.
            }
            _settingsWindow = null;
        }

        if (_themeWatcher != null)
        {
            try
            {
                _themeWatcher.RemoveHook(ThemeWatcherHook);
                _themeWatcher.Dispose();
            }
            catch
            {
                // Shutting down.
            }
            _themeWatcher = null;
        }

        if (_trayIcon != null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            catch
            {
                // Shutting down.
            }
            _trayIcon = null;
        }

        if (_mutex != null)
        {
            if (_ownsMutex)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch
                {
                    // Best effort.
                }
                _ownsMutex = false;
            }
            _mutex.Dispose();
            _mutex = null;
        }
    }
}
