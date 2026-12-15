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
            return new(status, settings.AiEnabled ? "提取时自动补全空白或标为“略”的答案" : "可在设置中开启自动补全");
        if (progress.Missing > 0)
        {
            string message = progress.Failed > 0
                ? $"还有 {progress.Missing} 题缺答案，{progress.Failed} 题补全失败"
                : $"还有 {progress.Missing} 题缺答案";
            return new(status, message + "。可在设置中点击“补全当前任务”");
        }
        return new(status, progress.Filled == 0
            ? $"{progress.Saved} 题均有答案，无需补全"
            : $"共 {progress.Saved} 题，AI 已补全 {progress.Filled} 题");
    }
}
