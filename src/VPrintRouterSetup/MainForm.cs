using System.Reflection;

namespace VPrintRouterSetup;

/// <summary>Installer window: welcome page, progress page with journal and finish page.</summary>
public sealed class MainForm : Form
{
    private enum Page
    {
        Welcome,
        Progress,
        Finish
    }

    private readonly bool _startUninstall;
    private readonly GradientPanel _header = new();
    private readonly Panel _content = new();
    private readonly FooterPanel _footer = new();

    private readonly Panel _welcomePage = new();
    private readonly Panel _progressPage = new();
    private readonly Panel _finishPage = new();

    private readonly Label _headerTitle = new();
    private readonly Label _headerSubtitle = new();
    private readonly Label _headerRight = new();
    private readonly Label _installedNote = new();
    private readonly Label _statusLabel = new();
    private readonly AccentProgressBar _progressBar = new();
    private readonly TextBox _logBox = new();
    private readonly Label _finishIcon = new();
    private readonly Label _finishTitle = new();
    private readonly Label _finishText = new();
    private readonly CheckBox _launchCheck = new();
    private readonly TextBox _finishLog = new();

    private readonly RoundedButton _primaryButton = new();
    private readonly RoundedButton _secondaryButton = new();
    private readonly RoundedButton _closeButton = new();
    private readonly Label _footerHint = new();

    private Page _page = Page.Welcome;
    private bool _busy;
    private bool _uninstalling;
    private bool _installed;
    private bool _lastSuccess;
    private bool _lastUninstall;

    public MainForm(bool startUninstall)
    {
        _startUninstall = startUninstall;

        Text = startUninstall ? "Удаление VPrint Router" : "Установка VPrint Router";
        ClientSize = new Size(680, 520);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        DoubleBuffered = true;

        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico");
            if (stream != null)
            {
                Icon = new Icon(stream);
            }
        }
        catch
        {
            // The default icon is fine.
        }

        BuildHeader();
        BuildFooter();
        BuildPages();

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.White,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 96f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 68f));
        root.Controls.Add(_header, 0, 0);
        root.Controls.Add(_content, 0, 1);
        root.Controls.Add(_footer, 0, 2);
        Controls.Add(root);

        if (startUninstall)
        {
            _headerTitle.Text = "Удаление VPrint Router";
            _headerSubtitle.Text = "Удаление виртуального принтера и приложения";
            _footerHint.Text = "Идёт удаление VPrint Router…";
            ShowPage(Page.Progress);
        }
        else
        {
            RefreshWelcome();
            ShowPage(Page.Welcome);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        LayoutFooter();
        if (_startUninstall)
        {
            BeginInvoke(new Action(() => StartWork(uninstall: true)));
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason != CloseReason.WindowsShutDown)
        {
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        SetupLog.Write("Окно установщика закрыто (причина: " + e.CloseReason + ").");
        if (_lastSuccess && _lastUninstall)
        {
            InstallerEngine.ScheduleSelfCleanupIfNeeded();
        }
    }

    // ------------------------------------------------------------------ layout

    private void BuildHeader()
    {
        _header.Dock = DockStyle.Fill;
        _header.Margin = Padding.Empty;
        _header.StartColor = Color.FromArgb(67, 56, 202);
        _header.EndColor = Color.FromArgb(99, 102, 241);

        var iconBox = new PictureBox
        {
            Size = new Size(46, 46),
            Location = new Point(26, 25),
            BackColor = Color.Transparent,
            SizeMode = PictureBoxSizeMode.Zoom
        };
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico");
            if (stream != null)
            {
                using var icon = new Icon(stream, new Size(64, 64));
                iconBox.Image = icon.ToBitmap();
            }
        }
        catch
        {
            // The header still works without the icon.
        }

        _headerTitle.Text = "Установка VPrint Router";
        _headerTitle.Font = new Font("Segoe UI", 16.5f, FontStyle.Bold);
        _headerTitle.ForeColor = Color.White;
        _headerTitle.BackColor = Color.Transparent;
        _headerTitle.AutoSize = true;
        _headerTitle.Location = new Point(86, 21);
        _headerSubtitle.Text = "Виртуальный принтер с перенаправлением печати";
        _headerSubtitle.Font = new Font("Segoe UI", 9.5f);
        _headerSubtitle.ForeColor = Color.FromArgb(224, 231, 255);
        _headerSubtitle.BackColor = Color.Transparent;
        _headerSubtitle.AutoSize = true;
        _headerSubtitle.Location = new Point(88, 57);
        _headerRight.Text = "Версия " + SetupInfo.Version + " " + SetupInfo.Edition + "\nCobalt60 · www.co60.ru";
        _headerRight.Font = new Font("Segoe UI", 8.5f);
        _headerRight.ForeColor = Color.FromArgb(199, 210, 254);
        _headerRight.BackColor = Color.Transparent;
        _headerRight.AutoSize = true;
        _headerRight.TextAlign = ContentAlignment.MiddleRight;
        _headerRight.UseCompatibleTextRendering = false;
        _header.Resize += (_, _) =>
        {
            _headerRight.Location = new Point(
                Math.Max(88, _header.ClientSize.Width - 26 - _headerRight.Width),
                Math.Max(8, (_header.ClientSize.Height - _headerRight.Height) / 2));
        };

        _header.Controls.Add(iconBox);
        _header.Controls.Add(_headerTitle);
        _header.Controls.Add(_headerSubtitle);
        _header.Controls.Add(_headerRight);
    }

    private void BuildFooter()
    {
        _footer.Dock = DockStyle.Fill;
        _footer.Margin = Padding.Empty;
        _footer.BackColor = Color.FromArgb(248, 250, 252);
        _footer.LineColor = Color.FromArgb(226, 232, 240);

        _primaryButton.Size = new Size(160, 40);
        _primaryButton.Text = "Установить";
        _primaryButton.Click += PrimaryButton_Click;

        _closeButton.Size = new Size(110, 40);
        _closeButton.Text = "Закрыть";
        _closeButton.FillColor = Color.White;
        _closeButton.HoverColor = Color.FromArgb(241, 245, 249);
        _closeButton.PressedColor = Color.FromArgb(226, 232, 240);
        _closeButton.TextColor = Color.FromArgb(51, 65, 85);
        _closeButton.BorderColor = Color.FromArgb(203, 213, 225);
        _closeButton.BorderWidth = 1f;
        _closeButton.Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        _closeButton.Click += (_, _) => Close();

        _secondaryButton.Size = new Size(185, 40);
        _secondaryButton.Text = "Удалить программу";
        _secondaryButton.FillColor = Color.White;
        _secondaryButton.HoverColor = Color.FromArgb(254, 242, 242);
        _secondaryButton.PressedColor = Color.FromArgb(254, 226, 226);
        _secondaryButton.TextColor = Color.FromArgb(185, 28, 28);
        _secondaryButton.BorderColor = Color.FromArgb(252, 165, 165);
        _secondaryButton.BorderWidth = 1f;
        _secondaryButton.Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        _secondaryButton.Click += SecondaryButton_Click;

        _footerHint.AutoSize = true;
        _footerHint.Text = "Идёт установка VPrint Router…";
        _footerHint.ForeColor = Color.FromArgb(100, 116, 139);
        _footerHint.Font = new Font("Segoe UI", 9f);
        _footerHint.BackColor = Color.Transparent;
        _footerHint.Visible = false;

        _footer.Controls.Add(_primaryButton);
        _footer.Controls.Add(_closeButton);
        _footer.Controls.Add(_secondaryButton);
        _footer.Controls.Add(_footerHint);
        _footer.Resize += (_, _) => LayoutFooter();
    }

    private void LayoutFooter()
    {
        if (_footer.ClientSize.Width <= 0)
        {
            return;
        }
        var height = _footer.ClientSize.Height;
        _primaryButton.Location = new Point(
            _footer.ClientSize.Width - 26 - _primaryButton.Width, (height - _primaryButton.Height) / 2);
        _closeButton.Location = new Point(
            _primaryButton.Left - 10 - _closeButton.Width, (height - _closeButton.Height) / 2);
        _secondaryButton.Location = new Point(26, (height - _secondaryButton.Height) / 2);
        _footerHint.Location = new Point(26, (height - _footerHint.Height) / 2);
    }

    private void BuildPages()
    {
        _content.Dock = DockStyle.Fill;
        _content.Margin = Padding.Empty;
        _content.BackColor = Color.White;
        _content.Padding = new Padding(26, 20, 26, 14);

        BuildWelcomePage();
        BuildProgressPage();
        BuildFinishPage();

        _content.Controls.Add(_welcomePage);
        _content.Controls.Add(_progressPage);
        _content.Controls.Add(_finishPage);
    }

    private void BuildWelcomePage()
    {
        _welcomePage.Dock = DockStyle.Fill;
        _welcomePage.BackColor = Color.White;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = Color.White,
            Margin = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (var i = 0; i < 4; i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var title = new Label
        {
            Text = "Добро пожаловать!",
            Font = new Font("Segoe UI", 15.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        var description = new Label
        {
            Text = "Установщик установит виртуальный принтер «Virtual Print Router», монитор порта VPrintMon.dll и приложение VPrintRouter.exe в область уведомлений.\n\n" +
                   "После установки при печати на «Virtual Print Router» будет появляться окно выбора принтера: задание уйдёт на выбранный принтер или автоматически на принтер по умолчанию по истечении таймера.",
            Font = new Font("Segoe UI", 9.75f),
            ForeColor = Color.FromArgb(51, 65, 85),
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 12)
        };
        var info = new Label
        {
            Text = "•  Версия:  " + SetupInfo.Version + " " + SetupInfo.Edition + ", сборка " + SetupInfo.BuildDate + "\n" +
                   "•  Папка установки:  " + SetupInfo.InstallDir + "\n" +
                   "•  Виртуальный принтер:  «Virtual Print Router», порт VPRINTER:\n" +
                   "•  Автозапуск при входе в Windows и ярлык в меню «Пуск»\n" +
                   "•  Принтер по умолчанию, таймер автопечати и тема — в меню значка VPrint Router",
            Font = new Font("Segoe UI", 9.25f),
            ForeColor = Color.FromArgb(51, 65, 85),
            BackColor = Color.FromArgb(241, 245, 249),
            AutoSize = true,
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };
        _installedNote.Text = "VPrint Router уже установлен. Установка обновит программу и пересоздаст виртуальный принтер.";
        _installedNote.Font = new Font("Segoe UI", 9.25f);
        _installedNote.ForeColor = Color.FromArgb(180, 83, 9);
        _installedNote.AutoSize = true;
        _installedNote.Dock = DockStyle.Fill;
        _installedNote.Margin = new Padding(0, 2, 0, 0);
        _installedNote.Visible = false;

        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(description, 0, 1);
        layout.Controls.Add(info, 0, 2);
        layout.Controls.Add(_installedNote, 0, 3);
        _welcomePage.Controls.Add(layout);
    }

    private void BuildProgressPage()
    {
        _progressPage.Dock = DockStyle.Fill;
        _progressPage.BackColor = Color.White;
        _progressPage.Visible = false;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.White,
            Margin = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _statusLabel.Text = "Подготовка к установке…";
        _statusLabel.Font = new Font("Segoe UI", 11.5f, FontStyle.Bold);
        _statusLabel.ForeColor = Color.FromArgb(15, 23, 42);
        _statusLabel.AutoSize = true;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.Margin = new Padding(0, 0, 0, 10);

        _progressBar.Dock = DockStyle.Fill;
        _progressBar.Height = 12;
        _progressBar.Margin = new Padding(0, 0, 0, 12);

        ConfigureLogBox(_logBox);
        _logBox.Margin = Padding.Empty;

        layout.Controls.Add(_statusLabel, 0, 0);
        layout.Controls.Add(_progressBar, 0, 1);
        layout.Controls.Add(_logBox, 0, 2);
        _progressPage.Controls.Add(layout);
    }

    private void BuildFinishPage()
    {
        _finishPage.Dock = DockStyle.Fill;
        _finishPage.BackColor = Color.White;
        _finishPage.Visible = false;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Color.White,
            Margin = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var headerRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 8)
        };
        _finishIcon.Text = "\uE73E";
        _finishIcon.Font = new Font("Segoe MDL2 Assets", 20f);
        _finishIcon.ForeColor = Color.FromArgb(5, 150, 105);
        _finishIcon.AutoSize = true;
        _finishIcon.Margin = new Padding(0, 0, 10, 0);
        _finishTitle.Font = new Font("Segoe UI", 15.5f, FontStyle.Bold);
        _finishTitle.ForeColor = Color.FromArgb(15, 23, 42);
        _finishTitle.AutoSize = true;
        _finishTitle.Margin = new Padding(0, 5, 0, 0);
        headerRow.Controls.Add(_finishIcon);
        headerRow.Controls.Add(_finishTitle);

        _finishText.Font = new Font("Segoe UI", 9.75f);
        _finishText.ForeColor = Color.FromArgb(51, 65, 85);
        _finishText.AutoSize = true;
        _finishText.Dock = DockStyle.Fill;
        _finishText.Margin = new Padding(0, 0, 0, 10);

        _launchCheck.Text = "Запустить VPrint Router";
        _launchCheck.Font = new Font("Segoe UI", 9.75f);
        _launchCheck.ForeColor = Color.FromArgb(15, 23, 42);
        _launchCheck.BackColor = Color.White;
        _launchCheck.AutoSize = true;
        _launchCheck.Checked = true;
        _launchCheck.Margin = new Padding(0, 2, 0, 8);
        _launchCheck.Visible = false;

        ConfigureLogBox(_finishLog);
        _finishLog.Visible = false;
        _finishLog.Margin = Padding.Empty;

        layout.Controls.Add(headerRow, 0, 0);
        layout.Controls.Add(_finishText, 0, 1);
        layout.Controls.Add(_launchCheck, 0, 2);
        layout.Controls.Add(_finishLog, 0, 3);
        _finishPage.Controls.Add(layout);
    }

    private static void ConfigureLogBox(TextBox box)
    {
        box.Multiline = true;
        box.ReadOnly = true;
        box.ScrollBars = ScrollBars.Vertical;
        box.BackColor = Color.FromArgb(248, 250, 252);
        box.ForeColor = Color.FromArgb(51, 65, 85);
        box.BorderStyle = BorderStyle.FixedSingle;
        box.Font = new Font("Consolas", 8.75f);
        box.Dock = DockStyle.Fill;
        box.WordWrap = false;
        box.TabStop = false;
    }

    // ------------------------------------------------------------------ pages

    private void RefreshWelcome()
    {
        _installed = InstallerEngine.IsInstalled();
        _installedNote.Visible = _installed;
    }

    private void ShowPage(Page page)
    {
        _page = page;
        _welcomePage.Visible = page == Page.Welcome;
        _progressPage.Visible = page == Page.Progress;
        _finishPage.Visible = page == Page.Finish;

        _primaryButton.Visible = page != Page.Progress;
        _closeButton.Visible = page == Page.Welcome;
        _secondaryButton.Visible = page == Page.Welcome && _installed;
        _footerHint.Visible = page == Page.Progress;

        if (page == Page.Welcome)
        {
            _primaryButton.Text = "Установить";
            _primaryButton.Enabled = true;
            _closeButton.Text = "Закрыть";
            _closeButton.Enabled = true;
        }
        else if (page == Page.Finish)
        {
            _primaryButton.Text = "Готово";
            _primaryButton.Enabled = true;
        }

        LayoutFooter();
    }

    // ------------------------------------------------------------------ actions

    private void PrimaryButton_Click(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }
        if (_page == Page.Welcome)
        {
            StartWork(uninstall: false);
        }
        else if (_page == Page.Finish)
        {
            FinishDone();
        }
    }

    private void SecondaryButton_Click(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }
        var answer = MessageBox.Show(
            this,
            "Удалить VPrint Router, виртуальный принтер «Virtual Print Router» и монитор порта?\n\n" +
            "Очередь заданий, журналы и настройки пользователя также будут удалены.",
            "Удаление VPrint Router",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (answer == DialogResult.Yes)
        {
            StartWork(uninstall: true);
        }
    }

    private void FinishDone()
    {
        SetupLog.Write("Нажата кнопка «Готово».");
        if (_lastSuccess && !_lastUninstall && _launchCheck.Visible && _launchCheck.Checked)
        {
            try
            {
                InstallerEngine.LaunchApp();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "Не удалось запустить VPrint Router: " + ex.Message + "\nЗапустите его из меню «Пуск».",
                    "VPrint Router",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        Close();
    }

    private async void StartWork(bool uninstall)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _uninstalling = uninstall;
        SetupLog.Start();
        _logBox.Clear();
        _progressBar.Value = 0;
        _statusLabel.Text = uninstall ? "Подготовка к удалению…" : "Подготовка к установке…";
        _footerHint.Text = uninstall ? "Идёт удаление VPrint Router…" : "Идёт установка VPrint Router…";
        ShowPage(Page.Progress);

        var progress = new Progress<(int Percent, string Status)>(p =>
        {
            if (IsDisposed)
            {
                return;
            }
            _progressBar.Value = p.Percent;
            _statusLabel.Text = p.Status;
        });

        Exception? error = null;
        try
        {
            await Task.Run(() =>
            {
                var engine = new InstallerEngine(
                    (percent, status) =>
                    {
                        SetupLog.Write(status);
                        ((IProgress<(int Percent, string Status)>)progress).Report((percent, status));
                    },
                    line =>
                    {
                        SetupLog.Write(line);
                        AppendLogSafe(line);
                    });
                if (uninstall)
                {
                    engine.Uninstall();
                }
                else
                {
                    engine.Install();
                }
            });
        }
        catch (Exception ex)
        {
            error = ex;
            SetupLog.Write("ОШИБКА: " + ex.Message);
        }

        _busy = false;
        if (IsDisposed)
        {
            return;
        }
        if (error == null)
        {
            _progressBar.Value = 100;
        }
        ShowFinish(uninstall, error);
    }

    private void ShowFinish(bool uninstall, Exception? error)
    {
        _lastSuccess = error == null;
        _lastUninstall = uninstall;
        if (error == null)
        {
            _finishIcon.Text = "\uE73E";
            _finishIcon.ForeColor = Color.FromArgb(5, 150, 105);
            _finishTitle.Text = uninstall ? "VPrint Router удалён" : "VPrint Router установлен";
            _finishText.Text = uninstall
                ? "Программа, виртуальный принтер «Virtual Print Router» и монитор порта удалены. Настройки пользователя и очередь заданий очищены."
                : "Программа установлена в " + SetupInfo.InstallDir + ".\n" +
                  "Виртуальный принтер «Virtual Print Router» готов к работе. Принтер по умолчанию, таймер автопечати и тему можно настроить в меню значка VPrint Router в области уведомлений.";
            _launchCheck.Visible = !uninstall;
            _launchCheck.Checked = !uninstall;
            _finishLog.Visible = false;
        }
        else
        {
            _finishIcon.Text = "\uE711";
            _finishIcon.ForeColor = Color.FromArgb(220, 38, 38);
            _finishTitle.Text = uninstall ? "Не удалось удалить VPrint Router" : "Не удалось установить VPrint Router";
            _finishText.Text = error.Message + "\n\nПодробности — в журнале установки ниже.";
            _launchCheck.Visible = false;
            _finishLog.Visible = true;
            _finishLog.Text = _logBox.Text;
        }
        ShowPage(Page.Finish);
    }

    private void AppendLogSafe(string line)
    {
        if (IsDisposed)
        {
            return;
        }
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action<string>(AppendLog), line);
            }
            catch
            {
                // The window is closing.
            }
            return;
        }
        AppendLog(line);
    }

    private void AppendLog(string line)
    {
        if (IsDisposed)
        {
            return;
        }
        _logBox.AppendText(line + Environment.NewLine);
    }
}
