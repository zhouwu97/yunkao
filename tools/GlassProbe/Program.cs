using System.Numerics;
using System.Text.Json;
using ComputeSharp;
using ComputeSharp.D2D1.Interop;
using ComputeSharp.D2D1.WinUI;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Windows.UI;
using YunKao.Controls;

string output = Path.GetFullPath(args.FirstOrDefault() ?? "build/glass-probe");
Directory.CreateDirectory(output);
using var device = new CanvasDevice();
using var scene = new CanvasRenderTarget(device, 320, 180, 96);
using (var draw = scene.CreateDrawingSession())
{
    draw.Clear(Color.FromArgb(255, 218, 230, 241));
    for (int x = 0; x < 320; x += 11) draw.FillRectangle(x, 0, 2, 180, Color.FromArgb(255, 35, 67, 104));
    for (int y = 0; y < 180; y += 11) draw.FillRectangle(0, y, 320, 2, Color.FromArgb(255, 35, 67, 104));
    draw.DrawText("GLASS / 0123", 102, 65, Color.FromArgb(255, 26, 32, 45));
}
using var ink = new CanvasRenderTarget(device, 320, 180, 96);
using var darkScene = new CanvasRenderTarget(device, 320, 180, 96);
using var lightScene = new CanvasRenderTarget(device,320,180,96);
using(var draw=lightScene.CreateDrawingSession()) draw.Clear(Color.FromArgb(255,224,224,230));
using (var draw = darkScene.CreateDrawingSession())
{
    draw.Clear(Color.FromArgb(255, 44, 42, 76));
    for (int x = 0; x < 320; x += 11) draw.FillRectangle(x, 0, 1, 180, Color.FromArgb(255, 105, 102, 138));
    draw.DrawText("CLEAR / 0123", 100, 77, Color.FromArgb(255, 230, 234, 245));
}
using (var draw = ink.CreateDrawingSession())
{
    draw.Clear(Color.FromArgb(0, 0, 0, 0));
    draw.FillRectangle(243, 70, 4, 38, Color.FromArgb(255, 25, 80, 220));
}
var results = new List<object>();
int failures = 0;
void Check(string name, bool passed, double measured)
{
    results.Add(new { name, passed, measured });
    if (!passed) failures++;
    Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}: {measured:F3}");
}
CanvasRenderTarget Render(float compare = 0, float bend = 0, float dpi = 96, float foreground = 1, float sheen = 0,
    bool translated = false, bool anchored = false, float stretch = 0, float pullY = 0, bool external = false, bool clearLens = false, bool flatColor = false,
    bool buttonLens = false)
{
    float scale = dpi / 96;
    // Keep the effect graph in physical pixels at 96 DPI. Win2D then presents this texture
    // in logical coordinates, avoiding implicit DPI-compensation nodes on complex samplers.
    var target = new CanvasRenderTarget(device, 320 * scale, 180 * scale, 96);
    using var atlas = new CanvasRenderTarget(device, 960, 700, 96);
    using (var draw = atlas.CreateDrawingSession())
    {
        draw.Clear(Color.FromArgb(255, 218, 230, 241));
        draw.DrawImage(scene, 400, 200);
    }
    using var backdrop = new Transform2DEffect { Source = translated ? atlas : flatColor ? lightScene : clearLens ? darkScene : scene,
        BorderMode = EffectBorderMode.Hard,
        TransformMatrix = (translated ? Matrix3x2.CreateTranslation(-400, -200) : Matrix3x2.Identity) * Matrix3x2.CreateScale(scale) };
    using var blur = new GaussianBlurEffect { Source = backdrop, BlurAmount = 0, BorderMode = EffectBorderMode.Hard };
    using var saturation = new SaturationEffect { Source = blur, Saturation = 1 };
    using var lettering = new Transform2DEffect { Source = ink, TransformMatrix = Matrix3x2.CreateScale(scale) };
    using var effect = new PixelShaderEffect<LiquidGlassShader>
    {
        ConstantBuffer = new(new Float2(200, clearLens || buttonLens ? 44 : 80), new Float2(160, 90),
            buttonLens ? new Float4(22, 22, 22, 22) : new Float4(40, 40, 40, 40),
            new Float2(90, 20), new Float4(1 / (1 + stretch), 0, 0, 1 + stretch), new Float2(bend, pullY), new Float4(1, 1, 1, clearLens || flatColor ? 0 : .06f),
            1, clearLens || buttonLens ? 14 : 22, .5f, .2f, dpi / 96, sheen, foreground, compare, external ? 2 : anchored ? 1 : 0,
            new Float2(.5f, 0), clearLens || buttonLens ? 0 : 1, 0, 1, buttonLens ? 1 : 0),
        TransformMapper = D2D1DrawTransformMapper<LiquidGlassShader>.Inflate(96),
    };
    effect.Sources[0] = saturation;
    effect.Sources[1] = lettering;
    using (var draw = target.CreateDrawingSession())
    {
        draw.Clear(Color.FromArgb(0, 0, 0, 0));
        draw.DrawImage(effect, Vector2.Zero, new Windows.Foundation.Rect(0, 0, 320 * scale, 180 * scale));
    }
    return target;
}
static double Difference(byte[] a, byte[] b, int left, int top, int right, int bottom, int channel = -1)
{
    double sum = 0;
    int count = 0;
    for (int y = top; y < bottom; y++)
        for (int x = left; x < right; x++)
            for (int c = channel < 0 ? 0 : channel; c < (channel < 0 ? 3 : channel + 1); c++)
            {
                sum += Math.Abs(a[(y * 320 + x) * 4 + c] - b[(y * 320 + x) * 4 + c]);
                count++;
            }
    return sum / Math.Max(1, count);
}
using var glass = Render();
using var buttonLens = Render(buttonLens: true, external: true, foreground: 0);
using var buttonFlat = Render(buttonLens: true, external: true, foreground: 0, compare: 1);
byte[] buttonPixels = buttonLens.GetPixelBytes(), flatButtonPixels = buttonFlat.GetPixelBytes();
double buttonRefraction = Difference(buttonPixels, flatButtonPixels, 85, 69, 235, 79);
Check("pressed native button displaces scene at identical geometry", buttonRefraction > 7, buttonRefraction);
double buttonAlpha = Difference(buttonPixels, flatButtonPixels, 50, 60, 270, 120, 3);
Check("button refraction is independent of silhouette expansion", buttonAlpha == 0, buttonAlpha);
double buttonCenter = Difference(buttonPixels, flatButtonPixels, 130, 86, 190, 94);
Check("pressed button preserves clear central detail", buttonCenter < .1, buttonCenter);
await buttonLens.SaveAsync(Path.Combine(output, "button-pressed-lens.png"), CanvasBitmapFileFormat.Png);
await buttonFlat.SaveAsync(Path.Combine(output, "button-pressed-flat.png"), CanvasBitmapFileFormat.Png);
using var control = Render(compare: 1);
using var right = Render(bend: 10);
using var left = Render(bend: -10);
using var retina = Render(dpi: 144);
using var lit = Render(sheen: .8f);
using var translated = Render(translated: true);
using var translatedRetina = Render(translated: true, dpi: 144);
using var anchored = Render(anchored: true, pullY: -18);
byte[] a = glass.GetPixelBytes(), b = control.GetPixelBytes(), rp = right.GetPixelBytes(), lp = left.GetPixelBytes();
Check("curved edge displaces scene", Difference(a, b, 65, 65, 84, 115) > 7, Difference(a, b, 65, 65, 84, 115));
Check("flat center preserves detail", Difference(a, b, 135, 75, 185, 105) < 1, Difference(a, b, 135, 75, 185, 105));
Check("foreground is optically sampled", Difference(a, b, 230, 70, 260, 110) > 5, Difference(a, b, 230, 70, 260, 110));
Check("outside stays transparent", a[3] == 0, a[3]);
double shapeChange = Difference(a, rp, 45, 45, 275, 135, 3);
Check("bend changes the silhouette", shapeChange > 1, shapeChange);
double mirrorError = 0;
for (int y = 30; y < 150; y++)
    for (int x = 30; x < 290; x++) mirrorError += Math.Abs(rp[(y * 320 + x) * 4 + 3] - lp[(y * 320 + 319 - x) * 4 + 3]);
mirrorError /= 120 * 260;
Check("reversal mirrors deformation", mirrorError < 1, mirrorError);
byte[] dp = retina.GetPixelBytes();
double dpiError = 0;
for (int y = 60; y < 120; y++)
    for (int x = 75; x < 245; x++)
        dpiError += Math.Abs(a[(y * 320 + x) * 4 + 3] - dp[((int)((y + .5) * 1.5) * 480 + (int)((x + .5) * 1.5)) * 4 + 3]);
dpiError /= 60 * 170;
Check("logical geometry survives 150 percent DPI", dpiError < 1, dpiError);
double lightDifference = Difference(a, lit.GetPixelBytes(), 65, 53, 255, 65);
Check("directional lighting affects rim", lightDifference > .5, lightDifference);
double translationError = Difference(a, translated.GetPixelBytes(), 70, 60, 250, 120);
Check("translated scene keeps sampling coordinates", translationError < 1, translationError);
byte[] tr = translatedRetina.GetPixelBytes();
double translatedDpiError = dp.Zip(tr, (one, two) => Math.Abs(one - two)).Average();
Check("translated scene remains aligned at 150 percent DPI", translatedDpiError < 1, translatedDpiError);
byte[] ap = anchored.GetPixelBytes();
double oppositeError = Difference(a, ap, 35, 92, 285, 145, 3);
Check("local pull leaves the opposite edge fixed", oppositeError == 0, oppositeError);
// Leave the support transition outside the stable-corner regions (52 DIP from the anchor).
double sidesError = Difference(a, ap, 35, 35, 105, 145, 3) + Difference(a, ap, 215, 35, 285, 145, 3);
Check("local pull leaves distant corners fixed", sidesError == 0, sidesError);
double bodyError = Difference(a, ap, 140, 80, 180, 100);
Check("local pull preserves the body texture", bodyError < .01, bodyError);
double anchoredChange = Difference(a, ap, 120, 25, 200, 70, 3);
Check("grabbed edge bulges locally", anchoredChange > 3, anchoredChange);
using var externalRest = Render(external: true, foreground: 0);
using var externalStrain = Render(external: true, foreground: 0, stretch: .15f);
using var externalBend = Render(external: true, foreground: 0, bend: 4);
byte[] er = externalRest.GetPixelBytes(), es = externalStrain.GetPixelBytes(), eb = externalBend.GetPixelBytes();
double repeatedStrain = Difference(er, es, 35, 35, 285, 145, 3);
Check("native affine strain is applied only once", repeatedStrain < .5, repeatedStrain);
double transformedOptics = Difference(er, es, 65, 65, 85, 115);
Check("external pose transforms optical sampling", transformedOptics > .2, transformedOptics);
double lagSilhouette = Difference(er, eb, 35, 35, 285, 145, 3);
Check("reference lag bend deforms the native surface", lagSilhouette > .5, lagSilhouette);
using var clearLens = Render(clearLens: true, foreground: 0);
using var clearControl = Render(clearLens: true, foreground: 0, compare: 1);
double darkCenter = Difference(clearLens.GetPixelBytes(), clearControl.GetPixelBytes(), 105, 85, 215, 95);
Check("clear navigation preserves dark center without an oval wash", darkCenter < .1, darkCenter);
double clearRim = Difference(clearLens.GetPixelBytes(), clearControl.GetPixelBytes(), 65, 85, 85, 95);
Check("clear navigation retains curved edge refraction", clearRim > 1, clearRim);
using var brightPressed=Render(flatColor:true,foreground:0,sheen:.85f);
byte[] bright=brightPressed.GetPixelBytes();
double darkest=0;
for(int y=53;y<127;y++)for(int x=65;x<255;x++)
    if(bright[(y*320+x)*4+3]==255)darkest=Math.Min(darkest,bright[(y*320+x)*4+2]-224);
Check("press does not paint a dark inner ring on pale glass",darkest>=-1,darkest);
double weakestRim=new[]{(160,50),(160,129),(60,90),(259,90)}
    .Select(p=>(double)bright[(p.Item2*320+p.Item1)*4+2]-224).Min();
Check("all four sides retain a bright rounded rim",weakestRim>4,weakestRim);
await brightPressed.SaveAsync(Path.Combine(output,"bright-pressed-rim.png"),CanvasBitmapFileFormat.Png);
await clearLens.SaveAsync(Path.Combine(output, "clear-navigation.png"), CanvasBitmapFileFormat.Png);
await externalBend.SaveAsync(Path.Combine(output, "tether-bend.png"), CanvasBitmapFileFormat.Png);
// A settings panel may extend well beyond the captured viewport while scrolling.
// Its visible bevel must sample the nearest scene pixel rather than transparent black.
async Task<byte[]> RenderOutsideCapture(bool clamp)
{
    using var small=new CanvasRenderTarget(device,120,80,96);
    using(var draw=small.CreateDrawingSession())draw.Clear(Color.FromArgb(255,236,226,242));
    using var crop=new CropEffect{Source=small,SourceRectangle=new Windows.Foundation.Rect(0,0,120,80)};
    using var border=new BorderEffect{Source=crop,ExtendX=CanvasEdgeBehavior.Clamp,ExtendY=CanvasEdgeBehavior.Clamp};
    using var positioned=new Transform2DEffect{Source=clamp?border:small,TransformMatrix=Matrix3x2.CreateTranslation(20,-40)};
    using var effect=new PixelShaderEffect<LiquidGlassShader>
    {
        ConstantBuffer=new(new Float2(180,280),new Float2(120,150),new Float4(28,28,28,28),
            new Float2(70,80),new Float4(1,0,0,1),new Float2(0,0),new Float4(1,1,1,0),
            0,28,.35f,0,1,.85f,0,0,2),
        TransformMapper=D2D1DrawTransformMapper<LiquidGlassShader>.Inflate(96)
    };
    effect.Sources[0]=positioned;effect.Sources[1]=ink;
    using var target=new CanvasRenderTarget(device,240,300,96);
    using(var draw=target.CreateDrawingSession()){draw.Clear(Color.FromArgb(0,0,0,0));draw.DrawImage(effect,Vector2.Zero,new Windows.Foundation.Rect(0,0,240,300));}
    if(clamp)await target.SaveAsync(Path.Combine(output,"scrolled-panel-clamped.png"),CanvasBitmapFileFormat.Png);
    return target.GetPixelBytes();
}
byte[] unclamped=await RenderOutsideCapture(false),clamped=await RenderOutsideCapture(true);
int atBottom=(278*240+120)*4;
Check("scrolled panel samples remain light beyond the capture",clamped[atBottom+2]>225,clamped[atBottom+2]);
Check("capture edge regression detects transparent black",unclamped[atBottom+2]<30,unclamped[atBottom+2]);

// Exercise the same rail-composition graph as the native switch. The final
// transform simulates the native thumb expansion; no raster mock is substituted.
CanvasRenderTarget RenderSwitch(float compare = 0, bool on = true, bool elasticLens = false, bool patterned = false,
    float bend = 0, float bendY = 0)
{
    const float sx = 52f / 30, sy = 32f / 24, cx = 160, cy = 90;
    using var background = new ColorSourceEffect { Color = Color.FromArgb(255, 28, 28, 30) };
    using var sceneInThumb = new Transform2DEffect
    {
        Source = patterned ? scene : background,
        TransformMatrix = Matrix3x2.CreateScale(1 / sx, 1 / sy, new Vector2(cx, cy)),
    };
    using var track = new PixelShaderEffect<SwitchTrackShader>
    {
        ConstantBuffer = new(new Float4(sx, 0, 0, sy), new Float2(28 - sx * cx, 22 - sy * cy),
            new Float2(56, 44), on ? new Float4(42 / 255f, 211 / 255f, 77 / 255f, 1)
                : new Float4(91 / 255f, 88 / 255f, 106 / 255f, 1), 1),
        TransformMapper = D2D1DrawTransformMapper<SwitchTrackShader>.Inflate(96),
    };
    track.Sources[0] = sceneInThumb;
    using var effect = new PixelShaderEffect<LiquidGlassShader>
    {
        ConstantBuffer = new(new Float2(30, 24), new Float2(cx, cy), new Float4(12, 12, 12, 12),
            new Float2(cx - 6, cy - 10), new Float4(1 / sx, 0, 0, 1 / sy), new Float2(bend, bendY),
            new Float4(1, 1, 1, .012f), 1, elasticLens ? 14 : 10, .5f, .4f, 1, .85f, 0, compare, 2,
            new Float2(.5f, .5f), 0, 1, 1, elasticLens ? 1 : 0),
        TransformMapper = D2D1DrawTransformMapper<LiquidGlassShader>.Inflate(96),
    };
    effect.Sources[0] = track;
    effect.Sources[1] = ink;
    using var expanded = new Transform2DEffect
    {
        Source = effect,
        TransformMatrix = Matrix3x2.CreateScale(sx, sy, new Vector2(cx, cy)),
    };
    var target = new CanvasRenderTarget(device, 320, 180, 96);
    using (var draw = target.CreateDrawingSession())
    {
        draw.Clear(Color.FromArgb(0, 0, 0, 0));
        draw.DrawImage(expanded, Vector2.Zero, new Windows.Foundation.Rect(0, 0, 320, 180));
    }
    return target;
}
using var switchLens = RenderSwitch();
using var switchFlat = RenderSwitch(compare: 1);
using var switchOff = RenderSwitch(on: false);
byte[] switchPixels = switchLens.GetPixelBytes(), switchIdentity = switchFlat.GetPixelBytes();
int switchWidth = Enumerable.Range(100, 120).Count(x => switchPixels[(90 * 320 + x) * 4 + 3] > 127);
int switchHeight = Enumerable.Range(50, 80).Count(y => switchPixels[(y * 320 + 160) * 4 + 3] > 127);
Check("pressed switch keeps the approved wide capsule", Math.Abs(switchWidth - 52) <= 1 && Math.Abs(switchHeight - 32) <= 1, switchWidth);
double switchShoulder = Difference(switchPixels, switchIdentity, 153, 75, 167, 79);
Check("switch shoulder refracts the rail into clear surrounding glass", switchShoulder > 20, switchShoulder);
int switchCenter = (90 * 320 + 160) * 4;
Check("switch transmits the rail color without a white interior wash", switchPixels[switchCenter + 1] > 195 && switchPixels[switchCenter + 2] < 65, switchPixels[switchCenter + 1]);
double switchColor = Difference(switchPixels, switchOff.GetPixelBytes(), 155, 86, 165, 94);
Check("switch optics sample the live changing rail", switchColor > 35, switchColor);
double switchAlpha = Difference(switchPixels, switchIdentity, 100, 50, 220, 130, 3);
Check("optical strength preserves the frozen switch outline", switchAlpha == 0, switchAlpha);
await switchLens.SaveAsync(Path.Combine(output, "switch-pressed.png"), CanvasBitmapFileFormat.Png);
using var elasticSwitch = RenderSwitch(elasticLens: true, patterned: true);
using var flatElasticSwitch = RenderSwitch(elasticLens: true, patterned: true, compare: 1);
using var switchBendRight = RenderSwitch(elasticLens: true, patterned: true, bend: 2);
using var switchBendLeft = RenderSwitch(elasticLens: true, patterned: true, bend: -2);
byte[] ep = elasticSwitch.GetPixelBytes(), br = switchBendRight.GetPixelBytes(), bl = switchBendLeft.GetPixelBytes();
Check("elastic switch keeps its saturated green rail", ep[switchCenter + 1] > 195 && ep[switchCenter + 2] < 65, ep[switchCenter + 1]);
double switchBevel = Difference(ep, flatElasticSwitch.GetPixelBytes(), 130, 72, 190, 108);
Check("elastic switch refracts the opaque rail boundary", switchBevel > 3, switchBevel);
double switchBendOutline = Difference(ep, br, 125, 68, 195, 112, 3);
Check("switch lag deforms the GPU silhouette", switchBendOutline > 1, switchBendOutline);
double switchBendOptics = Difference(ep, br, 135, 74, 185, 106);
Check("switch refraction follows its deformed field", switchBendOptics > 1, switchBendOptics);
double switchReversalError = 0;
for (int y = 65; y < 115; y++) for (int x = 120; x < 200; x++)
    switchReversalError += Math.Abs(br[(y * 320 + x) * 4 + 3] - bl[(y * 320 + 319 - x) * 4 + 3]);
switchReversalError /= 50 * 80;
Check("switch reversal mirrors the lag deformation", switchReversalError < 1, switchReversalError);
await elasticSwitch.SaveAsync(Path.Combine(output, "switch-elastic-green.png"), CanvasBitmapFileFormat.Png);
await switchBendRight.SaveAsync(Path.Combine(output, "switch-bend-right.png"), CanvasBitmapFileFormat.Png);
await switchBendLeft.SaveAsync(Path.Combine(output, "switch-bend-left.png"), CanvasBitmapFileFormat.Png);
await scene.SaveAsync(Path.Combine(output, "scene.png"), CanvasBitmapFileFormat.Png);
await glass.SaveAsync(Path.Combine(output, "refracted.png"), CanvasBitmapFileFormat.Png);
await control.SaveAsync(Path.Combine(output, "blur-only.png"), CanvasBitmapFileFormat.Png);
await left.SaveAsync(Path.Combine(output, "bend-left.png"), CanvasBitmapFileFormat.Png);
await right.SaveAsync(Path.Combine(output, "bend-right.png"), CanvasBitmapFileFormat.Png);
await lit.SaveAsync(Path.Combine(output, "directional-light.png"), CanvasBitmapFileFormat.Png);
await retina.SaveAsync(Path.Combine(output, "dpi-150.png"), CanvasBitmapFileFormat.Png);
await translated.SaveAsync(Path.Combine(output, "translated.png"), CanvasBitmapFileFormat.Png);
await anchored.SaveAsync(Path.Combine(output, "anchored-pull.png"), CanvasBitmapFileFormat.Png);
await File.WriteAllTextAsync(Path.Combine(output, "results.json"), JsonSerializer.Serialize(new
{
    backend = "Win2D / Direct2D / ComputeSharp pixel shader",
    forceSoftwareRenderer = device.ForceSoftwareRenderer,
    failures, checks = results,
}, new JsonSerializerOptions { WriteIndented = true }));
return failures == 0 ? 0 : 1;
