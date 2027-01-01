using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using CampusNetwork.Services;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace CampusNetwork;

public partial class UpdateDialog : Window
{
    private readonly UpdateInfo _info;
    private readonly bool _isDark;
    private readonly int _backdropIndex;
    private readonly Action<string>? _onLog;

    private CancellationTokenSource? _downloadCts;
    private bool _downloading;
    private double _currentFraction;
    private bool _indeterminate;

    public UpdateDownloadOutcome? DownloadOutcome { get; private set; }

    public UpdateDialog(UpdateInfo info, bool isDark, int backdropIndex, Action<string>? onLog = null)
    {
        InitializeComponent();
        _info = info;
        _isDark = isDark;
        _backdropIndex = backdropIndex;
        _onLog = onLog;

        TxtCurVer.Text = $"v{info.CurrentVersion}";
        TxtNewVer.Text = $"v{info.LatestVersion ?? "?"}";
        TxtFileSize.Text = info.ExpectedSize > 0
            ? $"· {info.ExpectedSize / (1024.0 * 1024.0):F2} MB"
            : string.Empty;
        TxtFileSize.Visibility = info.ExpectedSize > 0 ? Visibility.Visible : Visibility.Collapsed;

        string src = string.IsNullOrWhiteSpace(info.SourceName) ? "GitHub" : info.SourceName;
        TxtSourceNote.Text = $"来源：{src} · SHA-256 校验";

        ApplyAppearance();
        PopulateReleaseNotes(info.Notes);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.ApplyGlassBackdrop(hwnd, enableBlur: _backdropIndex == 0);
        };

        Loaded += (_, _) =>
        {
            DialogShell.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EaseOutOrDefault() }
            });
            DialogTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, 0.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EaseOutOrDefault() }
            });
        };
    }

    private static EasingMode EaseOutOrDefault() => EasingMode.EaseOut;

    private void ApplyAppearance()
    {
        static SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        static LinearGradientBrush FrozenGrad(Color c0, Color c1, Color c2, double p1 = 0.45)
        {
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            g.GradientStops.Add(new GradientStop(c0, 0.0));
            g.GradientStops.Add(new GradientStop(c1, p1));
            g.GradientStops.Add(new GradientStop(c2, 1.0));
            g.Freeze();
            return g;
        }

        if (_isDark)
        {
            var inkPrimary = Frozen(0xFF, 0xF8, 0xFA, 0xFC);
            var inkSecondary = Frozen(0xFF, 0xCB, 0xD5, 0xE1);
            Resources["TextFillColorPrimaryBrush"] = inkPrimary;
            Resources["TextFillColorSecondaryBrush"] = inkSecondary;
            Resources["ControlFillColorDefaultBrush"] = Frozen(0xFF, 0x2E, 0x35, 0x44);
            Resources["ControlStrokeColorDefaultBrush"] = Frozen(0x48, 0xFF, 0xFF, 0xFF);
            HeaderIcon.Foreground = Frozen(0xFF, 0x38, 0xBD, 0xF8);
            NewVerPill.Background = Frozen(0x36, 0x38, 0xBD, 0xF8);
            TxtNewVer.Foreground = Frozen(0xFF, 0x7D, 0xD3, 0xFC);
            ProgressTrackBg.Background = Frozen(0x36, 0x94, 0xA3, 0xB8);

            BtnClose.Foreground = inkSecondary;
            BtnLater.Foreground = inkPrimary;
            BtnLater.Background = Frozen(0x42, 0xFF, 0xFF, 0xFF);
            BtnLater.MouseOverBackground = Frozen(0x58, 0xFF, 0xFF, 0xFF);
            BtnLater.BorderBrush = Frozen(0x38, 0xFF, 0xFF, 0xFF);

            var darkPrimaryFg = Frozen(0xFF, 0x0B, 0x12, 0x20);
            BtnUpdateNow.Foreground = darkPrimaryFg;
            BtnUpdateNow.Background = Frozen(0xFF, 0x38, 0xBD, 0xF8);
            BtnUpdateNow.MouseOverBackground = Frozen(0xFF, 0x7D, 0xD3, 0xFC);
            BtnUpdateNow.BorderBrush = Frozen(0xFF, 0x38, 0xBD, 0xF8);
            if (BtnUpdateNow.Icon is SymbolIcon darkIcon) darkIcon.Foreground = darkPrimaryFg;

            if (_backdropIndex == 0)
            {
                // 磨砂 (Dark Blur)
                DialogShell.Background = FrozenGrad(
                    Color.FromArgb(0xB8, 0x16, 0x1E, 0x2E),
                    Color.FromArgb(0xA6, 0x0E, 0x13, 0x1E),
                    Color.FromArgb(0xB2, 0x16, 0x22, 0x34));
                DialogShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0x96, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x66, 0x88, 0xCC, 0xFF), 0.5);
                DialogSpecularSheen.Opacity = 0.40;
                Resources["CardBackgroundFillColorDefaultBrush"] = Frozen(0x88, 0x10, 0x15, 0x20);
                Resources["CardStrokeColorDefaultBrush"] = Frozen(0x3E, 0xFF, 0xFF, 0xFF);
                Resources["SubtleFillColorSecondaryBrush"] = Frozen(0x78, 0x0B, 0x10, 0x19);
                Resources["ControlFillColorSecondaryBrush"] = Frozen(0x46, 0xFF, 0xFF, 0xFF);
            }
            else if (_backdropIndex == 1)
            {
                // 半透明 (Dark Clear)
                DialogShell.Background = FrozenGrad(
                    Color.FromArgb(0xD8, 0x12, 0x17, 0x22),
                    Color.FromArgb(0xCC, 0x0C, 0x10, 0x19),
                    Color.FromArgb(0xD2, 0x14, 0x1B, 0x28));
                DialogShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xA2, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x6E, 0x90, 0xD0, 0xFF), 0.5);
                DialogSpecularSheen.Opacity = 0.40;
                Resources["CardBackgroundFillColorDefaultBrush"] = Frozen(0xCC, 0x0E, 0x13, 0x1D);
                Resources["CardStrokeColorDefaultBrush"] = Frozen(0x48, 0xFF, 0xFF, 0xFF);
                Resources["SubtleFillColorSecondaryBrush"] = Frozen(0xBA, 0x0A, 0x0E, 0x16);
                Resources["ControlFillColorSecondaryBrush"] = Frozen(0x36, 0xFF, 0xFF, 0xFF);
            }
            else
            {
                // 云母 (100% Opaque Dark Mica)
                DialogShell.Background = FrozenGrad(
                    Color.FromArgb(0xFF, 0x1E, 0x22, 0x2B),
                    Color.FromArgb(0xFF, 0x1A, 0x1E, 0x27),
                    Color.FromArgb(0xFF, 0x20, 0x23, 0x2E));
                DialogShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFF, 0x3D, 0x46, 0x5B),
                    Color.FromArgb(0xFF, 0x2D, 0x34, 0x45),
                    Color.FromArgb(0xFF, 0x3A, 0x43, 0x58), 0.5);
                DialogSpecularSheen.Opacity = 0.06;
                Resources["CardBackgroundFillColorDefaultBrush"] = Frozen(0xFF, 0x26, 0x2B, 0x36);
                Resources["CardStrokeColorDefaultBrush"] = Frozen(0xFF, 0x3A, 0x43, 0x56);
                Resources["SubtleFillColorSecondaryBrush"] = Frozen(0xFF, 0x20, 0x25, 0x30);
                Resources["ControlFillColorSecondaryBrush"] = Frozen(0xFF, 0x2D, 0x34, 0x44);
            }
        }
        else
        {
            var inkPrimary = Frozen(0xFF, 0x0B, 0x12, 0x20);
            var inkSecondary = Frozen(0xFF, 0x24, 0x30, 0x42);
            Resources["TextFillColorPrimaryBrush"] = inkPrimary;
            Resources["TextFillColorSecondaryBrush"] = inkSecondary;
            Resources["ControlFillColorDefaultBrush"] = Frozen(0xFF, 0xFF, 0xFF, 0xFF);
            Resources["ControlStrokeColorDefaultBrush"] = Frozen(0xFF, 0xD0, 0xDA, 0xE8);
            HeaderIcon.Foreground = Frozen(0xFF, 0x02, 0x84, 0xC7);
            NewVerPill.Background = Frozen(0x28, 0x0E, 0xA5, 0xE9);
            TxtNewVer.Foreground = Frozen(0xFF, 0x03, 0x69, 0xA1);
            ProgressTrackBg.Background = Frozen(0x28, 0x0F, 0x17, 0x2A);

            BtnClose.Foreground = inkSecondary;
            BtnLater.Foreground = inkPrimary;
            BtnLater.Background = Frozen(0xE8, 0xFF, 0xFF, 0xFF);
            BtnLater.MouseOverBackground = Frozen(0xFF, 0xF1, 0xF5, 0xF9);
            BtnLater.BorderBrush = Frozen(0xFF, 0xCB, 0xD5, 0xE1);

            var lightPrimaryFg = Frozen(0xFF, 0xFF, 0xFF, 0xFF);
            BtnUpdateNow.Foreground = lightPrimaryFg;
            BtnUpdateNow.Background = Frozen(0xFF, 0x00, 0x78, 0xD4);
            BtnUpdateNow.MouseOverBackground = Frozen(0xFF, 0x00, 0x67, 0xB8);
            BtnUpdateNow.BorderBrush = Frozen(0xFF, 0x00, 0x67, 0xB8);
            if (BtnUpdateNow.Icon is SymbolIcon lightIcon) lightIcon.Foreground = lightPrimaryFg;

            if (_backdropIndex == 0)
            {
                // 磨砂 (Light Luminous Blur)
                DialogShell.Background = FrozenGrad(
                    Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xC2, 0xF4, 0xFA, 0xFF));
                DialogShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xB0, 0xD6, 0xE4, 0xF5),
                    Color.FromArgb(0xD8, 0xC8, 0xE2, 0xFA), 0.5);
                DialogSpecularSheen.Opacity = 0.85;
                Resources["CardBackgroundFillColorDefaultBrush"] = Frozen(0xB8, 0xFF, 0xFF, 0xFF);
                Resources["CardStrokeColorDefaultBrush"] = Frozen(0xCC, 0xD8, 0xE5, 0xF4);
                Resources["SubtleFillColorSecondaryBrush"] = Frozen(0x98, 0xFF, 0xFF, 0xFF);
                Resources["ControlFillColorSecondaryBrush"] = Frozen(0xA6, 0xE8, 0xEF, 0xF8);
            }
            else if (_backdropIndex == 1)
            {
                // 半透明 (Light Clear Crystal)
                DialogShell.Background = FrozenGrad(
                    Color.FromArgb(0xD8, 0xF8, 0xFB, 0xFF),
                    Color.FromArgb(0xCC, 0xF6, 0xF9, 0xFE),
                    Color.FromArgb(0xD4, 0xEE, 0xF5, 0xFF));
                DialogShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0xC4, 0xD4, 0xE2, 0xF2),
                    Color.FromArgb(0xDC, 0xC4, 0xDA, 0xF4), 0.5);
                DialogSpecularSheen.Opacity = 0.72;
                Resources["CardBackgroundFillColorDefaultBrush"] = Frozen(0xDD, 0xFF, 0xFF, 0xFF);
                Resources["CardStrokeColorDefaultBrush"] = Frozen(0xD6, 0xD8, 0xE4, 0xF2);
                Resources["SubtleFillColorSecondaryBrush"] = Frozen(0xC4, 0xFF, 0xFF, 0xFF);
                Resources["ControlFillColorSecondaryBrush"] = Frozen(0xB8, 0xE4, 0xEC, 0xF6);
            }
            else
            {
                // 云母 (100% Opaque Light Mica)
                DialogShell.Background = FrozenGrad(
                    Color.FromArgb(0xFF, 0xF3, 0xF6, 0xFB),
                    Color.FromArgb(0xFF, 0xED, 0xF2, 0xF8),
                    Color.FromArgb(0xFF, 0xF4, 0xF2, 0xFA));
                DialogShell.BorderBrush = FrozenGrad(
                    Color.FromArgb(0xFF, 0xD0, 0xDA, 0xE8),
                    Color.FromArgb(0xFF, 0xDC, 0xE4, 0xEF),
                    Color.FromArgb(0xFF, 0xCE, 0xDA, 0xEC), 0.5);
                DialogSpecularSheen.Opacity = 0.08;
                Resources["CardBackgroundFillColorDefaultBrush"] = Frozen(0xFF, 0xFB, 0xFC, 0xFE);
                Resources["CardStrokeColorDefaultBrush"] = Frozen(0xFF, 0xDF, 0xE7, 0xF1);
                Resources["SubtleFillColorSecondaryBrush"] = Frozen(0xFF, 0xEE, 0xF2, 0xF8);
                Resources["ControlFillColorSecondaryBrush"] = Frozen(0xFF, 0xE6, 0xEC, 0xF5);
            }
        }
    }

    private void PopulateReleaseNotes(string? rawNotes)
    {
        NotesPanel.Children.Clear();
        var items = ParseReleaseNotes(rawNotes);
        if (items.Count == 0)
        {
            items.Add((false, string.Empty, "包含功能改进与稳定性修复，建议更新至最新版本。"));
        }

        var dotBrush = new SolidColorBrush(_isDark ? Color.FromRgb(56, 189, 248) : Color.FromRgb(2, 132, 199));
        dotBrush.Freeze();
        var primaryBrush = (Brush)Resources["TextFillColorPrimaryBrush"];
        var secondaryBrush = (Brush)Resources["TextFillColorSecondaryBrush"];

        bool firstItem = true;
        foreach (var (isHeading, lead, body) in items)
        {
            if (isHeading)
            {
                NotesPanel.Children.Add(new TextBlock
                {
                    Text = body,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = dotBrush,
                    Margin = new Thickness(0, firstItem ? 0 : 8, 0, 4)
                });
                firstItem = false;
                continue;
            }

            var row = new Grid { Margin = new Thickness(0, firstItem ? 0 : 5, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Ellipse
            {
                Width = 5,
                Height = 5,
                Fill = dotBrush,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(2, 7.5, 9, 0)
            };
            Grid.SetColumn(dot, 0);
            row.Children.Add(dot);

            var tb = new TextBlock
            {
                FontSize = 12.5,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                Foreground = primaryBrush
            };
            if (!string.IsNullOrEmpty(lead))
            {
                tb.Inlines.Add(new Run(lead) { FontWeight = FontWeights.SemiBold, Foreground = primaryBrush });
                if (!string.IsNullOrEmpty(body))
                {
                    tb.Inlines.Add(new Run(body) { Foreground = secondaryBrush });
                }
            }
            else
            {
                tb.Inlines.Add(new Run(body) { Foreground = primaryBrush });
            }

            Grid.SetColumn(tb, 1);
            row.Children.Add(tb);
            NotesPanel.Children.Add(row);
            firstItem = false;
        }
    }

    public static List<(bool IsHeading, string Lead, string Body)> ParseReleaseNotes(string? raw)
    {
        var result = new List<(bool, string, string)>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        string[] lines = raw.Replace("\r\n", "\n").Split('\n');
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // Stop at horizontal divider or file checksum footer (already shown cleanly in header/footer)
            if (line.StartsWith("---", StringComparison.Ordinal) ||
                line.Contains("文件校验", StringComparison.Ordinal) ||
                line.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            // Skip top-level redundant "## 更新内容" title
            if (Regex.IsMatch(line, @"^#{1,2}\s*更新内容"))
                continue;

            // Section subheading (e.g., "### 🐛 修复与改进")
            var hm = Regex.Match(line, @"^#{2,4}\s*(.+)$");
            if (hm.Success)
            {
                string heading = CleanInlineMarkdown(hm.Groups[1].Value);
                // Strip leading emoji/symbol characters that render as monochrome outlines in WPF TextBlock
                heading = Regex.Replace(heading, @"^[^\p{L}\p{N}\u4e00-\u9fff]+", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(heading))
                    result.Add((true, string.Empty, heading));
                continue;
            }

            // Strip list bullet or numbered prefix
            string content = Regex.Replace(line, @"^(?:[-*•]|\d+\.)\s+", string.Empty);

            // Split bold lead "**Title**：detail" or "**Title**: detail"
            var bm = Regex.Match(content, @"^\*\*(.+?)\*\*([：:\s]*)(.*)$");
            if (bm.Success)
            {
                string lead = CleanInlineMarkdown(bm.Groups[1].Value);
                string sep = bm.Groups[2].Value;
                string rest = CleanInlineMarkdown(bm.Groups[3].Value);
                if (!string.IsNullOrEmpty(rest))
                    result.Add((false, lead + (string.IsNullOrWhiteSpace(sep) ? "：" : sep), rest));
                else
                    result.Add((false, lead, string.Empty));
                continue;
            }

            string clean = CleanInlineMarkdown(content);
            if (!string.IsNullOrWhiteSpace(clean))
                result.Add((false, string.Empty, clean));
        }

        return result;
    }

    private static string CleanInlineMarkdown(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = text.Replace("**", string.Empty).Replace("`", string.Empty);
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
        return s.Trim();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void ProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateProgressBarVisual();
    }

    private void SetProgressVisual(double fraction, bool indeterminate)
    {
        _currentFraction = Math.Clamp(fraction, 0.0, 1.0);
        _indeterminate = indeterminate;
        UpdateProgressBarVisual();

        if (Resources["IndeterminatePulseStoryboard"] is Storyboard sb)
        {
            if (indeterminate) sb.Begin(this, true);
            else
            {
                sb.Stop(this);
                ProgressFill.Opacity = 1.0;
            }
        }
    }

    private void UpdateProgressBarVisual()
    {
        double trackW = ProgressTrack.ActualWidth;
        if (trackW <= 0) return;
        double targetW = _indeterminate ? trackW * 0.35 : trackW * _currentFraction;
        ProgressFill.Width = Math.Max(_indeterminate ? 24 : 0, targetW);
    }

    private async void BtnUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) return;
        _downloading = true;
        _downloadCts = new CancellationTokenSource();

        BtnUpdateNow.IsEnabled = false;
        BtnUpdateNow.Content = "下载中…";
        BtnLater.Content = "取消下载";
        BtnClose.IsEnabled = false;
        ProgressCard.Visibility = Visibility.Visible;
        ProgressCard.BorderBrush = (Brush)Resources["CardStrokeColorDefaultBrush"];
        TxtProgressStage.Text = $"正在连接下载源，准备下载 v{_info.LatestVersion}…";
        TxtProgressStats.Text = string.Empty;
        TxtProgressDetail.Text = "优先直连 GitHub，失败自动回退国内高速镜像";
        SetProgressVisual(0.0, indeterminate: true);

        try
        {
            _onLog?.Invoke($"开始下载新版本 v{_info.LatestVersion}（当前 v{_info.CurrentVersion}，来源：{_info.SourceName}）…");

            var outcome = await UpdateService.DownloadAsync(
                _info,
                onProgress: null,
                ct: _downloadCts.Token,
                onDetailedProgress: p =>
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_downloadCts?.IsCancellationRequested == true) return;
                        if (p.Stage == "connecting")
                        {
                            TxtProgressStage.Text = $"正在连接 {p.SourceName}…";
                            TxtProgressStats.Text = string.Empty;
                            TxtProgressDetail.Text = "若直连超时将自动切换国内镜像源";
                            SetProgressVisual(0.0, indeterminate: true);
                        }
                        else if (p.Stage == "downloading")
                        {
                            TxtProgressStage.Text = $"正在下载 v{_info.LatestVersion}…";
                            double readMb = p.BytesRead / (1024.0 * 1024.0);
                            if (p.TotalBytes > 0)
                            {
                                double totalMb = p.TotalBytes / (1024.0 * 1024.0);
                                TxtProgressStats.Text = $"{readMb:F1} / {totalMb:F1} MB · {p.Percent:F0}%";
                                SetProgressVisual(p.Percent / 100.0, indeterminate: false);
                            }
                            else
                            {
                                TxtProgressStats.Text = $"{readMb:F1} MB";
                                SetProgressVisual(0.35, indeterminate: true);
                            }
                            TxtProgressDetail.Text = $"当前通道：{p.SourceName}";
                        }
                        else if (p.Stage == "verifying")
                        {
                            TxtProgressStage.Text = "下载完成，正在校验文件完整性（SHA-256）…";
                            TxtProgressStats.Text = "100%";
                            TxtProgressDetail.Text = $"通道：{p.SourceName}";
                            SetProgressVisual(1.0, indeterminate: true);
                        }
                    });
                });

            if (_downloadCts.IsCancellationRequested)
            {
                ResetAfterCancel();
                return;
            }

            if (!string.IsNullOrEmpty(outcome.FilePath))
            {
                DownloadOutcome = outcome;
                TxtProgressStage.Text = $"校验通过（{outcome.SourceName}），正在准备自动替换并重启…";
                TxtProgressStats.Text = "✓";
                TxtProgressDetail.Text = "即将自动关闭当前窗口、更新程序并重新启动";
                SetProgressVisual(1.0, indeterminate: false);
                ProgressFill.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                await Task.Delay(450);
                _downloading = false;
                DialogResult = true;
                Close();
                return;
            }

            // Failed across all mirrors — allow instant retry
            SetProgressVisual(0.0, indeterminate: false);
            ProgressCard.BorderBrush = new SolidColorBrush(Color.FromArgb(140, 244, 63, 94));
            TxtProgressStage.Text = "下载失败，可点击右侧重试";
            TxtProgressStats.Text = "✗";
            TxtProgressDetail.Text = string.IsNullOrWhiteSpace(outcome.Error) ? "所有下载源均未成功，请检查网络" : outcome.Error;
            _onLog?.Invoke($"更新下载失败：{outcome.Error}");

            _downloading = false;
            BtnUpdateNow.IsEnabled = true;
            BtnUpdateNow.Content = "重试下载";
            BtnLater.Content = "稍后提醒";
            BtnClose.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            ResetAfterCancel();
        }
        catch (Exception ex)
        {
            SetProgressVisual(0.0, indeterminate: false);
            ProgressCard.BorderBrush = new SolidColorBrush(Color.FromArgb(140, 244, 63, 94));
            TxtProgressStage.Text = "下载出现异常";
            TxtProgressStats.Text = "✗";
            TxtProgressDetail.Text = ex.Message;
            _downloading = false;
            BtnUpdateNow.IsEnabled = true;
            BtnUpdateNow.Content = "重试下载";
            BtnLater.Content = "稍后提醒";
            BtnClose.IsEnabled = true;
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    private void ResetAfterCancel()
    {
        _downloading = false;
        SetProgressVisual(0.0, indeterminate: false);
        TxtProgressStage.Text = "已取消下载";
        TxtProgressStats.Text = string.Empty;
        TxtProgressDetail.Text = "可随时点「立即更新」重新开始";
        BtnUpdateNow.IsEnabled = true;
        BtnUpdateNow.Content = "立即更新";
        BtnLater.Content = "稍后提醒";
        BtnClose.IsEnabled = true;
    }

    private void BtnLater_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading)
        {
            try { _downloadCts?.Cancel(); } catch { }
            return;
        }
        DialogResult = false;
        Close();
    }

    private void Dialog_Closing(object? sender, CancelEventArgs e)
    {
        if (_downloading)
        {
            e.Cancel = true;
            try { _downloadCts?.Cancel(); } catch { }
        }
    }
}
