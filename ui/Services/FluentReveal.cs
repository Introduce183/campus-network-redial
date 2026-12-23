using System.Diagnostics;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace CampusNetwork.Services;

public enum RevealMode
{
    None,
    Card,
    Button
}

/// <summary>
/// Refined Windows 11 Fluent Iridescent Reveal:
/// - Applies to BOTH large Cards and interactive Buttons.
/// - Balanced 5-hue pearlescent spectrum (Sky Blue, Mint Aqua, Soft Lavender, Subtle Pink ~20%, Soft Peach).
/// - Subtle always-on flowing rim + gentle bottom-edge under-glow projection at rest.
/// - Smoothly brightens along the cursor proximity halo when hovering, projecting softly from the bottom of the frame.
/// </summary>
public static class FluentReveal
{
    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.RegisterAttached(
            "Mode",
            typeof(RevealMode),
            typeof(FluentReveal),
            new PropertyMetadata(RevealMode.None));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.RegisterAttached(
            "CornerRadius",
            typeof(double),
            typeof(FluentReveal),
            new PropertyMetadata(10.0));

    public static RevealMode GetMode(DependencyObject obj) => (RevealMode)obj.GetValue(ModeProperty);
    public static void SetMode(DependencyObject obj, RevealMode value) => obj.SetValue(ModeProperty, value);

    public static double GetCornerRadius(DependencyObject obj) => (double)obj.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject obj, double value) => obj.SetValue(CornerRadiusProperty, value);
}

public sealed class FluentRevealController
{
    private readonly Window _window;
    private readonly List<RevealAdorner> _adorners = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private bool _isDark;
    private bool _renderingHooked;
    private double _lastRenderMs;
    private Point? _lastMousePos;

    public FluentRevealController(Window window)
    {
        _window = window;
        _window.PreviewMouseMove += OnPreviewMouseMove;
        _window.MouseLeave += OnMouseLeave;
        _window.Activated += OnWindowActivated;
        _window.Deactivated += OnWindowDeactivated;
        _window.StateChanged += OnWindowStateChanged;
        _window.Closed += OnWindowClosed;
    }

    public void AttachAll()
    {
        _adorners.Clear();
        int idx = 0;
        WalkVisualTree(_window, ref idx);
        UpdateRenderLoopState();
    }

    public void SetDarkMode(bool isDark)
    {
        _isDark = isDark;
        foreach (var ad in _adorners)
        {
            ad.IsDark = isDark;
            ad.InvalidateVisual();
        }
    }

    /// <summary>Allows deterministic preview rendering at a specific window coordinate and flow angle.</summary>
    public void SimulateCursor(Point? windowPoint, double shimmerAngle = 28.0)
    {
        _lastMousePos = windowPoint;
        foreach (var ad in _adorners)
        {
            ad.FlowAngle = shimmerAngle;
        }
        UpdateAll(windowPoint);
        foreach (var ad in _adorners)
        {
            ad.InvalidateVisual();
        }
    }

    private void WalkVisualTree(DependencyObject parent, ref int idx)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement fe)
            {
                var mode = FluentReveal.GetMode(fe);
                if (mode != RevealMode.None)
                {
                    var layer = AdornerLayer.GetAdornerLayer(fe);
                    if (layer != null)
                    {
                        double phase = idx++ * 38.0;
                        var adorner = new RevealAdorner(fe, _window, mode, FluentReveal.GetCornerRadius(fe), phase)
                        {
                            IsDark = _isDark
                        };
                        layer.Add(adorner);
                        _adorners.Add(adorner);
                    }
                }
            }
            WalkVisualTree(child, ref idx);
        }
    }

    private void UpdateRenderLoopState()
    {
        bool shouldRun = _adorners.Count > 0 &&
                         _window.IsVisible &&
                         _window.WindowState != WindowState.Minimized;

        if (shouldRun && !_renderingHooked)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _renderingHooked = true;
        }
        else if (!shouldRun && _renderingHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _renderingHooked = false;
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        // Smooth ~33fps ambient flow across all visible cards & buttons with minimal CPU usage
        double nowMs = _clock.Elapsed.TotalMilliseconds;
        if (nowMs - _lastRenderMs < 30.0) return;
        _lastRenderMs = nowMs;

        // Calm, unhurried 6.4s full prismatic cycle
        double angle = (nowMs / 6400.0 * 360.0) % 360.0;
        foreach (var ad in _adorners)
        {
            if (ad.ShouldAnimate)
            {
                ad.FlowAngle = angle;
                ad.InvalidateVisual();
            }
        }
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(_window);
        _lastMousePos = pos;
        UpdateAll(pos);
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        _lastMousePos = null;
        UpdateAll(null);
    }

    private void OnWindowActivated(object? sender, EventArgs e) => UpdateRenderLoopState();

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateRenderLoopState();

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_lastMousePos.HasValue)
        {
            _lastMousePos = null;
            UpdateAll(null);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _renderingHooked = false;
        }
    }

    private void UpdateAll(Point? windowPos)
    {
        double angle = (_clock.Elapsed.TotalMilliseconds / 6400.0 * 360.0) % 360.0;
        foreach (var ad in _adorners)
        {
            ad.FlowAngle = angle;
            ad.UpdateMouse(windowPos);
        }
    }

    private sealed class RevealAdorner : Adorner
    {
        private readonly FrameworkElement _target;
        private readonly Window _window;
        private readonly RevealMode _mode;
        private readonly double _cornerRadius;
        private readonly double _phaseOffset;

        private Point? _localPoint;
        private bool _wasLit;

        public bool IsDark { get; set; }
        public double FlowAngle { get; set; }
        public bool ShouldAnimate => _target.IsVisible && (_mode == RevealMode.Card || _target.IsEnabled);

        private double ProximityRadius => _mode == RevealMode.Card ? 245.0 : 175.0;
        private double SurfaceRadius => _mode == RevealMode.Card ? 240.0 : 165.0;

        public RevealAdorner(FrameworkElement target, Window window, RevealMode mode, double cornerRadius, double phaseOffset)
            : base(target)
        {
            _target = target;
            _window = window;
            _mode = mode;
            _cornerRadius = cornerRadius;
            _phaseOffset = phaseOffset;
            IsHitTestVisible = false;
            _target.IsVisibleChanged += OnTargetIsVisibleChanged;
            if (!_target.IsVisible)
            {
                Visibility = Visibility.Collapsed;
            }
        }

        private void OnTargetIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!_target.IsVisible)
            {
                _localPoint = null;
                _wasLit = false;
                Visibility = Visibility.Collapsed;
            }
            else
            {
                Visibility = Visibility.Visible;
            }
            InvalidateVisual();
        }

        public void UpdateMouse(Point? windowPos)
        {
            if (!_target.IsVisible || _target.ActualWidth <= 0 || _target.ActualHeight <= 0 || !windowPos.HasValue)
            {
                if (_wasLit)
                {
                    _localPoint = null;
                    _wasLit = false;
                    InvalidateVisual();
                }
                return;
            }

            Point local;
            try
            {
                local = _window.TranslatePoint(windowPos.Value, _target);
            }
            catch
            {
                return;
            }

            double pad = ProximityRadius + 16;
            bool inRange = local.X >= -pad && local.X <= _target.ActualWidth + pad &&
                           local.Y >= -pad && local.Y <= _target.ActualHeight + pad;

            if (inRange)
            {
                _localPoint = local;
                _wasLit = true;
                InvalidateVisual();
            }
            else if (_wasLit)
            {
                _localPoint = null;
                _wasLit = false;
                InvalidateVisual();
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!_target.IsVisible) return;

            double w = _target.ActualWidth;
            double h = _target.ActualHeight;
            if (w <= 2 || h <= 2) return;

            bool isDisabledBtn = _mode == RevealMode.Button && !_target.IsEnabled;
            double r = Math.Min(_cornerRadius, Math.Min(w, h) / 2.0);
            double angle = (FlowAngle + _phaseOffset) % 360.0;

            // ==================== 1. Always-On Subtle Resting State (Soft & Understated) ====================
            if (!isDisabledBtn)
            {
                // 1a. Whisper-soft under-frame bottom reflection spilling subtly beneath the bottom edge
                DrawBottomUnderReflection(dc, w, h, r, angle, intensity: 0.38, cursorMask: null);

                // 1b. Subtle always-on flowing iridescent hairline border (softer at rest, brightens on hover)
                byte restAlpha = IsDark
                    ? (_mode == RevealMode.Card ? (byte)64 : (byte)78)
                    : (_mode == RevealMode.Card ? (byte)52 : (byte)64);
                var restBrush = BuildBalancedIridescentBrush(angle, restAlpha);
                double restThick = 1.1;
                double restInset = restThick / 2.0;
                var restPen = new Pen(restBrush, restThick);
                restPen.Freeze();
                dc.DrawRoundedRectangle(
                    null,
                    restPen,
                    new Rect(restInset, restInset, Math.Max(0, w - restThick), Math.Max(0, h - restThick)),
                    Math.Max(0, r - restInset),
                    Math.Max(0, r - restInset));
            }

            // ==================== 2. Hover / Proximity Enhanced State ====================
            if (!_localPoint.HasValue) return;

            Point p = _localPoint.Value;
            double scale = isDisabledBtn ? 0.25 : 1.0;

            var proximityMask = BuildRadialMask(p, ProximityRadius, scale);

            // 2a. Enhanced bottom-projected under-reflection right underneath the frame near cursor
            DrawBottomUnderReflection(dc, w, h, r, angle, intensity: 1.0 * scale, cursorMask: proximityMask);

            // 2b. Full-radius sakura-pink cursor spotlight (no premature spill cutoff -> circle continues seamlessly across adjacent buttons/cards)
            double spill = SurfaceRadius;
            bool nearSurface = p.X >= -spill && p.X <= w + spill && p.Y >= -spill && p.Y <= h + spill;
            if (nearSurface)
            {
                DrawBottomRecessedWash(dc, p, w, h, r, angle, scale);
            }

            // 2c. Enhanced flowing iridescent rim near cursor (clearly brighter on hover, still refined)
            byte hoverBloomAlpha = (byte)((IsDark ? 68 : 54) * scale);
            byte hoverRimAlpha = (byte)((IsDark ? 205 : 185) * scale);

            var bloomBrush = BuildBalancedIridescentBrush(angle, hoverBloomAlpha);
            var bloomPen = new Pen(bloomBrush, _mode == RevealMode.Button ? 3.2 : 3.0);
            bloomPen.Freeze();

            var rimBrush = BuildBalancedIridescentBrush(angle, hoverRimAlpha);
            double thickness = _mode == RevealMode.Button ? 1.65 : 1.55;
            double inset = thickness / 2.0;
            var rimPen = new Pen(rimBrush, thickness);
            rimPen.Freeze();

            dc.PushOpacityMask(proximityMask);
            dc.DrawRoundedRectangle(
                null,
                bloomPen,
                new Rect(1.0, 1.0, Math.Max(0, w - 2.0), Math.Max(0, h - 2.0)),
                Math.Max(0, r - 1.0),
                Math.Max(0, r - 1.0));
            dc.DrawRoundedRectangle(
                null,
                rimPen,
                new Rect(inset, inset, Math.Max(0, w - thickness), Math.Max(0, h - thickness)),
                Math.Max(0, r - inset),
                Math.Max(0, r - inset));
            dc.Pop();
        }

        /// <summary>
        /// Projects a soft, feathered iridescent light spill directly beneath the bottom edge of the card/button,
        /// giving the look of frosted glass softly backlit from underneath ("在框的底部映射出来，不要太突出").
        /// </summary>
        private void DrawBottomUnderReflection(DrawingContext dc, double w, double h, double r, double angle, double intensity, Brush? cursorMask)
        {
            double glowHeight = _mode == RevealMode.Card ? 7.5 : 6.0;
            double sideInset = Math.Min(r * 0.7, w * 0.15);
            double rectW = Math.Max(0, w - sideInset * 2);
            if (rectW <= 4) return;

            byte maxAlpha = (byte)Math.Clamp((IsDark ? 76 : 58) * intensity, 0, 255);
            var prism = BuildBalancedIridescentBrush(angle, maxAlpha);

            // Fade cleanly from bottom border (y=h) downward to transparent (y=h+glowHeight)
            var vMask = new LinearGradientBrush(
                Color.FromArgb(220, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                new Point(0.5, 0.0),
                new Point(0.5, 1.0));
            vMask.Freeze();

            var glowRect = new Rect(sideInset, h - 0.5, rectW, glowHeight);
            var clip = new RectangleGeometry(glowRect, glowHeight / 2.0, glowHeight / 2.0);
            clip.Freeze();

            if (cursorMask != null) dc.PushOpacityMask(cursorMask);
            dc.PushClip(clip);
            dc.PushOpacityMask(vMask);
            dc.DrawRectangle(prism, null, glowRect);
            dc.Pop();
            dc.Pop();
            if (cursorMask != null) dc.Pop();
        }

        /// <summary>
        /// Restores the soft sakura-pink cursor-tracking radial spotlight on hover, softly weighted toward
        /// the lower portion of the frame so it radiates cleanly from underneath without muddying text.
        /// </summary>
        private void DrawBottomRecessedWash(DrawingContext dc, Point p, double w, double h, double r, double angle, double scale)
        {
            byte a0 = (byte)((IsDark
                ? (_mode == RevealMode.Button ? 112 : 68)
                : (_mode == RevealMode.Button ? 92 : 56)) * scale);
            byte a1 = (byte)((IsDark
                ? (_mode == RevealMode.Button ? 48 : 28)
                : (_mode == RevealMode.Button ? 38 : 22)) * scale);

            Color c0 = IsDark ? Color.FromArgb(a0, 255, 118, 190) : Color.FromArgb(a0, 255, 76, 164);
            Color c1 = IsDark ? Color.FromArgb(a1, 255, 72, 160) : Color.FromArgb(a1, 255, 122, 190);
            Color c2 = Color.FromArgb(0, 255, 122, 190);

            double surfRad = SurfaceRadius;
            var pinkSpotlight = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = p,
                GradientOrigin = p,
                RadiusX = surfRad,
                RadiusY = surfRad
            };
            pinkSpotlight.GradientStops.Add(new GradientStop(c0, 0.00));
            pinkSpotlight.GradientStops.Add(new GradientStop(c1, 0.48));
            pinkSpotlight.GradientStops.Add(new GradientStop(c2, 1.00));
            pinkSpotlight.Freeze();

            // Soft vertical weighting: gentle at top, fullest toward the bottom of the frame
            var bottomMask = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0)
            };
            bottomMask.GradientStops.Add(new GradientStop(Color.FromArgb(_mode == RevealMode.Card ? (byte)55 : (byte)110, 255, 255, 255), 0.00));
            bottomMask.GradientStops.Add(new GradientStop(Color.FromArgb(_mode == RevealMode.Card ? (byte)145 : (byte)205, 255, 255, 255), 0.55));
            bottomMask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 255, 255, 255), 1.00));
            bottomMask.Freeze();

            var clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
            clip.Freeze();

            dc.PushClip(clip);
            dc.PushOpacityMask(bottomMask);
            dc.DrawRectangle(pinkSpotlight, null, new Rect(0, 0, w, h));
            dc.Pop();
            dc.Pop();
        }

        private static RadialGradientBrush BuildRadialMask(Point center, double radius, double scale)
        {
            byte a0 = (byte)Math.Clamp(255 * scale, 0, 255);
            byte a1 = (byte)Math.Clamp(175 * scale, 0, 255);
            var mask = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = center,
                GradientOrigin = center,
                RadiusX = radius,
                RadiusY = radius
            };
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(a0, 255, 255, 255), 0.00));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(a1, 255, 255, 255), 0.45));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.00));
            mask.Freeze();
            return mask;
        }

        /// <summary>
        /// Balanced 5-color pearlescent iridescent gradient where Pink is strictly ~20% (1/5 share):
        /// Sky Blue -> Mint Aqua -> Soft Lavender -> Subtle Pink -> Warm Peach -> Sky Blue.
        /// </summary>
        private LinearGradientBrush BuildBalancedIridescentBrush(double angle, byte alpha)
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                RelativeTransform = new RotateTransform(angle, 0.5, 0.5)
            };

            if (IsDark)
            {
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 56, 189, 248), 0.00));  // Ice Sky Blue
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 45, 212, 191), 0.20));  // Mint Aqua
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 167, 139, 250), 0.40)); // Soft Lavender
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 244, 114, 182), 0.60)); // Subtle Sakura Pink (~20%)
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 253, 186, 116), 0.80)); // Warm Soft Peach
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 56, 189, 248), 1.00));  // Seamless Loop
            }
            else
            {
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 14, 165, 233), 0.00));  // Clear Sky Blue
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 20, 184, 166), 0.20));  // Crisp Teal-Mint
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 139, 92, 246), 0.40));  // Soft Violet
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 236, 72, 153), 0.60));  // Subtle Rose Pink (~20%)
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 245, 158, 11), 0.80));  // Soft Amber Gold
                brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 14, 165, 233), 1.00));  // Seamless Loop
            }

            brush.Freeze();
            return brush;
        }
    }
}
