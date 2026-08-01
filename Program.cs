using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopAltTab;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\DesktopAltTab_1_0_Stable";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
            return;

        AppLog.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => AppLog.Error("Unhandled UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("Unhandled application exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };

        try
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new AltTabAppContext());
        }
        catch (Exception ex)
        {
            AppLog.Error("Fatal startup/runtime exception", ex);
            MessageBox.Show(
                @"DesktopAltTab could not start. Details were written to the log file in %LocalAppData%\DesktopAltTab.",
                "DesktopAltTab",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }
}

internal sealed class AltTabAppContext : ApplicationContext
{
    private readonly SwitcherForm _switcher = new();
    private readonly LowLevelKeyboardHook _hook = new();
    private readonly NotifyIcon _tray;
    private readonly Icon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _exitItem;
    private AppSettings _settings;
    private SettingsForm? _settingsForm;
    private bool _altDown;
    private bool _disposed;
    private readonly System.Windows.Forms.Timer _settingsSaveTimer = new() { Interval = 700 };

    public AltTabAppContext()
    {
        _settings = AppSettingsStore.Load();
        _switcher.ApplySettings(_settings);
        _trayIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? IconFactory.CreateTrayIcon();

        _trayMenu = new ContextMenuStrip();
        _trayMenu.Opening += (_, _) => ApplyTrayMenuTheme();
        ApplyTrayMenuTheme();

        _settingsItem = new ToolStripMenuItem();
        _settingsItem.Click += (_, _) => ShowSettings();

        _startupItem = new ToolStripMenuItem
        {
            CheckOnClick = true,
            Checked = AutostartManager.IsEnabled()
        };

        _startupItem.CheckedChanged += (_, _) =>
        {
            if (_startupItem.Checked)
                AutostartManager.Enable();
            else
                AutostartManager.Disable();
        };

        _exitItem = new ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitThread();

        _trayMenu.Items.Add(_settingsItem);
        _trayMenu.Items.Add(_startupItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_exitItem);
        ApplyLanguage();

        _tray = new NotifyIcon
        {
            Visible = true,
            Text = "DesktopAltTab 2.1.0 Final",
            Icon = _trayIcon,
            ContextMenuStrip = _trayMenu
        };

        _settingsSaveTimer.Tick += (_, _) =>
        {
            _settingsSaveTimer.Stop();
            AppSettingsStore.Save(_settings);
        };

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _hook.KeyEvent += OnKeyEvent;
        _hook.Start();

        // Тяжёлое получение чистого рабочего стола выполняем заранее,
        // чтобы первое открытие Alt+Tab не подвисало.
        _switcher.PreloadDesktopPreview();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => QueueEnvironmentRefresh();

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            QueueEnvironmentRefresh();
            ApplyTrayMenuTheme();
        }
    }


    private void ShowSettings()
    {
        if (_settingsForm is not null && !_settingsForm.IsDisposed)
        {
            _settingsForm.RestoreAndActivate();
            return;
        }

        _settingsForm = new SettingsForm(_settings, updated =>
        {
            _settings = updated.Normalize();
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Start();
            _switcher.ApplySettings(_settings);
            ApplyLanguage();
        });
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
        _settingsForm.RestoreAndActivate();
    }

    private void ApplyLanguage()
    {
        bool english = string.Equals(_settings.Language, "en", StringComparison.OrdinalIgnoreCase);
        _settingsItem.Text = english ? "Settings…" : "Налаштування…";
        _startupItem.Text = english ? "Start with Windows" : "Запускати разом із Windows";
        _exitItem.Text = english ? "Exit" : "Вихід";
    }

    private void ApplyTrayMenuTheme()
    {
        if (_disposed)
            return;

        void Apply()
        {
            bool dark = WindowsTheme.IsDarkAppTheme();
            _trayMenu.Renderer = new TrayMenuRenderer(dark);
            _trayMenu.BackColor = dark ? Color.FromArgb(32, 32, 32) : Color.White;
            _trayMenu.ForeColor = dark ? Color.White : Color.FromArgb(24, 24, 24);

            foreach (ToolStripItem item in _trayMenu.Items)
            {
                item.BackColor = _trayMenu.BackColor;
                item.ForeColor = _trayMenu.ForeColor;
            }

            _trayMenu.Invalidate();
        }

        try
        {
            if (_trayMenu.IsHandleCreated && _trayMenu.InvokeRequired)
                _trayMenu.BeginInvoke((Action)Apply);
            else
                Apply();
        }
        catch (InvalidOperationException)
        {
            // Application is shutting down.
        }
    }

    private void QueueEnvironmentRefresh()
    {
        if (_disposed || _switcher.IsDisposed)
            return;

        try
        {
            if (_switcher.IsHandleCreated)
                _switcher.BeginInvoke(new Action(_switcher.RefreshEnvironment));
        }
        catch (InvalidOperationException)
        {
            // Application is shutting down.
        }
    }

    private bool OnKeyEvent(int vkCode, bool keyDown, bool injected)
    {
        try
        {
            if (injected)
                return false;

        // Let Windows create its normal Print Screen image so the DWM thumbnails
        // and transparent DesktopAltTab overlay are captured exactly as displayed.
        // After Windows updates the clipboard, crop that image to the monitor that
        // contains DesktopAltTab. Do not swallow VK_SNAPSHOT.
        if (_switcher.Visible && vkCode == Native.VK_SNAPSHOT)
        {
            if (keyDown)
                _switcher.CropNextPrintScreenToCurrentMonitor();

            return false;
        }

        if (vkCode is Native.VK_LMENU or Native.VK_RMENU)
        {
            _altDown = keyDown;

            if (!keyDown && _switcher.Visible)
                _switcher.CommitSelection();

            return _switcher.Visible;
        }

        if (_altDown && keyDown && vkCode == Native.VK_TAB)
        {
            bool backwards = (Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0;

            if (!_switcher.Visible)
            {
                _switcher.Open();
                if (backwards)
                    _switcher.SelectLast();

                return true;
            }

            _switcher.MoveSelection(backwards ? -1 : 1);
            return true;
        }

        if (_switcher.Visible && keyDown)
        {
            switch (vkCode)
            {
                case Native.VK_ESCAPE:
                    _switcher.Cancel();
                    return true;
                case Native.VK_LEFT:
                    _switcher.MoveSelection(-1);
                    return true;
                case Native.VK_RIGHT:
                    _switcher.MoveSelection(1);
                    return true;
                case Native.VK_UP:
                    _switcher.MoveSelectionByRow(-1);
                    return true;
                case Native.VK_DOWN:
                    _switcher.MoveSelectionByRow(1);
                    return true;
                case Native.VK_RETURN:
                    _switcher.CommitSelection();
                    return true;
            }
        }

            return _switcher.Visible && _altDown;
        }
        catch (Exception ex)
        {
            AppLog.Error("Keyboard event handling failed", ex);
            return false;
        }
    }

    protected override void ExitThreadCore()
    {
        if (!_disposed)
        {
            _disposed = true;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _hook.KeyEvent -= OnKeyEvent;
            _settingsSaveTimer.Stop();
            AppSettingsStore.Save(_settings);
            _settingsSaveTimer.Dispose();
            _hook.Dispose();
            _switcher.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _trayMenu.Dispose();
            _trayIcon.Dispose();
        }

        base.ExitThreadCore();
    }
}

internal sealed class SwitcherForm : Form
{
    private readonly List<WindowItem> _items = [];
    private readonly List<nint> _thumbnails = [];
    private readonly List<Rectangle> _cardRects = [];
    private readonly List<Size> _sourceSizes = [];
    private readonly List<Rectangle> _closeRects = [];
    private readonly List<List<int>> _layoutRows = [];
    private readonly List<float> _titleMeasuredWidths = [];

    private Font _titleFont = new("Segoe UI Semibold", 12.8f, FontStyle.Regular);
    private Font _desktopFont = new("Segoe UI Semibold", 13.5f, FontStyle.Bold);
    private readonly System.Windows.Forms.Timer _fadeTimer = new() { Interval = 15 };
    private readonly System.Windows.Forms.Timer _selectionTimer = new() { Interval = 8 };
    private readonly System.Windows.Forms.Timer _windowRefreshTimer = new() { Interval = 220 };
    private readonly System.Windows.Forms.Timer _mousePollTimer = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer _marqueeTimer = new() { Interval = 16 };
    private readonly CardBackgroundForm _backgroundForm = new();
    private readonly Stopwatch _fadeWatch = new();
    private readonly Stopwatch _selectionWatch = new();
    private readonly Stopwatch _marqueeWatch = new();
    private readonly object _previewCacheLock = new();

    private int _selected;
    private int _selectionFrom;
    private int _selectionTo;
    private float _selectionProgress = 1f;
    private int _rows = 1;
    private int _columns = 1;
    private int _gap = 10;
    private Bitmap? _desktopPreview;
    private Bitmap? _preloadedDesktopPreview;
    private DateTime _desktopPreviewUpdatedUtc = DateTime.MinValue;
    private bool _desktopPreviewLoading;
    private bool _syncingWindows;
    private bool _disposed;
    private int _hoveredCloseIndex = -1;
    private Point _lastCursorPosition;
    private bool _pointerMode;
    private bool _marqueeActive;
    private bool _printScreenCropPending;
    private AppSettings _settings = AppSettings.Default;

    public SwitcherForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = Color.Fuchsia;
        TransparencyKey = Color.Fuchsia;
        Opacity = 1.0;

        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);

        MouseMove += OnMouseMove;
        MouseDown += OnMouseDown;
        MouseLeave += OnMouseLeave;

        _backgroundForm.PointerMoved += ProcessPointer;
        _backgroundForm.PointerPressed += ProcessMouseDown;

        _fadeTimer.Tick += (_, _) =>
        {
            double target = Math.Max(0.01, _settings.BackgroundOpacityPercent / 100.0);
            if (!_settings.AnimationsEnabled)
            {
                _backgroundForm.Opacity = target;
                _fadeTimer.Stop();
                _fadeWatch.Stop();
                return;
            }
            double durationMs = GetAnimationDuration(isSelection: false);
            double t = Math.Clamp(_fadeWatch.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            double eased = EaseAnimation(t);
            _backgroundForm.Opacity = 0.08 + eased * Math.Max(0.0, target - 0.08);

            if (t >= 1.0)
            {
                _backgroundForm.Opacity = target;
                _fadeTimer.Stop();
                _fadeWatch.Stop();
            }
        };

        _selectionTimer.Tick += (_, _) =>
        {
            if (!_settings.AnimationsEnabled)
            {
                _selectionProgress = 1f;
                _backgroundForm.SetSelectedIndex(_selectionTo, _selectionFrom, 1f);
                _selectionTimer.Stop();
                _selectionWatch.Stop();
                return;
            }
            double durationMs = GetAnimationDuration(isSelection: true);
            double t = Math.Clamp(_selectionWatch.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            _selectionProgress = (float)EaseAnimation(t);
            // Подсветка рисуется только в фоновом окне. Не перерисовываем
            // поверх него текст и DWM-превью на каждом кадре анимации — это
            // заметно уменьшает задержку при быстром движении мыши.
            _backgroundForm.SetSelectedIndex(_selectionTo, _selectionFrom, _selectionProgress);

            if (t >= 1.0)
            {
                _selectionProgress = 1f;
                _selectionTimer.Stop();
                _selectionWatch.Stop();
            }
        };

        _windowRefreshTimer.Tick += (_, _) => SyncOpenWindows();
        _mousePollTimer.Tick += (_, _) => PollMouse();
        _marqueeTimer.Tick += (_, _) =>
        {
            if (!Visible || !_marqueeActive)
                return;

            int count = Math.Min(Math.Min(_items.Count, _cardRects.Count), _titleMeasuredWidths.Count);
            for (int i = 0; i < count; i++)
            {
                WindowItem item = _items[i];
                Rectangle card = _cardRects[i];
                int titleWidth = Math.Max(1, card.Width - (item.IsDesktop ? 32 : 62) - _settings.InnerPadding * 2);
                if (_titleMeasuredWidths[i] <= titleWidth)
                    continue;

                // Invalidate the whole card, not only the title strip. With large inner
                // padding the old clipped pixels could remain and make the marquee look split.
                Invalidate(card, false);
            }
        };
    }

    public void CropNextPrintScreenToCurrentMonitor()
    {
        if (!Visible || IsDisposed || _printScreenCropPending)
            return;

        _printScreenCropPending = true;
        uint sequenceBefore = Native.GetClipboardSequenceNumber();
        Rectangle monitorBounds = Screen.FromRectangle(Bounds).Bounds;
        Rectangle virtualBounds = SystemInformation.VirtualScreen;

        try
        {
            BeginInvoke(new Action(() =>
            {
                int attempts = 0;
                var timer = new System.Windows.Forms.Timer { Interval = 35 };

                timer.Tick += (_, _) =>
                {
                    attempts++;
                    try
                    {
                        if (Native.GetClipboardSequenceNumber() == sequenceBefore || !Clipboard.ContainsImage())
                        {
                            if (attempts < 24)
                                return;

                            timer.Stop();
                            timer.Dispose();
                            _printScreenCropPending = false;
                            return;
                        }

                        using Image? captured = Clipboard.GetImage();
                        if (captured is null)
                            return;

                        if (captured.Width == virtualBounds.Width && captured.Height == virtualBounds.Height)
                        {
                            Rectangle source = new(
                                monitorBounds.Left - virtualBounds.Left,
                                monitorBounds.Top - virtualBounds.Top,
                                monitorBounds.Width,
                                monitorBounds.Height);

                            source.Intersect(new Rectangle(0, 0, captured.Width, captured.Height));
                            if (source.Width > 0 && source.Height > 0)
                            {
                                using var cropped = new Bitmap(
                                    source.Width,
                                    source.Height,
                                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);

                                using (Graphics graphics = Graphics.FromImage(cropped))
                                {
                                    graphics.DrawImage(
                                        captured,
                                        new Rectangle(0, 0, cropped.Width, cropped.Height),
                                        source,
                                        GraphicsUnit.Pixel);
                                }

                                Clipboard.SetDataObject(cropped, true);
                                AppLog.Write("Print Screen cropped to the DesktopAltTab monitor.");
                            }
                        }

                        timer.Stop();
                        timer.Dispose();
                        _printScreenCropPending = false;
                    }
                    catch (ExternalException)
                    {
                        if (attempts < 24)
                            return;

                        timer.Stop();
                        timer.Dispose();
                        _printScreenCropPending = false;
                    }
                    catch (Exception ex)
                    {
                        timer.Stop();
                        timer.Dispose();
                        _printScreenCropPending = false;
                        AppLog.Error("Could not crop Print Screen to current monitor", ex);
                    }
                };

                timer.Start();
            }));
        }
        catch (InvalidOperationException)
        {
            _printScreenCropPending = false;
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings.Normalize();
        _titleFont.Dispose();
        _desktopFont.Dispose();
        float textScale = _settings.TextScalePercent / 100f;
        _titleFont = new Font("Segoe UI Semibold", 12.8f * textScale, FontStyle.Regular);
        _desktopFont = new Font("Segoe UI Semibold", 13.5f * textScale, FontStyle.Bold);
        _backgroundForm.ApplyVisualSettings(_settings);
        _backgroundForm.SetTargetOpacity(_settings.BackgroundOpacityPercent / 100.0);
        ApplyFrameRateLimit();
        if (!_settings.MarqueeEnabled)
        {
            _marqueeTimer.Stop();
            _marqueeWatch.Reset();
        }

        if (Visible)
        {
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            CalculateAdaptiveLayout(area);
            Bounds = new Rectangle(
                area.Left + (area.Width - Width) / 2,
                area.Top + (area.Height - Height) / 2,
                Width,
                Height);
            SetRoundedRegion();
            _backgroundForm.UpdateLayout(Bounds, _cardRects, _selected);
            UnregisterThumbnails();
            RegisterThumbnails();
            UpdateMarqueeState();
            Invalidate();
        }
    }

    private void ApplyFrameRateLimit()
    {
        int interval = _settings.FpsLimit switch
        {
            30 => 33,
            60 => 16,
            120 => 8,
            _ => 8
        };

        _selectionTimer.Interval = interval;
        _marqueeTimer.Interval = interval;
        _fadeTimer.Interval = Math.Max(8, interval);
    }

    private double GetAnimationDuration(bool isSelection)
    {
        if (!_settings.AnimationsEnabled || _settings.AnimationStyle == "None") return 1.0;
        return _settings.AnimationStyle switch
        {
            "Fast" => isSelection ? 38.0 : 70.0,
            "Smooth" => isSelection ? 78.0 : 135.0,
            "Soft" => isSelection ? 105.0 : 170.0,
            _ => isSelection ? 52.0 : 105.0
        };
    }

    private double EaseAnimation(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return _settings.AnimationStyle switch
        {
            "Fast" => 1.0 - Math.Pow(1.0 - t, 2.0),
            "Soft" => t * t * (3.0 - 2.0 * t),
            "Smooth" => 1.0 - Math.Pow(1.0 - t, 4.0),
            _ => 1.0 - Math.Pow(1.0 - t, 3.0)
        };
    }

    public void PreloadDesktopPreview()
    {
        lock (_previewCacheLock)
        {
            if (_desktopPreviewLoading)
                return;

            _desktopPreviewLoading = true;
        }

        _ = Task.Run(() =>
        {
            Bitmap? captured = null;
            try
            {
                captured = DesktopCapture.CaptureCleanDesktop();
            }
            catch (Exception ex)
            {
                AppLog.Error("Desktop preview preload failed", ex);
            }

            lock (_previewCacheLock)
            {
                if (_disposed)
                {
                    captured?.Dispose();
                }
                else
                {
                    _preloadedDesktopPreview?.Dispose();
                    _preloadedDesktopPreview = captured;
                    _desktopPreviewUpdatedUtc = DateTime.UtcNow;
                }

                _desktopPreviewLoading = false;
            }
        });
    }

    private void AdoptPreloadedDesktopPreview()
    {
        lock (_previewCacheLock)
        {
            if (_preloadedDesktopPreview is null)
                return;

            _desktopPreview?.Dispose();
            _desktopPreview = _preloadedDesktopPreview;
            _preloadedDesktopPreview = null;
        }
    }

    public void RefreshEnvironment()
    {
        if (_disposed)
            return;

        if (Visible)
            Cancel();

        lock (_previewCacheLock)
        {
            _desktopPreview?.Dispose();
            _desktopPreview = null;
            _preloadedDesktopPreview?.Dispose();
            _preloadedDesktopPreview = null;
            _desktopPreviewUpdatedUtc = DateTime.MinValue;
        }

        PreloadDesktopPreview();
    }

    public void Open()
    {
        if (_disposed)
            return;
        UnregisterThumbnails();
        DisposeItems();

        _items.Clear();
        _cardRects.Clear();
        _sourceSizes.Clear();
        _closeRects.Clear();

        AdoptPreloadedDesktopPreview();

        // Не захватываем рабочий стол при каждом нажатии Alt+Tab: PrintWindow
        // у Wallpaper Engine и WorkerW иногда занимает десятки миллисекунд.
        // Используем подготовленный кадр и обновляем его в фоне не чаще раза в 30 секунд.
        if (_desktopPreview is null)
            _desktopPreview = DesktopCapture.LoadFastDesktopPreview();

        if (DateTime.UtcNow - _desktopPreviewUpdatedUtc > TimeSpan.FromSeconds(30))
            PreloadDesktopPreview();

        _items.Add(WindowItem.Desktop());
        _sourceSizes.Add(Screen.PrimaryScreen!.Bounds.Size);

        foreach (nint hwnd in WindowEnumerator.GetAltTabWindows())
        {
            _items.Add(WindowItem.FromWindow(hwnd));
            _sourceSizes.Add(WindowEnumerator.GetSourceSize(hwnd));
        }

        _selected = 0;
        _selectionFrom = 0;
        _selectionTo = 0;
        _selectionProgress = 1f;
        _pointerMode = false;
        _lastCursorPosition = Cursor.Position;
        _marqueeWatch.Restart();

        Rectangle area = Screen.PrimaryScreen!.WorkingArea;
        CalculateAdaptiveLayout(area);

        Bounds = new Rectangle(
            area.Left + (area.Width - Width) / 2,
            area.Top + (area.Height - Height) / 2,
            Width,
            Height);

        SetRoundedRegion();

        _backgroundForm.UpdateLayout(Bounds, _cardRects, _selected);
        _backgroundForm.Opacity = 0.08;
        _backgroundForm.Show();

        Show();
        UpdateMarqueeState();
        Native.SetWindowPos(_backgroundForm.Handle, Handle, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        Native.SetForegroundWindow(Handle);

        RegisterThumbnails();
        _windowRefreshTimer.Start();
        _mousePollTimer.Start();

        _fadeWatch.Restart();
        _fadeTimer.Start();
        Invalidate();
    }

    public void SelectLast()
    {
        if (_items.Count == 0)
            return;

        _pointerMode = false;
        _lastCursorPosition = Cursor.Position;
        SetSelectedIndex(_items.Count - 1);
    }

    public void MoveSelection(int delta)
    {
        if (_items.Count == 0)
            return;

        // Переключение с клавиатуры не должно тут же сбрасываться мышью,
        // если курсор всё это время находился за пределами окна Alt+Tab.
        _pointerMode = false;
        _lastCursorPosition = Cursor.Position;
        SetSelectedIndex((_selected + delta + _items.Count) % _items.Count);
    }

    public void MoveSelectionByRow(int direction)
    {
        if (_items.Count == 0 || _layoutRows.Count == 0)
            return;

        _pointerMode = false;
        _lastCursorPosition = Cursor.Position;

        int currentRow = 0;
        int currentPosition = 0;
        for (int row = 0; row < _layoutRows.Count; row++)
        {
            int position = _layoutRows[row].IndexOf(_selected);
            if (position >= 0)
            {
                currentRow = row;
                currentPosition = position;
                break;
            }
        }

        int targetRow = (currentRow + direction + _layoutRows.Count) % _layoutRows.Count;
        List<int> targetItems = _layoutRows[targetRow];
        if (targetItems.Count == 0)
            return;

        // Выбираем карточку, чей центр по X ближе всего к текущей. Так стрелки
        // вверх/вниз остаются естественными даже при карточках разной ширины.
        int currentCenter = _cardRects[_selected].Left + _cardRects[_selected].Width / 2;
        int target = targetItems[0];
        int bestDistance = int.MaxValue;
        foreach (int index in targetItems)
        {
            int center = _cardRects[index].Left + _cardRects[index].Width / 2;
            int distance = Math.Abs(center - currentCenter);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                target = index;
            }
        }

        SetSelectedIndex(target);
    }

    public void Cancel()
    {
        _fadeTimer.Stop();
        _selectionTimer.Stop();
        _windowRefreshTimer.Stop();
        _mousePollTimer.Stop();
        _marqueeTimer.Stop();
        _marqueeWatch.Stop();
        _marqueeActive = false;
        UnregisterThumbnails();
        Hide();
        _backgroundForm.Hide();
    }

    public void CommitSelection()
    {
        if (!Visible || _items.Count == 0)
            return;

        WindowItem item = _items[_selected];

        _fadeTimer.Stop();
        _selectionTimer.Stop();
        _windowRefreshTimer.Stop();
        _mousePollTimer.Stop();
        _marqueeTimer.Stop();
        _marqueeWatch.Stop();
        _marqueeActive = false;
        UnregisterThumbnails();
        Hide();
        _backgroundForm.Hide();

        if (item.IsDesktop)
        {
            DesktopController.MinimizeWindowsOnPrimaryMonitor();
            DesktopController.FocusDesktop();
        }
        else
        {
            WindowEnumerator.ForceActivate(item.Hwnd);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

        e.Graphics.Clear(Color.Fuchsia);

        _closeRects.Clear();
        _backgroundForm.SetSelectedIndex(_selectionTo, _selectionFrom, _selectionProgress);

        int drawableCount = Math.Min(_items.Count, _cardRects.Count);
        for (int i = 0; i < drawableCount; i++)
        {
            float highlight = i == _selectionTo ? _selectionProgress :
                              i == _selectionFrom ? 1f - _selectionProgress : 0f;
            DrawCard(e.Graphics, _items[i], _cardRects[i], highlight, i);
        }
    }

    private void DrawCard(Graphics g, WindowItem item, Rectangle rect, float highlight, int index)
    {
        using GraphicsPath cardPath = RoundedRect(rect, CurrentCornerRadius);

        // При полностью прозрачном фоне выбранная карточка всё равно должна быть
        // однозначно видна. Рисуем точный непрозрачный контур без сглаживания,
        // чтобы TransparencyKey не создавал фиолетовую кайму.
        if (_settings.BackgroundOpacityPercent == 0 && index == _selected)
        {
            Color accent = GetHighlightColor(_settings.HighlightColor);
            int effectiveBorder = Math.Max(2, _settings.BorderThickness);
            Rectangle outline = Rectangle.Inflate(rect, -1, -1);

            SmoothingMode oldSmoothing = g.SmoothingMode;
            PixelOffsetMode oldPixelOffset = g.PixelOffsetMode;
            g.SmoothingMode = SmoothingMode.None;
            g.PixelOffsetMode = PixelOffsetMode.None;

            if (_settings.BorderGlowPercent > 0)
            {
                int mix = Math.Clamp(_settings.BorderGlowPercent, 0, 100);
                Color glowColor = Color.FromArgb(
                    Math.Min(255, accent.R * (52 + mix / 2) / 100),
                    Math.Min(255, accent.G * (52 + mix / 2) / 100),
                    Math.Min(255, accent.B * (52 + mix / 2) / 100));
                using var glowPen = new Pen(glowColor, effectiveBorder + 2) { Alignment = PenAlignment.Inset };
                g.DrawRectangle(glowPen, outline);
            }

            using (var selectionPen = new Pen(accent, effectiveBorder) { Alignment = PenAlignment.Inset })
                g.DrawRectangle(selectionPen, outline);

            g.SmoothingMode = oldSmoothing;
            g.PixelOffsetMode = oldPixelOffset;
        }

        // Фон рисуется отдельным полупрозрачным окном, поэтому под Alt+Tab
        // всегда видны живые окна, а не застывший скриншот.

        int innerPad = _settings.InnerPadding;
        Rectangle titleRect = new(rect.X + 16 + innerPad, rect.Y + 12 + innerPad / 2,
            Math.Max(20, rect.Width - (item.IsDesktop ? 32 : 62) - innerPad * 2),
            Math.Max(22, 27 + innerPad / 2));

        // На окне с TransparencyKey ClearType/полупрозрачное сглаживание даёт
        // фиолетовые ореолы, потому что пиксели смешиваются с Color.Fuchsia.
        // Рисуем заголовки одноцветным GDI-текстом без цветных субпикселей.
        string title = item.IsDesktop ? "Рабочий стол" : item.Title;
        TextRenderingHint oldTextHint = g.TextRenderingHint;
        g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
        Font titleFont = item.IsDesktop ? _desktopFont : _titleFont;
        using (var titleBrush = new SolidBrush(Color.White))
        {
            float measuredWidth = index < _titleMeasuredWidths.Count
                ? _titleMeasuredWidths[index]
                : g.MeasureString(title, titleFont, int.MaxValue, StringFormat.GenericTypographic).Width;
            bool marquee = _settings.MarqueeEnabled && measuredWidth > titleRect.Width;

            if (marquee)
            {
                const float marqueeGap = 52f;
                double pixelsPerSecond = _settings.MarqueeSpeed;
                float cycleWidth = measuredWidth + marqueeGap;
                float offset = (float)((_marqueeWatch.Elapsed.TotalSeconds * pixelsPerSecond) % cycleWidth);

                GraphicsState state = g.Save();
                g.SetClip(titleRect);
                using var marqueeFormat = new StringFormat
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.None,
                    FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
                };

                RectangleF first = new(titleRect.X - offset, titleRect.Y, measuredWidth + 8f, titleRect.Height);
                RectangleF second = new(titleRect.X - offset + cycleWidth, titleRect.Y, measuredWidth + 8f, titleRect.Height);
                g.DrawString(title, titleFont, titleBrush, first, marqueeFormat);
                g.DrawString(title, titleFont, titleBrush, second, marqueeFormat);
                g.Restore(state);
            }
            else
            {
                using var titleFormat = new StringFormat
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                g.DrawString(title, titleFont, titleBrush, titleRect, titleFormat);
            }
        }
        g.TextRenderingHint = oldTextHint;

        if (!item.IsDesktop)
        {
            Rectangle closeRect = new(rect.Right - 38 - innerPad, rect.Y + 10 + innerPad / 2, 25, 25);
            _closeRects.Add(closeRect);

            bool closeHovered = index == _hoveredCloseIndex;

            // Без полупрозрачных кистей и AntiAlias: иначе TransparencyKey смешивает
            // серый/белый цвет с фуксией и появляется фиолетовый ореол.
            SmoothingMode oldSmoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            using var closePen = new Pen(
                closeHovered ? Color.White : Color.FromArgb(184, 184, 184),
                closeHovered ? 2f : 1f);

            int inset = 8;
            g.DrawLine(closePen, closeRect.Left + inset, closeRect.Top + inset, closeRect.Right - inset, closeRect.Bottom - inset);
            g.DrawLine(closePen, closeRect.Right - inset, closeRect.Top + inset, closeRect.Left + inset, closeRect.Bottom - inset);
            g.SmoothingMode = oldSmoothing;
        }
        else
        {
            _closeRects.Add(Rectangle.Empty);
        }

        Rectangle previewRect = GetPreviewRect(rect);

        if (item.IsDesktop && _desktopPreview is not null)
            DrawImageCover(g, _desktopPreview, previewRect, 1f);
        else if (!item.IsDesktop && item.Icon is not null)
            DrawFallbackIcon(g, item.Icon, previewRect);
    }


    private void UpdateMarqueeState()
    {
        _titleMeasuredWidths.Clear();
        _marqueeActive = false;

        if (!Visible || _items.Count == 0 || _cardRects.Count == 0)
        {
            _marqueeTimer.Stop();
            return;
        }

        using Bitmap measureBitmap = new(1, 1);
        using Graphics measureGraphics = Graphics.FromImage(measureBitmap);
        measureGraphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;

        int count = Math.Min(_items.Count, _cardRects.Count);
        for (int i = 0; i < count; i++)
        {
            WindowItem item = _items[i];
            string title = item.IsDesktop ? "Рабочий стол" : item.Title;
            Font font = item.IsDesktop ? _desktopFont : _titleFont;
            float width = measureGraphics.MeasureString(
                title,
                font,
                int.MaxValue,
                StringFormat.GenericTypographic).Width;

            _titleMeasuredWidths.Add(width);
            int available = Math.Max(1, _cardRects[i].Width - (item.IsDesktop ? 32 : 62));
            if (width > available)
                _marqueeActive = true;
        }

        while (_titleMeasuredWidths.Count < _items.Count)
            _titleMeasuredWidths.Add(0f);

        if (_settings.MarqueeEnabled && _marqueeActive)
        {
            if (!_marqueeWatch.IsRunning)
                _marqueeWatch.Restart();
            _marqueeTimer.Start();
        }
        else
        {
            _marqueeTimer.Stop();
            _marqueeWatch.Reset();
        }
    }

    private static Color Blend(Color from, Color to, float amount) => LerpColor(from, to, amount);

    private static Color LerpColor(Color from, Color to, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        return Color.FromArgb(
            (int)Math.Round(from.A + (to.A - from.A) * amount),
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private void SetSelectedIndex(int index)
    {
        if (_items.Count == 0)
            return;

        index = Math.Clamp(index, 0, _items.Count - 1);
        if (index == _selected)
            return;

        _selectionFrom = _selected;
        _selectionTo = index;
        _selected = index;
        _selectionProgress = 0f;
        _selectionWatch.Restart();
        _selectionTimer.Start();
        UpdateMarqueeState();
        _backgroundForm.SetSelectedIndex(_selectionTo, _selectionFrom, _selectionProgress);

        // The background window can be fully transparent. Redraw the old and new
        // cards once so the independent selection outline on the main overlay
        // remains visible even at 0% background opacity.
        if (_selectionFrom >= 0 && _selectionFrom < _cardRects.Count)
            Invalidate(Rectangle.Inflate(_cardRects[_selectionFrom], 4, 4), false);
        if (_selectionTo >= 0 && _selectionTo < _cardRects.Count)
            Invalidate(Rectangle.Inflate(_cardRects[_selectionTo], 4, 4), false);
    }

    private GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        radius = Math.Clamp(radius, 0, Math.Max(0, Math.Min(rect.Width, rect.Height) / 2));
        var path = new GraphicsPath();
        if (radius <= 0)
        {
            path.AddRectangle(rect);
            path.CloseFigure();
            return path;
        }

        int diameter = radius * 2;
        path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter - 1, rect.Y, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter - 1, rect.Bottom - diameter - 1, diameter, diameter, 0, 90);
        path.AddArc(rect.X, rect.Bottom - diameter - 1, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private int CurrentCornerRadius => (int)Math.Round(24 * (_settings.CornerRadiusPercent / 100.0));

    private static Color GetHighlightColor(string key)
    {
        if (!string.IsNullOrWhiteSpace(key) && key.StartsWith("#") &&
            int.TryParse(key.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out int rgb))
            return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);

        return key switch
        {
            "White" => Color.FromArgb(255, 255, 255),
            "Gray" => Color.FromArgb(170, 170, 180),
            "Silver" => Color.FromArgb(225, 225, 235),
            "Cyan" => Color.FromArgb(0, 245, 255),
            "SkyBlue" => Color.FromArgb(70, 205, 255),
            "Navy" => Color.FromArgb(55, 105, 255),
            "Green" => Color.FromArgb(50, 235, 125),
            "Lime" => Color.FromArgb(155, 255, 35),
            "Emerald" => Color.FromArgb(20, 225, 155),
            "Yellow" => Color.FromArgb(255, 235, 45),
            "Orange" => Color.FromArgb(255, 155, 35),
            "Gold" => Color.FromArgb(255, 200, 30),
            "Red" => Color.FromArgb(255, 55, 55),
            "Crimson" => Color.FromArgb(255, 35, 90),
            "Pink" => Color.FromArgb(255, 80, 180),
            "Purple" => Color.FromArgb(195, 90, 255),
            "Violet" => Color.FromArgb(145, 85, 255),
            _ => Color.FromArgb(0, 120, 215)
        };
    }

    private void CalculateAdaptiveLayout(Rectangle area)
    {
        int count = Math.Max(1, _items.Count);
        int padding = 24;
        _gap = _settings.CardGap;

        int maxPanelWidth = Math.Min((int)(area.Width * 0.992), 2520);
        int maxPanelHeight = Math.Min((int)(area.Height * 0.97), 1360);
        int availableWidth = maxPanelWidth - padding * 2;
        int availableHeight = maxPanelHeight - padding * 2;

        // Как в системном Alt+Tab: у всех карточек одна высота ряда, но ширина
        // следует реальным пропорциям окна. Карточки укладываются потоком и каждый
        // ряд центрируется отдельно — без жёстких одинаковых колонок.
        // Keep the user-selected scale meaningful. At larger scales we add
        // rows sooner instead of crushing every card into one very small row.
        int targetCardsPerRow = _settings.ScalePercent switch
        {
            >= 150 => 3,
            >= 115 => 4,
            _ => 5
        };
        int preferredRows = Math.Max(1, (int)Math.Ceiling(count / (double)targetCardsPerRow));

        // Preserve the familiar special cases: 5 items become 3+2 at large
        // scale, 6 items become 3+3, and dense layouts gain rows gradually.
        if (_settings.ScalePercent >= 150 && count == 5)
            preferredRows = 2;

        int maximumRowsByHeight = Math.Max(1,
            (availableHeight + _gap) / (112 + _gap));
        preferredRows = Math.Clamp(preferredRows, 1, Math.Min(count, maximumRowsByHeight));

        int maxCardHeight = Math.Max(180, (int)Math.Round(286 * (_settings.ScalePercent / 100.0)));
        int cardHeight = Math.Min(maxCardHeight,
            (availableHeight - Math.Max(0, preferredRows - 1) * _gap) / preferredRows);
        cardHeight = Math.Max(125, cardHeight);

        List<int> widths = BuildNaturalWidths(cardHeight, availableWidth);
        List<List<int>> rows = BuildBalancedRows(widths, preferredRows);

        // Если самый широкий ряд не помещается, пропорционально уменьшаем всю
        // композицию. Отдельные карточки не растягиваются и не сжимаются произвольно.
        int widest = GetWidestRow(rows, widths);
        if (widest > availableWidth && cardHeight > 125)
        {
            float scale = availableWidth / (float)widest;
            cardHeight = Math.Max(125, (int)Math.Floor(cardHeight * scale));
            widths = BuildNaturalWidths(cardHeight, availableWidth);
            rows = BuildBalancedRows(widths, preferredRows);
        }

        // На очень тесном экране допускаем дополнительный ряд вместо чрезмерного
        // уменьшения карточек. В обычных сценариях это не срабатывает.
        widest = GetWidestRow(rows, widths);
        while (widest > availableWidth && preferredRows < Math.Min(maximumRowsByHeight, count))
        {
            preferredRows++;
            cardHeight = Math.Min(maxCardHeight,
                (availableHeight - Math.Max(0, preferredRows - 1) * _gap) / preferredRows);
            cardHeight = Math.Max(112, cardHeight);
            widths = BuildNaturalWidths(cardHeight, availableWidth);
            rows = BuildBalancedRows(widths, preferredRows);
            widest = GetWidestRow(rows, widths);
        }

        _rows = rows.Count;
        _columns = rows.Count == 0 ? 1 : rows.Max(row => row.Count);
        int gridWidth = Math.Min(availableWidth, GetWidestRow(rows, widths));
        int gridHeight = _rows * cardHeight + Math.Max(0, _rows - 1) * _gap;

        Width = gridWidth + padding * 2;
        Height = gridHeight + padding * 2;

        _cardRects.Clear();
        _layoutRows.Clear();
        for (int i = 0; i < count; i++)
            _cardRects.Add(Rectangle.Empty);

        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            List<int> row = rows[rowIndex];
            _layoutRows.Add(new List<int>(row));
            int rowWidth = row.Sum(index => widths[index]) + Math.Max(0, row.Count - 1) * _gap;
            int x = padding + (gridWidth - rowWidth) / 2;
            int y = padding + rowIndex * (cardHeight + _gap);

            foreach (int index in row)
            {
                _cardRects[index] = new Rectangle(x, y, widths[index], cardHeight);
                x += widths[index] + _gap;
            }
        }
    }

    private List<int> BuildNaturalWidths(int cardHeight, int availableWidth)
    {
        var result = new List<int>(_items.Count);
        int previewHeight = Math.Max(1, cardHeight - 63);
        int technicalMinimum = Math.Min(150, Math.Max(118, availableWidth / 8));
        int technicalMaximum = Math.Max(technicalMinimum, (int)(availableWidth * 0.46));

        for (int index = 0; index < _items.Count; index++)
        {
            Size source = index < _sourceSizes.Count ? _sourceSizes[index] : new Size(16, 9);
            float aspect = source.Height > 0 ? source.Width / (float)source.Height : 16f / 9f;

            // Рабочий стол и каждое окно получают естественную ширину по своему
            // реальному соотношению сторон. Ограничения здесь только технические:
            // чтобы заголовок с крестиком помещался и одно сверхширокое окно не
            // заняло весь монитор в одиночку.
            int natural = (int)Math.Round(previewHeight * Math.Clamp(aspect, 0.28f, 4.5f)) + 26;
            result.Add(Math.Clamp(natural, technicalMinimum, technicalMaximum));
        }

        return result;
    }

    private List<List<int>> BuildBalancedRows(IReadOnlyList<int> widths, int rowCount)
    {
        int count = widths.Count;
        rowCount = Math.Clamp(rowCount, 1, Math.Max(1, count));

        // Динамическое разбиение сохраняет исходный порядок окон и подбирает
        // границы рядов так, чтобы их суммарная ширина была максимально близкой.
        long[,] dp = new long[rowCount + 1, count + 1];
        int[,] split = new int[rowCount + 1, count + 1];
        const long Inf = long.MaxValue / 8;
        for (int r = 0; r <= rowCount; r++)
            for (int i = 0; i <= count; i++)
                dp[r, i] = Inf;
        dp[0, 0] = 0;

        int[] prefix = new int[count + 1];
        for (int i = 0; i < count; i++)
            prefix[i + 1] = prefix[i] + widths[i];

        for (int r = 1; r <= rowCount; r++)
        {
            for (int i = r; i <= count; i++)
            {
                for (int k = r - 1; k < i; k++)
                {
                    int items = i - k;
                    int rowWidth = prefix[i] - prefix[k] + Math.Max(0, items - 1) * _gap;
                    long cost = Math.Max(dp[r - 1, k], rowWidth);
                    if (cost < dp[r, i])
                    {
                        dp[r, i] = cost;
                        split[r, i] = k;
                    }
                }
            }
        }

        var rows = new List<List<int>>();
        int end = count;
        for (int r = rowCount; r >= 1; r--)
        {
            int begin = split[r, end];
            var row = new List<int>();
            for (int i = begin; i < end; i++)
                row.Add(i);
            rows.Add(row);
            end = begin;
        }
        rows.Reverse();
        return rows;
    }

    private int GetWidestRow(IReadOnlyList<List<int>> rows, IReadOnlyList<int> widths)
    {
        int widest = 0;
        foreach (List<int> row in rows)
        {
            int width = row.Sum(index => widths[index]) + Math.Max(0, row.Count - 1) * _gap;
            widest = Math.Max(widest, width);
        }
        return widest;
    }

    private Rectangle GetPreviewRect(Rectangle card)
    {
        int p = _settings.InnerPadding;
        return new Rectangle(
            card.X + 13 + p,
            card.Y + 50 + p,
            Math.Max(1, card.Width - 26 - p * 2),
            Math.Max(1, card.Height - 63 - p * 2));
    }

    private int HitTest(Point point)
    {
        for (int i = 0; i < _cardRects.Count; i++)
        {
            if (_cardRects[i].Contains(point))
                return i;
        }

        return -1;
    }

    private int HitTestClose(Point point)
    {
        for (int i = 1; i < _closeRects.Count && i < _items.Count; i++)
        {
            if (_closeRects[i].Contains(point))
                return i;
        }

        return -1;
    }

    private void PollMouse()
    {
        if (!Visible)
            return;

        Point screenPoint = Cursor.Position;

        // Пока мышь физически не двигалась, она не должна вмешиваться
        // в выбор, сделанный клавишами Alt+Tab.
        if (screenPoint == _lastCursorPosition)
            return;

        _lastCursorPosition = screenPoint;
        Rectangle safeBounds = Bounds;
        safeBounds.Inflate(2, 2);

        if (!safeBounds.Contains(screenPoint))
        {
            if (_hoveredCloseIndex != -1)
            {
                _hoveredCloseIndex = -1;
                Invalidate();
            }

            // Возвращаемся на рабочий стол только после того, как пользователь
            // действительно управлял выбором мышью и затем вывел её наружу.
            if (_pointerMode)
                ResetSelectionToDesktop();

            return;
        }

        _pointerMode = true;
        ProcessPointer(PointToClient(screenPoint));
    }

    private void ProcessPointer(Point point)
    {
        _pointerMode = true;
        _lastCursorPosition = Cursor.Position;
        int closeHit = HitTestClose(point);
        if (closeHit != _hoveredCloseIndex)
        {
            _hoveredCloseIndex = closeHit;
            Invalidate();
        }

        int hit = HitTest(point);
        if (hit >= 0 && hit != _selected)
            SetSelectedIndex(hit);
    }

    private void OnMouseMove(object? sender, MouseEventArgs e) => ProcessPointer(e.Location);

    private void OnMouseLeave(object? sender, EventArgs e)
    {
        // Надёжный сброс выполняет PollMouse: MouseLeave у окна с TransparencyKey
        // может приходить в момент пересечения полностью прозрачного пикселя.
    }

    private void ResetSelectionToDesktop()
    {
        if (_items.Count > 0 && _selected != 0)
            SetSelectedIndex(0);
    }

    private void OnMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
            ProcessMouseDown(e.Location);
    }

    private void ProcessMouseDown(Point point)
    {
        int closeHit = HitTestClose(point);
        if (closeHit > 0)
        {
            CloseWindowAt(closeHit);
            return;
        }

        int hit = HitTest(point);
        if (hit < 0)
        {
            ResetSelectionToDesktop();
            return;
        }

        SetSelectedIndex(hit);
        CommitSelection();
    }

    private void CloseWindowAt(int index)
    {
        if (index <= 0 || index >= _items.Count)
            return;

        WindowItem item = _items[index];
        if (item.Hwnd != 0 && Native.IsWindow(item.Hwnd))
            Native.PostMessage(item.Hwnd, Native.WM_CLOSE, 0, 0);

        UnregisterThumbnails();
        item.Dispose();
        _items.RemoveAt(index);
        _sourceSizes.RemoveAt(index);

        if (_items.Count == 0)
        {
            Cancel();
            return;
        }

        RebuildVisibleLayout();
    }

    private void SyncOpenWindows()
    {
        if (!Visible || _syncingWindows || _disposed)
            return;

        _syncingWindows = true;
        try
        {
            List<nint> currentHandles = WindowEnumerator.GetAltTabWindows().ToList();
        var currentSet = new HashSet<nint>(currentHandles);
        bool changed = false;

        for (int i = _items.Count - 1; i >= 1; i--)
        {
            nint hwnd = _items[i].Hwnd;
            if (hwnd != 0 && currentSet.Contains(hwnd) && Native.IsWindow(hwnd) && Native.IsWindowVisible(hwnd))
                continue;

            _items[i].Dispose();
            _items.RemoveAt(i);
            _sourceSizes.RemoveAt(i);
            changed = true;
        }

        var known = new HashSet<nint>(_items.Skip(1).Select(item => item.Hwnd));
        foreach (nint hwnd in currentHandles)
        {
            if (known.Contains(hwnd))
                continue;

            _items.Add(WindowItem.FromWindow(hwnd));
            _sourceSizes.Add(WindowEnumerator.GetSourceSize(hwnd));
            known.Add(hwnd);
            changed = true;
        }

            if (changed)
                RebuildVisibleLayout();
        }
        catch (Exception ex)
        {
            AppLog.Error("Window list synchronization failed", ex);
        }
        finally
        {
            _syncingWindows = false;
        }
    }

    private void RebuildVisibleLayout()
    {
        UnregisterThumbnails();
        _selected = Math.Clamp(_selected, 0, Math.Max(0, _items.Count - 1));
        _selectionFrom = _selected;
        _selectionTo = _selected;
        _selectionProgress = 1f;
        _hoveredCloseIndex = -1;

        Rectangle area = Screen.PrimaryScreen!.WorkingArea;
        CalculateAdaptiveLayout(area);
        UpdateMarqueeState();
        Bounds = new Rectangle(
            area.Left + (area.Width - Width) / 2,
            area.Top + (area.Height - Height) / 2,
            Width,
            Height);
        SetRoundedRegion();
        _backgroundForm.UpdateLayout(Bounds, _cardRects, _selected);
        Native.SetWindowPos(_backgroundForm.Handle, Handle, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        RegisterThumbnails();
        Invalidate();
    }

    private void RegisterThumbnails()
    {
        UnregisterThumbnails();

        int count = Math.Min(_items.Count, _cardRects.Count);
        for (int i = 0; i < count; i++)
        {
            WindowItem item = _items[i];

            if (item.IsDesktop || item.Hwnd == 0)
            {
                _thumbnails.Add(0);
                continue;
            }

            int result = Native.DwmRegisterThumbnail(Handle, item.Hwnd, out nint thumbnail);

            if (result != 0 || thumbnail == 0)
            {
                _thumbnails.Add(0);
                continue;
            }

            Rectangle previewBounds = GetPreviewRect(_cardRects[i]);

            // Не задаём rcSource: на части окон DWM возвращает размер поверхности,
            // который немного отличается от реальной рамки окна. Ручная обрезка
            // такого источника и создавала чёрные полосы. Карточка уже рассчитана
            // под пропорции окна, поэтому DWM растягивает полный кадр на всю область.
            var properties = new Native.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = Native.DWM_TNP_RECTDESTINATION |
                          Native.DWM_TNP_VISIBLE |
                          Native.DWM_TNP_OPACITY,
                rcDestination = new Native.RECT(
                    previewBounds.Left,
                    previewBounds.Top,
                    previewBounds.Right,
                    previewBounds.Bottom),
                opacity = 255,
                fVisible = true,
                fSourceClientAreaOnly = false
            };

            Native.DwmUpdateThumbnailProperties(thumbnail, ref properties);
            _thumbnails.Add(thumbnail);
        }
    }

    private static Rectangle CalculateCoverSource(Size source, Size destination)
    {
        int sourceWidth = Math.Max(1, source.Width);
        int sourceHeight = Math.Max(1, source.Height);
        float sourceAspect = sourceWidth / (float)sourceHeight;
        float destinationAspect = Math.Max(1, destination.Width) / (float)Math.Max(1, destination.Height);

        if (sourceAspect > destinationAspect)
        {
            int cropWidth = Math.Max(1, (int)Math.Round(sourceHeight * destinationAspect));
            int left = Math.Max(0, (sourceWidth - cropWidth) / 2);
            return new Rectangle(left, 0, cropWidth, sourceHeight);
        }

        int cropHeight = Math.Max(1, (int)Math.Round(sourceWidth / destinationAspect));
        int top = Math.Max(0, (sourceHeight - cropHeight) / 2);
        return new Rectangle(0, top, sourceWidth, cropHeight);
    }

    private void UnregisterThumbnails()
    {
        foreach (nint thumbnail in _thumbnails)
        {
            if (thumbnail != 0)
                Native.DwmUnregisterThumbnail(thumbnail);
        }

        _thumbnails.Clear();
    }

    private static void DrawImageCover(Graphics g, Image image, Rectangle bounds, float opacity = 1f)
    {
        float scale = Math.Max(
            bounds.Width / (float)image.Width,
            bounds.Height / (float)image.Height);

        int width = Math.Max(1, (int)(image.Width * scale));
        int height = Math.Max(1, (int)(image.Height * scale));

        int x = bounds.X + (bounds.Width - width) / 2;
        int y = bounds.Y + (bounds.Height - height) / 2;

        Region oldClip = g.Clip;
        g.SetClip(bounds);
        using var attributes = new System.Drawing.Imaging.ImageAttributes();
        var matrix = new System.Drawing.Imaging.ColorMatrix { Matrix33 = Math.Clamp(opacity, 0f, 1f) };
        attributes.SetColorMatrix(matrix);
        g.DrawImage(image,
            new Rectangle(x, y, width, height),
            0, 0, image.Width, image.Height,
            GraphicsUnit.Pixel,
            attributes);
        g.Clip = oldClip;
        oldClip.Dispose();
    }

    private static void DrawFallbackIcon(Graphics g, Icon icon, Rectangle preview)
    {
        Rectangle iconRect = new(
            preview.X + (preview.Width - 56) / 2,
            preview.Y + (preview.Height - 56) / 2,
            56,
            56);

        g.DrawIcon(icon, iconRect);
    }

    private void DisposeItems()
    {
        foreach (WindowItem item in _items)
            item.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_previewCacheLock)
                _disposed = true;

            UnregisterThumbnails();
            DisposeItems();
            _desktopPreview?.Dispose();
            _fadeTimer.Dispose();
            _selectionTimer.Dispose();
            _windowRefreshTimer.Dispose();
            _mousePollTimer.Dispose();
            _marqueeTimer.Dispose();
            _backgroundForm.Dispose();
            _preloadedDesktopPreview?.Dispose();
            _titleFont.Dispose();
            _desktopFont.Dispose();
        }

        base.Dispose(disposing);
    }

    private void SetRoundedRegion()
    {
        Region?.Dispose();

        var region = new Region();
        region.MakeEmpty();

        foreach (Rectangle card in _cardRects)
        {
            using GraphicsPath path = RoundedRect(card, CurrentCornerRadius);
            region.Union(path);
        }

        Region = region;
    }
}

internal sealed class CardBackgroundForm : Form
{
    public event Action<Point>? PointerMoved;
    public event Action<Point>? PointerPressed;
    private readonly List<Rectangle> _cards = [];
    private int _selected;
    private int _selectionFrom;
    private float _selectionProgress = 1f;
    private double _targetOpacity = 0.54;
    private int _cornerRadius;
    private int _borderThickness = 1;
    private int _glowPercent;
    private Color _accentColor = Color.FromArgb(0, 120, 215);

    public CardBackgroundForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(24, 24, 29);
        DoubleBuffered = true;
        Opacity = _targetOpacity;

        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);

        MouseMove += (_, e) => PointerMoved?.Invoke(e.Location);
        MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                PointerPressed?.Invoke(e.Location);
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    public void SetTargetOpacity(double opacity)
    {
        _targetOpacity = Math.Clamp(opacity, 0.01, 1.0);
        if (Visible)
            Opacity = _targetOpacity;
    }

    public void ApplyVisualSettings(AppSettings settings)
    {
        _cornerRadius = (int)Math.Round(24 * (settings.CornerRadiusPercent / 100.0));
        _borderThickness = settings.BorderThickness;
        _glowPercent = settings.BorderGlowPercent;
        _accentColor = ParseAccent(settings.HighlightColor);
        if (Visible)
        {
            SetCardRegion();
            Invalidate();
        }
    }

    public void UpdateLayout(Rectangle bounds, IReadOnlyList<Rectangle> cards, int selected)
    {
        Bounds = bounds;
        _cards.Clear();
        _cards.AddRange(cards);
        _selected = selected;
        _selectionFrom = selected;
        _selectionProgress = 1f;
        SetCardRegion();
        Invalidate();
    }

    public void SetSelectedIndex(int selected, int selectionFrom, float progress)
    {
        _selected = selected;
        _selectionFrom = selectionFrom;
        _selectionProgress = progress;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.Clear(Color.FromArgb(24, 24, 29));

        for (int i = 0; i < _cards.Count; i++)
        {
            float highlight = i == _selected ? _selectionProgress :
                              i == _selectionFrom ? 1f - _selectionProgress : 0f;
            Color baseFill = Color.FromArgb(24, 24, 29);
            float fillStrength = 0.30f + 0.33f * (_glowPercent / 100f);
            Color selectedFill = Blend(baseFill, _accentColor, fillStrength);
            Color fill = LerpColor(baseFill, selectedFill, highlight);
            Color border = LerpColor(Color.FromArgb(92, 92, 102), _accentColor, highlight);

            using GraphicsPath path = RoundedRect(_cards[i], _cornerRadius);
            using var brush = new SolidBrush(fill);
            e.Graphics.FillPath(brush, path);
            if (_glowPercent > 0 && highlight > 0.01f)
            {
                for (int layer = 3; layer >= 1; layer--)
                {
                    int a = Math.Min(255, (int)(173 * (_glowPercent / 100f) * highlight / layer));
                    using var glowPen = new Pen(Color.FromArgb(a, _accentColor), Math.Max(1, _borderThickness + layer * 2));
                    e.Graphics.DrawPath(glowPen, path);
                }
            }
            if (_borderThickness > 0)
            {
                using var pen = new Pen(border, _borderThickness);
                e.Graphics.DrawPath(pen, path);
            }
        }
    }

    private static Color ParseAccent(string key)
    {
        if (!string.IsNullOrWhiteSpace(key) && key.StartsWith("#") &&
            int.TryParse(key.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out int rgb))
            return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        return key switch
        {
            "White" => Color.FromArgb(255,255,255),
            "Gray" => Color.FromArgb(170,170,180), "Silver" => Color.FromArgb(225,225,235), "Cyan" => Color.FromArgb(0,245,255),
            "SkyBlue" => Color.FromArgb(70,205,255), "Navy" => Color.FromArgb(55,105,255), "Green" => Color.FromArgb(50,235,125),
            "Lime" => Color.FromArgb(155,255,35), "Emerald" => Color.FromArgb(20,225,155), "Yellow" => Color.FromArgb(255,235,45),
            "Orange" => Color.FromArgb(255,155,35), "Gold" => Color.FromArgb(255,200,30), "Red" => Color.FromArgb(255,55,55),
            "Crimson" => Color.FromArgb(255,35,90), "Pink" => Color.FromArgb(255,80,180), "Purple" => Color.FromArgb(195,90,255),
            "Violet" => Color.FromArgb(145,85,255), _ => Color.FromArgb(0,150,255)
        };
    }

    private void SetCardRegion()
    {
        Region?.Dispose();
        var region = new Region();
        region.MakeEmpty();
        foreach (Rectangle card in _cards)
        {
            using GraphicsPath path = RoundedRect(card, _cornerRadius);
            region.Union(path);
        }
        Region = region;
    }

    private static Color Blend(Color from, Color to, float amount) => LerpColor(from, to, amount);

    private static Color LerpColor(Color from, Color to, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        return Color.FromArgb(
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        radius = Math.Clamp(radius, 0, Math.Max(0, Math.Min(rect.Width, rect.Height) / 2));
        var path = new GraphicsPath();
        if (radius <= 0)
        {
            path.AddRectangle(rect);
            path.CloseFigure();
            return path;
        }
        int diameter = radius * 2;
        path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter - 1, rect.Y, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter - 1, rect.Bottom - diameter - 1, diameter, diameter, 0, 90);
        path.AddArc(rect.X, rect.Bottom - diameter - 1, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed record AppSettings
{
    public int ScalePercent { get; init; } = 120;
    public int TextScalePercent { get; init; } = 100;
    public int BackgroundOpacityPercent { get; init; } = 20;
    public int CardGap { get; init; } = 5;
    public int InnerPadding { get; init; } = 0;
    public int CornerRadiusPercent { get; init; } = 10;
    public string HighlightColor { get; init; } = "White";
    public int BorderThickness { get; init; } = 0;
    public int BorderGlowPercent { get; init; } = 0;
    public int FpsLimit { get; init; } = 0;
    public bool MarqueeEnabled { get; init; } = true;
    public int MarqueeSpeed { get; init; } = 120;
    public bool AnimationsEnabled { get; init; } = true;
    public string AnimationStyle { get; init; } = "Soft";
    public string Language { get; init; } = "uk";

    public static AppSettings Default => new();

    public AppSettings Normalize() => this with
    {
        HighlightColor = string.Equals(HighlightColor, "Black", StringComparison.OrdinalIgnoreCase) ? "White" : HighlightColor,
        ScalePercent = Math.Clamp(ScalePercent, 50, 200),
        TextScalePercent = Math.Clamp(TextScalePercent, 50, 150),
        BackgroundOpacityPercent = Math.Clamp(BackgroundOpacityPercent, 0, 100),
        CardGap = Math.Clamp(CardGap, 0, 50),
        InnerPadding = Math.Clamp(InnerPadding, 0, 20),
        CornerRadiusPercent = Math.Clamp(CornerRadiusPercent, 0, 100),
        BorderThickness = Math.Clamp(BorderThickness, 0, 10),
        BorderGlowPercent = Math.Clamp(BorderGlowPercent, 0, 100),
        FpsLimit = FpsLimit is 30 or 60 or 120 or 0 ? FpsLimit : 0,
        MarqueeSpeed = Math.Clamp(MarqueeSpeed, 40, 260),
        AnimationStyle = AnimationStyle is "None" or "Windows" or "Smooth" or "Fast" or "Soft" ? AnimationStyle : "Soft",
        Language = string.Equals(Language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "uk"
    };
}

internal static class AppSettingsStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DesktopAltTab");
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return AppSettings.Default;
            return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? AppSettings.Default).Normalize();
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings load failed", ex);
            return AppSettings.Default;
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string json = JsonSerializer.Serialize(settings.Normalize(), new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(FilePath, json);
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings save failed", ex);
        }
    }
}

internal sealed class SettingsForm : Form
{
    private readonly Action<AppSettings> _onSave;
    private bool _loading = true;
    private string _customColor = "#FFFFFF";

    private readonly ComboBox _language = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly ComboBox _highlightColor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly ComboBox _fps = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly ComboBox _animationStyle = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };

    private readonly TrackBar _scale = Slider(50, 200, 5);
    private readonly TrackBar _textScale = Slider(50, 150, 5);
    private readonly TrackBar _opacity = Slider(0, 100, 5);
    private readonly TrackBar _speed = Slider(40, 260, 10);
    private readonly TrackBar _gap = Slider(0, 50, 1);
    private readonly TrackBar _innerPadding = Slider(0, 20, 5);
    private readonly TrackBar _radius = Slider(0, 100, 5);
    private readonly TrackBar _border = Slider(0, 10, 1);
    private readonly TrackBar _glow = Slider(0, 100, 5);

    private readonly CheckBox _marquee = new() { AutoSize = true };
    private readonly CheckBox _animations = new() { AutoSize = true };
    private readonly Label _hint = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(690, 0) };
    private readonly Button _reset = new() { AutoSize = true };
    private readonly Button _close = new() { AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, ForeColor = Color.ForestGreen };
    private readonly TableLayoutPanel _navBar = new()
    {
        Dock = DockStyle.Top, Height = 42, ColumnCount = 3, RowCount = 1,
        Margin = new Padding(0), Padding = new Padding(0)
    };
    private readonly TableLayoutPanel _rootLayout = new()
    {
        Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
        Margin = new Padding(0), Padding = new Padding(0),
        BackColor = Color.Transparent
    };
    private readonly Button _settingsNav = NavButton();
    private readonly Button _advancedNav = NavButton();
    private readonly Button _aboutNav = NavButton();
    private readonly Panel _contentHost = new() { Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(0) };
    private readonly Panel _settingsTab = new() { Dock = DockStyle.Fill };
    private readonly Panel _advancedTab = new() { Dock = DockStyle.Fill };
    private readonly Panel _aboutTab = new() { Dock = DockStyle.Fill };
    private int _activePage;
    private readonly Panel _buttonBar = new() { Dock = DockStyle.Bottom, Height = 58, Padding = new Padding(16, 8, 16, 8) };
    private readonly FlowLayoutPanel _main = new()
    {
        Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
        WrapContents = false, Padding = new Padding(18, 30, 18, 18)
    };
    private readonly FlowLayoutPanel _advancedMain = new()
    {
        Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
        WrapContents = false, Padding = new Padding(18, 30, 18, 18)
    };

    private readonly Dictionary<TrackBar, Label> _valueLabels = new();
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 900 };

    public AppSettings Settings { get; private set; }

    public SettingsForm(AppSettings settings, Action<AppSettings> onSave)
    {
        Settings = settings.Normalize();
        _onSave = onSave;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(820, 760);
        MinimumSize = new Size(760, 680);
        Font = new Font("Segoe UI", 10f);
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        EnableDoubleBuffering(_contentHost);
        EnableDoubleBuffering(_settingsTab);
        EnableDoubleBuffering(_advancedTab);
        EnableDoubleBuffering(_aboutTab);
        EnableDoubleBuffering(_main);
        EnableDoubleBuffering(_advancedMain);

        _language.Items.AddRange(new object[] { "Українська", "English" });
        _highlightColor.Items.AddRange(new object[]
        {
            "Windows Blue", "White", "Gray", "Silver", "Cyan", "Sky Blue", "Navy",
            "Green", "Lime", "Emerald", "Yellow", "Orange", "Gold", "Red", "Crimson",
            "Pink", "Purple", "Violet", "Власний колір… / Custom color…"
        });
        _fps.Items.AddRange(new object[] { "30 FPS", "60 FPS", "120 FPS", "Unlimited" });
        _animationStyle.Items.AddRange(new object[] { "Без анімації / None", "Windows", "Плавна / Smooth", "Швидка / Fast", "М’яка / Soft" });

        _navBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
        _navBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
        _navBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.334f));
        _navBar.Controls.Add(_settingsNav, 0, 0);
        _navBar.Controls.Add(_advancedNav, 1, 0);
        _navBar.Controls.Add(_aboutNav, 2, 0);
        _settingsNav.Click += (_, _) => ShowPage(0);
        _advancedNav.Click += (_, _) => ShowPage(1);
        _aboutNav.Click += (_, _) => ShowPage(2);

        _contentHost.Controls.Add(_aboutTab);
        _contentHost.Controls.Add(_advancedTab);
        _contentHost.Controls.Add(_settingsTab);

        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        _navBar.Dock = DockStyle.Fill;
        _contentHost.Dock = DockStyle.Fill;
        _buttonBar.Dock = DockStyle.Fill;
        _rootLayout.Controls.Add(_navBar, 0, 0);
        _rootLayout.Controls.Add(_contentHost, 0, 1);
        _rootLayout.Controls.Add(_buttonBar, 0, 2);
        Controls.Add(_rootLayout);

        _settingsTab.Controls.Add(_main);
        _advancedTab.Controls.Add(_advancedMain);

        BuildSettingsUi();
        BuildAdvancedUi();
        BuildButtons();
        BuildAboutUi();
        HookLiveEvents();
        LoadValues(Settings);
        UpdateLanguage();
        _loading = false;
        ApplyWindowTheme();
        ShowPage(0);

        _statusTimer.Tick += (_, _) => { _status.Text = ""; _statusTimer.Stop(); };
        Resize += (_, _) => EnsureUsableWindow();
        SizeChanged += (_, _) => EnsureUsableWindow();
        VisibleChanged += (_, _) => { if (Visible) BeginInvoke(EnsureUsableWindow); };
        Activated += (_, _) => ApplyWindowTheme();
        Deactivate += (_, _) => ApplyWindowTheme();
        HandleCreated += (_, _) => ApplyWindowTheme();
    }


    private static void EnableDoubleBuffering(Control control)
    {
        typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(control, true);
    }

    private void BuildSettingsUi()
    {
        _main.Controls.Add(CreateSetting("Мова інтерфейсу", "Interface language", _language));
        _main.Controls.Add(CreateSetting("Масштаб карток", "Card scale", SliderRow(_scale, "%")));
        _main.Controls.Add(CreateSetting("Масштаб тексту", "Title text scale", SliderRow(_textScale, "%")));
        _main.Controls.Add(CreateSetting("Прозорість фону", "Background opacity", SliderRow(_opacity, "%")));
        _main.Controls.Add(CreateSetting("Швидкість рухомого рядка", "Marquee speed", SliderRow(_speed, " px/s")));
        _main.Controls.Add(_marquee);
        _main.Controls.Add(_animations);
        _main.Controls.Add(_hint);
    }

    private void BuildAdvancedUi()
    {
        _advancedMain.Controls.Add(CreateSetting("Колір виділення", "Selection color", _highlightColor));
        _advancedMain.Controls.Add(CreateSetting("Тип анімації", "Animation style", _animationStyle));
        _advancedMain.Controls.Add(CreateSetting("Ліміт FPS", "Animation FPS limit", _fps));
        _advancedMain.Controls.Add(CreateSetting("Відстань між картками", "Spacing between cards", SliderRow(_gap, " px")));
        _advancedMain.Controls.Add(CreateSetting("Внутрішній відступ", "Inner card padding", SliderRow(_innerPadding, " px")));
        _advancedMain.Controls.Add(CreateSetting("Заокруглення", "Corner rounding", SliderRow(_radius, "%")));
        _advancedMain.Controls.Add(CreateSetting("Товщина рамки", "Border thickness", SliderRow(_border, " px")));
        _advancedMain.Controls.Add(CreateSetting("Світіння рамки", "Border glow", SliderRow(_glow, "%")));
    }

    private void BuildButtons()
    {
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false, Padding = new Padding(0), AutoSize = false
        };
        _reset.Click += (_, _) => { LoadValues(AppSettings.Default with { Language = CurrentLanguage }); ApplyLive(); };
        _close.Click += (_, _) => Close();
        buttons.Controls.Add(_reset);
        buttons.Controls.Add(_close);
        buttons.Controls.Add(_status);
        _buttonBar.Controls.Add(buttons);
    }

    private void BuildAboutUi()
    {
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(30)
        };
        var title = new Label { Text = "DesktopAltTab 2.1.0 Final", AutoSize = true, Font = new Font("Segoe UI Semibold", 19f), Margin = new Padding(0, 0, 0, 14) };
        var body = new Label
        {
            Name = "AboutBody", AutoSize = true, MaximumSize = new Size(680, 0), Font = new Font("Segoe UI", 10.5f)
        };
        panel.Controls.Add(title);
        panel.Controls.Add(body);
        _aboutTab.Controls.Add(panel);
    }

    private void HookLiveEvents()
    {
        foreach (TrackBar slider in new[] { _scale, _textScale, _opacity, _speed, _gap, _innerPadding, _radius, _border, _glow })
            slider.ValueChanged += (_, _) => { UpdateSliderLabel(slider); ApplyLive(); };

        _language.SelectedIndexChanged += (_, _) => { UpdateLanguage(); ApplyLive(); };
        _fps.SelectedIndexChanged += (_, _) => ApplyLive();
        _animationStyle.SelectedIndexChanged += (_, _) => ApplyLive();
        _marquee.CheckedChanged += (_, _) => { _speed.Enabled = _marquee.Checked; ApplyLive(); };
        _animations.CheckedChanged += (_, _) => { _animationStyle.Enabled = _animations.Checked; ApplyLive(); };
        _highlightColor.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            if (_highlightColor.SelectedIndex == _highlightColor.Items.Count - 1)
            {
                using var dialog = new ColorDialog { FullOpen = true, Color = ParseColor(_customColor) };
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    _customColor = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
                else
                    _highlightColor.SelectedIndex = HighlightIndexFromKey(Settings.HighlightColor);
            }
            ApplyLive();
        };
    }

    private void ApplyLive()
    {
        if (_loading) return;
        Settings = ReadValues().Normalize();
        _onSave(Settings);
        _status.Text = CurrentLanguage == "en" ? "Applied automatically" : "Застосовано автоматично";
        _statusTimer.Stop(); _statusTimer.Start();
    }

    private AppSettings ReadValues() => new()
    {
        ScalePercent = _scale.Value,
        TextScalePercent = _textScale.Value,
        BackgroundOpacityPercent = _opacity.Value,
        CardGap = _gap.Value,
        InnerPadding = _innerPadding.Value,
        CornerRadiusPercent = _radius.Value,
        HighlightColor = HighlightKeyFromIndex(_highlightColor.SelectedIndex),
        BorderThickness = _border.Value,
        BorderGlowPercent = _glow.Value,
        FpsLimit = FpsFromIndex(_fps.SelectedIndex),
        MarqueeEnabled = _marquee.Checked,
        MarqueeSpeed = _speed.Value,
        AnimationsEnabled = _animations.Checked,
        AnimationStyle = AnimationKeyFromIndex(_animationStyle.SelectedIndex),
        Language = CurrentLanguage
    };

    private void LoadValues(AppSettings settings)
    {
        bool old = _loading; _loading = true;
        settings = settings.Normalize(); Settings = settings;
        _scale.Value = settings.ScalePercent; _textScale.Value = settings.TextScalePercent;
        _opacity.Value = settings.BackgroundOpacityPercent;
        _speed.Value = settings.MarqueeSpeed; _gap.Value = settings.CardGap;
        _innerPadding.Value = settings.InnerPadding; _radius.Value = settings.CornerRadiusPercent;
        _border.Value = settings.BorderThickness; _glow.Value = settings.BorderGlowPercent;
        _language.SelectedIndex = settings.Language == "en" ? 1 : 0;
        _highlightColor.SelectedIndex = HighlightIndexFromKey(settings.HighlightColor);
        if (settings.HighlightColor.StartsWith("#")) _customColor = settings.HighlightColor;
        _fps.SelectedIndex = FpsIndex(settings.FpsLimit);
        _animationStyle.SelectedIndex = AnimationIndex(settings.AnimationStyle);
        _marquee.Checked = settings.MarqueeEnabled; _animations.Checked = settings.AnimationsEnabled;
        _speed.Enabled = _marquee.Checked; _animationStyle.Enabled = _animations.Checked;
        foreach (TrackBar slider in _valueLabels.Keys) UpdateSliderLabel(slider);
        _loading = old;
    }

    private void UpdateLanguage()
    {
        bool en = CurrentLanguage == "en";
        Text = en ? "DesktopAltTab Settings" : "Налаштування DesktopAltTab";
        _settingsNav.Text = en ? "Settings" : "Налаштування";
        _advancedNav.Text = en ? "Advanced settings" : "Додаткові параметри";
        _aboutNav.Text = en ? "About" : "Про програму";
        UpdateNavAppearance();
        _marquee.Text = en ? "Loop long window titles" : "Прокручувати довгі назви по колу";
        _animations.Text = en ? "Enable animations" : "Увімкнути анімації";
        _hint.Text = en
            ? "Changes are applied and saved immediately. Advanced options control spacing, borders, glow and performance."
            : "Зміни застосовуються та зберігаються одразу. Додаткові параметри керують кольором виділення, відстанню, рамкою, світінням і продуктивністю.";
        _reset.Text = en ? "Defaults" : "За замовчуванням";
        _close.Text = en ? "Close" : "Закрити";

        UpdateTaggedTextRecursive(_main, en);
        UpdateTaggedTextRecursive(_advancedMain, en);

        Control? body = _aboutTab.Controls.Find("AboutBody", true).FirstOrDefault();
        if (body is Label about)
            about.Text = en
                ? "DesktopAltTab is a fast, highly customizable Alt+Tab replacement for Windows 10 and Windows 11.\n\nKey features\n• Adaptive free-flow layout that respects real window proportions\n• Dedicated Desktop card\n• Keyboard and mouse navigation\n• Close buttons directly inside Alt+Tab\n• Live settings preview\n• Custom colors, text scale, opacity, spacing, rounding, borders, glow, animation style and FPS\n\nCreated by Stas Gryazyuka with assistance from OpenAI ChatGPT.\n\nAll settings and logs are stored locally in %LocalAppData%\\DesktopAltTab. The app does not require an internet connection."
                : "DesktopAltTab — швидка та гнучко налаштовувана заміна Alt+Tab для Windows 10 і Windows 11.\n\nОсновні можливості\n• Адаптивна вільна розкладка, що враховує реальні пропорції вікон\n• Окрема картка робочого столу\n• Керування клавіатурою та мишею\n• Кнопки закриття прямо в Alt+Tab\n• Живий перегляд налаштувань\n• Власні кольори, масштаб тексту, прозорість, відстані, заокруглення, рамки, світіння, тип анімації та FPS\n\nСтворено Стасом Грязюкою за допомогою OpenAI ChatGPT.\n\nУсі налаштування та журнали зберігаються локально у %LocalAppData%\\DesktopAltTab. Підключення до інтернету не потрібне.";
    }

    private static void UpdateTaggedTextRecursive(Control root, bool en)
    {
        if (root.Tag is ValueTuple<string,string> texts) root.Text = en ? texts.Item2 : texts.Item1;
        foreach (Control child in root.Controls) UpdateTaggedTextRecursive(child, en);
    }

    private Control CreateSetting(string uk, string en, Control control)
    {
        var panel = new TableLayoutPanel { Width = 720, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 3, 0, 5) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48));
        var label = new Label { Text = CurrentLanguage == "en" ? en : uk, AutoSize = true, MaximumSize = new Size(350, 0), Margin = new Padding(0, 8, 10, 4), Tag = (uk, en) };
        panel.Controls.Add(label, 0, 0); panel.Controls.Add(control, 1, 0);
        return panel;
    }

    private Control SliderRow(TrackBar slider, string suffix)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        slider.Width = 250;
        var value = new Label { AutoSize = false, Width = 82, Height = 28, Margin = new Padding(6, 8, 0, 0), TextAlign = ContentAlignment.MiddleLeft, Tag = suffix };
        _valueLabels[slider] = value;
        panel.Controls.Add(slider); panel.Controls.Add(value);
        return panel;
    }

    private void UpdateSliderLabel(TrackBar slider)
    {
        if (_valueLabels.TryGetValue(slider, out Label? label))
            label.Text = $"{slider.Value}{label.Tag}";
    }

    public void RestoreAndActivate()
    {
        if (IsDisposed) return;
        EnsureUsableWindow();
        Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(work.Left + Math.Max(0, (work.Width - Width) / 2), work.Top + Math.Max(0, (work.Height - Height) / 2));
        if (!Visible) Show();
        BringToFront(); Activate();
    }

    private void EnsureUsableWindow()
    {
        if (IsDisposed || Disposing) return;
        if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
        if (Width < 760 || Height < 680) ClientSize = new Size(820, 760);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020;
        if (m.Msg == WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == SC_MINIMIZE)
        { BeginInvoke(RestoreAndActivate); return; }
        base.WndProc(ref m);
    }

    private void ShowPage(int index)
    {
        _activePage = Math.Clamp(index, 0, 2);
        SuspendLayout();
        _contentHost.SuspendLayout();
        try
        {
            // Keep all pages created and themed. Only change Z-order to avoid
            // the white native-control flash that occurred when Visible was toggled.
            _settingsTab.Visible = true;
            _advancedTab.Visible = true;
            _aboutTab.Visible = true;
            if (_activePage == 0)
            {
                _settingsTab.BringToFront();
                _main.AutoScrollPosition = Point.Empty;
            }
            else if (_activePage == 1)
            {
                _advancedTab.BringToFront();
                _advancedMain.AutoScrollPosition = Point.Empty;
            }
            else _aboutTab.BringToFront();
            UpdateNavAppearance();
        }
        finally
        {
            _contentHost.ResumeLayout(false);
            ResumeLayout(false);
        }
        Invalidate(false);
    }

    private void UpdateNavAppearance()
    {
        bool dark = WindowsTheme.IsDarkAppTheme();
        Color selectedBack = dark ? Color.FromArgb(55, 55, 58) : Color.White;
        Color normalBack = dark ? Color.FromArgb(32, 32, 34) : Color.FromArgb(235, 235, 235);
        Color text = dark ? Color.White : Color.FromArgb(25, 25, 25);
        Color border = dark ? Color.FromArgb(82, 82, 88) : Color.FromArgb(170, 170, 170);
        Button[] buttons = { _settingsNav, _advancedNav, _aboutNav };
        for (int i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            button.BackColor = i == _activePage ? selectedBack : normalBack;
            button.ForeColor = text;
            button.FlatAppearance.BorderColor = border;
            button.FlatAppearance.BorderSize = i == _activePage ? 2 : 1;
        }
    }

    private static Button NavButton() => new()
    {
        Dock = DockStyle.Fill,
        Margin = new Padding(0),
        FlatStyle = FlatStyle.Flat,
        UseVisualStyleBackColor = false,
        TextAlign = ContentAlignment.MiddleCenter,
        AutoEllipsis = false,
        Font = new Font("Segoe UI Semibold", 9.5f)
    };

    private void ApplyWindowTheme()
    {
        bool dark = WindowsTheme.IsDarkAppTheme();
        ApplyImmersiveTitleBar(dark);
        Color formBack = dark ? Color.FromArgb(24, 24, 26) : SystemColors.Control;
        Color panelBack = dark ? Color.FromArgb(31, 31, 34) : SystemColors.Window;
        Color text = dark ? Color.FromArgb(245, 245, 245) : SystemColors.ControlText;
        Color muted = dark ? Color.FromArgb(175, 175, 180) : SystemColors.GrayText;
        Color inputBack = dark ? Color.FromArgb(46, 46, 50) : SystemColors.Window;
        Color buttonBack = dark ? Color.FromArgb(52, 52, 56) : SystemColors.Control;

        BackColor = formBack;
        ForeColor = text;
        _rootLayout.BackColor = formBack;
        _navBar.BackColor = formBack;
        _contentHost.BackColor = panelBack;
        _settingsTab.BackColor = panelBack;
        _advancedTab.BackColor = panelBack;
        _aboutTab.BackColor = panelBack;
        _main.BackColor = panelBack;
        _advancedMain.BackColor = panelBack;
        _buttonBar.BackColor = formBack;
        _hint.ForeColor = muted;

        ApplyThemeRecursive(this, dark, panelBack, inputBack, buttonBack, text);
        _settingsTab.BackColor = panelBack;
        _advancedTab.BackColor = panelBack;
        _aboutTab.BackColor = panelBack;
        _status.ForeColor = dark ? Color.FromArgb(105, 220, 135) : Color.ForestGreen;
        UpdateNavAppearance();
    }


    private void ApplyImmersiveTitleBar(bool dark)
    {
        if (!IsHandleCreated) return;
        int enabled = dark ? 1 : 0;
        // Windows 10 20H1+ / Windows 11. Attribute 19 is used as a fallback
        // by older Windows 10 builds. Reapply on activation/deactivation so the
        // non-client title bar never falls back to a bright inactive color.
        if (Native.DwmSetWindowAttribute(Handle, 20, ref enabled, sizeof(int)) != 0)
            Native.DwmSetWindowAttribute(Handle, 19, ref enabled, sizeof(int));
    }

    private static void ApplyThemeRecursive(Control root, bool dark, Color panelBack, Color inputBack, Color buttonBack, Color text)
    {
        foreach (Control child in root.Controls)
        {
            switch (child)
            {
                case TabPage:
                case FlowLayoutPanel:
                case TableLayoutPanel:
                case Panel:
                    child.BackColor = panelBack;
                    child.ForeColor = text;
                    break;
                case Button button:
                    button.UseVisualStyleBackColor = false;
                    button.FlatStyle = FlatStyle.Flat;
                    button.FlatAppearance.BorderColor = dark ? Color.FromArgb(82, 82, 88) : Color.FromArgb(170, 170, 170);
                    button.BackColor = buttonBack;
                    button.ForeColor = text;
                    break;
                case ComboBox combo:
                    combo.FlatStyle = FlatStyle.Flat;
                    combo.BackColor = inputBack;
                    combo.ForeColor = text;
                    break;
                case TrackBar track:
                    track.BackColor = panelBack;
                    track.ForeColor = text;
                    break;
                case CheckBox check:
                    check.BackColor = panelBack;
                    check.ForeColor = text;
                    break;
                case Label label when label != null:
                    if (label.ForeColor != Color.ForestGreen)
                        label.ForeColor = text;
                    label.BackColor = Color.Transparent;
                    break;
            }
            ApplyThemeRecursive(child, dark, panelBack, inputBack, buttonBack, text);
        }
    }

    private string CurrentLanguage => _language.SelectedIndex == 1 ? "en" : "uk";
    private string HighlightKeyFromIndex(int index)
    {
        string[] keys = { "WindowsBlue", "White", "Gray", "Silver", "Cyan", "SkyBlue", "Navy", "Green", "Lime", "Emerald", "Yellow", "Orange", "Gold", "Red", "Crimson", "Pink", "Purple", "Violet" };
        if (index >= keys.Length) return _customColor;
        return index >= 0 ? keys[index] : "White";
    }
    private static int HighlightIndexFromKey(string key)
    {
        string[] keys = { "WindowsBlue", "White", "Gray", "Silver", "Cyan", "SkyBlue", "Navy", "Green", "Lime", "Emerald", "Yellow", "Orange", "Gold", "Red", "Crimson", "Pink", "Purple", "Violet" };
        int i = Array.IndexOf(keys, key); return i >= 0 ? i : keys.Length;
    }
    private static int FpsFromIndex(int i) => i switch { 0 => 30, 1 => 60, 2 => 120, _ => 0 };
    private static int FpsIndex(int fps) => fps switch { 30 => 0, 60 => 1, 120 => 2, _ => 3 };
    private static string AnimationKeyFromIndex(int i) => i switch { 0 => "None", 2 => "Smooth", 3 => "Fast", 4 => "Soft", _ => "Windows" };
    private static int AnimationIndex(string key) => key switch { "None" => 0, "Smooth" => 2, "Fast" => 3, "Soft" => 4, _ => 1 };
    private static Color ParseColor(string key)
    {
        try { return ColorTranslator.FromHtml(key); } catch { return Color.White; }
    }
    private static TrackBar Slider(int min, int max, int change) => new()
    {
        Minimum = min, Maximum = max, TickFrequency = Math.Max(1, change * 2),
        SmallChange = change, LargeChange = change, AutoSize = true
    };
}

internal sealed class WindowItem : IDisposable
{
    public nint Hwnd { get; init; }
    public string Title { get; init; } = "";
    public Icon? Icon { get; init; }
    public bool IsDesktop { get; init; }

    public static WindowItem Desktop() => new()
    {
        IsDesktop = true,
        Title = "Рабочий стол"
    };

    public static WindowItem FromWindow(nint hwnd) => new()
    {
        Hwnd = hwnd,
        Title = WindowEnumerator.GetTitle(hwnd),
        Icon = WindowEnumerator.GetWindowIcon(hwnd)
    };

    public void Dispose()
    {
        Icon?.Dispose();
    }
}

internal static class DesktopCapture
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int SPI_GETDESKWALLPAPER = 0x0073;

    public static Bitmap? CaptureScreen(Rectangle bounds)
    {
        try
        {
            var bitmap = new Bitmap(Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
            using Graphics graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public static Bitmap? LoadFastDesktopPreview()
    {
        Bitmap? wallpaper = LoadCurrentWallpaper();
        return wallpaper ?? CreateFallbackDesktop();
    }

    public static Bitmap? CaptureCleanDesktop()
    {
        // Сначала пробуем получить кадр непосредственно от окна рабочего стола.
        // Это не захватывает открытые приложения и работает также с частью
        // живых обоев, включая Wallpaper Engine, когда его окно доступно DWM/GDI.
        Rectangle primaryBounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

        foreach (nint hwnd in FindDesktopHosts())
        {
            Bitmap? captured = CapturePrimaryMonitorFromDesktopHost(hwnd, primaryBounds);
            if (captured is not null && !LooksBlank(captured))
                return captured;

            captured?.Dispose();
        }

        // Запасной вариант для обычных статичных обоев Windows.
        Bitmap? wallpaper = LoadCurrentWallpaper();
        if (wallpaper is not null)
            return wallpaper;

        return CreateFallbackDesktop();
    }

    private static IEnumerable<nint> FindDesktopHosts()
    {
        var handles = new List<nint>();

        Native.EnumWindows((hwnd, _) =>
        {
            var className = new StringBuilder(256);
            Native.GetClassName(hwnd, className, className.Capacity);

            if (className.ToString() is "WorkerW" or "Progman")
                handles.Add(hwnd);

            return true;
        }, 0);

        // WorkerW обычно содержит Wallpaper Engine, Progman — стандартные обои.
        return handles.OrderBy(h => GetClassName(h) == "WorkerW" ? 0 : 1);
    }

    private static string GetClassName(nint hwnd)
    {
        var builder = new StringBuilder(256);
        Native.GetClassName(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    private static Bitmap? CapturePrimaryMonitorFromDesktopHost(nint hwnd, Rectangle primaryBounds)
    {
        if (hwnd == 0 || !Native.GetWindowRect(hwnd, out Native.RECT nativeRect))
            return null;

        Rectangle hostBounds = Rectangle.FromLTRB(
            nativeRect.Left,
            nativeRect.Top,
            nativeRect.Right,
            nativeRect.Bottom);

        if (hostBounds.Width < 100 || hostBounds.Height < 100)
            return null;

        Rectangle intersection = Rectangle.Intersect(hostBounds, primaryBounds);
        if (intersection.Width < 100 || intersection.Height < 100)
            return null;

        using var fullDesktop = new Bitmap(hostBounds.Width, hostBounds.Height);
        using Graphics graphics = Graphics.FromImage(fullDesktop);
        nint hdc = graphics.GetHdc();

        try
        {
            if (!Native.PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT))
                return null;
        }
        finally
        {
            graphics.ReleaseHdc(hdc);
        }

        Rectangle crop = new(
            intersection.Left - hostBounds.Left,
            intersection.Top - hostBounds.Top,
            intersection.Width,
            intersection.Height);

        var result = new Bitmap(primaryBounds.Width, primaryBounds.Height);
        using Graphics output = Graphics.FromImage(result);
        output.Clear(Color.Black);
        output.DrawImage(
            fullDesktop,
            new Rectangle(
                intersection.Left - primaryBounds.Left,
                intersection.Top - primaryBounds.Top,
                intersection.Width,
                intersection.Height),
            crop,
            GraphicsUnit.Pixel);

        return result;
    }

    private static Bitmap? LoadCurrentWallpaper()
    {
        try
        {
            var path = new StringBuilder(1024);
            if (!Native.SystemParametersInfo(SPI_GETDESKWALLPAPER, path.Capacity, path, 0))
                return null;

            string file = path.ToString();
            if (!File.Exists(file))
                return null;

            using Image source = Image.FromFile(file);
            return new Bitmap(source);
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksBlank(Bitmap bitmap)
    {
        try
        {
            Color first = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
            int different = 0;

            for (int y = 1; y <= 4; y++)
            {
                for (int x = 1; x <= 6; x++)
                {
                    Color sample = bitmap.GetPixel(bitmap.Width * x / 7, bitmap.Height * y / 5);
                    if (Math.Abs(sample.R - first.R) + Math.Abs(sample.G - first.G) + Math.Abs(sample.B - first.B) > 18)
                        different++;
                }
            }

            return different < 2 && first.GetBrightness() < 0.03f;
        }
        catch
        {
            return true;
        }
    }

    private static Bitmap CreateFallbackDesktop()
    {
        Size size = Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080);
        var bitmap = new Bitmap(size.Width, size.Height);
        using Graphics g = Graphics.FromImage(bitmap);
        using var brush = new LinearGradientBrush(
            new Rectangle(Point.Empty, size),
            Color.FromArgb(18, 35, 62),
            Color.FromArgb(8, 12, 22),
            35f);
        g.FillRectangle(brush, 0, 0, size.Width, size.Height);
        return bitmap;
    }
}

internal static class IconFactory
{
    public static Icon CreateTrayIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using Graphics g = Graphics.FromImage(bitmap);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Две перекрывающиеся карточки — читаются даже в системном трее 16x16.
        using var backBrush = new SolidBrush(Color.FromArgb(38, 96, 190));
        using var frontBrush = new SolidBrush(Color.FromArgb(69, 145, 255));
        using var edge = new Pen(Color.FromArgb(238, 245, 255), 1.8f);
        using var accent = new Pen(Color.White, 2f);

        using GraphicsPath back = RoundedRect(new Rectangle(4, 5, 21, 17), 3);
        using GraphicsPath front = RoundedRect(new Rectangle(8, 10, 20, 17), 3);

        g.FillPath(backBrush, back);
        g.DrawPath(edge, back);
        g.FillPath(frontBrush, front);
        g.DrawPath(edge, front);
        g.DrawLine(accent, 12, 15, 24, 15);

        nint hIcon = bitmap.GetHicon();

        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            Native.DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        int diameter = radius * 2;
        var path = new GraphicsPath();

        path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();

        return path;
    }
}

internal static class WindowEnumerator
{
    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TextInputHost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "LockApp"
    };

    private static readonly HashSet<string> IgnoredTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows Input Experience",
        "Интерфейс ввода Windows"
    };

    public static IEnumerable<nint> GetAltTabWindows()
    {
        var windows = new List<nint>();
        int ownProcessId = Environment.ProcessId;

        Native.EnumWindows((hwnd, _) =>
        {
            if (!Native.IsWindowVisible(hwnd))
                return true;

            string title = GetTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            if (IgnoredTitles.Contains(title))
                return true;

            Native.GetWindowThreadProcessId(hwnd, out uint processId);
            if (processId == ownProcessId)
                return true;

            string processName = GetProcessName(processId);
            if (IgnoredProcesses.Contains(processName))
                return true;

            nint exStyle = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
            nint owner = Native.GetWindow(hwnd, Native.GW_OWNER);

            bool toolWindow = ((long)exStyle & Native.WS_EX_TOOLWINDOW) != 0;
            bool appWindow = ((long)exStyle & Native.WS_EX_APPWINDOW) != 0;

            if (toolWindow)
                return true;

            if (owner != 0 && !appWindow)
                return true;

            string className = GetClass(hwnd);
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                return true;

            if (Native.DwmGetWindowAttribute(
                    hwnd,
                    Native.DWMWA_CLOAKED,
                    out int cloaked,
                    Marshal.SizeOf<int>()) == 0 &&
                cloaked != 0)
            {
                return true;
            }

            windows.Add(hwnd);
            return true;
        }, 0);

        return windows;
    }

    public static Size GetSourceSize(nint hwnd)
    {
        if (hwnd == 0)
            return new Size(16, 9);

        // Для свёрнутого окна DWM иногда сообщает размер иконки или сильно
        // уменьшенного кадра. Берём сохранённый нормальный размер окна.
        if (Native.IsIconic(hwnd))
        {
            var placement = new Native.WINDOWPLACEMENT
            {
                length = Marshal.SizeOf<Native.WINDOWPLACEMENT>()
            };

            if (Native.GetWindowPlacement(hwnd, ref placement))
            {
                int width = Math.Max(1, placement.rcNormalPosition.Right - placement.rcNormalPosition.Left);
                int height = Math.Max(1, placement.rcNormalPosition.Bottom - placement.rcNormalPosition.Top);

                if (width > 50 && height > 50)
                    return new Size(width, height);
            }
        }

        // DwmRegisterThumbnail для каждого окна во время открытия заметно тормозит
        // на системах с большим числом окон. Для раскладки достаточно фактической
        // рамки окна, которую можно получить одним дешёвым вызовом.
        if (Native.DwmGetWindowAttribute(
                hwnd,
                Native.DWMWA_EXTENDED_FRAME_BOUNDS,
                out Native.RECT frameRect,
                Marshal.SizeOf<Native.RECT>()) == 0)
        {
            int frameWidth = Math.Max(1, frameRect.Right - frameRect.Left);
            int frameHeight = Math.Max(1, frameRect.Bottom - frameRect.Top);
            if (frameWidth > 50 && frameHeight > 50)
                return new Size(frameWidth, frameHeight);
        }

        if (Native.GetWindowRect(hwnd, out Native.RECT rect))
        {
            int width = Math.Max(1, rect.Right - rect.Left);
            int height = Math.Max(1, rect.Bottom - rect.Top);
            return new Size(width, height);
        }

        return new Size(16, 9);
    }

    public static void ForceActivate(nint hwnd)
    {
        if (hwnd == 0 || !Native.IsWindow(hwnd))
            return;

        if (Native.IsIconic(hwnd))
            Native.ShowWindowAsync(hwnd, Native.SW_RESTORE);
        else
            Native.ShowWindowAsync(hwnd, Native.SW_SHOW);

        nint foreground = Native.GetForegroundWindow();
        uint currentThread = Native.GetCurrentThreadId();
        uint foregroundThread = foreground != 0
            ? Native.GetWindowThreadProcessId(foreground, out _)
            : 0;
        uint targetThread = Native.GetWindowThreadProcessId(hwnd, out _);

        bool attachedForeground = false;
        bool attachedTarget = false;

        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
                attachedForeground = Native.AttachThreadInput(currentThread, foregroundThread, true);

            if (targetThread != 0 && targetThread != currentThread)
                attachedTarget = Native.AttachThreadInput(currentThread, targetThread, true);

            Native.BringWindowToTop(hwnd);
            Native.SetForegroundWindow(hwnd);
            Native.SetFocus(hwnd);
        }
        finally
        {
            if (attachedTarget)
                Native.AttachThreadInput(currentThread, targetThread, false);

            if (attachedForeground)
                Native.AttachThreadInput(currentThread, foregroundThread, false);
        }
    }

    public static string GetTitle(nint hwnd)
    {
        int length = Native.GetWindowTextLength(hwnd);
        var builder = new StringBuilder(length + 1);
        Native.GetWindowText(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    public static Icon? GetWindowIcon(nint hwnd)
    {
        nint iconHandle = Native.SendMessage(hwnd, Native.WM_GETICON, Native.ICON_SMALL2, 0);

        if (iconHandle == 0)
            iconHandle = Native.SendMessage(hwnd, Native.WM_GETICON, Native.ICON_SMALL, 0);

        if (iconHandle == 0)
            iconHandle = Native.GetClassLongPtr(hwnd, Native.GCLP_HICONSM);

        if (iconHandle == 0)
            return null;

        try
        {
            using Icon temporary = Icon.FromHandle(iconHandle);
            return (Icon)temporary.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static string GetClass(nint hwnd)
    {
        var builder = new StringBuilder(256);
        Native.GetClassName(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    private static string GetProcessName(uint processId)
    {
        try
        {
            using Process process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch
        {
            return "";
        }
    }
}

internal static class DesktopController
{
    public static void MinimizeWindowsOnPrimaryMonitor()
    {
        Rectangle primary = Screen.PrimaryScreen!.Bounds;
        nint monitor = Native.MonitorFromPoint(
            new Native.POINT(primary.Left, primary.Top),
            Native.MONITOR_DEFAULTTONEAREST);

        Native.EnumWindows((hwnd, _) =>
        {
            if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd))
                return true;

            string className = GetClass(hwnd);
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                return true;

            nint windowMonitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);

            if (windowMonitor == monitor)
                Native.ShowWindowAsync(hwnd, Native.SW_MINIMIZE);

            return true;
        }, 0);
    }

    public static void FocusDesktop()
    {
        nint progman = Native.FindWindow("Progman", null);

        if (progman != 0)
            Native.SetForegroundWindow(progman);
    }

    private static string GetClass(nint hwnd)
    {
        var builder = new StringBuilder(256);
        Native.GetClassName(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }
}

internal sealed class LowLevelKeyboardHook : IDisposable
{
    public delegate bool KeyEventHandler(int vkCode, bool keyDown, bool injected);
    public event KeyEventHandler? KeyEvent;

    private Native.LowLevelKeyboardProc? _proc;
    private nint _hook;

    public void Start()
    {
        _proc = Callback;

        using Process process = Process.GetCurrentProcess();
        using ProcessModule module = process.MainModule!;

        _hook = Native.SetWindowsHookEx(
            Native.WH_KEYBOARD_LL,
            _proc,
            Native.GetModuleHandle(module.ModuleName),
            0);

        if (_hook == 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private nint Callback(int nCode, nint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0)
            {
            Native.KBDLLHOOKSTRUCT data =
                Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);

            bool keyDown = wParam == Native.WM_KEYDOWN || wParam == Native.WM_SYSKEYDOWN;
            bool keyUp = wParam == Native.WM_KEYUP || wParam == Native.WM_SYSKEYUP;

            if (keyDown || keyUp)
            {
                bool injected = (data.flags & Native.LLKHF_INJECTED) != 0;

                if (KeyEvent?.Invoke((int)data.vkCode, keyDown, injected) == true)
                    return 1;
            }
        }

            return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            AppLog.Error("Low-level keyboard hook callback failed", ex);
            return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
        }
    }

    public void Dispose()
    {
        if (_hook == 0)
            return;

        Native.UnhookWindowsHookEx(_hook);
        _hook = 0;
    }
}

internal static class Native
{
    public const int WH_KEYBOARD_LL = 13;

    public const int WM_KEYDOWN = 0x0100;
    public const int WM_CLOSE = 0x0010;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;
    public const uint LLKHF_INJECTED = 0x10;

    public const int VK_TAB = 0x09;
    public const int VK_SHIFT = 0x10;
    public const int VK_RETURN = 0x0D;
    public const int VK_CONTROL = 0x11;
    public const int VK_F12 = 0x7B;
    public const int VK_P = 0x50;
    public const int VK_SNAPSHOT = 0x2C;
    public const int VK_ESCAPE = 0x1B;
    public const int VK_LEFT = 0x25;
    public const int VK_UP = 0x26;
    public const int VK_RIGHT = 0x27;
    public const int VK_DOWN = 0x28;
    public const int VK_LMENU = 0xA4;
    public const int VK_RMENU = 0xA5;

    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_APPWINDOW = 0x00040000L;
    public const uint GW_OWNER = 4;

    public const int SW_SHOW = 5;
    public const int SW_MINIMIZE = 6;
    public const int SW_RESTORE = 9;

    public const int WM_GETICON = 0x007F;
    public const int ICON_SMALL = 0;
    public const int ICON_SMALL2 = 2;
    public const int GCLP_HICONSM = -34;

    public const uint MONITOR_DEFAULTTONEAREST = 2;

    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    public const int DWMWA_CLOAKED = 14;
    public const uint DWM_TNP_RECTDESTINATION = 0x00000001;
    public const uint DWM_TNP_RECTSOURCE = 0x00000002;
    public const uint DWM_TNP_OPACITY = 0x00000004;
    public const uint DWM_TNP_VISIBLE = 0x00000008;
    public const uint DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;

    public delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    public delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public readonly struct POINT
    {
        public readonly int X;
        public readonly int Y;

        public POINT(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public RECT(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }


    [StructLayout(LayoutKind.Sequential)]
    public struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;

        [MarshalAs(UnmanagedType.Bool)]
        public bool fVisible;

        [MarshalAs(UnmanagedType.Bool)]
        public bool fSourceClientAreaOnly;
    }

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(nint hwnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextLength(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(nint hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(nint hwnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    public static extern nint GetWindow(nint hwnd, uint command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern nint SetFocus(nint hwnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(nint hwnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindowAsync(nint hwnd, int command);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachState);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern nint FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    public static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(nint hwnd, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    public static extern nint GetClassLongPtr(nint hwnd, int index);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    public static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll")]
    public static extern nint MonitorFromPoint(POINT point, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern nint SetWindowsHookEx(
        int idHook,
        LowLevelKeyboardProc callback,
        nint module,
        uint threadId);

    [DllImport("user32.dll")]
    public static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    public static extern nint CallNextHookEx(nint hook, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    public static extern nint GetDesktopWindow();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern nint GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int valueSize);

    [DllImport("dwmapi.dll")]
    public static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUnregisterThumbnail(nint thumbnail);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUpdateThumbnailProperties(
        nint thumbnail,
        ref DWM_THUMBNAIL_PROPERTIES properties);

    [DllImport("dwmapi.dll")]
    public static extern int DwmQueryThumbnailSourceSize(
        nint thumbnail,
        out SIZE size);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(
        nint hwnd,
        int attribute,
        out int value,
        int valueSize);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(
        nint hwnd,
        int attribute,
        out RECT value,
        int valueSize);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool SystemParametersInfo(uint action, int parameter, StringBuilder value, uint flags);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(nint hIcon);
}



internal static class AppLog
{
    private static readonly object Sync = new();
    private static string? _logPath;

    public static void Initialize()
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DesktopAltTab");
            Directory.CreateDirectory(directory);
            _logPath = Path.Combine(directory, "DesktopAltTab.log");
            TrimIfNeeded();
            Write("DesktopAltTab 1.0 Stable started.");
        }
        catch
        {
            _logPath = null;
        }
    }

    public static void Error(string message, Exception? exception = null)
    {
        string details = exception is null ? message : $"{message}: {exception}";
        Write(details);
    }

    internal static void Write(string message)
    {
        if (string.IsNullOrWhiteSpace(_logPath))
            return;

        try
        {
            lock (Sync)
                File.AppendAllText(_logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never affect Alt+Tab.
        }
    }

    private static void TrimIfNeeded()
    {
        if (string.IsNullOrWhiteSpace(_logPath) || !File.Exists(_logPath))
            return;

        var info = new FileInfo(_logPath);
        if (info.Length <= 1_000_000)
            return;

        string backup = _logPath + ".old";
        File.Delete(backup);
        File.Move(_logPath, backup);
    }
}


internal static class WindowsTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsDarkAppTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, false);
            object? value = key?.GetValue("AppsUseLightTheme");
            return value is int lightTheme && lightTheme == 0;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    public TrayMenuRenderer(bool dark) : base(new TrayMenuColorTable(dark))
    {
        RoundedEdges = true;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = ((TrayMenuColorTable)ColorTable).Dark
            ? Color.White
            : Color.FromArgb(24, 24, 24);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        Color line = ((TrayMenuColorTable)ColorTable).Dark
            ? Color.FromArgb(68, 68, 68)
            : Color.FromArgb(220, 220, 220);
        int y = e.Item.ContentRectangle.Height / 2;
        using var pen = new Pen(line);
        e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
    }
}

internal sealed class TrayMenuColorTable : ProfessionalColorTable
{
    public bool Dark { get; }

    public TrayMenuColorTable(bool dark)
    {
        Dark = dark;
        UseSystemColors = false;
    }

    private Color Background => Dark ? Color.FromArgb(32, 32, 32) : Color.White;
    private Color Hover => Dark ? Color.FromArgb(58, 58, 58) : Color.FromArgb(232, 232, 232);
    private Color Border => Dark ? Color.FromArgb(76, 76, 76) : Color.FromArgb(205, 205, 205);

    public override Color ToolStripDropDownBackground => Background;
    public override Color ImageMarginGradientBegin => Background;
    public override Color ImageMarginGradientMiddle => Background;
    public override Color ImageMarginGradientEnd => Background;
    public override Color MenuBorder => Border;
    public override Color MenuItemBorder => Hover;
    public override Color MenuItemSelected => Hover;
    public override Color MenuItemSelectedGradientBegin => Hover;
    public override Color MenuItemSelectedGradientEnd => Hover;
    public override Color MenuItemPressedGradientBegin => Hover;
    public override Color MenuItemPressedGradientMiddle => Hover;
    public override Color MenuItemPressedGradientEnd => Hover;
    public override Color CheckBackground => Hover;
    public override Color CheckSelectedBackground => Hover;
    public override Color CheckPressedBackground => Hover;
    public override Color SeparatorDark => Border;
    public override Color SeparatorLight => Background;
}

internal static class AutostartManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DesktopAltTabPro";

    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            string? value = key?.GetValue(ValueName) as string;
            string currentPath = Environment.ProcessPath ?? "";

            return !string.IsNullOrWhiteSpace(value) &&
                   !string.IsNullOrWhiteSpace(currentPath) &&
                   value.Contains(currentPath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void Enable()
    {
        string? path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
            return;

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(ValueName, "\"" + path + "\"");
    }

    public static void Disable()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        key?.DeleteValue(ValueName, false);
    }
}
