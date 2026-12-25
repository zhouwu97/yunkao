using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

namespace YunKao.Controls;

/// <summary>
/// 透镜里的图标与文字。截图或缩放位图都会让小字发糊，所以读取原生文字的位置与字体，
/// 由 DirectWrite 按放大后的最终字号、对齐屏幕像素直接绘制。
/// </summary>
/// <param name="element">选项的容器，每个直接子元素是一项。</param>
/// <param name="vertical">选项是否纵向排列。</param>
internal sealed class LiquidGlassLabels(Panel element, bool vertical) : IDisposable
{
    private readonly record struct Glyphs(string Text, string Family, float Size, FontWeight Weight, Color Ink, Vector2 Center, Vector2 Anchor);

    private static readonly HashSet<string> Installed = new(CanvasTextFormat.GetSystemFontFamilies(["en-us"]), StringComparer.OrdinalIgnoreCase);
    private static readonly CanvasTextRenderingParameters GridFitted = new(CanvasTextRenderingMode.NaturalSymmetric, CanvasTextGridFit.Enable);
    private readonly List<Glyphs> _glyphs = [];
    private bool _stale = true;

    public Panel Element { get; } = element;
    /// <summary>垂直于排列方向的放大中心，取容器尺寸的比例。</summary>
    public double Pivot { get; set; } = .5;
    /// <summary>透镜内统一使用的文字颜色；为空时沿用原文字颜色。</summary>
    public Color? Ink { get; set; }
    public event Action? Changed;

    /// <summary>选中项、主题或布局变化后调用；等本轮样式和布局生效再重读。</summary>
    public void Invalidate()
        => Element.DispatcherQueue.TryEnqueue(() => { _stale = true; Changed?.Invoke(); });

    public void Dispose()
    {
        _glyphs.Clear();
        Changed = null;
    }

    /// <summary>每项以自身为中心放大，图标不会被挤到透镜边缘。</summary>
    /// <param name="pixels">与屏幕像素一一对应的文字，用于透镜平坦的中部。</param>
    /// <param name="fine">两倍精度的同一份文字，用于折射变形的边缘。</param>
    /// <param name="toPixels">容器坐标到屏幕像素。</param>
    public void Draw(CanvasRenderTarget pixels, CanvasRenderTarget fine, Matrix3x2 toPixels, float magnify)
    {
        if (_stale) Read();
        using var sharp = pixels.CreateDrawingSession();
        using var smooth = fine.CreateDrawingSession();
        foreach (var draw in new[] { sharp, smooth })
        {
            draw.Clear(Color.FromArgb(0, 0, 0, 0));
            draw.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
        }
        sharp.TextRenderingParameters = GridFitted;
        foreach (Glyphs glyph in _glyphs)
        {
            float size = glyph.Size * toPixels.M11 * magnify;
            Vector2 center = Vector2.Transform(glyph.Anchor + (glyph.Center - glyph.Anchor) * magnify, toPixels);
            if (center.X < -200 || center.Y < -40 || center.X > pixels.Size.Width + 200 || center.Y > pixels.Size.Height + 40) continue;
            using var layout = Layout(sharp, glyph, size);
            Rect box = layout.LayoutBounds;
            var at = new Vector2(MathF.Round(center.X - (float)(box.X + box.Width / 2)), MathF.Round(center.Y - (float)(box.Y + box.Height / 2)));
            sharp.DrawTextLayout(layout, at, glyph.Ink);
            using var twice = Layout(smooth, glyph, size * 2);
            smooth.DrawTextLayout(twice, at * 2, glyph.Ink);
        }
    }

    private static CanvasTextLayout Layout(ICanvasResourceCreator creator, Glyphs glyph, float size)
    {
        using var format = new CanvasTextFormat
        {
            FontFamily = glyph.Family, FontSize = size, FontWeight = glyph.Weight, WordWrapping = CanvasWordWrapping.NoWrap,
        };
        return new CanvasTextLayout(creator, glyph.Text, format, 0, 0);
    }

    private void Read()
    {
        _glyphs.Clear();
        foreach (UIElement child in Element.Children)
        {
            if (child is not FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } item) continue;
            Point at = item.TransformToVisual(Element).TransformPoint(new Point());
            var anchor = new Vector2((float)(at.X + item.ActualWidth * (vertical ? Pivot : .5)),
                (float)(at.Y + item.ActualHeight * (vertical ? .5 : Pivot)));
            Read(item, anchor);
        }
        _stale = _glyphs.Count == 0;
    }

    private void Read(DependencyObject parent, Vector2 anchor)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is not TextBlock text) { Read(child, anchor); continue; }
            if (text.Text.Length == 0 || text.Visibility != Visibility.Visible) continue;
            Point center = text.TransformToVisual(Element).TransformPoint(new Point(text.ActualWidth / 2, text.ActualHeight / 2));
            bool icon = text.Text[0] is >= '\uE000' and <= '\uF8FF';
            _glyphs.Add(new(text.Text, Family(text.FontFamily.Source), (float)text.FontSize,
                Ink is null || icon ? text.FontWeight : FontWeights.SemiBold,
                Ink ?? (text.Foreground as SolidColorBrush)?.Color ?? Color.FromArgb(255, 255, 255, 255),
                new((float)center.X, (float)center.Y), anchor));
        }
    }

    // XAML 允许写多个备选字体，DirectWrite 的文本格式只接受一个。
    private static string Family(string source)
    {
        string[] names = source.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names.FirstOrDefault(Installed.Contains) ?? names.FirstOrDefault() ?? "Segoe UI";
    }
}
