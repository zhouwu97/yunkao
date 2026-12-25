using System.Numerics;
using System.Runtime.CompilerServices;
using ComputeSharp;
using ComputeSharp.D2D1.Interop;
using ComputeSharp.D2D1.WinUI;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;
using YunKao.Core.Presentation;

namespace YunKao.Controls;

internal readonly record struct LiquidGlassMaterial(
    GlassCorners Corners, float Blur, float Refraction, float Saturation, Color Tint, float TintOpacity,
    bool ShowSheen, float Padding = 0, float Dispersion = .35f, float InteriorEffects = 1,
    bool CompareOnly = false, bool LensOptics = false, Vector2 Growth = default, float Shadow = 0);

/// <summary>GPU surface optics, ported from FlutterLiquidglass. No CPU normal maps or geometry-only deformation.</summary>
internal sealed class LiquidGlassRenderer : IDisposable
{
    private static readonly ConditionalWeakTable<LiquidGlassScene, SceneBitmaps> Bitmaps = new();
    private readonly Grid _host;
    private readonly LiquidGlassScene _scene;
    private readonly LiquidGlassLabels? _labels;
    private readonly Action<bool>? _materialReady;
    private readonly FrameworkElement? _switchTrack;
    private readonly float _opticalScale;
    private readonly PixelShaderEffect<SwitchTrackShader>? _trackEffect;
    private Color _trackColor;
    private readonly CanvasControl _canvas = new() { IsHitTestVisible = false };
    private readonly CropEffect _sceneCrop = new();
    private readonly BorderEffect _sceneBorder;
    private readonly Transform2DEffect _sceneEffect = new() { BorderMode = EffectBorderMode.Hard };
    private readonly GaussianBlurEffect _blur;
    private readonly SaturationEffect _saturation;
    private readonly Transform2DEffect _crisp = new() { InterpolationMode = CanvasImageInterpolation.NearestNeighbor };
    // Lenses are drawn on the display's pixel grid; ancestor scaling is folded into the drawing.
    private readonly bool _aligned;
    private readonly MatrixTransform _placement = new();
    private readonly ColorSourceEffect _transparent = new() { Color = Color.FromArgb(0, 0, 0, 0) };
    private readonly PixelShaderEffect<LiquidGlassShader> _shader;
    private CanvasBitmap? _backdrop;
    private CanvasRenderTarget? _target, _fineText, _pixelText;
    private (int Width, int Height) _targetSize;
    private int _version = -1;
    private LiquidGlassMaterial _material;
    private float _pressure, _stretch, _angle, _energy, _lift = 1;
    private bool _externalPose;
    private Vector2 _bend;
    private Vector2 _grab = new(.5f, .5f);
    private Vector2 _light = new(.22f, .05f);
    private bool _disposed, _failed, _ready;

    public bool HasFailed => _failed;
    public bool IsReady => _ready && !_failed;

    public LiquidGlassRenderer(Grid host, LiquidGlassScene scene, float cornerRadius,
        LiquidGlassLabels? labels = null, Action<bool>? materialReady = null,
        FrameworkElement? switchTrack = null, float opticalScale = 1)
    {
        _host = host;
        _scene = scene;
        _labels = labels;
        _materialReady = materialReady;
        _switchTrack = switchTrack;
        _opticalScale = opticalScale;
        _aligned = labels is not null || switchTrack is not null;
        _sceneBorder = new BorderEffect { Source = _sceneCrop, ExtendX = CanvasEdgeBehavior.Clamp, ExtendY = CanvasEdgeBehavior.Clamp };
        _sceneEffect.Source = _sceneBorder;
        _material = new(new GlassCorners(cornerRadius), 6, 24, 1.12f, Color.FromArgb(255, 232, 223, 252), .24f, true);
        _blur = new GaussianBlurEffect { Source = _sceneEffect, BorderMode = EffectBorderMode.Hard, Optimization = EffectOptimization.Balanced };
        _saturation = new SaturationEffect { Source = _blur, Saturation = 1.12f };
        _shader = new PixelShaderEffect<LiquidGlassShader>
        {
            // Include all displaced samples in the upstream input rectangles.
            TransformMapper = D2D1DrawTransformMapper<LiquidGlassShader>.Inflate(96),
        };
        if (switchTrack is not null)
        {
            _trackEffect = new PixelShaderEffect<SwitchTrackShader>
            {
                TransformMapper = D2D1DrawTransformMapper<SwitchTrackShader>.Inflate(96),
            };
            _trackEffect.Sources[0] = _saturation;
            _shader.Sources[0] = _trackEffect;
        }
        else _shader.Sources[0] = _saturation;
        _shader.Sources[1] = _shader.Sources[2] = _transparent;
        _canvas.CreateResources += OnCreateResources;
        _canvas.Draw += OnDraw;
        _scene.Changed += Invalidate;
        if (_labels is not null) { _labels.Changed += Invalidate; _labels.Invalidate(); }
        _scene.Invalidate();
        if (_aligned)
        {
            // A Canvas panel does not clip the enlarged drawing to the host's own slot.
            _canvas.RenderTransform = _placement;
            _layer.Children.Add(_canvas);
            host.Children.Add(_layer);
            host.SizeChanged += OnHostSizeChanged;
            FitCanvas();
        }
        else host.Children.Add(_canvas);
    }

    private readonly Canvas _layer = new() { IsHitTestVisible = false };

    private void OnHostSizeChanged(object sender, SizeChangedEventArgs args) => FitCanvas();

    private void FitCanvas()
    {
        double dpi = (_host.XamlRoot?.RasterizationScale ?? 1);
        double room = _switchTrack is null ? 1.08 : 1.25;
        // Whole physical pixels, so the surface is never stretched into its layout slot.
        _canvas.Width = Math.Ceiling(_host.ActualWidth * room * dpi + 2) / dpi;
        _canvas.Height = Math.Ceiling(_host.ActualHeight * room * dpi + 2) / dpi;
        Invalidate();
    }

    public void SetTrackColor(Color color)
    {
        if (_trackColor == color) return;
        _trackColor = color;
        Invalidate();
    }

    public void SetMaterial(LiquidGlassMaterial material)
    {
        if (_material == material) return;
        _material = material;
        Invalidate();
    }

    public void Invalidate()
    {
        if (!_disposed && !_failed) _canvas.Invalidate();
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        _backdrop = null;
        _version = -1;
        _sceneCrop.Source = null;
        ReleaseTargets();
        if (_aligned) FitCanvas();
        _targetSize = default;
        _failed = false;
        _canvas.Opacity = 1;
        SetReady(false);
    }

    public void SetInteraction(double pressure, double x, double y)
    {
        _pressure = (float)Math.Clamp(pressure, 0, 1.16);
        _light = new((float)Math.Clamp(x, 0, 1), (float)Math.Clamp(y, 0, 1));
        Invalidate();
    }

    public void SetDeformation(double stretch, double angle, double bendX, double bendY, double energy)
    {
        _stretch = (float)Math.Clamp(stretch, -.20, .34);
        _angle = (float)angle;
        _bend = new((float)Math.Clamp(bendX, -16, 16), (float)Math.Clamp(bendY, -16, 16));
        _energy = (float)Math.Clamp(energy, 0, 1);
        Invalidate();
    }

    public void SetPull(double x, double y, double grabX, double grabY, double energy)
    {
        _stretch = _angle = 0;
        _bend = new((float)Math.Clamp(x, -24, 24), (float)Math.Clamp(y, -24, 24));
        _grab = new((float)Math.Clamp(grabX, 0, 1), (float)Math.Clamp(grabY, 0, 1));
        _energy = (float)Math.Clamp(energy, 0, 1);
        Invalidate();
    }

    // The native visual carries the affine pose, including crisp foreground content.
    // Supply its inverse to the optics so normals/refraction remain in scene coordinates.
    public void SetJellyPose(double stretch, double angle, double lift, double bendX, double bendY, double energy)
    {
        _externalPose = true;
        _lift = (float)lift;
        SetDeformation(stretch, angle, bendX, bendY, energy);
    }

    private void OnDraw(CanvasControl canvas, CanvasDrawEventArgs args)
    {
        if (_disposed || _failed || _scene.IsDisposed || _scene.Pixels is null) return;
        float w = (float)(_aligned ? _host.ActualWidth : canvas.ActualWidth), h = (float)(_aligned ? _host.ActualHeight : canvas.ActualHeight);
        if (w < 2 || h < 2 || _aligned && _host.XamlRoot is null) return;
        bool lens = _labels is not null;
        try
        {
            // The switch expands through a native transform and the selection lens magnifies text.
            // Render these small textures at twice the display resolution so both stay sharp.
            float scale = LiquidGlassOptics.TextureScale(w, h, canvas.Dpi * (_aligned ? 2 : 1));
            int width = Math.Max(1, (int)Math.Ceiling(w * scale)), height = Math.Max(1, (int)Math.Ceiling(h * scale));
            float dpi = canvas.Dpi / 96;
            Matrix3x2 pose = _aligned ? AlignToPixels(dpi) : Matrix3x2.Identity;
            Vector2 origin = Vector2.Zero;
            int pixelWidth = 0, pixelHeight = 0;
            if (lens)
            {
                // Text needs one texel per display pixel, so this target covers the canvas instead of the host.
                pixelWidth = Math.Max(1, (int)Math.Round(canvas.ActualWidth * dpi));
                pixelHeight = Math.Max(1, (int)Math.Round(canvas.ActualHeight * dpi));
                width = pixelWidth * 2;
                height = pixelHeight * 2;
                scale = 2 * dpi * pose.M11;
                origin = pose.Translation * 2 * dpi;
            }
            Matrix3x2 toTarget = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(origin);
            // The scale follows the press bounce. Keying on it would rebuild every target on each frame.
            if (_target is null || _targetSize != (width, height))
            {
                ReleaseTargets();
                _target = new CanvasRenderTarget(canvas, width, height, 96);
                if (lens)
                {
                    _fineText = new CanvasRenderTarget(canvas, width, height, 96);
                    _pixelText = new CanvasRenderTarget(canvas, pixelWidth, pixelHeight, 96);
                    _crisp.Source = _pixelText;
                    _crisp.TransformMatrix = Matrix3x2.CreateScale(2);
                    _shader.Sources[1] = _fineText;
                    _shader.Sources[2] = _crisp;
                }
                _targetSize = (width, height);
            }
            if (_version != _scene.Version)
            {
                _backdrop = GetBitmap(_scene, canvas);
                _sceneCrop.Source = _backdrop;
                _version = _scene.Version;
            }
            if (_backdrop is null) return;
            // A tall/scrolled card can refract past the captured window. Clamp the
            // decorative scene's layout extent, excluding transparent capture overflow.
            _sceneCrop.SourceRectangle = new Rect(0, 0,
                Math.Min(_backdrop.Size.Width, _scene.Element.ActualWidth * _scene.PixelsPerDip * _backdrop.Size.Width / _scene.Width),
                Math.Min(_backdrop.Size.Height, _scene.Element.ActualHeight * _scene.PixelsPerDip * _backdrop.Size.Height / _scene.Height));
            UIElement space = _aligned ? _host : canvas;
            _sceneEffect.TransformMatrix = SourceTransform(space, _scene, _backdrop) * toTarget;
            bool switchLens = _switchTrack is not null && _material.LensOptics;
            float activation = Math.Clamp(_pressure, 0, 1);
            if (_switchTrack is not null && _trackEffect is not null)
            {
                var toTrack = space.TransformToVisual(_switchTrack);
                Point trackOrigin = toTrack.TransformPoint(new Point());
                Point axisX = toTrack.TransformPoint(new Point(1, 0));
                Point axisY = toTrack.TransformPoint(new Point(0, 1));
                _trackEffect.ConstantBuffer = new(
                    new Float4((float)(axisX.X - trackOrigin.X), (float)(axisY.X - trackOrigin.X),
                        (float)(axisX.Y - trackOrigin.Y), (float)(axisY.Y - trackOrigin.Y)),
                    new Float2((float)trackOrigin.X, (float)trackOrigin.Y),
                    new Float2((float)_switchTrack.ActualWidth, (float)_switchTrack.ActualHeight),
                    new Float4(_trackColor.R / 255f, _trackColor.G / 255f, _trackColor.B / 255f, 1), scale);
            }
            if (_labels is not null)
                _labels.Draw(_pixelText!, _fineText!, ToSpace(space, _labels.Element) * toTarget * Matrix3x2.CreateScale(.5f), 1 + .20f * activation);
            _blur.BlurAmount = _material.Blur * scale * (lens ? 1 - LiquidLensPreset.PressedBlurReduction * activation : 1);
            _saturation.Saturation = _material.Saturation;
            var size = new Vector2(Math.Max(1, w - 2 * _material.Padding), Math.Max(1, h - 2 * _material.Padding));
            var pointer = new Float2(_material.Padding + size.X * _light.X, _material.Padding + size.Y * _light.Y);
            if (lens) size += _material.Growth * activation;
            GlassCorners corners = _material.Corners.Fit(size.X, size.Y);
            if (lens) corners = new GlassCorners(Math.Min(size.X, size.Y) / 2);
            float along = 1 + _stretch, across = 1 / along;
            float c = MathF.Cos(_angle), s = MathF.Sin(_angle);
            // Invert the volume-preserving stretch along the actual velocity vector.
            float lift = _externalPose ? _lift : 1;
            // ComputeSharp vector operators are shader intrinsics, not CPU arithmetic.
            // Do scalar arithmetic before constructing the uniform (vector division returns default on the CPU).
            var inverse = new Float4((across * c * c + along * s * s) / lift, (across - along) * c * s / lift,
                (across - along) * c * s / lift, (across * s * s + along * c * c) / lift);
            Color tint = _material.Tint;
            float opacity = _material.TintOpacity * tint.A / 255f * (lens ? 1 : 1 - .12f * activation);
            _shader.ConstantBuffer = new LiquidGlassShader(
                new Float2(size.X, size.Y), new Float2(w / 2, h / 2),
                new Float4(corners.TopLeft, corners.TopRight, corners.BottomRight, corners.BottomLeft),
                pointer, inverse, new Float2(_bend.X, _bend.Y),
                new Float4(tint.R / 255f, tint.G / 255f, tint.B / 255f, opacity),
                activation, _material.Refraction * (lens || switchLens ? 1 : 1 + .25f * activation),
                _material.Dispersion, _energy, scale, _material.ShowSheen ? lens || switchLens ? LiquidLensPreset.Sheen : .75f : 0,
                lens ? 1 : 0, _material.CompareOnly ? 1 : 0, lens ? 0 : _externalPose ? 2 : 1,
                new Float2(_grab.X, _grab.Y), _material.InteriorEffects,
                _switchTrack is null ? 0 : 1, _opticalScale, switchLens ? activation : 0, _material.Shadow,
                new Float2(origin.X, origin.Y));
            // Complex samplers stay in one physical-pixel space. Final presentation alone uses the XAML DPI.
            using (var draw = _target!.CreateDrawingSession())
            {
                draw.Clear(Color.FromArgb(0, 0, 0, 0));
                draw.DrawImage(_shader, Vector2.Zero, new Rect(0, 0, width, height));
            }
            if (lens)
                args.DrawingSession.DrawImage(_target, new Rect(0, 0, pixelWidth / dpi, pixelHeight / dpi), new Rect(0, 0, width, height));
            else
            {
                args.DrawingSession.Transform = pose;
                args.DrawingSession.DrawImage(_target, new Rect(0, 0, w, h), new Rect(0, 0, w * scale, h * scale), 1,
                    _aligned ? CanvasImageInterpolation.MultiSampleLinear : CanvasImageInterpolation.Linear);
            }
            SetReady(true);
        }
        catch (Exception ex)
        {
            if (canvas.Device.IsDeviceLost(ex.HResult)) throw;
            _failed = true;
            SetReady(false);
            _canvas.Opacity = 0;
            App.Services.Diagnostics.Warning("玻璃像素着色器已降级：" + ex.Message);
        }
    }

    /// <summary>
    /// Cancels every ancestor transform on the canvas and leaves it on a whole physical pixel.
    /// Returns the pose (host to canvas, in DIPs) that the drawing has to apply instead.
    /// </summary>
    private Matrix3x2 AlignToPixels(float dpi)
    {
        var transform = _host.TransformToVisual(null);
        Point o = transform.TransformPoint(new Point());
        Point x = transform.TransformPoint(new Point(1, 0));
        Point y = transform.TransformPoint(new Point(0, 1));
        var world = new Matrix3x2((float)(x.X - o.X), (float)(x.Y - o.Y), (float)(y.X - o.X), (float)(y.Y - o.Y), (float)o.X, (float)o.Y);
        var pixel = new Vector2(MathF.Floor(world.M31 * dpi) / dpi, MathF.Floor(world.M32 * dpi) / dpi);
        if (!Matrix3x2.Invert(world, out var inverse)) return Matrix3x2.Identity;
        Matrix3x2 place = Matrix3x2.CreateTranslation(pixel) * inverse;
        _placement.Matrix = new Matrix(place.M11, place.M12, place.M21, place.M22, place.M31, place.M32);
        return world * Matrix3x2.CreateTranslation(-pixel);
    }

    private void ReleaseTargets()
    {
        _crisp.Source = null;
        _shader.Sources[1] = _shader.Sources[2] = _transparent;
        _target?.Dispose(); _fineText?.Dispose(); _pixelText?.Dispose();
        _target = _fineText = _pixelText = null;
    }

    private static Matrix3x2 SourceTransform(UIElement space, LiquidGlassScene scene, CanvasBitmap bitmap)
    {
        // RenderTargetBitmap includes overflowing descendants in its pixel extent. Its width
        // is not the layout width: fitting the whole bitmap would squeeze transparent padding
        // into every lens. Preserve the capture's native pixel-to-DIP scale instead.
        return Matrix3x2.CreateScale((float)(scene.Width / bitmap.Size.Width / scene.PixelsPerDip),
            (float)(scene.Height / bitmap.Size.Height / scene.PixelsPerDip)) * ToSpace(space, scene.Element);
    }

    private static Matrix3x2 ToSpace(UIElement space, UIElement element)
    {
        var transform = space.TransformToVisual(element);
        Point p = transform.TransformPoint(new Point());
        Point x = transform.TransformPoint(new Point(1, 0));
        Point y = transform.TransformPoint(new Point(0, 1));
        var toElement = new Matrix3x2((float)(x.X - p.X), (float)(x.Y - p.Y),
            (float)(y.X - p.X), (float)(y.Y - p.Y), (float)p.X, (float)p.Y);
        return Matrix3x2.Invert(toElement, out var inverse) ? inverse : Matrix3x2.Identity;
    }

    private void SetReady(bool ready)
    {
        if (_ready == ready) return;
        _ready = ready;
        _materialReady?.Invoke(ready);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Changed -= Invalidate;
        if (_labels is not null) _labels.Changed -= Invalidate;
        _canvas.CreateResources -= OnCreateResources;
        _canvas.Draw -= OnDraw;
        _host.SizeChanged -= OnHostSizeChanged;
        _host.Children.Remove(_canvas);
        _layer.Children.Remove(_canvas);
        _host.Children.Remove(_layer);
        _canvas.RemoveFromVisualTree();
        ReleaseTargets();
        _shader.Dispose();
        _trackEffect?.Dispose();
        _sceneCrop.Source = null;
        _crisp.Dispose(); _saturation.Dispose(); _blur.Dispose(); _sceneEffect.Dispose(); _sceneBorder.Dispose(); _sceneCrop.Dispose(); _transparent.Dispose();
        _backdrop = null;
        SetReady(false);
    }

    private static CanvasBitmap GetBitmap(LiquidGlassScene scene, CanvasControl canvas)
        => Bitmaps.GetValue(scene, source => new SceneBitmaps(source)).Get(canvas);

    // Shared devices upload a decorative scene once per revision, rather than once per control.
    private sealed class SceneBitmaps : IDisposable
    {
        private readonly LiquidGlassScene _scene;
        private readonly Dictionary<CanvasDevice, (CanvasBitmap Bitmap, int Version)> _devices = new();

        public SceneBitmaps(LiquidGlassScene scene) { _scene = scene; scene.Disposed += Dispose; }

        public CanvasBitmap Get(CanvasControl canvas)
        {
            CanvasDevice device = canvas.Device;
            if (_devices.TryGetValue(device, out var entry) && entry.Version == _scene.Version) return entry.Bitmap;
            CanvasBitmap bitmap = CanvasBitmap.CreateFromBytes(canvas, _scene.Pixels!, _scene.Width, _scene.Height,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
            float scale = Math.Min(1, LiquidGlassOptics.TextureScale(_scene.Width, _scene.Height, 96));
            if (scale < 1)
            {
                var reduced = new CanvasRenderTarget(canvas, Math.Max(1, MathF.Floor(_scene.Width * scale)),
                    Math.Max(1, MathF.Floor(_scene.Height * scale)), 96);
                using (var draw = reduced.CreateDrawingSession())
                {
                    draw.Clear(Color.FromArgb(0, 0, 0, 0));
                    draw.DrawImage(bitmap, new Rect(0, 0, reduced.Size.Width, reduced.Size.Height),
                        new Rect(0, 0, _scene.Width, _scene.Height));
                }
                bitmap.Dispose();
                bitmap = reduced;
            }
            if (_devices.ContainsKey(device)) entry.Bitmap.Dispose();
            _devices[device] = (bitmap, _scene.Version);
            return bitmap;
        }

        public void Dispose()
        {
            _scene.Disposed -= Dispose;
            foreach (var entry in _devices.Values) entry.Bitmap.Dispose();
            _devices.Clear();
        }
    }
}
