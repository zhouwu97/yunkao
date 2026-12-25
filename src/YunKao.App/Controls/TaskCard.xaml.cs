using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YunKao.Core.Services;
using YunKao.ViewModels;

namespace YunKao.Controls;

public sealed partial class TaskCard : UserControl
{
    public TaskCard() => InitializeComponent();

    public TaskViewModel ViewModel => App.Services.Task;

    private void OnAiSettingsClick(object sender, RoutedEventArgs args) => App.MainWindow?.ShowAiSettings();

    private async void OnFillMissingClick(object sender, RoutedEventArgs args)
    {
        if (ViewModel.Backfill.Enabled) await ConfirmAnswersAsync(redo: false);
    }

    private async void OnRedoAnswersClick(object sender, RoutedEventArgs args)
    {
        if (ViewModel.CanRedoAnswers) await ConfirmAnswersAsync(redo: true);
    }

    private async Task ConfirmAnswersAsync(bool redo)
    {
        if (App.Services.Coordinator is not { } coordinator) return;
        var session = coordinator.Session;
        var id = session.SessionId;
        int count = redo ? session.Questions.Count(question => question.CanRedoAnswer) : session.AiProgress.CanFillCount;
        if (count == 0) return;
        try
        {
            var config = App.Services.Settings.LoadAiConfiguration();
            if (!config.IsComplete)
            {
                App.Services.Notifications.Show(new Services.WorkspaceBannerInfo(
                    "请先配置 AI", "填写接口地址、选择模型并保存 API Key 后即可按次补答，无需开启自动补全。",
                    InfoBarSeverity.Informational, "配置 AI", () => App.MainWindow?.ShowAiSettings(),
                    ReturnToWorkspace: false));
                return;
            }
            var research = App.Services.Settings.LoadResearchSettings();
            string sources = research.Effective switch
            {
                ResearchMode.Web => "会先查已导入的教材课件，需要时把检索词发送给 Tavily 搜索网页，查到的片段一并发送给 AI。",
                ResearchMode.Materials => "已导入教材课件时，会把相关片段一并发送给 AI。",
                _ => "",
            };
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Title = redo ? $"重新作答 {count} 道 AI 补的题？" : $"补全当前任务的 {count} 道题？",
                Content = $"将把{(redo ? "这些" : "缺少答案的")}题目{(config.SupportsImages ? "（含图片）" : "（不含图片）")}及课程、章节和相关平台原题与答案解析发送至 {config.BaseUrl}，使用 {config.Model} 作答。服务商可能收费。{sources}{(redo ? "不使用以前保存的答案。平台答案不会改动，完成后可以对比新旧答案。" : "已有答案会保留，以前用同一模型答过的相同题目直接沿用。")}补答期间可以选择导出格式。如果中途更换 AI，尚未发出的题会改用新配置。",
                PrimaryButtonText = redo ? "重新作答" : "开始补全",
                SecondaryButtonText = "修改配置",
                CloseButtonText = "取消",
            };
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.Secondary) App.MainWindow?.ShowAiSettings();
            if (choice != ContentDialogResult.Primary) return;
            await coordinator.FillMissingAnswersAsync(id, count, redo);
        }
        catch (Exception exception)
        {
            App.Services.Diagnostics.Error("启动 AI 补答失败", exception);
            App.Services.Notifications.Show("无法启动 AI 补答", "请检查已保存的配置后重试，已有题目仍可导出。",
                InfoBarSeverity.Error);
        }
    }

    private async void OnFilteredExportClick(object sender, RoutedEventArgs args)
    {
        if (!ViewModel.CanExport || App.Services.Coordinator is not { } coordinator) return;
        var session = coordinator.Session;
        var sessionId = session.SessionId;
        var format = ExportPathGenerator.NormalizeExtension(App.Services.Settings.Load().DefaultExportFormat);
        var dialog = new ExportFilterDialog(session.Questions, format, ViewModel.PracticeMode)
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            coordinator.ExportFiltered(dialog.Format, sessionId, dialog.Filter);
    }

    public void SetCompact(bool compact)
    {
        ExpandedRoot.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>弹出层里放一张展开状态的任务卡；首次打开时再创建，避免 XAML 自引用。</summary>
    private void OnCompactFlyoutOpening(object? sender, object args)
    {
        var scene = LiquidGlassScope.Find(this, outermost: true);
        ElementTheme theme = scene?.Element.ActualTheme ?? ActualTheme;
        if (CompactFlyout.Content is not TaskCard card)
        {
            card = new TaskCard { Width = 260, RequestedTheme = theme };
            YunKao.Services.ButtonMotion.Attach(card);
            CompactFlyout.Content = card;
        }
        card.RequestedTheme = theme;
        // A popup has its own visual ancestry. Carry the shared decorative source across it.
        if (scene is not null) LiquidGlassScope.SetScene(card, scene);
    }
}
