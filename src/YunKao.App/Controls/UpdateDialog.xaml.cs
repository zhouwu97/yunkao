using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using YunKao.Core.Updates;
using YunKao.Services;

namespace YunKao.Controls;

/// <summary>发现新版本时的弹窗，直接显示 Release 正文里的更新内容。</summary>
public sealed partial class UpdateDialog : ContentDialog
{
    public UpdateDialog(ReleaseInfo release, string currentVersion)
    {
        InitializeComponent();
        Title = $"发现新版本 v{release.Version}";
        PrimaryButtonText = release.CanAutoUpdate ? "立即更新" : "打开发布页";

        var meta = new List<string> { $"当前版本 v{currentVersion}" };
        if (release.PublishedAt is { } published) meta.Add($"{published.ToLocalTime():yyyy-MM-dd} 发布");
        if ((release.TotalSize ?? release.Mirror?.TotalSize) is > 0 and { } size) meta.Add(AppUpdateService.FormatSize(size));
        Meta.Text = string.Join(" · ", meta);

        ReleaseNotes notes = ReleaseNotes.Parse(release.Notes);
        Headline.Text = notes.Headline;
        Headline.Visibility = notes.Headline.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (ReleaseNoteLine line in notes.Lines) Notes.Children.Add(Render(line));
        if (notes.Lines.Count == 0) Notes.Children.Add(CreateText("这个版本没有填写更新说明。"));
    }

    private static FrameworkElement Render(ReleaseNoteLine line)
    {
        TextBlock text = CreateText(line.Text);
        if (line.Kind == ReleaseNoteKind.Heading)
        {
            text.FontSize = 15;
            text.FontWeight = FontWeights.SemiBold;
            text.Margin = new Thickness(0, 5, 0, 0);
        }
        if (line.Kind != ReleaseNoteKind.Bullet) return text;

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(CreateText("•"));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return row;
    }

    /// <summary>成对的 ** 之间显示为粗体；不成对时原样当作普通文字。</summary>
    private static TextBlock CreateText(string text)
    {
        var block = new TextBlock { FontSize = 14, LineHeight = 22, TextWrapping = TextWrapping.Wrap };
        string[] parts = text.Split("**");
        for (int index = 0; index < parts.Length; index++)
        {
            var run = new Run { Text = parts[index] };
            if (index % 2 == 1 && parts.Length % 2 == 1) run.FontWeight = FontWeights.SemiBold;
            block.Inlines.Add(run);
        }
        return block;
    }
}
