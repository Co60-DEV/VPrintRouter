using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Navigation;
using System.Windows.Threading;
using VPrintRouter.Models;
using VPrintRouter.Services;
using VPrintRouter.Shared;

namespace VPrintRouter;

public sealed class PrintRequestedEventArgs : EventArgs
{
    public PrinterInfo Printer { get; }
    public bool Automatic { get; }
    public JobDuplexMode? DuplexOverride { get; }

    public PrintRequestedEventArgs(PrinterInfo printer, bool automatic, JobDuplexMode? duplexOverride = null)
    {
        Printer = printer;
        Automatic = automatic;
        DuplexOverride = duplexOverride;
    }
}

public partial class PrintJobWindow : Window
{
    private readonly JobEntry _job;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _autoPrintTimer;
    private readonly bool _previewMode;
    private List<PrinterInfo> _printers = new();
    private string? _defaultPrinterName;
    private int _autoPrintTotal;
    private int _autoPrintLeft;
    private bool _busy;
    private bool _completed;
    private bool _suppressSelection;
    private bool _initialSelectionDone;
    private bool _autoPrintDisabled;

    public bool Completed => _completed;
    public event EventHandler<PrintRequestedEventArgs>? PrintRequested;

    public PrintJobWindow(JobEntry job, int remaining, AppSettings settings)
        : this(job, remaining, settings, previewMode: false)
    {
    }

    /// <summary>Creates a non-printing demo of the chooser with the printers currently
    /// configured in the settings; used by the "Предпросмотр меню" button in settings.</summary>
    public static PrintJobWindow CreatePreview(AppSettings settings) =>
        new(CreatePreviewJob(), 0, settings, previewMode: true);

    private PrintJobWindow(JobEntry job, int remaining, AppSettings settings, bool previewMode)
    {
        _job = job;
        _settings = settings;
        _previewMode = previewMode;
        InitializeComponent();

        _autoPrintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoPrintTimer.Tick += AutoPrintTimer_Tick;

        DocumentNameText.Text = job.Metadata.SafeDocumentName;
        DocumentNameText.ToolTip = job.Metadata.SafeDocumentName;
        DuplexAsJobRadio.IsChecked = true;
        UpdateDocumentInfo();
        DeveloperVersionText.Text = ProductInfo.FullVersion;

        if (_previewMode)
        {
            Title = "VPrint Router — предпросмотр меню";
            HeaderSubtitleText.Text = "Демонстрация окна выбора принтера";
            ShortcutHintText.Text = "Предпросмотр · задание не отправляется на печать";
            QueueBadge.Visibility = Visibility.Visible;
            QueueBadgeText.Text = "Предпросмотр";
            CancelButton.Content = "Закрыть";
            PrintButton.ToolTip = "Предпросмотр: кнопка показывает, как выглядит печать; задание не отправляется";
        }
        else if (remaining > 0)
        {
            QueueBadge.Visibility = Visibility.Visible;
            QueueBadgeText.Text = $"В очереди ещё: {remaining}";
        }

        Loaded += OnLoaded;
        Closing += OnClosing;
        RefreshPrinters(preserveCountdown: false);
    }

    /// <summary>Sample job shown in the chooser preview (not a real queued job).</summary>
    private static JobEntry CreatePreviewJob()
    {
        var metadata = new JobMetadata
        {
            JobId = 0,
            DocumentName = "Пример задания.pdf",
            PrinterName = "Virtual Print Router",
            CreatedUtc = DateTimeOffset.Now
        };
        var options = new JobPrintOptions
        {
            PaperKeyword = "ISOA4",
            PaperName = "A4",
            PaperWidthMicrons = 210000,
            PaperHeightMicrons = 297000,
            Landscape = false,
            Duplex = JobDuplexMode.TwoSidedLongEdge,
            Copies = 2,
            OutputColor = "Grayscale"
        };
        return new JobEntry
        {
            JobPath = string.Empty,
            MetaPath = string.Empty,
            Metadata = metadata,
            Job = new JobInfo(3, 254 * 1024, options)
        };
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        var area = SystemParameters.WorkArea;
        MaxHeight = Math.Max(560, Math.Min(820, area.Height - 12));
        UpdateLayout();

        Left = area.Left + Math.Max(0, (area.Width - ActualWidth) / 2.0);
        Top = area.Top + Math.Max(0, (area.Height - ActualHeight) / 2.0);

        Dispatcher.BeginInvoke(new Action(BringToForeground), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Makes sure the modal chooser is visible and focused above all other windows.</summary>
    public void BringToForeground()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var foreground = NativeMethods.GetForegroundWindow();
            var foregroundThread = foreground != IntPtr.Zero
                ? NativeMethods.GetWindowThreadProcessId(foreground, out _)
                : 0;
            var currentThread = NativeMethods.GetCurrentThreadId();
            var attached = foregroundThread != 0 && foregroundThread != currentThread &&
                           NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);

            NativeMethods.ShowWindow(hwnd, NativeMethods.SwShow);
            NativeMethods.SetWindowPos(
                hwnd, NativeMethods.HwndTopmost, 0, 0, 0, 0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpShowWindow);
            NativeMethods.SetForegroundWindow(hwnd);
            NativeMethods.BringWindowToTop(hwnd);

            if (attached)
            {
                NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
            }

            Activate();
            Focus();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not bring job window to foreground: {ex.Message}");
        }
    }

    private PrinterInfo? FindPrinter(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        return _printers.FirstOrDefault(p =>
            string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Reloads the printer list. When no explicit selection is saved, the legacy
    /// ShowLocalPrinters filter is used and the default printer is always included so the
    /// countdown can auto-print to it. Once the user has chosen printers in settings, exactly
    /// those printers are shown in the configured top-to-bottom order.</summary>
    private void RefreshPrinters(bool preserveCountdown)
    {
        var selectedBefore = (PrinterList.SelectedItem as PrinterInfo)?.Name;
        var configuredDefault = _settings.DefaultPrinter;
        var systemDefault = PrinterEnumerator.GetSystemDefaultPrinter();

        List<PrinterInfo> items;
        var allPrintersHidden = false;
        try
        {
            if (_settings.VisiblePrinters == null)
            {
                var alwaysInclude = !string.IsNullOrWhiteSpace(configuredDefault) ? configuredDefault : systemDefault;
                items = PrinterEnumerator.GetPrinters(_settings.ShowLocalPrinters, alwaysInclude);
            }
            else
            {
                var all = PrinterEnumerator.GetPrinters(includeLocal: true);
                items = PrinterMenuService.ApplySelection(all, _settings.VisiblePrinters);
                allPrintersHidden = all.Count > 0 && items.Count == 0;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Printer enumeration failed.", ex);
            items = new List<PrinterInfo>();
        }

        PrinterNames.Apply(items, _settings);
        _printers = items;
        // Only the configured default printer is used for the countdown. If it is hidden
        // from the chooser, fall back to the Windows default only when no configured default
        // exists at all — otherwise the countdown must not run for an unselected printer.
        var preferredDefault = !string.IsNullOrWhiteSpace(configuredDefault) ? configuredDefault : systemDefault;
        _defaultPrinterName = FindPrinter(preferredDefault)?.Name;

        _suppressSelection = true;
        PrinterList.ItemsSource = null;
        PrinterList.ItemsSource = _printers;

        if (_printers.Count == 0)
        {
            PrinterList.Visibility = Visibility.Collapsed;
            EmptyPanel.Visibility = Visibility.Visible;

            if (allPrintersHidden)
            {
                EmptyTitleText.Text = "В меню не выбрано ни одного принтера";
                EmptyHintText.Text = "Откройте «Настройки…» в меню значка VPrint Router и отметьте принтеры, которые должны показываться в окне выбора.";
            }
            else
            {
                EmptyTitleText.Text = "Принтеры не найдены";
                EmptyHintText.Text = "Подключите принтер в Windows и нажмите «Обновить».";
            }
            PrinterList.SelectedItem = null;
            _suppressSelection = false;
            _initialSelectionDone = true;
            UpdateButtons();
            UpdateAutoPrintForSelection(false);
            return;
        }

        PrinterList.Visibility = Visibility.Visible;
        EmptyPanel.Visibility = Visibility.Collapsed;

        PrinterInfo? pick = null;
        if (preserveCountdown && selectedBefore != null)
        {
            pick = FindPrinter(selectedBefore);
        }
        if (pick == null && !_initialSelectionDone)
        {
            // The default printer is preselected; the countdown prints there unless the user
            // explicitly selects another printer.
            pick = FindPrinter(_defaultPrinterName) ?? FindPrinter(_settings.LastPrinter);
        }
        if (pick == null)
        {
            pick = FindPrinter(_defaultPrinterName) ?? FindPrinter(selectedBefore);
        }
        pick ??= _printers[0];

        PrinterList.SelectedItem = pick;
        _suppressSelection = false;
        _initialSelectionDone = true;
        PrinterList.ScrollIntoView(pick);

        UpdateButtons();
        UpdateAutoPrintForSelection(preserveCountdown);
    }

    private void UpdateButtons()
    {
        PrintButton.IsEnabled = !_busy && PrinterList.SelectedItem is PrinterInfo;
    }

    private void UpdateAutoPrintForSelection(bool preserveRunningCountdown)
    {
        if (_previewMode)
        {
            // Preview shows a static countdown panel (no timer, nothing is printed).
            UpdatePreviewCountdown();
            return;
        }

        if (_busy || _autoPrintDisabled || !_settings.AutoPrintEnabled || _defaultPrinterName == null)
        {
            StopCountdown();
            return;
        }

        var selected = PrinterList.SelectedItem as PrinterInfo;
        var defaultSelected = selected != null &&
                              string.Equals(selected.Name, _defaultPrinterName, StringComparison.OrdinalIgnoreCase);
        if (!defaultSelected)
        {
            // Another printer is selected: the user makes the choice explicitly.
            StopCountdown();
            return;
        }

        if (preserveRunningCountdown && _autoPrintTimer.IsEnabled)
        {
            UpdateCountdownVisuals();
            return;
        }

        StartCountdown();
    }

    /// <summary>Static countdown preview: shown for the default printer when auto-print is on,
    /// hidden when another printer is selected. No timer runs in preview mode.</summary>
    private void UpdatePreviewCountdown()
    {
        var selected = PrinterList.SelectedItem as PrinterInfo;
        var defaultSelected = selected != null && _defaultPrinterName != null &&
                              string.Equals(selected.Name, _defaultPrinterName, StringComparison.OrdinalIgnoreCase);
        if (!_settings.AutoPrintEnabled || !defaultSelected)
        {
            CountdownPanel.Visibility = Visibility.Collapsed;
            CountdownProgress.Value = 0;
            return;
        }

        var total = Math.Clamp(
            _settings.AutoPrintSeconds, AppSettings.MinAutoPrintSeconds, AppSettings.MaxAutoPrintSeconds);
        var defaultPrinter = FindPrinter(_defaultPrinterName!);
        var displayName = defaultPrinter?.DisplayName ?? PrinterNames.Resolve(_settings, _defaultPrinterName!);
        CountdownText.Text = $"Автопечать на «{displayName}»: выберите другой принтер, чтобы остановить";
        CountdownText.ToolTip = CountdownText.Text;
        CountdownSecondsText.Text = $"{total} с";
        CountdownProgress.Value = 1;
        CountdownPanel.Visibility = Visibility.Visible;
    }

    private void StartCountdown()
    {
        if (_previewMode)
        {
            UpdatePreviewCountdown();
            return;
        }
        if (_defaultPrinterName == null || !_settings.AutoPrintEnabled)
        {
            StopCountdown();
            return;
        }

        _autoPrintTotal = Math.Clamp(
            _settings.AutoPrintSeconds, AppSettings.MinAutoPrintSeconds, AppSettings.MaxAutoPrintSeconds);
        _autoPrintLeft = _autoPrintTotal;
        CountdownPanel.Visibility = Visibility.Visible;
        UpdateCountdownVisuals();
        _autoPrintTimer.Stop();
        _autoPrintTimer.Start();
    }

    private void StopCountdown()
    {
        _autoPrintTimer.Stop();
        CountdownPanel.Visibility = Visibility.Collapsed;
        CountdownProgress.Value = 0;
    }

    private void UpdateCountdownVisuals()
    {
        if (_defaultPrinterName == null)
        {
            return;
        }
        var defaultPrinter = FindPrinter(_defaultPrinterName);
        var displayName = defaultPrinter?.DisplayName ?? PrinterNames.Resolve(_settings, _defaultPrinterName);
        CountdownText.Text = $"Автопечать на «{displayName}»: выберите другой принтер, чтобы остановить";
        CountdownText.ToolTip = CountdownText.Text;
        CountdownSecondsText.Text = $"{_autoPrintLeft} с";
        CountdownProgress.Value = _autoPrintTotal > 0 ? (double)_autoPrintLeft / _autoPrintTotal : 0;
    }

    private void AutoPrintTimer_Tick(object? sender, EventArgs e)
    {
        if (_previewMode)
        {
            _autoPrintTimer.Stop();
            return;
        }
        if (_busy || _autoPrintDisabled || !_settings.AutoPrintEnabled)
        {
            StopCountdown();
            return;
        }

        _autoPrintLeft--;
        if (_autoPrintLeft > 0)
        {
            UpdateCountdownVisuals();
            return;
        }

        _autoPrintTimer.Stop();
        _autoPrintLeft = 0;
        UpdateCountdownVisuals();

        var selected = PrinterList.SelectedItem as PrinterInfo;
        if (selected != null && _defaultPrinterName != null &&
            string.Equals(selected.Name, _defaultPrinterName, StringComparison.OrdinalIgnoreCase))
        {
            var selectedLabel = selected.HasCustomDisplayName
                ? $"'{selected.Name}' (отображаемое имя '{selected.DisplayName}')"
                : $"'{selected.Name}'";
            AppLog.Info($"Auto-print timer elapsed; printing to default printer {selectedLabel}.");
            TriggerPrint(automatic: true);
        }
        else
        {
            StopCountdown();
        }
    }

    private void TriggerPrint(bool automatic = false)
    {
        if (_previewMode)
        {
            // Never raise PrintRequested from the demo: just remind that this is a preview.
            ShortcutHintText.Text = "Это предпросмотр — задание не отправляется на печать";
            return;
        }
        if (_busy)
        {
            return;
        }
        if (PrinterList.SelectedItem is PrinterInfo printer)
        {
            _autoPrintTimer.Stop();
            CountdownPanel.Visibility = Visibility.Collapsed;
            PrintRequested?.Invoke(this, new PrintRequestedEventArgs(printer, automatic, GetDuplexOverride()));
        }
    }

    /// <summary>Duplex mode chosen by the quick toggle; null means "as in the job".</summary>
    private JobDuplexMode? GetDuplexOverride()
    {
        if (DuplexOneSidedRadio.IsChecked == true)
        {
            return JobDuplexMode.OneSided;
        }
        if (DuplexLongEdgeRadio.IsChecked == true)
        {
            return JobDuplexMode.TwoSidedLongEdge;
        }
        return null;
    }

    private void DuplexMode_Checked(object sender, RoutedEventArgs e)
    {
        if (DocumentInfoText == null)
        {
            return;
        }
        UpdateDocumentInfo();
    }

    private void UpdateDocumentInfo()
    {
        var duplexOverride = GetDuplexOverride();
        var text = BuildDocumentInfo(_job, duplexOverride);
        DocumentInfoText.Text = text;
        DocumentInfoText.ToolTip = text;

        var jobDuplex = _job.Job.PrintOptions?.Duplex;
        DuplexAsJobRadio.ToolTip = jobDuplex.HasValue
            ? $"Использовать режим из задания: {JobPrintOptions.GetDuplexDisplayName(jobDuplex.Value)}."
            : "Использовать режим из задания (в задании он не указан — будет применён режим целевого принтера).";
    }

    /// <summary>Applies renamed display names from settings to the open printer list (tiles update in place).</summary>
    public void RefreshDisplayNames()
    {
        PrinterNames.Apply(_printers, _settings);
        if (CountdownPanel.Visibility == Visibility.Visible)
        {
            if (_previewMode)
            {
                UpdatePreviewCountdown();
            }
            else
            {
                UpdateCountdownVisuals();
            }
        }
        if (_busy && PrinterList.SelectedItem is PrinterInfo selected)
        {
            BusySubText.Text = selected.DisplayName;
        }
    }

    public void SetBusy(bool busy, string printerName = "")
    {
        _busy = busy;
        if (busy)
        {
            StopCountdown();
        }
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            BusySubText.Text = printerName;
            ErrorPanel.Visibility = Visibility.Collapsed;
        }

        RefreshButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        CloseButton.IsEnabled = !busy;
        PrinterList.IsEnabled = !busy;
        DuplexPanel.IsEnabled = !busy;
        UpdateButtons();
    }

    public void ShowError(string message)
    {
        // Do not retry the automatic countdown after a failure: the user can choose another
        // printer explicitly or cancel the job.
        _autoPrintDisabled = true;
        StopCountdown();
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    public void MarkCompleted()
    {
        _completed = true;
        _busy = false;
        _autoPrintTimer.Stop();
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _autoPrintTimer.Stop();
        if (_busy)
        {
            e.Cancel = true;
        }
    }

    private void PrintButton_Click(object sender, RoutedEventArgs e)
    {
        TriggerPrint(automatic: false);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            Close();
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            RefreshPrinters(preserveCountdown: true);
        }
    }

    private void PrinterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection)
        {
            return;
        }
        UpdateButtons();
        UpdateAutoPrintForSelection(preserveRunningCountdown: false);
    }

    private void PrinterList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_busy || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(PrinterList, e.OriginalSource as DependencyObject) is ListBoxItem item &&
            item.DataContext is PrinterInfo printer)
        {
            PrinterList.SelectedItem = printer;
            TriggerPrint(automatic: false);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // DragMove can throw if the mouse button was already released.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!_busy)
            {
                Close();
            }
        }
        else if (e.Key == Key.Enter)
        {
            if (!_busy && PrintButton.IsEnabled)
            {
                e.Handled = true;
                TriggerPrint(automatic: false);
            }
        }
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            if (!_busy)
            {
                RefreshPrinters(preserveCountdown: true);
            }
        }
    }

    private void DeveloperSite_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not open the developer website: {ex.Message}");
        }
        e.Handled = true;
    }

    private static string BuildDocumentInfo(JobEntry job, JobDuplexMode? duplexOverride = null)
    {
        var info = $"{FormatPages(job.Job.PageCount)}  ·  {job.Job.FileSizeText}";
        var options = job.Job.PrintOptions?.DescribeRu(duplexOverride);
        if (string.IsNullOrWhiteSpace(options) && duplexOverride.HasValue)
        {
            options = JobPrintOptions.GetDuplexDisplayName(duplexOverride.Value);
        }
        return string.IsNullOrWhiteSpace(options) ? info : $"{info}  ·  {options}";
    }

    private static string FormatPages(int pages)
    {
        var mod100 = pages % 100;
        var mod10 = pages % 10;
        var word = mod100 is >= 11 and <= 14
            ? "страниц"
            : mod10 switch
            {
                1 => "страница",
                2 or 3 or 4 => "страницы",
                _ => "страниц"
            };
        return $"{pages} {word}";
    }
}
