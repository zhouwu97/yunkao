using System.Text.Json;
using System.Text.RegularExpressions;
using YunKao.Core.Models;

namespace YunKao.Core.Services;

public enum ResearchMode { Off, Materials, Web }

public sealed record ResearchSettings(ResearchMode Mode, string SearchKey)
{
    /// <summary>没有保存搜索 Key 时只查本地资料。</summary>
    public ResearchMode Effective => Mode == ResearchMode.Web && string.IsNullOrWhiteSpace(SearchKey) ? ResearchMode.Materials : Mode;
}

/// <summary>
/// 作答前查资料：先查导入的教材课件，再按需搜索网页。查不到或服务不可用时照常作答，只是不标“有资料依据”。
/// </summary>
public sealed class ResearchService(MaterialStore materials, IWebSearchProvider search, IWebPageReader pages, Action<string>? warn = null)
{
    private const int MaximumPages = 3;
    private const int PassageLength = 900;
    private readonly SemaphoreSlim _webGate = new(3, 3);

    /// <summary>用于答案缓存键。空字符串表示这道题不查资料，与快速补全共用缓存。</summary>
    public async Task<string> KeyAsync(Question question, ResearchSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Effective == ResearchMode.Off) return "";
        string fingerprint = await materials.FingerprintAsync(question.Course, cancellationToken).ConfigureAwait(false);
        return settings.Effective == ResearchMode.Web ? "web|" + fingerprint
            : fingerprint.Length == 0 ? "" : "materials|" + fingerprint;
    }

    public async Task<ResearchContext?> PrepareAsync(Question question, ResearchSettings settings, CancellationToken cancellationToken)
    {
        ResearchMode mode = settings.Effective;
        if (mode == ResearchMode.Off) return null;
        IReadOnlyList<EvidenceItem> local = [];
        bool degraded = false;
        try
        {
            if (mode == ResearchMode.Materials
                && (await materials.FingerprintAsync(question.Course, cancellationToken).ConfigureAwait(false)).Length == 0) return null;
            local = await materials.SearchAsync(question, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            warn?.Invoke("教材检索失败：" + exception.Message);
            degraded = true;
        }
        var context = new ResearchContext(local, CanRequestSearch: mode == ResearchMode.Web, degraded);
        // 其余题先让模型判断，资料不足时它会给出检索词。
        return mode == ResearchMode.Web && NeedsSearch(question)
            ? await SearchWebAsync(question, context, DefaultQuery(question), settings, cancellationToken).ConfigureAwait(false)
            : context;
    }

    public async Task<ResearchContext> SearchWebAsync(Question question, ResearchContext context, string query,
        ResearchSettings settings, CancellationToken cancellationToken)
    {
        await _webGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<WebHit> hits = await search.SearchAsync(query, settings.SearchKey, cancellationToken).ConfigureAwait(false);
            HashSet<string> terms = MaterialStore.SearchTerms(question.Title + " " + query);
            var chosen = hits.OrderByDescending(hit => IsInstitution(hit.Url.Host)).Take(MaximumPages).ToList();
            string[] texts = await Task.WhenAll(chosen.Select(hit => pages.ReadAsync(hit.Url, cancellationToken))).ConfigureAwait(false);
            var items = context.Items.ToList();
            for (int i = 0; i < chosen.Count; i++)
                items.Add(new($"S{items.Count + 1}", EvidenceItem.Web, chosen[i].Title, chosen[i].Url.AbsoluteUri,
                    BestPassage(terms, texts[i], chosen[i].Excerpt)));
            return context with { Items = items, CanRequestSearch = false };
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is WebSearchException or HttpRequestException or OperationCanceledException or JsonException)
        {
            warn?.Invoke("联网搜索失败，改用本地资料作答：" + (exception is WebSearchException ? exception.Message : "无法连接搜索服务。"));
            return context with { CanRequestSearch = false, Degraded = true };
        }
        finally { _webGate.Release(); }
    }

    /// <summary>这些题的答案取决于教材给出的数据或图，凭记忆作答最容易出错。</summary>
    internal static bool NeedsSearch(Question question) => AiService.IsDrawingQuestion(question)
        || Regex.IsMatch(Regex.Replace(question.Title, @"!\[img\]<[^>]*>", ""), "相图|特征温度|特征点|国家标准|教材|规定的");

    internal static string DefaultQuery(Question question)
    {
        string title = Regex.Replace(Regex.Replace(question.Title, @"!\[img\]<[^>]*>", " "), @"\s+", " ").Trim();
        return $"{QuestionKeyBuilder.CourseName(question.Course)} {(title.Length > 200 ? title[..200] : title)}".Trim();
    }

    private static bool IsInstitution(string host) => Regex.IsMatch(host, @"\.(?:edu|gov|ac)(?:\.[a-z]{2})?$", RegexOptions.IgnoreCase);

    // 正文很长，只取与题目最相关的一段。正文不如搜索摘要贴题时用摘要。
    internal static string BestPassage(HashSet<string> terms, string text, string excerpt)
    {
        string best = excerpt.Length > PassageLength ? excerpt[..PassageLength] : excerpt;
        double score = MaterialStore.Coverage(terms, best);
        for (int start = 0; start < text.Length; start += PassageLength / 2)
        {
            string passage = text.Substring(start, Math.Min(PassageLength, text.Length - start));
            double coverage = MaterialStore.Coverage(terms, passage);
            if (coverage > score) (best, score) = (passage, coverage);
        }
        return best;
    }
}
