using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Navigation;
using System.Windows.Threading;
using VPrintRouter.Models;
using VPrintRouter.Services;
using VPrintRouter.Shared;

namespace VPrintRouter;

/// <summary>Settings window opened from the tray menu (or with --settings).
/// Every change is applied and saved immediately.</summary>
public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private List<PrinterInfo> _printers = new();
    private readonly ObservableCollection<PrinterInfo> _menuPrinters = new();
    private readonly ObservableCollection<PrinterInfo> _hiddenPrinters = new();
    private bool _loading = true;
    private bool _suppressSelection;
    private bool _suppressMenuEvents;

    // Drag-and-drop reordering of the selected-printer tiles.
    private readonly DispatcherTimer _dragScrollTimer;
    private Point _dragStartPoint;
    private PrinterInfo? _dragCandidate;
    private PrinterInfo? _draggedPrinter;
    private bool _dragOrderChanged;

    public event EventHandler? SettingsChanged;

    public SettingsWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();

        var workArea = SystemParameters.WorkArea;
        MaxHeight = Math.Max(560, workArea.Height - 16);
        MinHeight = Math.Min(620, MaxHeight);
        Height = Math.Min(900, MaxHeight);

        DeveloperVersionText.Text = ProductInfo.FullVersion;

        MenuPrintersList.ItemsSource = _menuPrinters;
        HiddenPrintersList.ItemsSource = _hiddenPrinters;
        DefaultPrinterList.ItemsSource = _menuPrinters;

        _dragScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _dragScrollTimer.Tick += DragScrollTimer_Tick;

        var seconds = Math.Clamp(
            settings.AutoPrintSeconds, AppSettings.MinAutoPrintSeconds, AppSettings.MaxAutoPrintSeconds);
        _settings.AutoPrintSeconds = seconds;
        SelectSeconds(seconds);
        AutoPrintEnabledCheckBox.IsChecked = settings.AutoPrintEnabled;
        TimeoutPanel.IsEnabled = settings.AutoPrintEnabled;

        var theme = ThemeManager.Normalize(settings.Theme);
        _settings.Theme = theme;
        ApplyThemeSelection(theme);

        InitializePaperControls();

        RefreshPrinters();
        UpdateTimeoutSummary();
        _loading = false;
    }

    private void InitializePaperControls()
    {
        PassThroughPrintSettingsCheckBox.IsChecked = _settings.PassThroughPrintSettings;
        PaperDefaultsPanel.IsEnabled = !_settings.PassThroughPrintSettings;

        PaperSizeCombo.ItemsSource = PrintSettingsCatalog.Papers;
        PaperSizeCombo.SelectedItem = PrintSettingsCatalog.GetPaper(_settings.PaperSize);

        var orientation = PrintSettingsCatalog.NormalizeOrientation(_settings.PaperOrientation);
        OrientationPortrait.IsChecked = orientation == PrintSettingsCatalog.Portrait;
        OrientationLandscape.IsChecked = orientation == PrintSettingsCatalog.Landscape;

        var duplex = PrintSettingsCatalog.NormalizeDuplex(_settings.DuplexMode);
        DuplexOneSided.IsChecked = duplex == PrintSettingsCatalog.OneSided;
        DuplexLongEdge.IsChecked = duplex == PrintSettingsCatalog.TwoSidedLongEdge;
        DuplexShortEdge.IsChecked = duplex == PrintSettingsCatalog.TwoSidedShortEdge;

        UpdatePaperSummary();
    }

    private void UpdatePaperSummary()
    {
        if (_settings.PassThroughPrintSettings)
        {
            PaperSettingsStatusText.Text = VirtualPrinterSettingsService.PassThroughMessage;
            return;
        }

        PaperSettingsStatusText.Text =
            "Сейчас: " + PrintSettingsCatalog.GetPaperDisplayName(_settings.PaperSize) +
            ", " + PrintSettingsCatalog.GetOrientationDisplayName(_settings.PaperOrientation).ToLowerInvariant() +
            ", " + PrintSettingsCatalog.GetDuplexDisplayName(_settings.DuplexMode).ToLowerInvariant() + ".";
    }

    private void PassThroughPrintSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        var enabled = PassThroughPrintSettingsCheckBox.IsChecked == true;
        if (_settings.PassThroughPrintSettings == enabled)
        {
            return;
        }

        _settings.PassThroughPrintSettings = enabled;
        PaperDefaultsPanel.IsEnabled = !enabled;
        AppLog.Info(enabled
            ? "Print settings pass-through enabled: virtual printer defaults are not changed; settings from the source job are forwarded."
            : "Print settings pass-through disabled: virtual printer defaults are applied again.");
        UpdatePaperSummary();
        SaveAndNotify();

        _paperApplyVersion++;
        if (!_paperApplyRunning)
        {
            _ = ApplyPaperSettingsLoopAsync();
        }
    }

    private void PaperSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _settings.PassThroughPrintSettings)
        {
            return;
        }

        var paper = PrintSettingsCatalog.GetPaper((PaperSizeCombo.SelectedItem as PaperDefinition)?.Key);
        var orientation = OrientationLandscape.IsChecked == true
            ? PrintSettingsCatalog.Landscape
            : PrintSettingsCatalog.Portrait;
        var duplex = DuplexShortEdge.IsChecked == true
            ? PrintSettingsCatalog.TwoSidedShortEdge
            : DuplexLongEdge.IsChecked == true
                ? PrintSettingsCatalog.TwoSidedLongEdge
                : PrintSettingsCatalog.OneSided;

        if (string.Equals(_settings.PaperSize, paper.Key, StringComparison.Ordinal) &&
            string.Equals(_settings.PaperOrientation, orientation, StringComparison.Ordinal) &&
            string.Equals(_settings.DuplexMode, duplex, StringComparison.Ordinal))
        {
            return;
        }

        _settings.PaperSize = paper.Key;
        _settings.PaperOrientation = orientation;
        _settings.DuplexMode = duplex;
        AppLog.Info($"Virtual printer defaults changed: paper={paper.Key}, orientation={orientation}, duplex={duplex}.");
        UpdatePaperSummary();
        SaveAndNotify();
        _paperApplyVersion++;
        if (!_paperApplyRunning)
        {
            _ = ApplyPaperSettingsLoopAsync();
        }
    }

    private bool _paperApplyRunning;
    private int _paperApplyVersion;

    /// <summary>Applies the latest paper defaults. Rapid changes are coalesced: while one
    /// apply is running, further clicks only bump the version and one more apply runs at the end.</summary>
    private async Task ApplyPaperSettingsLoopAsync()
    {
        _paperApplyRunning = true;
        try
        {
            while (true)
            {
                var version = _paperApplyVersion;
                PaperSettingsStatusText.Text = "Применение параметров к виртуальному принтеру…";
                VirtualPrinterApplyResult result;
                try
                {
                    result = await VirtualPrinterSettingsService.ApplyAsync(_settings);
                }
                catch (Exception ex)
                {
                    result = new VirtualPrinterApplyResult(VirtualPrinterApplyStatus.Failed, "Не удалось применить параметры: " + ex.Message);
                }

                if (version != _paperApplyVersion)
                {
                    continue;
                }

                PaperSettingsStatusText.Text = result.Message;
                if (result.Status == VirtualPrinterApplyStatus.Failed)
                {
                    AppLog.Warn("Virtual printer defaults: " + result.Message);
                }
                else
                {
                    AppLog.Info("Virtual printer defaults: " + result.Message);
                }
                break;
            }
        }
        finally
        {
            _paperApplyRunning = false;
        }
    }

    private void SelectSeconds(int seconds)
    {
        foreach (var radio in new[] { Timeout10, Timeout11, Timeout12, Timeout13, Timeout14, Timeout15 })
        {
            radio.IsChecked = int.TryParse(radio.Tag?.ToString(), out var value) && value == seconds;
        }
    }

    private void RefreshPrinters()
    {
        List<PrinterInfo> items;
        try
        {
            items = PrinterEnumerator.GetPrinters(includeLocal: true);
        }
        catch (Exception ex)
        {
            AppLog.Error("Printer enumeration failed in settings.", ex);
            items = new List<PrinterInfo>();
        }

        _printers = items;
        _suppressSelection = true;
        _suppressMenuEvents = true;

        // Build the visible/hidden printer lists from the saved selection. In legacy mode
        // (VisiblePrinters == null) this uses ShowLocalPrinters and keeps the default printer shown.
        var (shown, hidden) = PrinterMenuService.SplitForSettings(_printers, _settings);
        _menuPrinters.Clear();
        foreach (var printer in shown)
        {
            _menuPrinters.Add(printer);
        }
        _hiddenPrinters.Clear();
        foreach (var printer in hidden)
        {
            _hiddenPrinters.Add(printer);
        }

        // The default printer list mirrors the "shown in menu" printers. A saved default that is
        // currently hidden stays in settings (the summary warns about it) but is not listed.
        var pick = FindDefaultPrinter();
        var defaultChanged = false;
        if (pick == null)
        {
            var systemDefault = PrinterEnumerator.GetSystemDefaultPrinter();
            if (!string.IsNullOrWhiteSpace(systemDefault))
            {
                pick = _menuPrinters.FirstOrDefault(p =>
                    string.Equals(p.Name, systemDefault, StringComparison.OrdinalIgnoreCase));
            }
            pick ??= _menuPrinters.FirstOrDefault();
            if (pick != null)
            {
                defaultChanged = !string.Equals(_settings.DefaultPrinter, pick.Name, StringComparison.Ordinal);
                if (defaultChanged)
                {
                    _settings.DefaultPrinter = pick.Name;
                }
            }
        }

        var pickIsListed = pick != null && _menuPrinters.Contains(pick);
        DefaultPrinterList.SelectedItem = pickIsListed ? pick : null;
        UpdateMenuEmptyStates();
        _suppressSelection = false;
        _suppressMenuEvents = false;

        if (pickIsListed)
        {
            DefaultPrinterList.ScrollIntoView(pick);
        }
        if (defaultChanged)
        {
            SaveAndNotify();
        }

        UpdateSummary(pick);
        UpdateTimeoutSummary();
    }

    private PrinterInfo? FindDefaultPrinter()
    {
        var name = _settings.DefaultPrinter?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        return _printers.FirstOrDefault(p =>
            string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateSummary(PrinterInfo? pick)
    {
        if (pick == null)
        {
            DefaultSummaryText.Text = "Принтер по умолчанию не выбран — автопечать по таймеру недоступна.";
            DefaultSummaryText.ToolTip = DefaultSummaryText.Text;
            return;
        }

        var hidden = !_menuPrinters.Any(p => string.Equals(p.Name, pick.Name, StringComparison.OrdinalIgnoreCase));
        DefaultSummaryText.Text = $"По умолчанию: {pick.Name}  ·  {pick.KindLabel}  ·  {pick.StatusText}" +
                                  (hidden ? "  ·  скрыт в меню выбора" : string.Empty);
        DefaultSummaryText.ToolTip = DefaultSummaryText.Text;
    }

    private void UpdateMenuEmptyStates()
    {
        var hasAnyPrinters = _printers.Count > 0;

        // The default printer list only offers printers shown in the chooser menu.
        var hasDefaultChoices = _menuPrinters.Count > 0;
        DefaultPrinterList.Visibility = hasDefaultChoices ? Visibility.Visible : Visibility.Collapsed;
        NoPrintersPanel.Visibility = hasDefaultChoices ? Visibility.Collapsed : Visibility.Visible;
        if (!hasDefaultChoices)
        {
            if (hasAnyPrinters)
            {
                NoDefaultPrintersTitleText.Text = "Нет принтеров для выбора";
                NoDefaultPrintersHintText.Text = "Отметьте нужные принтеры в блоке «Показываются в меню» ниже, чтобы выбрать принтер по умолчанию.";
            }
            else
            {
                NoDefaultPrintersTitleText.Text = "Принтеры не найдены";
                NoDefaultPrintersHintText.Text = "Подключите принтер в Windows и нажмите «Обновить список».";
            }
        }

        if (_menuPrinters.Count == 0)
        {
            NoMenuPrintersPanel.Visibility = Visibility.Visible;
            MenuPrintersList.Visibility = Visibility.Collapsed;
            if (hasAnyPrinters)
            {
                NoMenuPrintersTitleText.Text = "Принтеры не выбраны";
                NoMenuPrintersHintText.Text = "Отметьте нужные принтеры в списке справа.";
            }
            else
            {
                NoMenuPrintersTitleText.Text = "Принтеры не найдены";
                NoMenuPrintersHintText.Text = "Подключите принтер в Windows и нажмите «Обновить список».";
            }
        }
        else
        {
            NoMenuPrintersPanel.Visibility = Visibility.Collapsed;
            MenuPrintersList.Visibility = Visibility.Visible;
        }

        if (_hiddenPrinters.Count == 0)
        {
            NoHiddenPrintersPanel.Visibility = Visibility.Visible;
            HiddenPrintersList.Visibility = Visibility.Collapsed;
            if (hasAnyPrinters)
            {
                NoHiddenPrintersText.Text = "Все принтеры показываются в меню";
                NoHiddenPrintersHintText.Text = "Снимите флажок слева, чтобы скрыть принтер из меню выбора.";
            }
            else
            {
                NoHiddenPrintersText.Text = "Принтеры не найдены";
                NoHiddenPrintersHintText.Text = "Подключите принтер в Windows и нажмите «Обновить список».";
            }
        }
        else
        {
            NoHiddenPrintersPanel.Visibility = Visibility.Collapsed;
            HiddenPrintersList.Visibility = Visibility.Visible;
        }
    }

    private void UpdateTimeoutSummary()
    {
        var defaultPick = FindDefaultPrinter();
        if (defaultPick == null)
        {
            TimeoutSummaryText.Text = _settings.AutoPrintEnabled
                ? "Принтер по умолчанию не выбран — автопечать по таймеру недоступна."
                : "Автопечать отключена. При открытии окна выбора задание уйдёт на выбранный принтер только после нажатия «Печатать».";
            return;
        }

        if (!_settings.AutoPrintEnabled)
        {
            TimeoutSummaryText.Text =
                "Автопечать отключена. При открытии окна выбора принтер по умолчанию будет выбран, но обратный отсчёт не запустится — задание уйдёт только после нажатия «Печатать».";
            return;
        }

        var hidden = !_menuPrinters.Any(p => string.Equals(p.Name, defaultPick.Name, StringComparison.OrdinalIgnoreCase));
        if (hidden)
        {
            TimeoutSummaryText.Text =
                $"Автопечать включена, но принтер по умолчанию «{defaultPick.Name}» скрыт в меню выбора — отсчёт не запустится. Отметьте его в списке «Показываются в меню» или выберите другой принтер по умолчанию.";
            return;
        }

        TimeoutSummaryText.Text =
            $"Сейчас: {_settings.AutoPrintSeconds} с. Отсчёт начинается при появлении окна выбора и останавливается, если выбрать другой принтер.";
    }

    private void SaveAndNotify()
    {
        SettingsService.Save(_settings);
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DefaultPrinterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _suppressSelection || _draggedPrinter != null)
        {
            return;
        }

        if (DefaultPrinterList.SelectedItem is PrinterInfo pick)
        {
            if (!string.Equals(_settings.DefaultPrinter, pick.Name, StringComparison.Ordinal))
            {
                _settings.DefaultPrinter = pick.Name;
                AppLog.Info($"Default printer set to '{pick.Name}'.");
            }
            UpdateSummary(pick);
            UpdateTimeoutSummary();
            SaveAndNotify();
        }
    }

    private void AutoPrintEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        _settings.AutoPrintEnabled = AutoPrintEnabledCheckBox.IsChecked == true;
        TimeoutPanel.IsEnabled = _settings.AutoPrintEnabled;
        AppLog.Info($"Auto-print countdown enabled set to {_settings.AutoPrintEnabled}.");
        UpdateTimeoutSummary();
        SaveAndNotify();
    }

    private void Timeout_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (sender is RadioButton radio && int.TryParse(radio.Tag?.ToString(), out var seconds))
        {
            seconds = Math.Clamp(seconds, AppSettings.MinAutoPrintSeconds, AppSettings.MaxAutoPrintSeconds);
            if (_settings.AutoPrintSeconds != seconds)
            {
                _settings.AutoPrintSeconds = seconds;
                AppLog.Info($"Auto-print timeout set to {seconds} s.");
            }
            UpdateTimeoutSummary();
            SaveAndNotify();
        }
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        var theme = ThemeManager.Normalize((sender as RadioButton)?.Tag?.ToString());
        if (!string.Equals(_settings.Theme, theme, StringComparison.Ordinal))
        {
            _settings.Theme = theme;
            ThemeManager.Apply(theme);
            AppLog.Info(theme == ThemeManager.System
                ? $"Theme changed to System (auto; Windows theme: {ThemeManager.EffectiveTheme})."
                : $"Theme changed to {theme}.");
        }
        SaveAndNotify();
    }

    private void ApplyThemeSelection(string theme)
    {
        ThemeDarkRadio.IsChecked = theme == ThemeManager.Dark;
        ThemeLightRadio.IsChecked = theme == ThemeManager.Light;
        ThemeSystemRadio.IsChecked = theme == ThemeManager.System;
    }

    /// <summary>Updates the theme cards after the theme was changed from the tray menu.</summary>
    public void RefreshThemeSelection()
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            ApplyThemeSelection(ThemeManager.Normalize(_settings.Theme));
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    // ------------------------------------------------------------------ menu printer selection

    private void MenuPrinterCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _suppressMenuEvents)
        {
            return;
        }

        if (sender is CheckBox { DataContext: PrinterInfo printer } check && check.IsChecked != true)
        {
            if (_menuPrinters.Remove(printer))
            {
                InsertHiddenSorted(printer);
                PersistMenuSelection($"Menu printer '{printer.Name}' hidden.");
            }
        }
    }

    private void HiddenPrinterCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _suppressMenuEvents)
        {
            return;
        }

        if (sender is CheckBox { DataContext: PrinterInfo printer } check && check.IsChecked == true)
        {
            if (_hiddenPrinters.Remove(printer))
            {
                _menuPrinters.Add(printer);
                PersistMenuSelection($"Menu printer '{printer.Name}' shown at the end of the menu.");
                MenuPrintersList.ScrollIntoView(printer);
            }
        }
    }

    private void InsertHiddenSorted(PrinterInfo printer)
    {
        var index = 0;
        while (index < _hiddenPrinters.Count && CompareDefaultOrder(_hiddenPrinters[index], printer) <= 0)
        {
            index++;
        }
        _hiddenPrinters.Insert(index, printer);
    }

    private static int CompareDefaultOrder(PrinterInfo left, PrinterInfo right)
    {
        var byOffline = left.IsOffline.CompareTo(right.IsOffline);
        return byOffline != 0
            ? byOffline
            : StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
    }

    private void PersistMenuSelection(string logMessage)
    {
        _settings.VisiblePrinters = _menuPrinters.Select(p => p.Name).ToList();
        AppLog.Info(logMessage + " Order: " + string.Join(", ", _settings.VisiblePrinters));
        UpdateMenuEmptyStates();
        SyncDefaultSelection();
        UpdateSummary(FindDefaultPrinter());
        UpdateTimeoutSummary();
        SaveAndNotify();
    }

    /// <summary>Keeps the default-printer list selection in sync with the saved default when
    /// printers are hidden or shown again: a hidden default is not listed and has no selection.</summary>
    private void SyncDefaultSelection()
    {
        var saved = FindDefaultPrinter();
        var selectable = saved != null && _menuPrinters.Contains(saved) ? saved : null;
        if (ReferenceEquals(DefaultPrinterList.SelectedItem, selectable))
        {
            return;
        }

        var wasSuppressed = _suppressSelection;
        _suppressSelection = true;
        try
        {
            DefaultPrinterList.SelectedItem = selectable;
        }
        finally
        {
            _suppressSelection = wasSuppressed;
        }
    }

    // ------------------------------------------------------------------ drag reorder

    private void MenuPrintersList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(MenuPrintersList);
        _dragCandidate = null;
        if (_loading || IsInsideInteractive(e.OriginalSource as DependencyObject))
        {
            return;
        }

        _dragCandidate = FindMenuPrinter(e.OriginalSource as DependencyObject);
    }

    private void MenuPrintersList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_loading || _draggedPrinter != null)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate == null)
        {
            _dragCandidate = null;
            return;
        }

        var position = e.GetPosition(MenuPrintersList);
        if (Math.Abs(position.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var printer = _dragCandidate;
        _dragCandidate = null;
        _draggedPrinter = printer;
        _dragOrderChanged = false;
        _dragScrollTimer.Start();
        try
        {
            var data = new DataObject(typeof(PrinterInfo), printer);
            DragDrop.DoDragDrop(MenuPrintersList, data, DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Printer tile drag failed: {ex.Message}");
        }
        finally
        {
            _dragScrollTimer.Stop();
            _draggedPrinter = null;
            if (_dragOrderChanged)
            {
                _settings.VisiblePrinters = _menuPrinters.Select(p => p.Name).ToList();
                AppLog.Info("Menu printer order changed: " + string.Join(", ", _settings.VisiblePrinters));
                SaveAndNotify();
            }
        }
    }

    private void MenuPrintersList_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedPrinter == null || !e.Data.GetDataPresent(typeof(PrinterInfo)))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        ReorderDraggedAt(e.GetPosition(MenuPrintersList), e.OriginalSource as DependencyObject);
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void MenuPrintersList_Drop(object sender, DragEventArgs e)
    {
        if (_draggedPrinter != null)
        {
            ReorderDraggedAt(e.GetPosition(MenuPrintersList), e.OriginalSource as DependencyObject);
            e.Effects = DragDropEffects.Move;
        }
        e.Handled = true;
    }

    private void DragScrollTimer_Tick(object? sender, EventArgs e)
    {
        if (_draggedPrinter == null)
        {
            _dragScrollTimer.Stop();
            return;
        }

        var position = Mouse.GetPosition(MenuPrintersList);
        if (position.Y < 0 || position.Y > MenuPrintersList.ActualHeight)
        {
            return;
        }

        var scroller = FindScrollViewer(MenuPrintersList);
        if (scroller == null)
        {
            return;
        }

        double delta = 0;
        if (position.Y < 22)
        {
            delta = -16;
        }
        else if (position.Y > MenuPrintersList.ActualHeight - 22)
        {
            delta = 16;
        }
        if (delta == 0)
        {
            return;
        }

        var before = scroller.VerticalOffset;
        scroller.ScrollToVerticalOffset(before + delta);
        if (Math.Abs(scroller.VerticalOffset - before) > 0.1)
        {
            var hit = VisualTreeHelper.HitTest(MenuPrintersList, position)?.VisualHit;
            ReorderDraggedAt(position, hit);
        }
    }

    private void ReorderDraggedAt(Point position, DependencyObject? source)
    {
        if (_draggedPrinter == null)
        {
            return;
        }

        var target = source != null ? FindMenuPrinter(source) : null;
        if (target == null)
        {
            var hit = VisualTreeHelper.HitTest(MenuPrintersList, position)?.VisualHit;
            target = FindMenuPrinter(hit);
        }
        if (target == null || ReferenceEquals(target, _draggedPrinter))
        {
            return;
        }

        var oldIndex = _menuPrinters.IndexOf(_draggedPrinter);
        var newIndex = _menuPrinters.IndexOf(target);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex)
        {
            return;
        }

        _menuPrinters.Move(oldIndex, newIndex);
        _dragOrderChanged = true;
    }

    private PrinterInfo? FindMenuPrinter(DependencyObject? source)
    {
        if (source == null)
        {
            return null;
        }
        return (ItemsControl.ContainerFromElement(MenuPrintersList, source) as ListBoxItem)?.DataContext
            as PrinterInfo;
    }

    private static bool IsInsideInteractive(DependencyObject? source)
    {
        for (var current = source; current != null; current = GetParent(current))
        {
            if (current is ButtonBase)
            {
                return true;
            }
        }
        return false;
    }

    private static DependencyObject? GetParent(DependencyObject? element)
    {
        if (element == null)
        {
            return null;
        }
        if (element is Visual or Visual3D)
        {
            return VisualTreeHelper.GetParent(element);
        }
        return LogicalTreeHelper.GetParent(element);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
        {
            return viewer;
        }
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found != null)
            {
                return found;
            }
        }
        return null;
    }

    private void RefreshPrinters_Click(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            RefreshPrinters();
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

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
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
            Close();
        }
    }
}
