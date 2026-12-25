using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CampusNetwork.Models;
using CampusNetwork.Services;
using Wpf.Ui;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace CampusNetwork;

public partial class MainWindow : FluentWindow
{
    private readonly ScriptHostService _host;
    private readonly NativeNetworkStatusService _statusService;
    private readonly DispatcherTimer _timer;
    private readonly SnackbarService _snackbar = new();
    private readonly FluentRevealController _reveal;

    private NetworkStatusSnapshot? _lastStatus;
    private bool _reallyExiting;
    private int _statusPollBusy;
    private int _actionBusyCount;
    private bool _closeButtonAllowed = true;
    private bool _isDark;
    private int _backdropIndex; // 0 = Acrylic, 1 = Mica, 2 = Tabbed
    private bool _isGameTab;
    private bool _highBandwidth;
    private bool _filterKeyOnly;
    private bool _pulseRunning;
    private string _dialSpeed = "—";
    private string _wifiSpeed = "—";
    private bool _updateCheckBusy;
    private (string NewExePath, string TargetExePath, string Version)? _pendingUpdate;

    private readonly List<(string Time, string Text, LogLevel Level)> _logEntries = new();

    public MainWindow(ScriptHostService host)
    {
        InitializeComponent();
        _host = host;
        _statusService = new NativeNetworkStatusService(_host.StatusFile);
        _snackbar.SetSnackbarPresenter(RootSnackbar);
        _reveal = new FluentRevealController(this);
        var savedUi = UiSettingsService.Load();
        _isDark = savedUi.IsDark;
        _backdropIndex = savedUi.BackdropIndex;
        WindowBackdropType = _backdropIndex switch
        {
            1 => WindowBackdropType.Mica,
            2 => WindowBackdropType.Tabbed,
            _ => WindowBackdropType.Acrylic
        };
        BtnCheckUpdate.ToolTip = $"检查更新（当前 v{UpdateService.CurrentVersionText}，自动走 GitHub / 国内镜像）";

        if (File.Exists(_host.IconPath))
        {
            try { Icon = new BitmapImage(new Uri(_host.IconPath)); } catch { }
        }

        _host.LogEmitted += (msg, level) => Dispatcher.BeginInvoke(() => AppendLogUi(msg, level));
        _host.RedialStateChanged += () => Dispatcher.BeginInvoke(UpdateUiFromState);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _timer.Tick += async (_, _) => await OnTimerTickAsync();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProcHook);
    }

    private static IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WmNcActivate)
        {
            // Keep the native DWM backdrop (Acrylic / Mica / Tabbed) in its active appearance
            // even when the window loses focus, avoiding the opaque white/gray unfocused fallback.
            handled = true;
            return Win32Native.DefWindowProcW(hwnd, msg, new IntPtr(1), lParam);
        }
        return IntPtr.Zero;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyCurrentAppearance();
        _reveal.AttachAll();
        EmitLog("界面已就绪（WPF-UI 4.3 Fluent Design 2 · 实时探照灯光效 · 异步状态引擎）。", LogLevel.Normal);

        _timer.Start();
        await RefreshStatusAsync(forceWifiPing: true);
        _ = LoadAutoStartAsync();

        if (_lastStatus != null && !_lastStatus.WifiAlive)
        {
            EmitLog("提示：当前未检测到可用 Wi-Fi 热点 —— 游戏模式暂不可用，重拨与测速功能正常。", LogLevel.Warning);
        }
    }

    // ==================== Toast Snackbar ====================

    private void ShowToast(string title, string message, ControlAppearance appearance, SymbolRegular icon, int seconds = 3)
    {
        try
        {
            _snackbar.Show(
                title,
                message,
                appearance,
                new SymbolIcon(icon) { FontSize = 18 },
                TimeSpan.FromSeconds(seconds));
        }
        catch { }
    }

    // ==================== Theme, Backdrop & Animated Tabs ====================

    private static readonly Color BrandAccentLight = Color.FromRgb(0x00, 0x78, 0xD4); // Crisp Win11 Azure Blue
    private static readonly Color BrandAccentDark = Color.FromRgb(0x38, 0xBD, 0xF8);  // Luminous Sky Blue on Dark
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");
    private static readonly FontFamily UiFont = new("Microsoft YaHei UI");
    private bool _accentBootstrapped;

    private void ApplyCurrentAppearance()
    {
        var theme = _isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        var backdrop = _backdropIndex switch
        {
            1 => WindowBackdropType.Mica,
            2 => WindowBackdropType.Tabbed,
            _ => WindowBackdropType.Acrylic
        };
        WindowBackdropType = backdrop;

        // Apply our curated Win11 Fluent Blue BEFORE (re)loading the theme dictionary so Light.xaml's
        // StaticResource accent brushes never stay stuck on Windows' wallpaper color on first boot.
        ApplicationAccentColorManager.Apply(_isDark ? BrandAccentDark : BrandAccentLight, theme);
        if (!_accentBootstrapped)
        {
            _accentBootstrapped = true;
            var flip = theme == ApplicationTheme.Light ? ApplicationTheme.Dark : ApplicationTheme.Light;
            ApplicationThemeManager.Apply(flip, backdrop, updateAccent: false);
        }
        ApplicationThemeManager.Apply(theme, backdrop, updateAccent: false);
        ApplicationAccentColorManager.Apply(_isDark ? BrandAccentDark : BrandAccentLight, theme);

        BtnTheme.Content = _isDark ? "浅色" : "暗夜";
        BtnTheme.Icon = new SymbolIcon(_isDark ? SymbolRegular.WeatherSunny20 : SymbolRegular.WeatherMoon20);
        BtnBackdrop.Content = _backdropIndex switch
        {
            1 => "云母",
            2 => "深云母",
            _ => "磨砂"
        };

        // Update exit button rose tint for light/dark readability
        var rose = new SolidColorBrush(_isDark ? Color.FromRgb(251, 113, 133) : Color.FromRgb(225, 29, 72));
        BtnExit.Foreground = rose;
        BtnExit.Icon = new SymbolIcon(SymbolRegular.SignOut20) { Foreground = rose };
        _reveal.SetDarkMode(_isDark);
    }

    private void SaveAppearanceSettings()
    {
        UiSettingsService.Save(new UiSettings(_isDark, _backdropIndex));
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        _isDark = !_isDark;
        ApplyCurrentAppearance();
        SaveAppearanceSettings();
        RebuildLogDocument();
        UpdateUiFromState();
    }

    private void BtnBackdrop_Click(object sender, RoutedEventArgs e)
    {
        _backdropIndex = (_backdropIndex + 1) % 3;
        ApplyCurrentAppearance();
        SaveAppearanceSettings();
        string label = _backdropIndex switch
        {
            1 => "云母（Mica）",
            2 => "深云母（Tabbed）",
            _ => "透明磨砂（Acrylic）"
        };
        ShowToast("窗口材质已切换", $"当前材质：{label}", ControlAppearance.Secondary, SymbolRegular.Sparkle20, 2);
    }

    private void ModeTrackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double half = Math.Max(0, ModeTrackGrid.ActualWidth / 2.0);
        ModeSlidingThumb.Width = half;
        ModeSlidingThumb.BeginAnimation(MarginProperty, null);
        ModeSlidingThumb.Margin = new Thickness(_isGameTab ? half : 0, 0, 0, 0);
    }

    private void SwitchModeTab(bool toGame)
    {
        if (_isGameTab == toGame) return;
        _isGameTab = toGame;

        double half = Math.Max(0, ModeTrackGrid.ActualWidth / 2.0);
        ModeSlidingThumb.Width = half;
        var targetMargin = new Thickness(toGame ? half : 0, 0, 0, 0);
        var thumbAnim = new ThicknessAnimation(targetMargin, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ModeSlidingThumb.BeginAnimation(MarginProperty, thumbAnim);

        BtnTabRedial.FontWeight = toGame ? FontWeights.Normal : FontWeights.SemiBold;
        BtnTabGame.FontWeight = toGame ? FontWeights.SemiBold : FontWeights.Normal;
        TxtTabRedial.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, toGame ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush");
        TxtTabGame.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, toGame ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        IconTabRedial.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, toGame ? "TextFillColorSecondaryBrush" : "SystemAccentColorPrimaryBrush");
        IconTabGame.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, toGame ? "SystemAccentColorPrimaryBrush" : "TextFillColorSecondaryBrush");

        PanelRedial.Visibility = toGame ? Visibility.Collapsed : Visibility.Visible;
        PanelGame.Visibility = toGame ? Visibility.Visible : Visibility.Collapsed;

        // WinUI 3 Fluent Entrance Transition (fade + subtle 8px upward glide)
        FrameworkElement entering = toGame ? PanelGame : PanelRedial;
        TranslateTransform enterTx = toGame ? PanelGameTransform : PanelRedialTransform;
        entering.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        enterTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void BtnTabRedial_Click(object sender, RoutedEventArgs e) => SwitchModeTab(false);

    private void BtnTabGame_Click(object sender, RoutedEventArgs e) => SwitchModeTab(true);

    private void BtnStratPlain_Click(object sender, RoutedEventArgs e)
    {
        if (_host.TestRedialRunning() || _actionBusyCount > 0) return;
        _highBandwidth = false;
        UpdateStrategyButtons();
        UpdateUiFromState();
    }

    private void BtnStratHighBw_Click(object sender, RoutedEventArgs e)
    {
        if (_host.TestRedialRunning() || _actionBusyCount > 0) return;
        _highBandwidth = true;
        UpdateStrategyButtons();
        UpdateUiFromState();
    }

    private void UpdateStrategyButtons()
    {
        BtnStratPlain.Appearance = _highBandwidth ? ControlAppearance.Transparent : ControlAppearance.Secondary;
        BtnStratPlain.BorderThickness = _highBandwidth ? new Thickness(0) : new Thickness(1);
        BtnStratPlain.FontWeight = _highBandwidth ? FontWeights.Normal : FontWeights.SemiBold;

        BtnStratHighBw.Appearance = _highBandwidth ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        BtnStratHighBw.BorderThickness = _highBandwidth ? new Thickness(1) : new Thickness(0);
        BtnStratHighBw.FontWeight = _highBandwidth ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void SetHeroPulse(bool active, Color color)
    {
        HeroPulseRing.BorderBrush = new SolidColorBrush(color);
        if (active == _pulseRunning) return;
        _pulseRunning = active;

        if (Resources["HeroPulseStoryboard"] is Storyboard sb)
        {
            if (active) sb.Begin(this, true);
            else
            {
                sb.Stop(this);
                HeroPulseRing.Opacity = 0;
            }
        }
    }

    // ==================== Polling & UI Projection ====================

    private async Task OnTimerTickAsync()
    {
        _host.PollRedialOutput();
        await RefreshStatusAsync(forceWifiPing: false);
    }

    private async Task RefreshStatusAsync(bool forceWifiPing)
    {
        if (Interlocked.Exchange(ref _statusPollBusy, 1) == 1) return;
        try
        {
            bool mgrRunning = _host.TestManagerRunning();
            var snap = await _statusService.QueryAsync(mgrRunning, forceWifiPing);
            _lastStatus = snap;
            UpdateUiFromState();
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _statusPollBusy, 0);
        }
    }

    private async Task LoadAutoStartAsync()
    {
        bool? enabled = await _host.QueryAutoStartAsync();
        if (enabled.HasValue)
        {
            TglAutoStart.IsChecked = enabled.Value;
        }
    }

    private void UpdateUiFromState()
    {
        bool isBusy = _actionBusyCount > 0;
        bool mgrRunning = _host.TestManagerRunning();
        bool redialRunning = _host.TestRedialRunning();
        bool redialLocal = _host.IsRedialLocalRunning;

        bool allowClose = !mgrRunning && !redialRunning && !isBusy;
        if (allowClose != _closeButtonAllowed)
        {
            _closeButtonAllowed = allowClose;
            Win32Native.SetCloseEnabled(new WindowInteropHelper(this).Handle, allowClose);
        }

        var s = _lastStatus;
        if (s == null) return;

        // Hero status
        string heroTitle;
        string heroBadge;
        Color accentColor;
        BadgeTone heroTone;
        SymbolRegular heroSymbol;
        bool shouldPulse = false;

        if (mgrRunning)
        {
            shouldPulse = true;
            if (s.State == "primary")
            {
                heroTitle = $"校园网拨号主用 · 稳定 {FormatDuration(s.HealthySeconds)}";
                heroBadge = "游戏模式 · 主用";
                accentColor = Color.FromRgb(16, 185, 129);
                heroTone = BadgeTone.Green;
                heroSymbol = SymbolRegular.ShieldCheckmark20;
            }
            else if (s.State == "verifying")
            {
                heroTitle = "正在校验拨号出口质量…";
                heroBadge = "游戏模式 · 校验中";
                accentColor = Color.FromRgb(245, 158, 11);
                heroTone = BadgeTone.Amber;
                heroSymbol = SymbolRegular.ArrowSync20;
            }
            else if (s.State == "dialing")
            {
                heroTitle = "正在后台重拨寻找好出口…";
                heroBadge = "游戏模式 · 重拨中";
                accentColor = Color.FromRgb(245, 158, 11);
                heroTone = BadgeTone.Amber;
                heroSymbol = SymbolRegular.ArrowCounterclockwise20;
            }
            else if (s.State == "parked")
            {
                heroTitle = "Wi-Fi 热点保底承载中";
                heroBadge = "游戏模式 · 停放";
                accentColor = Color.FromRgb(14, 165, 233);
                heroTone = BadgeTone.Blue;
                heroSymbol = SymbolRegular.Wifi120;
            }
            else if (s.State == "stopping")
            {
                heroTitle = "正在优雅关闭并还原拨号优先…";
                heroBadge = "停止中";
                accentColor = Color.FromRgb(245, 158, 11);
                heroTone = BadgeTone.Amber;
                heroSymbol = SymbolRegular.Power20;
            }
            else
            {
                heroTitle = $"游戏模式运行中（{s.State}）";
                heroBadge = "游戏模式";
                accentColor = Color.FromRgb(14, 165, 233);
                heroTone = BadgeTone.Blue;
                heroSymbol = SymbolRegular.Games20;
            }
        }
        else if (redialRunning)
        {
            shouldPulse = true;
            heroTitle = _host.KeepWatching ? "正常重拨运行中 · 持续盯防" : "正在重拨寻找好出口…";
            heroBadge = $"重拨中 · 第 {_host.RedialAttempts} 次";
            accentColor = Color.FromRgb(245, 158, 11);
            heroTone = BadgeTone.Amber;
            heroSymbol = SymbolRegular.ArrowCounterclockwise20;
        }
        else if (s.CurrentPath == "pppoe")
        {
            heroTitle = "当前出口：校园网拨号";
            heroBadge = "空闲 · 拨号";
            accentColor = Color.FromRgb(16, 185, 129);
            heroTone = BadgeTone.Green;
            heroSymbol = SymbolRegular.Globe20;
        }
        else if (s.CurrentPath == "wifi")
        {
            heroTitle = "当前出口：Wi-Fi 热点";
            heroBadge = "空闲 · Wi-Fi";
            accentColor = Color.FromRgb(14, 165, 233);
            heroTone = BadgeTone.Blue;
            heroSymbol = SymbolRegular.Wifi120;
        }
        else if (s.CurrentPath.StartsWith("other:", StringComparison.Ordinal))
        {
            heroTitle = $"当前出口：{s.CurrentPath.Substring(6)}";
            heroBadge = "空闲 · 其它";
            accentColor = Color.FromRgb(99, 102, 241);
            heroTone = BadgeTone.Blue;
            heroSymbol = SymbolRegular.Globe20;
        }
        else
        {
            heroTitle = "当前无可用默认出口";
            heroBadge = "离线 / 未知";
            accentColor = Color.FromRgb(244, 63, 94);
            heroTone = BadgeTone.Red;
            heroSymbol = SymbolRegular.Warning20;
        }

        string parkLabel = s.ParkSwitch == "1" ? "拨号优先 (1)" : s.ParkSwitch == "0" ? "停放态 (0)" : "未读到";
        string probeStr = s.LastProbeTotal > 0 ? $" · 探针 {s.LastProbePassed}/{s.LastProbeTotal}" : string.Empty;

        HeroGlowStop.Color = accentColor;
        HeroAccentBar.Background = new SolidColorBrush(accentColor);
        HeroIconTile.Background = new SolidColorBrush(Color.FromArgb((byte)(_isDark ? 48 : 34), accentColor.R, accentColor.G, accentColor.B));
        HeroIcon.Symbol = heroSymbol;
        HeroIcon.Foreground = new SolidColorBrush(accentColor);
        SetHeroPulse(shouldPulse, accentColor);

        TxtHeroTitle.Text = heroTitle;
        SetBadge(HeroBadgeBorder, TxtHeroBadge, heroBadge, heroTone);
        TxtHeroSub.Text = $"默认承载：{TranslatePath(s.CurrentPath)} · 电话簿：{parkLabel}{probeStr} · 更新 {s.LastCheckedAt}";

        // Active-route subtle border + top sheen bar on KPI cards
        var defaultCardStroke = (Brush)FindResource("CardStrokeColorDefaultBrush");
        bool dialIsActive = s.CurrentPath == "pppoe";
        bool wifiIsActive = s.CurrentPath == "wifi";
        DialCardBorder.BorderBrush = dialIsActive
            ? new SolidColorBrush(Color.FromArgb(145, 16, 185, 129))
            : defaultCardStroke;
        DialActiveBar.Visibility = dialIsActive ? Visibility.Visible : Visibility.Collapsed;

        WifiCardBorder.BorderBrush = wifiIsActive
            ? new SolidColorBrush(Color.FromArgb(145, 14, 165, 233))
            : defaultCardStroke;
        WifiActiveBar.Visibility = wifiIsActive ? Visibility.Visible : Visibility.Collapsed;

        // Dial KPI
        TxtDialName.Text = string.IsNullOrEmpty(s.DialName) ? "校园网拨号" : $"校园网拨号 · {s.DialName}";
        TxtDialIp.Text = s.DialConnected ? (string.IsNullOrEmpty(s.DialIp) ? "已连接" : s.DialIp) : "未连接";
        TxtDialSwitch.Text = $"电话簿：{parkLabel}";
        TxtDialSpeed.Text = $"测速 {_dialSpeed}";
        if (s.DialConnected && s.DialHasDefaultRoute)
            SetBadge(DialBadgeBorder, TxtDialBadge, "主用路由", BadgeTone.Green);
        else if (s.DialConnected)
            SetBadge(DialBadgeBorder, TxtDialBadge, "停放候补", BadgeTone.Blue);
        else
            SetBadge(DialBadgeBorder, TxtDialBadge, "已断开", BadgeTone.Neutral);

        // Wi-Fi KPI
        TxtWifiName.Text = string.IsNullOrEmpty(s.WifiName) ? "Wi-Fi 保底热点" : $"Wi-Fi · {s.WifiName}";
        TxtWifiIp.Text = !string.IsNullOrEmpty(s.WifiIp) ? s.WifiIp : (s.WifiStatus == "Up" ? "已连接" : "未连接");
        TxtWifiGw.Text = $"网关：{(string.IsNullOrEmpty(s.WifiGateway) ? "—" : s.WifiGateway)}";
        TxtWifiSpeed.Text = $"测速 {_wifiSpeed}";
        if (s.WifiAlive)
            SetBadge(WifiBadgeBorder, TxtWifiBadge, "热点可用", BadgeTone.Green);
        else
            SetBadge(WifiBadgeBorder, TxtWifiBadge, s.WifiStatus == "Up" ? "网关不通" : "未连热点", BadgeTone.Red);

        // Redial controls
        BtnStratPlain.IsEnabled = !redialRunning && !isBusy;
        BtnStratHighBw.IsEnabled = !redialRunning && !isBusy;
        TglWatch.IsEnabled = !redialRunning && !_highBandwidth && !isBusy;
        BtnStartRedial.IsEnabled = !redialRunning && !mgrRunning && !isBusy;
        BtnStopRedial.IsEnabled = redialLocal && !isBusy;
        BtnStopRedial.Appearance = redialLocal ? ControlAppearance.Danger : ControlAppearance.Secondary;

        if (redialRunning)
        {
            int elapsed = _host.RedialStartedAt.HasValue
                ? Math.Max(0, (int)(DateTime.Now - _host.RedialStartedAt.Value).TotalSeconds)
                : 0;
            SetBadge(RedialStatusPill, TxtRedialStatus, $"运行中 · 第 {_host.RedialAttempts} 次 · {FormatDuration(elapsed)}", BadgeTone.Amber);
        }
        else
        {
            SetBadge(RedialStatusPill, TxtRedialStatus, mgrRunning ? "需先关闭游戏模式" : "空闲未运行", BadgeTone.Neutral);
        }

        // Game controls
        TglAutoStart.IsEnabled = !isBusy;
        BtnToggleGame.IsEnabled = mgrRunning ? !isBusy : (!redialRunning && s.WifiAlive && !isBusy);
        BtnToggleGame.Content = mgrRunning ? "关闭游戏模式" : "开启游戏模式";
        BtnToggleGame.Appearance = mgrRunning ? ControlAppearance.Danger : ControlAppearance.Success;

        if (mgrRunning)
            SetBadge(GameHintPill, TxtGameHint, "后台常驻中 · 关闭自动还原拨号优先", BadgeTone.Green);
        else if (s.WifiAlive)
            SetBadge(GameHintPill, TxtGameHint, "Wi-Fi 热点已就绪 · 可随时开启", BadgeTone.Blue);
        else
            SetBadge(GameHintPill, TxtGameHint, "需先连接可用 Wi-Fi 热点", BadgeTone.Red);

        // Quick action controls
        BtnRefresh.IsEnabled = !isBusy;
        BtnRestoreDial.IsEnabled = !mgrRunning && !redialRunning && !isBusy;
        BtnTestBoth.IsEnabled = !mgrRunning && !redialRunning && !isBusy;
        BtnToggleDial.IsEnabled = !mgrRunning && !redialRunning && !isBusy;
        BtnToggleDial.Content = s.DialConnected ? "断开拨号" : "连接拨号";
        BtnToggleDial.Icon = new SymbolIcon(s.DialConnected ? SymbolRegular.PlugDisconnected20 : SymbolRegular.PlugConnected20);
        BtnExit.IsEnabled = !isBusy;
    }

    private enum BadgeTone { Neutral, Green, Blue, Amber, Red }

    private void SetBadge(System.Windows.Controls.Border border, System.Windows.Controls.TextBlock text, string label, BadgeTone tone)
    {
        text.Text = label;
        Color bg, fg;
        if (_isDark)
        {
            (bg, fg) = tone switch
            {
                BadgeTone.Green => (Color.FromArgb(46, 16, 185, 129), Color.FromRgb(110, 231, 183)),
                BadgeTone.Blue => (Color.FromArgb(46, 14, 165, 233), Color.FromRgb(125, 211, 252)),
                BadgeTone.Amber => (Color.FromArgb(46, 245, 158, 11), Color.FromRgb(252, 211, 77)),
                BadgeTone.Red => (Color.FromArgb(46, 244, 63, 94), Color.FromRgb(253, 164, 175)),
                _ => (Color.FromArgb(26, 255, 255, 255), Color.FromRgb(203, 213, 225))
            };
        }
        else
        {
            (bg, fg) = tone switch
            {
                BadgeTone.Green => (Color.FromArgb(32, 16, 185, 129), Color.FromRgb(4, 120, 87)),
                BadgeTone.Blue => (Color.FromArgb(32, 14, 165, 233), Color.FromRgb(3, 105, 161)),
                BadgeTone.Amber => (Color.FromArgb(34, 245, 158, 11), Color.FromRgb(180, 83, 9)),
                BadgeTone.Red => (Color.FromArgb(32, 244, 63, 94), Color.FromRgb(190, 18, 60)),
                _ => (Color.FromArgb(16, 15, 23, 42), Color.FromRgb(71, 85, 105))
            };
        }
        border.Background = new SolidColorBrush(bg);
        text.Foreground = new SolidColorBrush(fg);
    }

    private static string FormatDuration(int seconds)
    {
        if (seconds < 60) return $"{seconds}s";
        if (seconds < 3600) return $"{seconds / 60}m {seconds % 60}s";
        return $"{seconds / 3600}h {(seconds % 3600) / 60}m";
    }

    private static string TranslatePath(string path) => path switch
    {
        "pppoe" => "校园网拨号",
        "wifi" => "Wi-Fi 热点",
        var p when p.StartsWith("other:", StringComparison.Ordinal) => p.Substring(6),
        _ => "未知 / 无默认路由"
    };

    // ==================== Logging ====================

    private void EmitLog(string text, LogLevel level)
    {
        _host.AppendUiLogDisk(text);
        AppendLogUi(text, level);
    }

    private void AppendLogUi(string text, LogLevel level)
    {
        string time = DateTime.Now.ToString("HH:mm:ss");
        _logEntries.Add((time, text, level));
        if (_logEntries.Count > 500)
        {
            _logEntries.RemoveAt(0);
            if (!_filterKeyOnly && LogDoc.Blocks.Count > 0) LogDoc.Blocks.Remove(LogDoc.Blocks.FirstBlock);
        }

        if (!_filterKeyOnly || level != LogLevel.Normal)
        {
            LogDoc.Blocks.Add(BuildLogParagraph(time, text, level));
            LogBox.ScrollToEnd();
        }
        UpdateLogCountText();
    }

    private void UpdateLogCountText()
    {
        int visible = _filterKeyOnly ? _logEntries.Count(e => e.Level != LogLevel.Normal) : _logEntries.Count;
        TxtLogCount.Text = _filterKeyOnly ? $"{visible}/{_logEntries.Count} 条" : $"{_logEntries.Count} 条";
    }

    private Paragraph BuildLogParagraph(string time, string text, LogLevel level)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 2.5), FontFamily = UiFont };
        var dotBrush = new SolidColorBrush(DotColorForLevel(level));
        var timeBrush = new SolidColorBrush(_isDark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(100, 116, 139));
        var msgBrush = new SolidColorBrush(ColorForLevel(level));

        p.Inlines.Add(new Run("● ") { Foreground = dotBrush, FontSize = 8.5, FontFamily = UiFont });
        p.Inlines.Add(new Run($"[{time}] ") { Foreground = timeBrush, FontFamily = MonoFont, FontSize = 11.5 });
        p.Inlines.Add(new Run(text) { Foreground = msgBrush, FontFamily = UiFont });
        return p;
    }

    private Color DotColorForLevel(LogLevel level) => level switch
    {
        LogLevel.Success => Color.FromRgb(16, 185, 129),
        LogLevel.Highlight => Color.FromRgb(245, 158, 11),
        LogLevel.Warning => Color.FromRgb(249, 115, 22),
        LogLevel.Error => Color.FromRgb(244, 63, 94),
        _ => _isDark ? Color.FromRgb(100, 116, 139) : Color.FromRgb(148, 163, 184)
    };

    private Color ColorForLevel(LogLevel level) => _isDark
        ? level switch
        {
            LogLevel.Success => Color.FromRgb(52, 211, 153),
            LogLevel.Highlight => Color.FromRgb(252, 211, 77),
            LogLevel.Warning => Color.FromRgb(251, 146, 60),
            LogLevel.Error => Color.FromRgb(251, 113, 133),
            _ => Color.FromRgb(226, 232, 240)
        }
        : level switch
        {
            LogLevel.Success => Color.FromRgb(4, 120, 87),
            LogLevel.Highlight => Color.FromRgb(180, 83, 9),
            LogLevel.Warning => Color.FromRgb(194, 65, 12),
            LogLevel.Error => Color.FromRgb(190, 18, 60),
            _ => Color.FromRgb(30, 41, 59)
        };

    private void RebuildLogDocument()
    {
        LogDoc.Blocks.Clear();
        foreach (var e in _logEntries)
        {
            if (_filterKeyOnly && e.Level == LogLevel.Normal) continue;
            LogDoc.Blocks.Add(BuildLogParagraph(e.Time, e.Text, e.Level));
        }
        UpdateLogCountText();
        LogBox.ScrollToEnd();
    }

    private void BtnLogFilter_Click(object sender, RoutedEventArgs e)
    {
        _filterKeyOnly = !_filterKeyOnly;
        BtnLogFilter.Content = _filterKeyOnly ? "仅关键" : "全部";
        BtnLogFilter.Appearance = _filterKeyOnly ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        RebuildLogDocument();
    }

    private IDisposable BeginActionBusy(string hint)
    {
        _actionBusyCount++;
        BusyRing.Visibility = Visibility.Visible;
        TxtBusy.Text = hint;
        TxtBusy.Visibility = Visibility.Visible;
        UpdateUiFromState();

        return new BusyScope(() =>
        {
            _actionBusyCount = Math.Max(0, _actionBusyCount - 1);
            if (_actionBusyCount == 0)
            {
                BusyRing.Visibility = Visibility.Collapsed;
                TxtBusy.Visibility = Visibility.Collapsed;
                TxtBusy.Text = string.Empty;
            }
            UpdateUiFromState();
        });
    }

    // ==================== Click-to-Copy IP ====================

    private void TxtDialIp_Click(object sender, MouseButtonEventArgs e)
    {
        string? ip = _lastStatus?.DialIp;
        if (string.IsNullOrWhiteSpace(ip)) return;
        try
        {
            Clipboard.SetText(ip);
            ShowToast("已复制拨号 IP", ip, ControlAppearance.Success, SymbolRegular.CheckmarkCircle20, 2);
        }
        catch { }
    }

    private void TxtWifiIp_Click(object sender, MouseButtonEventArgs e)
    {
        string? ip = _lastStatus?.WifiIp;
        if (string.IsNullOrWhiteSpace(ip)) return;
        try
        {
            Clipboard.SetText(ip);
            ShowToast("已复制 Wi-Fi IP", ip, ControlAppearance.Success, SymbolRegular.CheckmarkCircle20, 2);
        }
        catch { }
    }

    // ==================== Button Click Handlers ====================

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        using var busy = BeginActionBusy("正在重新检测与行为确认…");
        await RefreshStatusAsync(forceWifiPing: true);
        _ = LoadAutoStartAsync();
        if (_lastStatus != null)
        {
            string evidence = await _host.ProbeCarrierEvidenceAsync(_lastStatus);
            EmitLog($"重新检测完成：{evidence}", LogLevel.Highlight);
            ShowToast("状态检测完成", evidence, ControlAppearance.Info, SymbolRegular.CheckmarkCircle20, 3);
        }
        else
        {
            EmitLog("重新检测完成，但未获取到网络状态。", LogLevel.Warning);
        }
    }

    private async void BtnStartRedial_Click(object sender, RoutedEventArgs e)
    {
        bool watch = TglWatch.IsChecked == true;
        var (status, msg) = _host.StartRedial(_highBandwidth, watch);
        if (status != "started")
        {
            EmitLog($"无法启动重拨：{msg}", LogLevel.Warning);
            ShowToast("无法启动重拨", msg, ControlAppearance.Caution, SymbolRegular.Warning20, 3);
        }
        await RefreshStatusAsync(forceWifiPing: false);
    }

    private async void BtnStopRedial_Click(object sender, RoutedEventArgs e)
    {
        using var busy = BeginActionBusy("正在停止重拨…");
        await _host.StopRedialAsync("用户点击停止", _lastStatus);
        await RefreshStatusAsync(forceWifiPing: true);
        ShowToast("已停止重拨", "后台重拨任务已安全结束", ControlAppearance.Secondary, SymbolRegular.CheckmarkCircle20, 2);
    }

    private async void BtnToggleGame_Click(object sender, RoutedEventArgs e)
    {
        if (_host.TestManagerRunning())
        {
            using var busy = BeginActionBusy("正在优雅关闭游戏模式并还原拨号优先…");
            string r = await _host.StopGameModeAsync();
            bool ok = r == "stopped";
            EmitLog(ok
                ? "游戏模式已关闭（已优雅还原为拨号优先）。"
                : "停止超时：游戏模式仍在运行，请再试一次。",
                ok ? LogLevel.Success : LogLevel.Error);
            ShowToast(ok ? "游戏模式已关闭" : "停止超时",
                ok ? "已优雅还原为校园网拨号优先" : "后台引擎仍在运行，请再试一次",
                ok ? ControlAppearance.Success : ControlAppearance.Danger,
                ok ? SymbolRegular.CheckmarkCircle20 : SymbolRegular.ErrorCircle20, 3);
        }
        else
        {
            using var busy = BeginActionBusy("正在启动游戏模式…");
            await RefreshStatusAsync(forceWifiPing: true);
            var (status, msg) = await _host.StartGameModeAsync(_lastStatus);
            bool ok = status == "started";
            EmitLog(msg, ok ? LogLevel.Success : LogLevel.Warning);
            ShowToast(ok ? "游戏模式已开启" : "无法开启游戏模式", msg,
                ok ? ControlAppearance.Success : ControlAppearance.Caution,
                ok ? SymbolRegular.ShieldCheckmark20 : SymbolRegular.Warning20, 3);
        }
        await RefreshStatusAsync(forceWifiPing: true);
    }

    private async void TglAutoStart_Click(object sender, RoutedEventArgs e)
    {
        bool want = TglAutoStart.IsChecked == true;
        using var busy = BeginActionBusy($"正在设置开机自启 -> {(want ? "开" : "关")}…");
        var (ok, msg) = await _host.SetAutoStartAsync(want);
        EmitLog($"开机自启 -> {(want ? "开启" : "关闭")}：{msg}", ok ? LogLevel.Success : LogLevel.Warning);
        ShowToast(want ? "开机自启已开启" : "开机自启已关闭", msg,
            ok ? ControlAppearance.Success : ControlAppearance.Caution,
            ok ? SymbolRegular.CheckmarkCircle20 : SymbolRegular.Warning20, 3);
        await LoadAutoStartAsync();
    }

    private async void BtnRestoreDial_Click(object sender, RoutedEventArgs e)
    {
        using var busy = BeginActionBusy("正在恢复拨号优先…");
        var (ok, summary) = await _host.RestoreDialPriorityAsync();
        EmitLog($"恢复拨号优先：{summary}", ok ? LogLevel.Success : LogLevel.Error);
        ShowToast(ok ? "已恢复拨号优先" : "恢复失败", summary,
            ok ? ControlAppearance.Success : ControlAppearance.Danger,
            ok ? SymbolRegular.CheckmarkCircle20 : SymbolRegular.ErrorCircle20, 3);
        await RefreshStatusAsync(forceWifiPing: true);
    }

    private async void BtnTestBoth_Click(object sender, RoutedEventArgs e)
    {
        using var busy = BeginActionBusy("双出口探测 + 各 5 秒测速中（约 15-20 秒）…");
        EmitLog("开始双出口对比测试（每出口：2 个探针 + 源地址校验 + 5 秒校内测速）…", LogLevel.Normal);

        var (res, rawOut, rawErr, code) = await _host.TestBothExitsAsync();
        if (res != null)
        {
            _dialSpeed = res.Dial.Mbps.HasValue
                ? $"{res.Dial.Mbps.Value:N1} Mbps ({res.Dial.Passed}/{res.Dial.Total})"
                : (string.IsNullOrEmpty(res.Dial.SpeedNote) ? "—" : res.Dial.SpeedNote);
            _wifiSpeed = res.Wifi.Mbps.HasValue
                ? $"{res.Wifi.Mbps.Value:N1} Mbps ({res.Wifi.Passed}/{res.Wifi.Total})"
                : (string.IsNullOrEmpty(res.Wifi.SpeedNote) ? "—" : res.Wifi.SpeedNote);

            EmitLog($"  拨号  {res.Dial.Ip}  {(res.Dial.Ok ? "可用" : "不可用")}  探针 {res.Dial.Passed}/{res.Dial.Total}  测速 {_dialSpeed}  源={res.Dial.Egress}", res.Dial.Ok ? LogLevel.Success : LogLevel.Warning);
            EmitLog($"  Wi-Fi {res.Wifi.Ip}  {(res.Wifi.Ok ? "可用" : "不可用")}  探针 {res.Wifi.Passed}/{res.Wifi.Total}  测速 {_wifiSpeed}  源={res.Wifi.Egress}", res.Wifi.Ok ? LogLevel.Success : LogLevel.Warning);
            EmitLog($"  => {res.Verdict}", LogLevel.Highlight);
            ShowToast("双出口测速完成", res.Verdict, ControlAppearance.Info, SymbolRegular.Pulse20, 4);
        }
        else
        {
            EmitLog($"双出口测试失败（退出码 {code}）：{rawErr} {rawOut}".Trim(), LogLevel.Error);
            ShowToast("双出口测试失败", $"退出码 {code}", ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 3);
        }

        if (!string.IsNullOrWhiteSpace(rawErr) && res != null)
        {
            foreach (string line in rawErr.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
                EmitLog($"  [警告] {line.Trim()}", LogLevel.Warning);
        }

        await RefreshStatusAsync(forceWifiPing: true);
    }

    private async void BtnToggleDial_Click(object sender, RoutedEventArgs e)
    {
        using var busy = BeginActionBusy("正在操作拨号连接…");
        await RefreshStatusAsync(forceWifiPing: false);
        var s = _lastStatus;
        if (s == null || string.IsNullOrEmpty(s.DialName))
        {
            EmitLog("未找到拨号连接名，请先点「重新检测」。", LogLevel.Warning);
            ShowToast("未找到拨号配置", "请先点击右上角「重新检测」", ControlAppearance.Caution, SymbolRegular.Warning20, 3);
            return;
        }

        bool disconnect = s.DialConnected;
        EmitLog(disconnect ? $"正在断开拨号（{s.DialName}）…" : $"正在连接拨号（{s.DialName}）…", LogLevel.Normal);
        var r = await _host.ToggleDialAsync(s.DialName, disconnect);
        await RefreshStatusAsync(forceWifiPing: false);

        if (r.TimedOut)
        {
            EmitLog("  操作超时（45s）。", LogLevel.Error);
            ShowToast("拨号操作超时", "等待 45 秒无响应", ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 3);
        }
        else if (r.ExitCode == 0)
        {
            string doneMsg = disconnect ? "已断开拨号（电话簿开关保持不变）" : $"已连上拨号（当前电话簿开关={_lastStatus?.ParkSwitch}）";
            EmitLog("  " + doneMsg + "。", LogLevel.Success);
            ShowToast(disconnect ? "已断开拨号" : "拨号连接成功", doneMsg, ControlAppearance.Success, SymbolRegular.CheckmarkCircle20, 3);
        }
        else
        {
            EmitLog($"  rasdial 失败（退出码 {r.ExitCode}）。", LogLevel.Error);
            ShowToast("拨号失败", $"rasdial 退出码 {r.ExitCode}", ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 3);
        }
    }

    private async void BtnCopyLogs_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        foreach (var item in _logEntries)
        {
            sb.Append('[').Append(item.Time).Append("] ").AppendLine(item.Text);
        }
        try
        {
            Clipboard.SetText(sb.ToString());
            BtnCopyLogs.Content = "已复制";
            BtnCopyLogs.Icon = new SymbolIcon(SymbolRegular.Checkmark20);
            ShowToast("日志已复制", $"共复制 {_logEntries.Count} 条运行日志", ControlAppearance.Success, SymbolRegular.CheckmarkCircle20, 2);
            await Task.Delay(1400);
            BtnCopyLogs.Content = "复制";
            BtnCopyLogs.Icon = new SymbolIcon(SymbolRegular.Copy20);
        }
        catch { }
    }

    private void BtnClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _logEntries.Clear();
        LogDoc.Blocks.Clear();
        UpdateLogCountText();
    }

    private void BtnOpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start("explorer.exe", _host.LogDir); } catch { }
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCheckBusy || _reallyExiting) return;
        _updateCheckBusy = true;
        BtnCheckUpdate.IsEnabled = false;
        try
        {
            UpdateInfo check;
            UpdateDownloadOutcome? dl = null;
            using (var busy = BeginActionBusy("正在检查更新…"))
            {
                EmitLog("正在检查更新（GitHub API / 国内镜像 latest.json）…", LogLevel.Normal);
                check = await UpdateService.CheckLatestAsync();
                if (!check.HasUpdate && string.IsNullOrEmpty(check.LatestVersion))
                {
                    string err = string.IsNullOrEmpty(check.Error) ? "无法获取最新版本信息" : check.Error;
                    EmitLog($"检查更新失败：{err}", LogLevel.Warning);
                    ShowToast("检查更新失败", "无法连接 GitHub 及镜像源，请检查网络后重试", ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
                    return;
                }
                if (!check.HasUpdate)
                {
                    EmitLog($"当前已是最新版本 v{check.CurrentVersion}（最新 v{check.LatestVersion}，来源：{check.SourceName}）。", LogLevel.Success);
                    ShowToast("已是最新版本", $"当前版本 v{check.CurrentVersion}", ControlAppearance.Success, SymbolRegular.CheckmarkCircle20, 2);
                    return;
                }

                EmitLog($"发现新版本 v{check.LatestVersion}（当前 v{check.CurrentVersion}，来源：{check.SourceName}），开始自动下载…", LogLevel.Highlight);
                TxtBusy.Text = $"正在下载更新 v{check.LatestVersion}…";
                dl = await UpdateService.DownloadAsync(check, msg =>
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_actionBusyCount > 0) TxtBusy.Text = msg;
                    });
                });
            }

            if (dl == null || string.IsNullOrEmpty(dl.FilePath))
            {
                string err = dl?.Error ?? "未知错误";
                EmitLog($"更新下载失败：{err}", LogLevel.Error);
                ShowToast("更新下载失败", "所有下载源均失败，详见运行日志", ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
                return;
            }

            string? targetExe = UpdateService.ResolveTargetExePath();
            if (string.IsNullOrEmpty(targetExe))
            {
                EmitLog("更新下载完成，但无法确定当前 exe 路径，已取消自动替换。", LogLevel.Error);
                ShowToast("无法自动替换", "请前往 Releases 手动下载最新版", ControlAppearance.Caution, SymbolRegular.Warning20, 4);
                return;
            }

            EmitLog($"更新 v{check.LatestVersion} 已下载并通过校验（来源：{dl.SourceName}），准备自动替换并重启…", LogLevel.Success);
            ShowToast("发现新版本", $"v{check.LatestVersion} 已下载，正在自动更新并重启", ControlAppearance.Info, SymbolRegular.ArrowDownload20, 3);
            _pendingUpdate = (dl.FilePath!, targetExe, check.LatestVersion!);
            await RunExitFlowAsync();
            if (!_reallyExiting)
            {
                _pendingUpdate = null;
                EmitLog("已取消自动更新。", LogLevel.Warning);
            }
        }
        catch (Exception ex)
        {
            EmitLog($"检查更新异常：{ex.Message}", LogLevel.Error);
            ShowToast("检查更新异常", ex.Message, ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
        }
        finally
        {
            _updateCheckBusy = false;
            if (!_reallyExiting) BtnCheckUpdate.IsEnabled = true;
        }
    }

    private async void BtnExit_Click(object sender, RoutedEventArgs e)
    {
        await RunExitFlowAsync();
    }

    // ==================== Safe Exit with Guaranteed Dial-Priority Restore ====================

    private async Task RunExitFlowAsync()
    {
        if (_reallyExiting) return;

        bool mgrRunning = _host.TestManagerRunning();
        bool redialRunning = _host.TestRedialRunning();
        await RefreshStatusAsync(forceWifiPing: false);

        if (mgrRunning || redialRunning)
        {
            var active = new List<string>();
            if (mgrRunning) active.Add("游戏模式");
            if (redialRunning) active.Add("重拨模式");
            string msg = _pendingUpdate != null
                ? $"发现新版本 v{_pendingUpdate.Value.Version}。确定更新并重启吗？正在运行的 {string.Join(" 和 ", active)} 会一起停掉，并在退出前确保电话簿恢复为拨号优先。"
                : $"确定退出吗？正在运行的 {string.Join(" 和 ", active)} 会一起停掉，并在退出前确保电话簿恢复为拨号优先。";
            string title = _pendingUpdate != null ? "更新并重启确认" : "退出确认";
            if (MessageBox.Show(this, msg, title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        using var busy = BeginActionBusy("正在收尾并确认恢复拨号优先…");

        if (_host.IsRedialLocalRunning)
        {
            await _host.StopRedialAsync("退出时停止", _lastStatus);
        }

        if (_host.TestManagerRunning())
        {
            while (true)
            {
                string stopRes = await _host.StopGameModeAsync();
                if (stopRes == "stopped" || stopRes == "not-running") break;

                var retry = MessageBox.Show(this,
                    "游戏模式停止超时（后台引擎仍在运行）。\n点「是」重试停止，点「否」取消退出（避免留下无界面后台进程）。",
                    "停止超时", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (retry != MessageBoxResult.Yes) return;
            }
        }

        await RefreshStatusAsync(forceWifiPing: false);
        if (string.Equals(_lastStatus?.ParkSwitch, "0", StringComparison.Ordinal))
        {
            EmitLog("退出前检测到电话簿仍处于停放态（0），正在自动恢复拨号优先…", LogLevel.Highlight);
            var (ok, summary) = await _host.RestoreDialPriorityAsync();
            EmitLog($"退出自动恢复拨号优先：{summary}", ok ? LogLevel.Success : LogLevel.Error);
            if (!ok)
            {
                var forceClose = MessageBox.Show(this,
                    $"自动恢复拨号优先失败：{summary}\n\n仍要退出吗？（点「否」留在界面手动处理）",
                    "恢复失败", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (forceClose != MessageBoxResult.Yes) return;
            }
        }

        if (_pendingUpdate is { } upd)
        {
            try
            {
                UpdateService.LaunchUpdater(upd.NewExePath, upd.TargetExePath);
                EmitLog($"已启动更新替换器：退出后将自动替换为 v{upd.Version} 并重启。", LogLevel.Highlight);
            }
            catch (Exception ex)
            {
                _pendingUpdate = null;
                EmitLog($"启动自动更新失败：{ex.Message}", LogLevel.Error);
                ShowToast("自动更新失败", ex.Message, ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
                return;
            }
        }

        _reallyExiting = true;
        _timer.Stop();
        EmitLog("正在退出。", LogLevel.Normal);
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_reallyExiting)
        {
            _timer.Stop();
            return;
        }

        bool mgrRunning = _host.TestManagerRunning();
        bool redialRunning = _host.TestRedialRunning();
        if (mgrRunning || redialRunning || _actionBusyCount > 0)
        {
            e.Cancel = true;
            MessageBox.Show(this,
                "当前还有任务在运行，无法直接点 X 关闭。\n请先停止运行中的模式，或点击「退出」按钮统一收尾。",
                "先别关", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.Equals(_lastStatus?.ParkSwitch, "0", StringComparison.Ordinal))
        {
            e.Cancel = true;
            _ = RunExitFlowAsync();
            return;
        }

        _timer.Stop();
    }

    private sealed class BusyScope : IDisposable
    {
        private Action? _onDispose;
        public BusyScope(Action onDispose) => _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
