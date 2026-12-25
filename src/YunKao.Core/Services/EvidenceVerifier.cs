using System.Text;
using System.Text.Json;
using YunKao.Core.Models;

namespace YunKao.Core.Services;

/// <summary>核对模型给出的引文。编号不存在或原文里找不到的引文一律丢弃。</summary>
public static class EvidenceVerifier
{
    private const int MinimumQuoteLength = 6;

    public static AnswerEvidence Verify(JsonElement result, IReadOnlyList<EvidenceItem> items)
    {
        var sources = new List<AnswerSource>();
        if (result.TryGetProperty("citations", out var citations) && citations.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement citation in citations.EnumerateArray())
            {
                if (citation.ValueKind != JsonValueKind.Object) continue;
                string quote = ReadText(citation, "quote", 200), id = ReadText(citation, "id", 20).Trim('[', ']');
                string compact = Compact(quote);
                EvidenceItem? item = items.FirstOrDefault(entry => entry.Id == id);
                if (item is null || compact.Length < MinimumQuoteLength
                    || !Compact(item.Text).Contains(compact, StringComparison.Ordinal)) continue;
                var source = new AnswerSource(item.Kind, item.Title, item.Location, quote);
                if (!sources.Contains(source)) sources.Add(source);
            }
        }
        return new(sources, items.Count == 0 ? "" : ReadText(result, "conflict", 300));
    }

    public static string ReadText(JsonElement parent, string name, int limit)
    {
        string text = parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim() : "";
        return text.Length <= limit ? text : text[..limit];
    }

    // 只忽略空白和全半角差异。大小写、数字、小数点和正负号必须与原文一致。
    private static string Compact(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char c in text.Normalize(NormalizationForm.FormC))
            if (!char.IsWhiteSpace(c)) builder.Append(c is >= '！' and <= '～' ? (char)(c - 0xFEE0) : c);
        return builder.ToString();
    }
}
