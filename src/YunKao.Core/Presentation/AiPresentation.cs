using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Core.Presentation;

public sealed record AiPresentation(string Status, string Detail)
{
    public static AiPresentation From(AppSettings settings, AiProgress progress)
    {
        string status = settings.AiEnabled ? "已启用" : "自动补全已关闭";
        if (progress.Pending > 0)
            return new(status, $"正在补全，还剩 {progress.Pending} 题，已补全 {progress.Filled} 题");

        if (settings.AiEnabled)
        {
            if (string.IsNullOrWhiteSpace(settings.AiBaseUrl))
                return new("已启用 · 待配置", "请在设置中填写接口地址");
            if (!settings.AiKeySaved)
                return new("已启用 · 待配置", "请在设置中保存 API Key");
            if (string.IsNullOrWhiteSpace(settings.AiModel))
                return new("已启用 · 待配置", "请在设置中查询并选择模型");
        }

        if (progress.Saved == 0)
            return new(status, settings.AiEnabled ? "暂停或导出答案时参考原题自动补答" : "可在设置中开启自动补全");
        if (progress.Missing > 0)
        {
            string message = progress.Failed > 0
                ? $"还有 {progress.Missing} 题缺答案，{progress.Failed} 题补全失败"
                : $"还有 {progress.Missing} 题缺答案";
            return new(status, message + (progress.CanFillCount > 0
                ? "。可在任务卡的导出区补全答案" : "。选项不完整，请重新提取"));
        }
        return new(status, progress.Filled == 0
            ? $"{progress.Saved} 题均有答案，无需补全"
            : $"共 {progress.Saved} 题，AI 已补全 {progress.Filled} 题");
    }
}

public sealed record AiBackfillPresentation(string Label, bool Enabled, string Hint)
{
    public bool ShowButton => Label.Length > 0;
    public bool ShowHint => Hint.Length > 0;

    public static AiBackfillPresentation From(AiProgress progress, ExtractionStatus status, bool busy)
    {
        int count = progress.CanFillCount;
        string hint = progress.IncompleteChoices > 0
            ? $"{progress.IncompleteChoices} 题选项不完整，请重新提取。" : "";
        if (progress.Pending > 0)
            return new($"AI 补答中 · 剩 {progress.Pending} 题", false, hint);
        if (count == 0) return new("", false, hint);
        if (status == ExtractionStatus.Running)
            return new($"暂停后可补全 {count} 题", false, hint);
        bool retry = progress.Failed > 0;
        if (retry && progress.LastFailure is { } reason) hint = reason + hint;
        return new(retry ? $"AI 重试补答 · {count} 题" : $"AI 补全答案 · {count} 题",
            !busy && status != ExtractionStatus.Completing, hint);
    }

    /// <summary>有 AI 答案且没有其他工作在进行时，才能重新作答。</summary>
    public static bool CanRedo(AiProgress progress, ExtractionStatus status, bool busy) => !busy && progress.Filled > 0
        && progress.Pending == 0 && status is not (ExtractionStatus.Running or ExtractionStatus.Completing);

    public static string FailureMessage(Exception error) => AiFailure.Describe(error);
}
