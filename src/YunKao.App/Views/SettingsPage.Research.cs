using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Views;

/// <summary>设置页中的资料部分：搜索 Key、教材课件和已保存的 AI 答案。</summary>
public sealed partial class SettingsPage
{
    private void UpdateSearchKeyHint()
    {
        bool saved = App.Services.Settings.GetSearchKey().Length > 0;
        SearchKeyBox.PlaceholderText = saved ? SavedCredentialMask : "输入 Tavily Key";
        SearchKeyHint.Text = saved ? "Tavily Key 已保存。搜索时只发送课程名和检索词"
            : "使用 Tavily 搜索。没有 Key 时只查教材课件";
    }

    private void OnSaveSearchKeyClick(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(SearchKeyBox.Password))
        {
            SetStatus("请输入搜索 Key 后再保存。");
            return;
        }
        SetSearchKey(SearchKeyBox.Password, "搜索 Key 已保存");
    }

    private void OnClearSearchKeyClick(object sender, RoutedEventArgs args) => SetSearchKey("", "搜索 Key 已清除");

    private void SetSearchKey(string key, string status)
    {
        try
        {
            App.Services.Settings.SetSearchKey(key);
            SearchKeyBox.Password = "";
            UpdateSearchKeyHint();
            SetStatus(status);
        }
        catch (Exception exception)
        {
            SetStatus("保存搜索 Key 失败：" + exception.Message);
        }
    }

    private async Task RefreshResearchAsync()
    {
        try
        {
            IReadOnlyList<CourseMaterial> materials = await App.Services.Materials.ListAsync();
            int answers = await App.Services.AnswerCache.CountAsync();
            MaterialList.Children.Clear();
            foreach (CourseMaterial material in materials) MaterialList.Children.Add(MaterialRow(material));
            MaterialList.Visibility = materials.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            AnswerCacheHint.Text = $"共 {answers} 题。相同题目换任务或重启后直接沿用，不再收费。更换模型或教材后自动重新作答";
        }
        catch (Exception exception)
        {
            App.Services.Diagnostics.Error("读取教材列表失败", exception);
            MaterialHint.Text = "读取教材列表失败：" + exception.Message;
        }
    }

    private Grid MaterialRow(CourseMaterial material)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock
        {
            Text = $"{material.Title} · {(material.Course.Length == 0 ? "所有课程" : material.Course)} · {material.SectionCount} 页/节",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
        });
        var remove = new Button { Content = "移除", Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
        AutomationProperties.SetName(remove, "移除 " + material.Title);
        remove.Click += async (_, _) =>
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"移除“{material.Title}”？",
                Content = "只移除导入的文字，不会删除原文件。已补的答案保留，引用过它的题下次会重新作答。",
                PrimaryButtonText = "移除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try { await App.Services.Materials.DeleteAsync(material.Id); }
            catch (Exception exception) { SetStatus("移除失败：" + exception.Message); }
            await RefreshResearchAsync();
        };
        Grid.SetColumn(remove, 1);
        row.Children.Add(remove);
        return row;
    }

    private async void OnImportMaterialClick(object sender, RoutedEventArgs args)
    {
        ImportMaterialButton.IsEnabled = false;
        try
        {
            var picker = new FileOpenPicker();
            foreach (string extension in new[] { ".pdf", ".docx", ".pptx", ".txt", ".md" }) picker.FileTypeFilter.Add(extension);
            if (App.MainWindow is not null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var files = await picker.PickMultipleFilesAsync();
            if (files.Count == 0) return;

            var course = new TextBox
            {
                Header = "适用课程",
                Text = QuestionKeyBuilder.CourseName(App.Services.Workspace.CurrentCourse),
                PlaceholderText = "留空表示所有课程",
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"导入 {files.Count} 份资料",
                Content = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        course,
                        new TextBlock
                        {
                            Text = "课程名要与题目中的一致，其他课程不会用到这份资料。补答时会把相关片段发送给你配置的 AI 服务商。",
                            TextWrapping = TextWrapping.Wrap,
                            Style = (Style)Application.Current.Resources["CaptionTextStyle"],
                        },
                    },
                },
                PrimaryButtonText = "导入",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            var problems = new List<string>();
            int imported = 0;
            foreach (var file in files)
            {
                MaterialHint.Text = $"正在读取 {file.Name}…";
                try
                {
                    JsonElement result = await App.Services.Worker.CallAsync<JsonElement>("readDocument", new { filePath = file.Path });
                    var sections = result.GetProperty("sections").Deserialize<List<MaterialSection>>() ?? [];
                    string name = Path.GetFileNameWithoutExtension(file.Name);
                    // 建索引较慢，放到后台线程，避免界面停住。
                    if (await Task.Run(() => App.Services.Materials.ImportAsync(name, course.Text, sections))) imported++;
                    else problems.Add($"{file.Name} 已导入过");
                }
                catch (Exception exception)
                {
                    App.Services.Diagnostics.Warning($"导入资料失败：{exception.Message}");
                    problems.Add($"{file.Name}：{exception.Message}");
                }
            }
            MaterialHint.Text = $"已导入 {imported} 份资料。" + string.Join("；", problems);
            await RefreshResearchAsync();
        }
        catch (Exception exception)
        {
            MaterialHint.Text = "导入失败：" + exception.Message;
        }
        finally
        {
            ImportMaterialButton.IsEnabled = true;
        }
    }

    private async void OnClearAnswerCacheClick(object sender, RoutedEventArgs args)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清空已保存的 AI 答案？",
            Content = "题库和历史任务中的答案不受影响。以后遇到相同题目会重新请求 AI，可能产生费用。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await App.Services.AnswerCache.ClearAsync();
            SetStatus("已清空保存的 AI 答案");
        }
        catch (Exception exception)
        {
            SetStatus("清空失败：" + exception.Message);
        }
        await RefreshResearchAsync();
    }
}
