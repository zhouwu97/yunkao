using Windows.UI.ViewManagement;
using YunKao.Core.Services;
using System.Runtime.InteropServices;

namespace YunKao.Services;

/// <summary>
/// 全局玻璃材质状态。窗口材质与透明强度变化时通知所有 <see cref="Controls.GlassPanel"/> 重新应用，
/// 系统关闭透明效果或开启高对比度时自动降级为实体表面。
/// </summary>
public static class GlassSettings
{
    private static readonly UISettings SystemSettings = CreateSettings();

    private static string _material = "acrylic", _clarity = "standard";

    public static double TintOpacity => TintOpacityFor(dark: false);
    public static double TintOpacityFor(bool dark)
        => AppearancePolicy.GetGlassTintOpacity(IsSolidRequested ? "solid" : _material, _clarity, dark);
    public static bool IsSolidRequested { get; private set; }
    public static bool IsSolid => IsSolidRequested || !SystemTransparencyEnabled || IsHighContrast;
    public static bool BlurEnabled => !IsSolid;
    public static event EventHandler? Changed;

    public static void Update(string material, string clarity, bool appliedSolid)
    {
        IsSolidRequested = appliedSolid || AppearancePolicy.ResolveMaterial(material) == AppearanceMaterial.Solid;
        (_material, _clarity) = (material, clarity);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>系统设置（透明效果、高对比度）变化后由窗口调用。</summary>
    public static void Refresh() => Changed?.Invoke(null, EventArgs.Empty);

    public static bool SystemTransparencyEnabled
    {
        get
        {
            try { return SystemSettings.AdvancedEffectsEnabled; }
            catch { return true; }
        }
    }

    public static bool IsHighContrast
    {
        get
        {
            var info = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
            return SystemParametersInfo(0x0042 /* SPI_GETHIGHCONTRAST */, info.Size, ref info, 0)
                && (info.Flags & 1 /* HCF_HIGHCONTRASTON */) != 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr DefaultScheme;
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint size, ref HighContrastInfo info, uint flags);

    private static UISettings CreateSettings()
    {
        var settings = new UISettings();
        return settings;
    }
}
