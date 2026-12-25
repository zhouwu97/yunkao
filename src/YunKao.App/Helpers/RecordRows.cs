using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace YunKao.Helpers;

/// <summary>列表页各行共用的布局规则。</summary>
internal static class RecordRows
{
    private const double NarrowWidth = 640;

    /// <summary>窄窗口隐藏独立的状态、时间列（Tag=Wide），改在标题下用一行文字显示（Tag=Narrow）。</summary>
    public static void Fit(object sender)
    {
        if (sender is not Grid row) return;
        Apply(row, row.ActualWidth < NarrowWidth);
    }

    private static void Apply(Panel panel, bool narrow)
    {
        foreach (UIElement child in panel.Children)
        {
            if (child is FrameworkElement { Tag: "Wide" or "Narrow" } element)
                element.Visibility = Ui.Visible(narrow == element.Tag is "Narrow");
            else if (child is Panel nested) Apply(nested, narrow);
        }
    }

    /// <summary>行间细线画在每行顶部，第一行不画。</summary>
    public static void Divide(ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is Grid { Children: [FrameworkElement divider, ..] })
            divider.Opacity = args.ItemIndex == 0 ? 0 : 1;
    }

    public static string Time(DateTimeOffset value)
    {
        DateTime local = value.LocalDateTime, today = DateTime.Today;
        if (local.Date == today) return $"今天 {local:HH:mm}";
        if (local.Date == today.AddDays(-1)) return $"昨天 {local:HH:mm}";
        return local.Year == today.Year ? $"{local:MM-dd HH:mm}" : $"{local:yyyy-MM-dd}";
    }
}
