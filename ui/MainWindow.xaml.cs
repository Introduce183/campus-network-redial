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

public partial class MainWindow : Window
{
    private readonly ScriptHostService _host;
    private readonly NativeNetworkStatusService _statusService;
    private readonly SniDesyncService _sni = new();
    private readonly DispatcherTimer _timer;
    private readonly SnackbarService _snackbar = new();
    private readonly FluentRevealController _reveal;

    private NetworkStatusSnapshot? _lastStatus;
    private bool _reallyExiting;
    private int _statusPollBusy;
    private int _actionBusyCount;
    private bool _closeButtonAllowed = true;
    private bool _isDark;
    private int _backdropIndex; // 0 = 磨砂 (Blur Glass), 1 = 半透明 (Clear Translucent), 2 = 云母 (Opaque Mica)
    private int _activeTab; // 0 = Redial, 1 = Game, 2 = WiFi Mode (IPv6 + Optional SNI)
    private SniScope _sniScope = SniScope.SteamAndLive;
    private WifiIpv6Snapshot? _lastWifiIpv6;
    private Ipv6ProbeOutcome? _lastIpv6Probe;
    private string _probedIpv6Addr = string.Empty;
    private bool _ipv6CheckBusy;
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
        _sniScope = savedUi.SniScope == 1 ? SniScope.AllExceptExcluded : SniScope.SteamAndLive;
        BtnCheckUpdate.ToolTip = $"检查更新（当前 v{UpdateService.CurrentVersionText}，自动走 GitHub / 国内镜像）";

        if (File.Exists(_host.IconPath))
        {
            try { Icon = new BitmapImage(new Uri(_host.IconPath)); } catch { }
        }

        _host.LogEmitted += (msg, level) => Dispatcher.BeginInvoke(() => AppendLogUi(msg, level));
        _host.RedialStateChanged += () => Dispatcher.BeginInvoke(UpdateUiFromState);
        _sni.LogEmitted += (msg, level) => Dispatcher.BeginInvoke(() => AppendLogUi(msg, level));
        _sni.StateChanged += () => Dispatcher.BeginInvoke(UpdateSniUi);
        UpdateSniScopeButtons();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _timer.Tick += async (_, _) => await OnTimerTickAsync();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        ApplyGlassHwndBackdrop();
    }

    private void ApplyGlassHwndBackdrop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        // Mode 0 (磨砂) uses WCA BlurBehind; Mode 1 (半透明) uses unblurred translucency; Mode 2 (云母) is 100% opaque Mica.
        bool enableBlur = _backdropIndex == 0;
        Win32Native.ApplyGlassBackdrop(hwnd, enableBlur);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void BtnWinMin_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void BtnWinClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ResizeBorder_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && int.TryParse(fe.Tag?.ToString(), out int edge))
        {
            e.Handled = true;
            Win32Native.BeginWindowResize(new WindowInteropHelper(this).Handle, edge);
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyCurrentAppearance();
        _reveal.AttachAll();
        EmitLog("界面已就绪（WPF-UI 4.3 Fluent Design 2 · 实时探照灯光效 · 异步状态引擎）。", LogLevel.Normal);

        _timer.Start();
        await RefreshStatusAsync(forceWifiPing: true);
        _ = LoadAutoStartAsync();
        _ = CheckWifiIpv6PassiveAsync(probeIfReady: true);
        _ = CheckUpdateOnStartupAsync();

        if (_lastStatus != null && !_lastStatus.WifiAlive)
        {
            EmitLog("提示：当前未检测到可用 Wi-Fi —— 游戏模式暂不可用，重拨与测速功能正常。", LogLevel.Warning);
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

    private static void ApplyWpfUiThemeResources(ApplicationTheme theme)
    {
        var merged = Application.Current?.Resources.MergedDictionaries;
        if (merged == null) return;
        for (int i = 0; i < merged.Count; i++)
        {
            if (merged[i] is Wpf.Ui.Markup.ThemesDictionary td)
            {
                td.Theme = theme;
                return;
            }
        }
        merged.Insert(0, new Wpf.Ui.Markup.ThemesDictionary { Theme = theme });
    }

    private void ApplyCurrentAppearance()
    {
        var theme = _isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;

        // Swap only the WPF-UI ThemesDictionary + accent brushes directly so WPF-UI never calls
        // WindowBackdrop.RemoveBackdrop on our layered MainWindow (which would set DWM attr 38=None / white bg).
        ApplicationAccentColorManager.Apply(_isDark ? BrandAccentDark : BrandAccentLight, theme);
        if (!_accentBootstrapped)
        {
            _accentBootstrapped = true;
            var flip = theme == ApplicationTheme.Light ? ApplicationTheme.Dark : ApplicationTheme.Light;
            ApplyWpfUiThemeResources(flip);
        }
        ApplyWpfUiThemeResources(theme);
        ApplicationAccentColorManager.Apply(_isDark ? BrandAccentDark : BrandAccentLight, theme);
        Background = Brushes.Transparent;

        BtnTheme.Content = _isDark ? "暗夜" : "浅色";
        BtnTheme.Icon = new SymbolIcon(_isDark ? SymbolRegular.WeatherMoon20 : SymbolRegular.WeatherSunny20);
        BtnBackdrop.Content = _backdropIndex switch
        {
            1 => "半透明",
            2 => "云母",
            _ => "磨砂"
        };

        ApplyGlassHwndBackdrop();
        ApplySurfaceTranslucency();

        // Update exit button rose tint for light/dark readability
        var rose = new SolidColorBrush(_isDark ? Color.FromRgb(251, 113, 133) : Color.FromRgb(225, 29, 72));
        BtnExit.Foreground = rose;
        BtnExit.Icon = new SymbolIcon(SymbolRegular.SignOut20) { Foreground = rose };
        _reveal.SetDarkMode(_isDark);
    }

    private void ApplySurfaceTranslucency()
    {
        const string cardKey = "CardBackgroundFillColorDefaultBrush";
        const string cardStrokeKey = "CardStrokeColorDefaultBrush";
        const string layerKey = "LayerFillColorDefaultBrush";
        const string ctrlKey = "ControlFillColorDefaultBrush";
        const string ctrlSecKey = "ControlFillColorSecondaryBrush";
        const string subtleSecKey = "SubtleFillColorSecondaryBrush";
        const string textPrimaryKey = "TextFillColorPrimaryBrush";
        const string textSecondaryKey = "TextFillColorSecondaryBrush";
        const string textTertiaryKey = "TextFillColorTertiaryBrush";
        const string textDisabledKey = "TextFillColorDisabledBrush";

        static SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        static LinearGradientBrush FrozenGrad(Color c0, Color c1, Color c2, double p1 = 0.45)
        {
            var g = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            g.GradientStops.Add(new GradientStop(c0, 0.0));
            g.GradientStops.Add(new GradientStop(c1, p1));
            g.GradientStops.Add(new GradientStop(c2, 1.0));
            g.Freeze();
            return g;
        }

        if (_isDark)
        {
            // Opaque crisp high-contrast ink on dark glass (never muddy/faint)
            Resources[textPrimaryKey] = Frozen(0xFF, 0xF8, 0xFA, 0xFC);
            Resources[textSecondaryKey] = Frozen(0xFF, 0xCB, 0xD5, 0xE1);
            Resources[textTertiaryKey] = Frozen(0xFF, 0x94, 0xA3, 0xB8);
            Resources[textDisabledKey] = Frozen(0xFF, 0x64, 0x74, 0x8B);
            Resources.Remove(ctrlKey);
            Resources.Remove(ctrlSecKey);
            Resources.Remove(subtleSecKey);

            if (_backdropIndex == 0)
            {
                // 0. Dark Liquid Blur Glass (sleek luminous obsidian glass, clear & legible)
                GlassShell.Background = FrozenGrad(
                    Color.FromArgb(0x66, 0x16, 0x1E, 0x2E),
                    Color.FromArgb(0x52, 0x0E, 0x13, 0x1E),
                    Color.FromArgb(0x5E, 0x16, 0x22, 0x34));
                GlassShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x34, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x5E, 0x88, 0xCC, 0xFF), 0.5);
                GlassSpecularSheen.Opacity = 0.45;
                GlassTopEdgeGlint.Opacity = 0.58;
                Resources[cardKey] = Frozen(0x66, 0x10, 0x15, 0x20);       // 40% calm obsidian glass
                Resources[cardStrokeKey] = Frozen(0x3A, 0xFF, 0xFF, 0xFF);
                Resources[layerKey] = Frozen(0x5C, 0x0B, 0x10, 0x19);      // 36%
            }
            else if (_backdropIndex == 1)
            {
                // 1. Dark Clear Crystal Glass (substantial unblurred smoked glass, never overly see-through)
                GlassShell.Background = FrozenGrad(
                    Color.FromArgb(0xB4, 0x12, 0x17, 0x22),
                    Color.FromArgb(0xA4, 0x0C, 0x10, 0x19),
                    Color.FromArgb(0xAC, 0x14, 0x1B, 0x28));
                GlassShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0x96, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x64, 0x90, 0xD0, 0xFF), 0.5);
                GlassSpecularSheen.Opacity = 0.46;
                GlassTopEdgeGlint.Opacity = 0.60;
                Resources[cardKey] = Frozen(0xBE, 0x0E, 0x13, 0x1D);       // 75% solid-feel smoked crystal
                Resources[cardStrokeKey] = Frozen(0x46, 0xFF, 0xFF, 0xFF);
                Resources[layerKey] = Frozen(0xB4, 0x0A, 0x0E, 0x16);      // 71%
                Resources[ctrlKey] = Frozen(0xC6, 0x18, 0x20, 0x30);       // 78%
            }
            else
            {
                // 2. Dark Mica (100% opaque Win11 Mica slate-indigo surface)
                GlassShell.Background = FrozenGrad(
                    Color.FromArgb(0xFF, 0x1E, 0x22, 0x2B),
                    Color.FromArgb(0xFF, 0x1A, 0x1E, 0x27),
                    Color.FromArgb(0xFF, 0x20, 0x23, 0x2E));
                GlassShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFF, 0x38, 0x40, 0x52),
                    Color.FromArgb(0xFF, 0x2B, 0x31, 0x40),
                    Color.FromArgb(0xFF, 0x36, 0x3E, 0x50), 0.5);
                GlassSpecularSheen.Opacity = 0.06;
                GlassTopEdgeGlint.Opacity = 0.18;
                Resources[cardKey] = Frozen(0xFF, 0x26, 0x2B, 0x36);       // 100% opaque elevated dark Mica card
                Resources[cardStrokeKey] = Frozen(0xFF, 0x38, 0x40, 0x52);
                Resources[layerKey] = Frozen(0xFF, 0x1D, 0x21, 0x2B);      // 100% opaque dark Mica log pane
                Resources[ctrlKey] = Frozen(0xFF, 0x2E, 0x35, 0x44);       // 100% opaque buttons
                Resources[subtleSecKey] = Frozen(0xFF, 0x20, 0x25, 0x30);  // 100% opaque inset
                Resources[ctrlSecKey] = Frozen(0xFF, 0x2D, 0x34, 0x44);    // 100% opaque chips
            }
        }
        else
        {
            // Opaque deep ink text on Light glass — eliminates faint semi-transparent #9E000000 gray text
            Resources[textPrimaryKey] = Frozen(0xFF, 0x0B, 0x12, 0x20);
            Resources[textSecondaryKey] = Frozen(0xFF, 0x24, 0x30, 0x42);
            Resources[textTertiaryKey] = Frozen(0xFF, 0x3E, 0x4C, 0x63);
            Resources[textDisabledKey] = Frozen(0xFF, 0x5A, 0x67, 0x7C);

            if (_backdropIndex == 0)
            {
                // 0. Light Liquid Blur Glass: bright luminous white lift completely neutralizes DWM BlurBehind
                // darkening and prevents dark wallpapers/windows from making the UI look black or muddy.
                GlassShell.Background = FrozenGrad(
                    Color.FromArgb(0x94, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x8C, 0xF4, 0xFA, 0xFF));
                GlassShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x9A, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xCC, 0xE2, 0xF2, 0xFF), 0.5);
                GlassSpecularSheen.Opacity = 1.0;
                GlassTopEdgeGlint.Opacity = 1.0;
                Resources[cardKey] = Frozen(0x94, 0xFF, 0xFF, 0xFF);       // 58% luminous crystal card (~81% net over dark)
                Resources[cardStrokeKey] = Frozen(0xCC, 0xFF, 0xFF, 0xFF); // crisp specular white rim
                Resources[layerKey] = Frozen(0x8A, 0xFF, 0xFF, 0xFF);      // 54% bright glass log pane
                Resources[ctrlKey] = Frozen(0xC0, 0xFF, 0xFF, 0xFF);       // 75% bright luminous buttons
                Resources[subtleSecKey] = Frozen(0x5C, 0xFF, 0xFF, 0xFF);  // 36% pure white inset (zero gray tint)
                Resources[ctrlSecKey] = Frozen(0x84, 0xFF, 0xFF, 0xFF);    // 52% bright white chips
            }
            else if (_backdropIndex == 1)
            {
                // 1. Light Clear Crystal Glass (substantial cool-white unblurred crystal pane, no longer overly see-through)
                GlassShell.Background = FrozenGrad(
                    Color.FromArgb(0xA4, 0xF8, 0xFB, 0xFF),
                    Color.FromArgb(0x94, 0xF6, 0xF9, 0xFE),
                    Color.FromArgb(0x9E, 0xEE, 0xF5, 0xFF));
                GlassShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xA4, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xD4, 0xDC, 0xEE, 0xFF), 0.5);
                GlassSpecularSheen.Opacity = 0.85;
                GlassTopEdgeGlint.Opacity = 0.95;
                Resources[cardKey] = Frozen(0xB8, 0xFF, 0xFF, 0xFF);       // 72% substantial clear crystal card (~89% net)
                Resources[cardStrokeKey] = Frozen(0xD6, 0xFF, 0xFF, 0xFF);
                Resources[layerKey] = Frozen(0xB0, 0xFF, 0xFF, 0xFF);      // 69% crisp glass log pane
                Resources[ctrlKey] = Frozen(0xD4, 0xFF, 0xFF, 0xFF);       // 83% crisp buttons
                Resources[subtleSecKey] = Frozen(0x74, 0xFF, 0xFF, 0xFF);  // 45% clean white inset
                Resources[ctrlSecKey] = Frozen(0x96, 0xFF, 0xFF, 0xFF);    // 59% clean white chips
            }
            else
            {
                // 2. Light Mica (100% opaque Win11 Mica cool-pearl surface)
                GlassShell.Background = FrozenGrad(
                    Color.FromArgb(0xFF, 0xF3, 0xF6, 0xFB),
                    Color.FromArgb(0xFF, 0xED, 0xF2, 0xF8),
                    Color.FromArgb(0xFF, 0xF4, 0xF2, 0xFA));
                GlassShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFF, 0xD6, 0xDF, 0xEA),
                    Color.FromArgb(0xFF, 0xE2, 0xE8, 0xF0),
                    Color.FromArgb(0xFF, 0xD5, 0xDF, 0xF0), 0.5);
                GlassSpecularSheen.Opacity = 0.08;
                GlassTopEdgeGlint.Opacity = 0.25;
                Resources[cardKey] = Frozen(0xFF, 0xFB, 0xFC, 0xFE);       // 100% opaque elevated Mica card
                Resources[cardStrokeKey] = Frozen(0xFF, 0xDF, 0xE7, 0xF1);
                Resources[layerKey] = Frozen(0xFF, 0xF5, 0xF8, 0xFC);      // 100% opaque Mica log pane
                Resources[ctrlKey] = Frozen(0xFF, 0xFF, 0xFF, 0xFF);       // 100% opaque crisp buttons
                Resources[subtleSecKey] = Frozen(0xFF, 0xEE, 0xF2, 0xF8);  // 100% opaque soft inset
                Resources[ctrlSecKey] = Frozen(0xFF, 0xE6, 0xEC, 0xF5);    // 100% opaque soft chips
            }
        }
    }

    private void SaveAppearanceSettings()
    {
        UiSettingsService.Save(new UiSettings(_isDark, _backdropIndex, (int)_sniScope));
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
        UpdateUiFromState();
        string label = _backdropIndex switch
        {
            1 => "半透明（清透无模糊）",
            2 => "云母（不透明质感）",
            _ => "磨砂（柔光模糊）"
        };
        ShowToast("窗口材质已切换", $"当前材质：{label}", ControlAppearance.Secondary, SymbolRegular.Sparkle20, 2);
    }

    private void ModeTrackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double segWidth = Math.Max(0, ModeTrackGrid.ActualWidth / 3.0);
        ModeSlidingThumb.Width = segWidth;
        ModeSlidingThumb.BeginAnimation(MarginProperty, null);
        ModeSlidingThumb.Margin = new Thickness(_activeTab * segWidth, 0, 0, 0);
    }

    private void SwitchModeTab(int targetTab)
    {
        targetTab = Math.Clamp(targetTab, 0, 2);
        if (_activeTab == targetTab) return;
        _activeTab = targetTab;

        double segWidth = Math.Max(0, ModeTrackGrid.ActualWidth / 3.0);
        ModeSlidingThumb.Width = segWidth;
        var targetMargin = new Thickness(targetTab * segWidth, 0, 0, 0);
        var thumbAnim = new ThicknessAnimation(targetMargin, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ModeSlidingThumb.BeginAnimation(MarginProperty, thumbAnim);

        BtnTabRedial.FontWeight = targetTab == 0 ? FontWeights.SemiBold : FontWeights.Normal;
        BtnTabGame.FontWeight = targetTab == 1 ? FontWeights.SemiBold : FontWeights.Normal;
        BtnTabSni.FontWeight = targetTab == 2 ? FontWeights.SemiBold : FontWeights.Normal;

        TxtTabRedial.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, targetTab == 0 ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        TxtTabGame.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, targetTab == 1 ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        TxtTabSni.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, targetTab == 2 ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");

        IconTabRedial.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, targetTab == 0 ? "SystemAccentColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        IconTabGame.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, targetTab == 1 ? "SystemAccentColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        IconTabSni.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, targetTab == 2 ? "SystemAccentColorPrimaryBrush" : "TextFillColorSecondaryBrush");

        PanelRedial.Visibility = targetTab == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelGame.Visibility = targetTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelSni.Visibility = targetTab == 2 ? Visibility.Visible : Visibility.Collapsed;

        // WinUI 3 Fluent Entrance Transition (fade + subtle 8px upward glide)
        FrameworkElement entering = targetTab switch
        {
            1 => PanelGame,
            2 => PanelSni,
            _ => PanelRedial
        };
        TranslateTransform enterTx = targetTab switch
        {
            1 => PanelGameTransform,
            2 => PanelSniTransform,
            _ => PanelRedialTransform
        };
        entering.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        enterTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void BtnTabRedial_Click(object sender, RoutedEventArgs e) => SwitchModeTab(0);

    private void BtnTabGame_Click(object sender, RoutedEventArgs e) => SwitchModeTab(1);

    private void BtnTabSni_Click(object sender, RoutedEventArgs e)
    {
        SwitchModeTab(2);
        _ = CheckWifiIpv6PassiveAsync(probeIfReady: true);
    }

    private async Task CheckWifiIpv6PassiveAsync(bool probeIfReady)
    {
        if (_ipv6CheckBusy) return;
        var snap = await Task.Run(WifiIpv6Service.InspectLocalWifiIpv6);
        _lastWifiIpv6 = snap;

        // If IPv6 address changed or vanished, clear stale probe cache
        if (!string.Equals(_probedIpv6Addr, snap.GlobalIpv6Address, StringComparison.Ordinal))
        {
            _lastIpv6Probe = null;
            _probedIpv6Addr = string.Empty;
        }
        UpdateWifiIpv6Ui();

        if (probeIfReady && snap.HasUsableAddress && _lastIpv6Probe == null)
        {
            _ipv6CheckBusy = true;
            UpdateWifiIpv6Ui();
            try
            {
                var probe = await WifiIpv6Service.ProbeIpv6ConnectivityAsync(snap.GlobalIpv6Address);
                _lastIpv6Probe = probe;
                _probedIpv6Addr = snap.GlobalIpv6Address;
            }
            catch { }
            finally
            {
                _ipv6CheckBusy = false;
                UpdateWifiIpv6Ui();
            }
        }
    }

    private async void BtnWifiIpv6_Click(object sender, RoutedEventArgs e)
    {
        if (_ipv6CheckBusy || _actionBusyCount > 0) return;
        _ipv6CheckBusy = true;
        UpdateWifiIpv6Ui();
        try
        {
            using var busy = BeginActionBusy("正在检测 / 尝试启用无线 IPv6 通道…");
            var (snap, probe, summary) = await WifiIpv6Service.TryEnableAndVerifyAsync(
                (msg, lvl) => Dispatcher.BeginInvoke(() => AppendLogUi(msg, lvl)));

            _lastWifiIpv6 = snap;
            _lastIpv6Probe = probe;
            _probedIpv6Addr = probe != null ? snap.GlobalIpv6Address : string.Empty;

            bool ok = probe?.Reachable == true;
            EmitLog($"WiFi 模式 IPv6 检测：{summary}", ok ? LogLevel.Success : LogLevel.Warning);
            ShowToast(
                ok ? "IPv6 可用" : "IPv6 暂不可用",
                ok ? $"{snap.PrefixSummary} 连通正常，通常无需开启 SNI 分片" : "未获取到可用 IPv6，可手动开启下方 SNI 分片",
                ok ? ControlAppearance.Success : ControlAppearance.Caution,
                ok ? SymbolRegular.CheckmarkCircle20 : SymbolRegular.Warning20,
                4);
        }
        catch (Exception ex)
        {
            EmitLog($"检测/启用 IPv6 异常：{ex.Message}", LogLevel.Error);
            ShowToast("IPv6 检测失败", ex.Message, ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
        }
        finally
        {
            _ipv6CheckBusy = false;
            UpdateWifiIpv6Ui();
        }
    }

    private void UpdateWifiIpv6Ui()
    {
        var snap = _lastWifiIpv6;
        bool isBusy = _actionBusyCount > 0 || _ipv6CheckBusy;
        BtnWifiIpv6.IsEnabled = !isBusy;

        if (_ipv6CheckBusy)
        {
            SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "检测中…", BadgeTone.Blue);
            TxtWifiIpv6Detail.Text = "正在检测无线网卡 IPv6 地址与外网连通性…";
            return;
        }

        if (snap == null)
        {
            SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "待检测", BadgeTone.Neutral);
            TxtWifiIpv6Detail.Text = "点击右侧检测或尝试启用无线网卡 IPv6";
            return;
        }

        if (!snap.WifiConnected)
        {
            SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "未连 Wi-Fi", BadgeTone.Neutral);
            TxtWifiIpv6Detail.Text = "当前未连接 Wi-Fi（有线连接时也可按需开启下方 SNI 分片）";
            BtnWifiIpv6.Content = "检测 IPv6";
            return;
        }

        string wifiDisplayName = !string.IsNullOrEmpty(_lastStatus?.WifiSsid) ? _lastStatus!.WifiSsid : snap.WifiAlias;

        if (snap.HasUsableAddress)
        {
            if (_lastIpv6Probe is { Reachable: true } okProbe)
            {
                SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "IPv6 可用", BadgeTone.Green);
                string prefWarn = snap.PreferIpv4Reg ? "（注意：注册表设为优先 IPv4）" : "，Steam/直播可直通，通常无需开 SNI 分片";
                TxtWifiIpv6Detail.Text = $"{wifiDisplayName} 已通 {snap.PrefixSummary}{prefWarn}";
                WifiIpv6BadgeBorder.ToolTip = $"{snap.GlobalIpv6Address}\n探测结果：{okProbe.Detail}";
                BtnWifiIpv6.Content = "复测 IPv6";
            }
            else if (_lastIpv6Probe is { Reachable: false } failProbe)
            {
                SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "IPv6 不可用", BadgeTone.Red);
                TxtWifiIpv6Detail.Text = $"{wifiDisplayName} 已拿 {snap.PrefixSummary} 但外网不通，可手动开启下方 SNI 分片";
                WifiIpv6BadgeBorder.ToolTip = $"{snap.GlobalIpv6Address}\n探测结果：{failProbe.Detail}";
                BtnWifiIpv6.Content = "重试 IPv6";
            }
            else
            {
                SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "已获取 IPv6", BadgeTone.Blue);
                TxtWifiIpv6Detail.Text = $"{wifiDisplayName} 已获取 {snap.PrefixSummary}，点击右侧验证连通";
                WifiIpv6BadgeBorder.ToolTip = snap.GlobalIpv6Address;
                BtnWifiIpv6.Content = "验证 IPv6";
            }
            return;
        }

        if (snap.GlobalRegDisabled)
        {
            SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "系统已禁用", BadgeTone.Red);
            TxtWifiIpv6Detail.Text = "注册表全局禁用了 IPv6，建议直接开启下方 SNI 分片";
            BtnWifiIpv6.Content = "尝试启用 IPv6";
        }
        else if (!snap.Ipv6Supported)
        {
            SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "网卡未启用", BadgeTone.Amber);
            TxtWifiIpv6Detail.Text = $"{snap.WifiAlias} 未启用 IPv6 协议，点右侧一键启用；不行再开 SNI 分片";
            BtnWifiIpv6.Content = "启用 IPv6";
        }
        else
        {
            SetBadge(WifiIpv6BadgeBorder, TxtWifiIpv6Badge, "IPv6 不可用", BadgeTone.Amber);
            TxtWifiIpv6Detail.Text = "当前 Wi-Fi 未下发公网 IPv6，点右侧续约重试，或手动开启下方 SNI 分片";
            BtnWifiIpv6.Content = "尝试启用 IPv6";
        }
    }

    private void UpdateSniScopeButtons()
    {
        bool isGlobal = _sniScope == SniScope.AllExceptExcluded;
        BtnSniSteam.Appearance = isGlobal ? ControlAppearance.Transparent : ControlAppearance.Secondary;
        BtnSniSteam.BorderThickness = isGlobal ? new Thickness(0) : new Thickness(1);
        BtnSniSteam.FontWeight = isGlobal ? FontWeights.Normal : FontWeights.SemiBold;

        BtnSniGlobal.Appearance = isGlobal ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        BtnSniGlobal.BorderThickness = isGlobal ? new Thickness(1) : new Thickness(0);
        BtnSniGlobal.FontWeight = isGlobal ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void BtnSniSteam_Click(object sender, RoutedEventArgs e)
    {
        _sniScope = SniScope.SteamAndLive;
        _sni.Scope = _sniScope;
        UpdateSniScopeButtons();
        SaveAppearanceSettings();
        if (_sni.IsRunning) EmitLog("SNI 分片范围已切换为：Steam + 直播精准模式（实时生效）。", LogLevel.Highlight);
    }

    private void BtnSniGlobal_Click(object sender, RoutedEventArgs e)
    {
        _sniScope = SniScope.AllExceptExcluded;
        _sni.Scope = _sniScope;
        UpdateSniScopeButtons();
        SaveAppearanceSettings();
        if (_sni.IsRunning) EmitLog("SNI 分片范围已切换为：全域名模式（自动排除 QQ/内网，实时生效）。", LogLevel.Highlight);
    }

    private void BtnToggleSni_Click(object sender, RoutedEventArgs e)
    {
        if (_sni.IsRunning)
        {
            _sni.Stop();
            UpdateUiFromState();
            ShowToast("SNI 加速已关闭", "WinDivert 驱动已安全释放", ControlAppearance.Secondary, SymbolRegular.FlashOff20, 2);
            return;
        }

        var (ok, msg) = _sni.Start(_sniScope);
        UpdateUiFromState();
        if (ok)
        {
            ShowToast("SNI 分片加速已开启", msg, ControlAppearance.Success, SymbolRegular.Flash20, 3);
        }
        else
        {
            EmitLog($"开启 SNI 加速失败：{msg}", LogLevel.Error);
            ShowToast("开启 SNI 加速失败", msg, ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
        }
    }

    private async void BtnTestSni_Click(object sender, RoutedEventArgs e)
    {
        if (_actionBusyCount > 0) return;
        using var busy = BeginActionBusy("正在验证 Steam 下载节点与下载速度…");

        var statsBefore = _sni.GetStats();
        EmitLog($"开始验证 Steam 下载节点与 3 秒吞吐（SNI 加速：{(statsBefore.IsRunning ? "已开启" : "未开启")}）…", LogLevel.Highlight);

        var targets = new (string Name, string Url)[]
        {
            ("Steam TYO3", "https://cache2-tyo3.steamcontent.com/"),
            ("Steam Akamai", "https://steampipe.akamaized.net/"),
            ("Steam 国服CDN", "https://st.dl.eccdnx.com/"),
            ("斗鱼", "https://www.douyu.com/"),
            ("虎牙", "https://www.huya.com/")
        };

        int passed = 0;
        var summaryParts = new List<string>();
        foreach (var (name, url) in targets)
        {
            var (ok, note) = await ProbeUrlAsync(url, 4000);
            if (ok) passed++;
            EmitLog($"  {name,-12} {note}", ok ? LogLevel.Success : LogLevel.Warning);
            summaryParts.Add($"{name}:{(ok ? "通" : "超时")}");
        }

        var (speedOk, mbps, speedNote) = await MeasureDownloadSpeedAsync(3);
        var statsAfter = _sni.GetStats();
        long deltaSplit = Math.Max(0, statsAfter.TotalSplit - statsBefore.TotalSplit);
        long deltaMatched = Math.Max(0, statsAfter.TotalMatched - statsBefore.TotalMatched);
        EmitLog($"  3 秒下载实测：{speedNote}（本轮首包拦截 {deltaMatched} / 分片 {deltaSplit}，数据流内核直通）",
            speedOk ? LogLevel.Highlight : LogLevel.Warning);

        ShowToast(
            $"验证完成：{passed}/{targets.Length} 通过",
            speedOk ? $"下载 {mbps:F1} Mbps · 分片 {deltaSplit} 次" : string.Join(" · ", summaryParts),
            passed >= 4 ? ControlAppearance.Success : ControlAppearance.Caution,
            SymbolRegular.Pulse20, 4);
    }

    private static async Task<(bool Ok, string Note)> ProbeUrlAsync(string url, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = new System.Net.Http.SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(timeoutMs),
                PooledConnectionLifetime = TimeSpan.Zero
            };
            using var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Head, url);
            using var resp = await http.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            sw.Stop();
            return (true, $"HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds}ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, $"失败 ({sw.ElapsedMilliseconds}ms): {ex.Message}");
        }
    }

    private static async Task<(bool Ok, double Mbps, string Note)> MeasureDownloadSpeedAsync(int seconds)
    {
        long totalBytes = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var tasks = Enumerable.Range(0, 4).Select(async idx =>
            {
                try
                {
                    using var handler = new System.Net.Http.SocketsHttpHandler
                    {
                        UseProxy = false,
                        ConnectTimeout = TimeSpan.FromSeconds(3)
                    };
                    using var http = new System.Net.Http.HttpClient(handler);
                    string url = $"http://test.xidian.edu.cn/backend/garbage.php?r=sni{idx}_{Environment.TickCount64}&ckSize=100";
                    using var resp = await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                    await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                    byte[] buf = new byte[65536];
                    while (!cts.IsCancellationRequested)
                    {
                        int n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                        Interlocked.Add(ref totalBytes, n);
                    }
                }
                catch { }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            sw.Stop();
            double sec = Math.Max(0.2, sw.Elapsed.TotalSeconds);
            double mbps = totalBytes * 8.0 / sec / 1e6;
            double mbs = totalBytes / sec / (1024.0 * 1024.0);
            if (totalBytes > 0)
                return (true, mbps, $"{mbps:F1} Mbps ({mbs:F1} MB/s，共 {totalBytes / (1024.0 * 1024.0):F1} MB)");
            return (false, 0, "校内测速节点未返回数据（可能当前不在校园网）");
        }
        catch (Exception ex)
        {
            return (false, 0, $"测速失败：{ex.Message}");
        }
    }

    private void UpdateSniUi()
    {
        var st = _sni.GetStats();
        bool isBusy = _actionBusyCount > 0;
        BtnToggleSni.IsEnabled = !isBusy;
        BtnToggleSni.Content = st.IsRunning ? "关闭 SNI 分片" : "开启 SNI 分片";
        BtnToggleSni.Appearance = st.IsRunning ? ControlAppearance.Danger : ControlAppearance.Primary;
        BtnToggleSni.Icon = new SymbolIcon(st.IsRunning ? SymbolRegular.FlashOff20 : SymbolRegular.Flash20);
        BtnTestSni.IsEnabled = !isBusy;

        if (st.IsRunning)
        {
            string hostTip = string.IsNullOrEmpty(st.LastHost) ? "等待命中目标域名" : $"最近分片：{st.LastHost}";
            SetBadge(SniStatusPill, TxtSniStatus, $"分片中 · {st.TotalSplit} 次", BadgeTone.Green);
            SniStatusPill.ToolTip = $"已检查首包 {st.TotalMatched} 次 · 已分片 {st.TotalSplit} 次 · {hostTip}";
        }
        else
        {
            SetBadge(SniStatusPill, TxtSniStatus, "SNI 未开启", BadgeTone.Neutral);
            SniStatusPill.ToolTip = "仅无可用 IPv6 或仍受限时按需开启；只切首包，下载与游戏零降速";
        }
        UpdateWifiIpv6Ui();
    }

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
            var v6 = await Task.Run(WifiIpv6Service.InspectLocalWifiIpv6);
            if (!string.Equals(_probedIpv6Addr, v6.GlobalIpv6Address, StringComparison.Ordinal))
            {
                _lastIpv6Probe = null;
                _probedIpv6Addr = string.Empty;
            }
            _lastWifiIpv6 = v6;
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
            BtnWinClose.IsEnabled = allowClose;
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
                heroTitle = s.IsCampusWifi
                    ? (string.IsNullOrEmpty(s.WifiSsid) ? "校园网 Wi-Fi 承载中" : $"校园网 Wi-Fi 承载中（{s.WifiSsid}）")
                    : "Wi-Fi 热点保底承载中";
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
            if (s.IsCampusWifi)
            {
                heroTitle = "当前出口：校园网 Wi-Fi";
                heroBadge = "空闲 · 校园网";
                accentColor = Color.FromRgb(16, 185, 129);
                heroTone = BadgeTone.Green;
            }
            else
            {
                heroTitle = "当前出口：Wi-Fi 热点";
                heroBadge = "空闲 · 热点";
                accentColor = Color.FromRgb(14, 165, 233);
                heroTone = BadgeTone.Blue;
            }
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
        string sniStr = _sni.IsRunning ? $" · SNI 分片({_sni.GetStats().TotalSplit})" : string.Empty;

        HeroGlowStop.Color = accentColor;
        HeroAccentBar.Background = new SolidColorBrush(accentColor);
        HeroIconTile.Background = new SolidColorBrush(Color.FromArgb((byte)(_isDark ? 48 : 34), accentColor.R, accentColor.G, accentColor.B));
        HeroIcon.Symbol = heroSymbol;
        HeroIcon.Foreground = new SolidColorBrush(accentColor);
        SetHeroPulse(shouldPulse, accentColor);

        TxtHeroTitle.Text = heroTitle;
        SetBadge(HeroBadgeBorder, TxtHeroBadge, heroBadge, heroTone);
        TxtHeroSub.Text = $"默认承载：{TranslatePath(s)} · 电话簿：{parkLabel}{probeStr}{sniStr} · 更新 {s.LastCheckedAt}";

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
        TxtWifiName.Text = s.IsCampusWifi
            ? (string.IsNullOrEmpty(s.WifiSsid) ? "校园网 Wi-Fi" : $"校园网 Wi-Fi · {s.WifiSsid}")
            : !string.IsNullOrEmpty(s.WifiSsid)
                ? $"Wi-Fi 热点 · {s.WifiSsid}"
                : (string.IsNullOrEmpty(s.WifiName) ? "Wi-Fi 网络" : $"Wi-Fi · {s.WifiName}");
        TxtWifiIp.Text = !string.IsNullOrEmpty(s.WifiIp) ? s.WifiIp : (s.WifiStatus == "Up" ? "已连接" : "未连接");
        TxtWifiGw.Text = $"网关：{(string.IsNullOrEmpty(s.WifiGateway) ? "—" : s.WifiGateway)}";
        TxtWifiSpeed.Text = $"测速 {_wifiSpeed}";
        if (s.WifiAlive)
            SetBadge(WifiBadgeBorder, TxtWifiBadge, s.IsCampusWifi ? "校园网可用" : "热点可用", BadgeTone.Green);
        else
            SetBadge(WifiBadgeBorder, TxtWifiBadge, s.WifiStatus == "Up" ? "网关不通" : "未连 Wi-Fi", BadgeTone.Red);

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
        else if (s.WifiAlive && s.IsCampusWifi)
            SetBadge(GameHintPill, TxtGameHint, $"当前为校园网 Wi-Fi（{s.WifiSsid}）· 保底建议换手机热点", BadgeTone.Amber);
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
        UpdateSniUi();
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
                BadgeTone.Red => (Color.FromArgb(36, 244, 63, 94), Color.FromRgb(190, 18, 60)),
                _ => (Color.FromArgb(30, 15, 23, 42), Color.FromRgb(30, 41, 59))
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

    private static string TranslatePath(NetworkStatusSnapshot s) => s.CurrentPath switch
    {
        "pppoe" => "校园网拨号",
        "wifi" => s.IsCampusWifi
            ? (string.IsNullOrEmpty(s.WifiSsid) ? "校园网 Wi-Fi" : $"校园网 Wi-Fi（{s.WifiSsid}）")
            : (string.IsNullOrEmpty(s.WifiSsid) ? "Wi-Fi 热点" : $"Wi-Fi 热点（{s.WifiSsid}）"),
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
        var timeBrush = new SolidColorBrush(_isDark ? Color.FromRgb(186, 198, 214) : Color.FromRgb(51, 65, 85));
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
            _ => Color.FromRgb(15, 23, 42)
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

            string wifiTag = _lastStatus?.IsCampusWifi == true
                ? (string.IsNullOrEmpty(_lastStatus.WifiSsid) ? "校园网Wi-Fi" : $"校园网({_lastStatus.WifiSsid})")
                : (!string.IsNullOrEmpty(_lastStatus?.WifiSsid) ? $"热点({_lastStatus.WifiSsid})" : "Wi-Fi");
            string verdict = _lastStatus?.IsCampusWifi == true
                ? res.Verdict.Replace("Wi-Fi", "校园网 Wi-Fi")
                : res.Verdict;

            EmitLog($"  拨号  {res.Dial.Ip}  {(res.Dial.Ok ? "可用" : "不可用")}  探针 {res.Dial.Passed}/{res.Dial.Total}  测速 {_dialSpeed}  源={res.Dial.Egress}", res.Dial.Ok ? LogLevel.Success : LogLevel.Warning);
            EmitLog($"  {wifiTag} {res.Wifi.Ip}  {(res.Wifi.Ok ? "可用" : "不可用")}  探针 {res.Wifi.Passed}/{res.Wifi.Total}  测速 {_wifiSpeed}  源={res.Wifi.Egress}", res.Wifi.Ok ? LogLevel.Success : LogLevel.Warning);
            EmitLog($"  => {verdict}", LogLevel.Highlight);
            ShowToast("双出口测速完成", verdict, ControlAppearance.Info, SymbolRegular.Pulse20, 4);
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

    private async Task CheckUpdateOnStartupAsync()
    {
        try
        {
            await Task.Delay(1500);
            if (_updateCheckBusy || _reallyExiting || !IsLoaded) return;

            var check = await UpdateService.CheckLatestAsync();
            if (_reallyExiting || _updateCheckBusy || !IsLoaded) return;
            if (!check.HasUpdate || string.IsNullOrEmpty(check.LatestVersion)) return;

            EmitLog($"启动检测到新版本 v{check.LatestVersion}（当前 v{check.CurrentVersion}，来源：{check.SourceName}）。", LogLevel.Highlight);
            BtnCheckUpdate.Content = $"更新 v{check.LatestVersion}";

            // Avoid blocking off-screen automated render/smoke tests
            if (!IsVisible || Left < -5000 || Top < -5000) return;

            string notesSummary = FormatUpdateNotesSummary(check.Notes);
            string notesBlock = string.IsNullOrEmpty(notesSummary) ? string.Empty : $"\n\n更新内容：\n{notesSummary}";
            string prompt = $"检测到新版本 v{check.LatestVersion}（当前版本 v{check.CurrentVersion}）。{notesBlock}\n\n是否立即下载更新并自动重启？";

            var choice = MessageBox.Show(this, prompt, "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (choice == MessageBoxResult.Yes && !_reallyExiting && !_updateCheckBusy)
            {
                await DownloadAndApplyUpdateAsync(check);
            }
        }
        catch { }
    }

    private static string FormatUpdateNotesSummary(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return string.Empty;
        var lines = notes
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Take(8);
        string joined = string.Join("\n", lines);
        return joined.Length > 360 ? joined.Substring(0, 357) + "…" : joined;
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCheckBusy || _reallyExiting) return;
        _updateCheckBusy = true;
        BtnCheckUpdate.IsEnabled = false;
        UpdateInfo check;
        try
        {
            using (BeginActionBusy("正在检查更新…"))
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
            }
        }
        catch (Exception ex)
        {
            EmitLog($"检查更新异常：{ex.Message}", LogLevel.Error);
            ShowToast("检查更新异常", ex.Message, ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
            return;
        }
        finally
        {
            _updateCheckBusy = false;
            if (!_reallyExiting) BtnCheckUpdate.IsEnabled = true;
        }

        await DownloadAndApplyUpdateAsync(check);
    }

    private async Task DownloadAndApplyUpdateAsync(UpdateInfo check)
    {
        if (_updateCheckBusy || _reallyExiting || !check.HasUpdate || string.IsNullOrEmpty(check.LatestVersion)) return;
        _updateCheckBusy = true;
        BtnCheckUpdate.IsEnabled = false;
        try
        {
            UpdateDownloadOutcome dl;
            using (BeginActionBusy($"正在下载更新 v{check.LatestVersion}…"))
            {
                EmitLog($"发现新版本 v{check.LatestVersion}（当前 v{check.CurrentVersion}，来源：{check.SourceName}），开始自动下载…", LogLevel.Highlight);
                dl = await UpdateService.DownloadAsync(check, msg =>
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_actionBusyCount > 0) TxtBusy.Text = msg;
                    });
                });
            }

            if (string.IsNullOrEmpty(dl.FilePath))
            {
                string err = string.IsNullOrEmpty(dl.Error) ? "未知错误" : dl.Error;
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
            EmitLog($"更新异常：{ex.Message}", LogLevel.Error);
            ShowToast("更新异常", ex.Message, ControlAppearance.Danger, SymbolRegular.ErrorCircle20, 4);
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
        bool sniRunning = _sni.IsRunning;
        await RefreshStatusAsync(forceWifiPing: false);

        if (mgrRunning || redialRunning || sniRunning)
        {
            var active = new List<string>();
            if (mgrRunning) active.Add("游戏模式");
            if (redialRunning) active.Add("重拨模式");
            if (sniRunning) active.Add("SNI 分片");
            string msg = _pendingUpdate != null
                ? $"发现新版本 v{_pendingUpdate.Value.Version}。确定更新并重启吗？正在运行的 {string.Join("、", active)} 会一起停掉，并在退出前确保电话簿恢复为拨号优先。"
                : $"确定退出吗？正在运行的 {string.Join("、", active)} 会一起停掉，并在退出前确保电话簿恢复为拨号优先。";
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
        _sni.Stop();
        EmitLog("正在退出。", LogLevel.Normal);
        Close();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_reallyExiting)
        {
            _timer.Stop();
            _sni.Dispose();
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

        if (_sni.IsRunning)
        {
            var confirm = MessageBox.Show(this,
                "SNI 分片加速正在运行中，关闭窗口将同时停止 SNI 分片并释放驱动。\n确定退出吗？",
                "SNI 分片运行中", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        _timer.Stop();
        _sni.Dispose();
    }

    private sealed class BusyScope : IDisposable
    {
        private Action? _onDispose;
        public BusyScope(Action onDispose) => _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
