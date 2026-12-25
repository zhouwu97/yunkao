using System.Text.Json;
using System.Text.Json.Serialization;

namespace YunKao.Core.Models;

public sealed class AiRequestConfiguration
{
    public string Provider { get; init; } = "openai";
    public string BaseUrl { get; init; } = "";
    public string Model { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public bool SupportsImages { get; init; }

    public bool IsComplete => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model)
        && Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri? uri) && uri.Scheme is "https" or "http";

    public bool IsSameAs(AiRequestConfiguration other) => Provider == other.Provider && BaseUrl == other.BaseUrl
        && Model == other.Model && ApiKey == other.ApiKey && SupportsImages == other.SupportsImages;
}

public sealed class AiResult
{
    public string? DiagramSvg { get; init; }
    public string Answer { get; init; } = "";
    public string Analysis { get; init; } = "";
    public double Confidence { get; init; }
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public int TotalTokens { get; init; }
    public AiUsage Usage { get; init; } = new(null, null, null, null);
    /// <summary>资料依据。null 表示作答时没有查资料。</summary>
    public AnswerEvidence? Evidence { get; init; }
    /// <summary>模型认为资料不足时给出的检索词。此时没有答案。</summary>
    public string SearchQuery { get; init; } = "";
    /// <summary>实际作答的配置。排队期间可能换过 AI，保存答案时以它为准。</summary>
    public AiRequestConfiguration? Configuration { get; init; }
}

/// <summary>接口实报的用量。null 表示接口没有报告，不能当成 0。</summary>
public sealed record AiUsage(long? Input, long? Output, long? CacheRead, long? CacheWrite)
{
    // 口径移植自咕嘎的 token_usage.dart。
    public static AiUsage Parse(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return new(null, null, null, null);
        long? Read(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out long n) && n >= 0 ? n : null;
        JsonElement details = raw.TryGetProperty("prompt_tokens_details", out var chat) ? chat
            : raw.TryGetProperty("input_tokens_details", out var responses) ? responses : default;

        long? prompt = Read(raw, "prompt_tokens");
        long? input = prompt ?? Read(raw, "input_tokens");
        long? output = Read(raw, "completion_tokens") ?? Read(raw, "output_tokens");
        long? read = Read(details, "cached_tokens") ?? Read(raw, "cached_tokens") ?? Read(raw, "prompt_cache_hit_tokens");
        long? write = Read(details, "cache_write_tokens") ?? Read(raw, "cache_write_tokens");
        long? splitRead = Read(raw, "cache_read_input_tokens"), splitWrite = Read(raw, "cache_creation_input_tokens");
        if (read is null && prompt is null && (splitRead ?? splitWrite) is not null)
        {
            // 分列上报时，输入量不含缓存部分，需要加回。
            (read, write) = (splitRead, splitWrite);
            if (input is not null) input += (read ?? 0) + (write ?? 0);
        }
        // 读取量超过输入说明口径不明，按未报告处理。
        if (input is not null && read > input) read = null;
        return new(input, output, read, write);
    }
}

/// <summary>交给模型的一段资料。编号、标题和位置都由程序给出，不采用模型填写的页码或网址。</summary>
public sealed record EvidenceItem(string Id, string Kind, string Title, string Location, string Text)
{
    public const string Material = "material";
    public const string Web = "web";
}

/// <param name="CanRequestSearch">资料不足时，是否允许模型给出检索词再查一次网页。</param>
/// <param name="Degraded">本应查到的资料没有取到，答案不能按“查过资料”长期保存。</param>
public sealed record ResearchContext(IReadOnlyList<EvidenceItem> Items, bool CanRequestSearch = false, bool Degraded = false);

public sealed record AnswerSource(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("location")] string Location,
    [property: JsonPropertyName("quote")] string Quote);

public sealed record AnswerEvidence(
    [property: JsonPropertyName("sources")] IReadOnlyList<AnswerSource> Sources,
    [property: JsonPropertyName("conflict")] string Conflict = "")
{
    /// <summary>至少有一条引文能在资料原文中找到。这只说明有出处，不代表答案一定正确。</summary>
    [JsonIgnore]
    public bool Supported => Sources.Count > 0;
}
