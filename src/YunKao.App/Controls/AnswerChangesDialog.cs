using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YunKao.Core.Models;

namespace YunKao.Controls;

/// <summary>重新作答后逐题对比新旧答案。只供查看，不改动题目。</summary>
internal static class AnswerChangesDialog
{
    public static async Task ShowAsync(IReadOnlyList<Question> questions)
    {
        if (App.MainWindow?.Content is not FrameworkElement root) return;
        var list = new StackPanel { Spacing = 14, Padding = new Thickness(0, 0, 12, 0) };
        foreach (Question question in questions)
        {
            var item = new StackPanel { Spacing = 4 };
            item.Children.Add(Line(Plain(question.Title), "BodyTextStyle"));
            item.Children.Add(Line("旧答案：" + Plain(question.PreviousAnswer ?? ""), "SecondaryTextStyle"));
            item.Children.Add(Line("新答案：" + Plain(question.Answer), "BodyTextStyle"));
            foreach (AnswerSource source in question.Evidence?.Sources ?? [])
                item.Children.Add(Line($"依据：{source.Title}，{source.Location}", "CaptionTextStyle"));
            list.Children.Add(item);
        }
        await new ContentDialog
        {
            XamlRoot = root.XamlRoot,
            RequestedTheme = root.ActualTheme,
            Title = $"{questions.Count} 道题的答案有变化",
            Content = new ScrollViewer { Content = list, MaxHeight = 420 },
            CloseButtonText = "关闭",
        }.ShowAsync();
    }

    private static TextBlock Line(string text, string style) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Style = (Style)Application.Current.Resources[style],
    };

    private static string Plain(string text) => Regex.Replace(text, @"!\[img\]<[^>]*>", "[图片]");
}
