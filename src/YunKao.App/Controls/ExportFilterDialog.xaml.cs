using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using YunKao.Core.Models;

namespace YunKao.Controls;

public sealed partial class ExportFilterDialog : ContentDialog
{
    private sealed record Row(string Key, string Label, CheckBox Box, Border Highlight, TextBlock Number);
    private readonly IReadOnlyList<Question> _questions;
    private readonly List<Row> _chapters;
    private readonly List<Row> _types;
    private readonly bool _noChapters;

    public string Format => (string)((ComboBoxItem)FormatBox.SelectedItem).Tag;
    public ExportFilter Filter => new(_questions.Count, Selected(_chapters), Selected(_types));

    public ExportFilterDialog(IReadOnlyList<Question> questions, string format, bool practice)
    {
        InitializeComponent();
        _questions = questions;
        _noChapters = questions.All(q => ExportFilter.ChapterOf(q).Length == 0);
        if (_noChapters)
            Hint.Text = "这批题没有章节信息，可按题型导出。重新提取可获取网页提供的章节。";
        Edition.Text = practice ? "练习版" : "答案版";
        FormatBox.SelectedItem = FormatBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(item => (string)item.Tag == format) ?? FormatBox.Items[0];

        _chapters = BuildChoices(ChapterList, "未标注章节", ExportFilter.ChapterOf);
        _types = BuildChoices(TypeList, "未标注题型", ExportFilter.TypeOf);
        UpdateSummary();
    }

    private List<Row> BuildChoices(StackPanel list, string unknown, Func<Question, string> key)
    {
        var rows = new List<Row>();
        var template = (DataTemplate)Resources["ChoiceRow"];
        foreach (var (value, count) in _questions.CountBy(key))
        {
            var grid = (Grid)template.LoadContent();
            string label = value.Length == 0 ? unknown : value;
            ((TextBlock)grid.FindName("Label")).Text = label;
            var row = new Row(value, label, (CheckBox)grid.FindName("Choice"),
                (Border)grid.FindName("Highlight"), (TextBlock)grid.FindName("Number"));
            row.Box.Click += (_, _) => UpdateSummary();
            SetCount(row, count);
            rows.Add(row);
            list.Children.Add(grid);
        }
        return rows;
    }

    private static void SetCount(Row row, int count)
    {
        row.Number.Text = count.ToString();
        AutomationProperties.SetName(row.Box, $"{row.Label}，{count} 题");
    }

    private void OnSelectAll(object sender, RoutedEventArgs args)
    {
        var button = (Button)sender;
        var rows = button == AllChapters || button == ClearChapters ? _chapters : _types;
        bool select = button == AllChapters || button == AllTypes;
        foreach (var row in rows) row.Box.IsChecked = select;
        UpdateSummary();
    }

    private static string[] Selected(List<Row> rows) =>
        rows.Where(row => row.Box.IsChecked == true).Select(row => row.Key).ToArray();

    private void UpdateSummary()
    {
        var filter = Filter;
        var counts = filter.CountByType(_questions);
        foreach (var row in _types) SetCount(row, counts.GetValueOrDefault(row.Key));
        foreach (var row in _chapters.Concat(_types))
        {
            bool selected = row.Box.IsChecked == true;
            row.Highlight.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            row.Number.Style = (Style)Resources[selected ? "SelectedCount" : "Count"];
        }

        int count = filter.QuestionTypes.Sum(type => counts.GetValueOrDefault(type));
        PrimaryButtonText = $"导出 {count} 题";
        IsPrimaryButtonEnabled = count > 0;
        Summary.Text = (_noChapters ? "" : $"已选 {filter.Chapters.Length} 章 · ")
            + $"{filter.QuestionTypes.Length} 种题型";
        Warning.Text = count > 0 ? ""
            : filter.Chapters.Length == 0 ? "请至少选择一个章节"
            : filter.QuestionTypes.Length == 0 ? "请至少选择一种题型"
            : filter.QuestionTypes is [string type] && type.Length is > 0 and <= 8
                ? $"所选章节没有{type}" : "所选章节没有匹配的题型";
        Summary.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Warning.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
