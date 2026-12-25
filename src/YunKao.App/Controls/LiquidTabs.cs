using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using YunKao.Core.Presentation;
using YunKao.Services;

namespace YunKao.Controls;

/// <summary>
/// 横向单选栏：分类栏（玻璃底座）与分段选择（面板内的平面底座）。
/// 语义、键盘与自动化由其中的 RadioButton 提供，这里只负责选中块、按压透镜和拖动。
/// </summary>
[ContentProperty(Name = nameof(Items))]
public sealed partial class LiquidTabs : Grid
{
    private const double Inset = 4;
    private const float LensPadding = 24;

    public static readonly DependencyProperty IsFlatProperty = Register(nameof(IsFlat), typeof(bool), false);
    public static readonly DependencyProperty TrackBrushProperty = Register(nameof(TrackBrush), typeof(Brush), null);
    public static readonly DependencyProperty PillBrushProperty = Register(nameof(PillBrush), typeof(Brush), null);
    public static readonly DependencyProperty SelectedInkProperty = Register(nameof(SelectedInk), typeof(Brush), null);

    private readonly LiquidGlassSurface _glass = new();
    private readonly Border _track = new() { IsHitTestVisible = false };
    private readonly Grid _gesture = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Margin = new Thickness(Inset), ManipulationMode = ManipulationModes.None };
    private readonly Border _pill = new() { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Grid _items = new();
    private readonly Grid _lensHost = new() { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, Opacity = 0 };
    private readonly TranslateTransform _pillAt = new(), _lensAt = new();
    private readonly ScaleTransform _scale = new();
    private readonly LiquidRailMotion _motion = new();
    private readonly LiquidPressBounce _bounce = new();
    private LiquidGlassLabels? _labels;
    private LiquidGlassRenderer? _lens;
    private bool _wired, _live, _animating, _lensReady;
    private uint? _pointer;
    private double _grabX, _grabY, _lastX, _speed, _lightX = .5, _lightY = .1;
    private ulong _lastSample;
    private long _lastTick;

    /// <summary>面板内使用：底座是平面填充，不再叠一层玻璃。</summary>
    public bool IsFlat { get => (bool)GetValue(IsFlatProperty); set => SetValue(IsFlatProperty, value); }
    public Brush? TrackBrush { get => (Brush?)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush? PillBrush { get => (Brush?)GetValue(PillBrushProperty); set => SetValue(PillBrushProperty, value); }
    /// <summary>选中文字的颜色，也是透镜里所有文字的颜色。</summary>
    public Brush? SelectedInk { get => (Brush?)GetValue(SelectedInkProperty); set => SetValue(SelectedInkProperty, value); }
    public UIElementCollection Items => _items.Children;

    private static DependencyProperty Register(string name, Type type, object? value)
        => DependencyProperty.Register(name, type, typeof(LiquidTabs),
            new PropertyMetadata(value, (sender, _) => ((LiquidTabs)sender).ApplyMaterial()));

    public LiquidTabs()
    {
        RenderTransform = _scale;
        RenderTransformOrigin = new Point(.5, .5);
        _pill.RenderTransform = _pillAt;
        _lensHost.RenderTransform = _lensAt;
        foreach (UIElement layer in new UIElement[] { _pill, _items, _lensHost }) _gesture.Children.Add(layer);
        foreach (UIElement layer in new UIElement[] { _glass, _track, _gesture }) Children.Add(layer);

        _gesture.AddHandler(PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        _gesture.AddHandler(PointerMovedEvent, new PointerEventHandler(OnMoved), true);
        _gesture.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        _gesture.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnCancelled), true);
        _gesture.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnCancelled), true);
        _gesture.SizeChanged += (_, _) => Arrange();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private int Count => _items.Children.Count;
    private double Step => _gesture.ActualWidth / Math.Max(1, Count);

    private int SelectedIndex
    {
        get
        {
            for (int i = 0; i < Count; i++)
                if (_items.Children[i] is RadioButton { IsChecked: true }) return i;
            return -1;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (!_wired)
        {
            _wired = true;
            for (int i = 0; i < Count; i++)
            {
                _items.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (_items.Children[i] is not RadioButton radio) continue;
                SetColumn(radio, i);
                radio.HorizontalAlignment = HorizontalAlignment.Stretch;
                radio.Checked += OnChecked;
            }
        }
        _labels = new LiquidGlassLabels(_items, vertical: false);
        GlassSettings.Changed += OnGlassChanged;
        MotionService.Changed += OnMotionChanged;
        ApplyMaterial();
        Arrange();
        // 页面载入时写入已保存的选项，只定位，不播放滑动。
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _live = IsLoaded);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _live = false;
        GlassSettings.Changed -= OnGlassChanged;
        MotionService.Changed -= OnMotionChanged;
        _pointer = null;
        _gesture.ReleasePointerCaptures();
        Settle();
        ReleaseLens();
        _labels?.Dispose();
        _labels = null;
    }

    private void OnGlassChanged(object? sender, EventArgs args)
    {
        if (_lens?.HasFailed == true) ReleaseLens();
        ApplyMaterial();
    }

    private void OnMotionChanged(object? sender, EventArgs args)
    {
        if (MotionService.ReduceMotion) Settle();
    }

    private void OnChecked(object sender, RoutedEventArgs args)
    {
        _labels?.Invalidate();
        if (_pointer.HasValue) return;
        if (_live) Aim(SelectedIndex);
        else Settle();
    }

    // ---------------- 材质 ----------------

    private void ApplyMaterial()
    {
        bool solid = GlassSettings.IsSolid;
        _glass.Visibility = IsFlat || solid ? Visibility.Collapsed : Visibility.Visible;
        _glass.Tint = _glass.SolidBackground = TrackBrush;
        _track.Visibility = IsFlat || solid ? Visibility.Visible : Visibility.Collapsed;
        _track.Background = TrackBrush;
        _pill.Background = PillBrush;
        if (!IsLoaded) return;

        if (_labels is not null) _labels.Ink = (SelectedInk as SolidColorBrush)?.Color;
        _labels?.Invalidate();
        LiquidGlassScene? scene = solid ? null : LiquidGlassScope.Find(this);
        if (scene is null) { ReleaseLens(); Paint(); return; }
        try
        {
            _lens ??= new LiquidGlassRenderer(_lensHost, scene, 0, _labels,
                materialReady: ready => { _lensReady = ready; Paint(); });
            double height = _gesture.ActualHeight;
            // 分段栏的透镜下面是平面底色，分类栏的透镜下面是清晰的窗口背景。
            var under = (TrackBrush as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.White;
            _lens.SetMaterial(new(new GlassCorners((float)height / 2), 0, IsFlat ? 4 : LiquidLensPreset.Refraction,
                LiquidLensPreset.Saturation, under, IsFlat ? 1 : 0, true, LensPadding, LiquidLensPreset.Dispersion,
                InteriorEffects: 0,
                Growth: new((float)Math.Min(Step * .18, 16), (float)(height * (IsFlat ? .24 : .28)))));
        }
        catch (Exception ex)
        {
            ReleaseLens();
            App.Services.Diagnostics.Warning("选择栏玻璃不可用：" + ex.Message);
        }
    }

    private void ReleaseLens()
    {
        _lens?.Dispose();
        _lens = null;
        _lensReady = false;
    }

    private void Arrange()
    {
        double height = _gesture.ActualHeight;
        if (Count == 0 || height <= 0) return;
        double outer = (height + 2 * Inset) / 2;
        _glass.SurfaceCorners = _track.CornerRadius = new CornerRadius(outer);
        _pill.CornerRadius = new CornerRadius(height / 2);
        _pill.Width = Step;
        _lensHost.Width = Step + 2 * LensPadding;
        _lensHost.Margin = new Thickness(-LensPadding, -LensPadding, -LensPadding, -LensPadding);
        ApplyMaterial();
        if (!_pointer.HasValue) Settle();
    }

    // ---------------- 手势 ----------------

    private double IndexAt(double x) => (x - Step / 2) / Math.Max(1, Step);

    private void OnPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_gesture);
        if (_pointer.HasValue || !point.Properties.IsLeftButtonPressed) return;
        // RadioButton 会先捕获指针；转交给整条栏，才能跨项拖动。
        for (var node = args.OriginalSource as DependencyObject; node is not null && node != _gesture; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ButtonBase button) continue;
            button.ReleasePointerCapture(args.Pointer);
            break;
        }
        if (!_gesture.CapturePointer(args.Pointer)) return;
        _pointer = point.PointerId;
        double center = point.Position.X - Step / 2;
        double grabbed = Math.Abs(center - _motion.Position) <= Step / 2
            ? _motion.Position : Math.Round(IndexAt(point.Position.X)) * Step;
        _grabX = center - grabbed;
        _grabY = point.Position.Y;
        _lastX = point.Position.X;
        _lastSample = point.Timestamp;
        _speed = 0;
        _bounce.Press();
        Follow(point);
        args.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_gesture);
        if (_pointer != point.PointerId) return;
        if (point.Timestamp > _lastSample)
        {
            double dt = (point.Timestamp - _lastSample) / 1_000_000d;
            _speed += (1 - Math.Exp(-dt * 30)) * ((point.Position.X - _lastX) / dt - _speed);
        }
        _lastSample = point.Timestamp;
        _lastX = point.Position.X;
        Follow(point);
        args.Handled = true;
    }

    private void Follow(PointerPoint point)
    {
        double index = Math.Clamp(IndexAt(point.Position.X - _grabX), 0, Count - 1);
        _lightX = Math.Clamp(point.Position.X / Math.Max(1, _gesture.ActualWidth), 0, 1);
        _lightY = Math.Clamp(point.Position.Y / Math.Max(1, _gesture.ActualHeight), 0, 1);
        Aim(index, held: true, cross: (point.Position.Y - _grabY) * .12);
    }

    private void OnReleased(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(_gesture);
        if (_pointer != point.PointerId) return;
        _pointer = null;
        _bounce.Release();
        _gesture.ReleasePointerCapture(args.Pointer);
        bool inside = point.Position.X > -24 && point.Position.X < _gesture.ActualWidth + 24
            && point.Position.Y > -24 && point.Position.Y < _gesture.ActualHeight + 24;
        if (inside)
        {
            double speed = point.Timestamp - _lastSample > 100_000 ? 0 : _speed;
            int index = LiquidRailMotion.ReleaseIndex(IndexAt(point.Position.X - _grabX), speed, Step, Count);
            if (_items.Children[index] is RadioButton { IsEnabled: true } radio)
            {
                radio.Focus(FocusState.Pointer);
                radio.IsChecked = true;
            }
        }
        Aim(SelectedIndex);
        args.Handled = true;
    }

    private void OnCancelled(object sender, PointerRoutedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, _gesture) || _pointer != args.Pointer.PointerId) return;
        _pointer = null;
        _bounce.Release();
        Aim(SelectedIndex);
    }

    // ---------------- 动效 ----------------

    private void Aim(double index, bool held = false, double cross = 0)
    {
        if (MotionService.ReduceMotion && !held) { Settle(); return; }
        if (MotionService.ReduceMotion) return;
        _motion.Aim(Math.Max(0, index) * Step, held, held ? 1 : 0, cross);
        if (_animating) return;
        _animating = true;
        _lastTick = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, object args)
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds;
        _lastTick = now;
        _motion.Advance(elapsed);
        _bounce.Advance(elapsed);
        Paint();
        if (!_motion.Moving && !_bounce.Moving) StopFrames();
    }

    private void StopFrames()
    {
        if (_animating) CompositionTarget.Rendering -= OnFrame;
        _animating = false;
    }

    private void Settle()
    {
        StopFrames();
        _bounce.Reset();
        _motion.Snap(Math.Max(0, SelectedIndex) * Step);
        Paint();
    }

    private void Paint()
    {
        _pillAt.X = _lensAt.X = _motion.Position;
        _pillAt.Y = _lensAt.Y = _motion.Cross;
        _scale.ScaleX = _scale.ScaleY = 1 + LiquidPressBounce.Growth(ActualWidth) * _bounce.Value;
        double lens = _lensReady ? Math.Clamp(_motion.Pressure * 3, 0, 1) : 0;
        _lensHost.Opacity = lens;
        _pill.Opacity = SelectedIndex < 0 ? 0 : 1 - lens;
        // 弹簧以纵向导航为基准，横向时把主轴与副轴互换。
        _lens?.SetInteraction(_motion.Pressure, _lightX, _lightY);
        _lens?.SetDeformation(_motion.Stretch, Math.PI / 2 - _motion.Angle, _motion.Bend, _motion.CrossBend, _motion.Energy);
        _lens?.Invalidate();
    }
}
