using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YunKao.Core.Models;

namespace YunKao.Core.Services;

public sealed record AiProviderPreset(
    string Label,
    string BaseUrl,
    string Model,
    bool SupportsImages,
    string AuthHeader,
    string AuthPrefix);

public static class AiProviderRegistry
{
    private static readonly IReadOnlyDictionary<string, AiProviderPreset> Presets =
        new Dictionary<string, AiProviderPreset>(StringComparer.OrdinalIgnoreCase)
        {
            ["openai"] = new("OpenAI / GPT", "https://api.openai.com/v1", "gpt-4o-mini", true, "Authorization", "Bearer "),
            ["deepseek"] = new("DeepSeek", "https://api.deepseek.com", "deepseek-v4-flash", false, "Authorization", "Bearer "),
            ["kimi"] = new("Kimi / Moonshot", "https://api.moonshot.cn/v1", "kimi-k2.6", true, "Authorization", "Bearer "),
            ["qwen"] = new("千问 / Qwen", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-vl-plus", true, "Authorization", "Bearer "),
            ["glm"] = new("智谱 / GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-5.1", true, "Authorization", "Bearer "),
            ["mimo"] = new("小米 MiMo", "https://api.xiaomimimo.com/v1", "mimo-v2.5-pro", true, "api-key", ""),
            ["custom"] = new("自定义兼容接口", "", "", false, "Authorization", "Bearer "),
        };

    public static AiProviderPreset Get(string? provider)
    {
        return provider is not null && Presets.TryGetValue(provider, out AiProviderPreset? preset)
            ? preset
            : Presets["custom"];
    }

    public static IReadOnlyDictionary<string, AiProviderPreset> All => Presets;
}

public sealed record AiConnectionTestResult(bool Success, string Message, TimeSpan Latency);
public sealed record AiModelsResult(bool Success, string Message, IReadOnlyList<string> Models);

public sealed class AiService(HttpClient httpClient)
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<AiResult> InferAsync(
        Question question,
        AiRequestConfiguration configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (question.MissingChoiceOptions)
            throw new InvalidOperationException("选项不完整，请重新提取。");
        if (string.IsNullOrWhiteSpace(configuration.ApiKey)
            || string.IsNullOrWhiteSpace(configuration.BaseUrl)
            || string.IsNullOrWhiteSpace(configuration.Model))
        {
            throw new InvalidOperationException("AI 配置不完整。");
        }

        AiProviderPreset preset = AiProviderRegistry.Get(configuration.Provider);
        object payload = BuildPayload(question, configuration);
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{configuration.BaseUrl.TrimEnd('/')}/chat/completions");
            request.Headers.TryAddWithoutValidation(
                preset.AuthHeader,
                $"{preset.AuthPrefix}{configuration.ApiKey.Trim()}");
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload, _jsonOptions),
                Encoding.UTF8,
                "application/json");

            HttpResponseMessage? response = null;
            try
            {
                response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < 4)
            {
                await Task.Delay(GetRetryDelay(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < 4)
            {
                await Task.Delay(GetRetryDelay(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    if (IsRetryable((int)response.StatusCode) && attempt < 4)
                    {
                        TimeSpan delay = GetRetryAfter(response) ?? GetRetryDelay(attempt);
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    throw new AiHttpException((int)response.StatusCode, response.ReasonPhrase ?? "AI 请求失败");
                }

                string responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(responseText);
                AiResult parsed = ParseResponse(document.RootElement);
                string answer = AiAnswerFormatter.Normalize(question, parsed.Answer);
                if (AnswerPolicy.IsPlaceholder(answer))
                    throw new AiResponseException("模型没有给出有效答案，原题已保留。");
                return new AiResult
                {
                    Answer = answer,
                    DiagramSvg = IsDrawingQuestion(question) ? parsed.DiagramSvg : null,
                    Analysis = parsed.Analysis,
                    Confidence = parsed.Confidence,
                    PromptTokens = parsed.PromptTokens,
                    CompletionTokens = parsed.CompletionTokens,
                    TotalTokens = parsed.TotalTokens,
                };
            }
        }
    }

    public async Task<AiConnectionTestResult> TestConnectionAsync(
        AiRequestConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configuration.ApiKey)
            || string.IsNullOrWhiteSpace(configuration.BaseUrl))
        {
            return new AiConnectionTestResult(false, "API Key 或 Base URL 未填写", TimeSpan.Zero);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        AiProviderPreset preset = AiProviderRegistry.Get(configuration.Provider);
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{configuration.BaseUrl.TrimEnd('/')}/chat/completions");
            request.Headers.TryAddWithoutValidation(
                preset.AuthHeader,
                $"{preset.AuthPrefix}{configuration.ApiKey.Trim()}");

            var payload = new
            {
                model = string.IsNullOrWhiteSpace(configuration.Model) ? "gpt-4o-mini" : configuration.Model,
                max_tokens = 5,
                messages = new object[]
                {
                    new { role = "user", content = "ping" }
                }
            };
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload, _jsonOptions),
                Encoding.UTF8,
                "application/json");

            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            if (response.IsSuccessStatusCode)
            {
                return new AiConnectionTestResult(true, $"连接成功，延时 {stopwatch.ElapsedMilliseconds} ms", stopwatch.Elapsed);
            }

            string errorDetail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new AiConnectionTestResult(false, $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase} ({errorDetail})", stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new AiConnectionTestResult(false, $"连接失败：{ex.Message}", stopwatch.Elapsed);
        }
    }

    public async Task<AiModelsResult> GetModelsAsync(
        AiRequestConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configuration.ApiKey)
            || string.IsNullOrWhiteSpace(configuration.BaseUrl))
        {
            return new AiModelsResult(false, "API Key 或 Base URL 未填写", []);
        }

        AiProviderPreset preset = AiProviderRegistry.Get(configuration.Provider);
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{configuration.BaseUrl.TrimEnd('/')}/models");
            request.Headers.TryAddWithoutValidation(
                preset.AuthHeader,
                $"{preset.AuthPrefix}{configuration.ApiKey.Trim()}");

            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed or System.Net.HttpStatusCode.NotImplemented)
                {
                    return new AiModelsResult(false, "当前供应商接口不支持自动获取模型列表（未提供 /models 端点），请手动填写模型名称。", []);
                }
                return new AiModelsResult(false, $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}", []);
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            var models = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            JsonElement data = doc.RootElement;
            if (data.ValueKind == JsonValueKind.Object
                && (data.TryGetProperty("data", out var items) || data.TryGetProperty("models", out items)))
                data = items;
            if (data.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in data.EnumerateArray())
                {
                    JsonElement value = item;
                    if (item.ValueKind == JsonValueKind.Object
                        && !item.TryGetProperty("id", out value) && !item.TryGetProperty("name", out value)) continue;
                    if (value.ValueKind != JsonValueKind.String) continue;
                    string id = value.GetString()!.Trim();
                    if (id.Length > 0 && seen.Add(id)) models.Add(id);
                }
            }
            return models.Count == 0
                ? new AiModelsResult(false, "接口没有返回可选模型，请手动填写模型名称。", [])
                : new AiModelsResult(true, $"已获取 {models.Count} 个模型", models);
        }
        catch (Exception ex)
        {
            return new AiModelsResult(false, $"获取模型失败：{ex.Message}", []);
        }
    }

    private static bool IsRetryable(int statusCode)
        => statusCode is 408 or 429 or 500 or 502 or 503 or 504;

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta) return delta;
        if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            TimeSpan remaining = date - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
        return null;
    }

    private static TimeSpan GetRetryDelay(int attempt)
    {
        double[] delays = [1, 2, 4, 8];
        return TimeSpan.FromSeconds(delays[Math.Min(attempt, delays.Length - 1)]);
    }

    public static AiResult ParseResponse(JsonElement root)
    {
        JsonElement choices = root.GetProperty("choices");
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            throw new AiResponseException("AI 返回缺少 choices。");
        }

        JsonElement message = choices[0].GetProperty("message");
        string content = ExtractMessageContent(message);
        using JsonDocument resultDocument = JsonDocument.Parse(ExtractJson(content));
        JsonElement result = resultDocument.RootElement;
        string answer = result.TryGetProperty("answer", out JsonElement answerElement)
            ? ReadAnswer(answerElement) : "";
        string analysis = result.TryGetProperty("analysis", out JsonElement analysisElement)
            && analysisElement.ValueKind == JsonValueKind.String ? analysisElement.GetString()! : "";
        double confidence = result.TryGetProperty("confidence", out JsonElement confidenceElement)
            && double.TryParse(confidenceElement.ToString(), System.Globalization.CultureInfo.InvariantCulture, out double parsedConfidence)
            && double.IsFinite(parsedConfidence)
            ? Math.Clamp(parsedConfidence, 0, 1)
            : 0;
        JsonElement usage = root.TryGetProperty("usage", out JsonElement usageElement)
            ? usageElement
            : default;

        return new AiResult
        {
            Answer = answer.Trim(),
            DiagramSvg = result.TryGetProperty("diagram_svg", out var svg)
                && svg.ValueKind == JsonValueKind.String && svg.GetString() is { Length: > 0 and <= 65536 } drawing
                ? drawing.Trim() : null,
            Analysis = analysis.Trim(),
            Confidence = confidence,
            PromptTokens = ReadInt(usage, "prompt_tokens"),
            CompletionTokens = ReadInt(usage, "completion_tokens"),
            TotalTokens = ReadInt(usage, "total_tokens"),
        };
    }

    private static string ReadAnswer(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String or JsonValueKind.Number => element.ToString(),
        JsonValueKind.True => "对",
        JsonValueKind.False => "错",
        JsonValueKind.Array => string.Join("；", element.EnumerateArray().Select(ReadAnswer)),
        _ => "",
    };

    public static string ExtractJson(string? content)
    {
        string text = (content ?? "").Trim();
        if (text.Length == 0) throw new AiResponseException("AI 返回为空。");

        string fence = new string((char)96, 3);
        int fenceStart = text.IndexOf(fence, StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            int bodyStart = text.IndexOf(Environment.NewLine, fenceStart, StringComparison.Ordinal);
            int bodyEnd = text.LastIndexOf(fence, StringComparison.Ordinal);
            if (bodyStart >= 0 && bodyEnd > bodyStart)
            {
                text = text[(bodyStart + Environment.NewLine.Length)..bodyEnd].Trim();
            }
        }

        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start >= 0 && end > start) text = text[start..(end + 1)];
        return text;
    }

    private static bool IsDrawingQuestion(Question question) =>
        Regex.IsMatch(question.QuestionType ?? "", "画图|绘图|作图|制图")
        || (!Regex.IsMatch(question.QuestionType ?? "", "选择|单选|多选|判断|填空")
            && Regex.IsMatch(question.Title ?? "", "画出|绘制|作出.{0,30}图|画一.{0,3}图|画图|作图"));

    private static object BuildPayload(Question question, AiRequestConfiguration configuration)
    {
        // 不把图片地址、内嵌字体或整段 base64 塞进文字提示。按题干、选项、解析顺序编号。
        var urls = new List<string>();
        string Format(string text) => Regex.Replace(text, @"!\[img\]<([^>|]+)[^>]*>", match =>
        {
            string url = match.Groups[1].Value.Trim();
            if (url.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase)
                && ReadMathMl(url) is { } math) return math;
            if (!configuration.SupportsImages) return "[图片未发送]";
            if (!url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
                && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"))
                return "[图片不可用]";
            int index = urls.IndexOf(url);
            if (index < 0)
            {
                index = urls.Count;
                urls.Add(url);
            }
            return $"[图{index + 1}]";
        });
        string title = Format(question.Title);
        string options = question.Options.Count > 0 ? string.Join(Environment.NewLine, question.Options.Select(Format)) : "无选项";
        string analysis = AnswerPolicy.IsPlaceholder(question.Analysis) ? "无" : Format(question.Analysis);
        string drawing = IsDrawingQuestion(question)
            ? "这是作图题。answer 用文字独立说明关键步骤、坐标或连接关系，不要用字符拼图。"
              + "请在同一 JSON 中另加 diagram_svg 字符串，提供完整静态 SVG。使用单引号属性、白底深色线、"
              + "viewBox='0 0 800 520'，留白防裁切，中文标签字号至少 20。只用 svg、g、path、line、"
              + "rect、circle、ellipse、polygon、polyline、text 和直接属性。禁止脚本、外链、样式表、图片和事件。"
              + "根据题意标出坐标轴、单位、关键点或元件，核对图文一致。无法可靠绘制时省略该字段。"
            : "";
        string prompt = "你是一个严格的考试题答案补全助手。只返回 JSON："
            + "{\"answer\":\"答案\",\"analysis\":\"简短解析\",\"confidence\":0.0}。"
            + Environment.NewLine
            + "answer 格式与题库原始答案一致：单选题只写一个对应选项字母；多选题只写对应选项字母组合；选项不全时留空；"
            + "判断题只写 对 或 错；填空题按空的顺序写，多个空用中文分号；分隔；"
            + "简答、计算等题请独立求解，写出结果和必要步骤。按 MathML 读取公式。不要返回“略”或“见解析”。"
            + "不要加“答案：”前缀。把握不足时降低 confidence，缺少必要条件时将 answer 留空。"
            + drawing
            + Environment.NewLine
            + $"题型：{question.QuestionType}{Environment.NewLine}题干：{title}{Environment.NewLine}"
            + $"选项：{Environment.NewLine}{options}{Environment.NewLine}现有解析：{analysis}";

        if (urls.Count > 0)
        {
            var content = new List<object> { new { type = "text", text = prompt } };
            content.AddRange(urls.Select(url => (object)new { type = "image_url", image_url = new { url } }));
            return new
            {
                model = configuration.Model,
                temperature = 0.2,
                messages = new[] { new { role = "user", content } },
            };
        }

        return new
        {
            model = configuration.Model,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = "你只输出 JSON。你的目标是补全题目答案，并给出谨慎的置信度。" },
                new { role = "user", content = prompt },
            },
        };
    }

    private static string? ReadMathMl(string url)
    {
        int comma = url.IndexOf(',');
        if (comma < 0) return null;
        try
        {
            string data = Uri.UnescapeDataString(url[(comma + 1)..]);
            if (url[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase))
                data = Encoding.UTF8.GetString(Convert.FromBase64String(data));
            Match math = Regex.Match(data, @"<!--\s*MathML:\s*(<math\b.*?</math>)\s*-->", RegexOptions.Singleline);
            return math.Success ? math.Groups[1].Value : null;
        }
        catch (FormatException) { return null; }
    }

    private static string ExtractMessageContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out JsonElement content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind == JsonValueKind.Array)
        {
            return string.Join(
                Environment.NewLine,
                content.EnumerateArray()
                    .Where(part => part.TryGetProperty("text", out _))
                    .Select(part => part.GetProperty("text").GetString() ?? ""));
        }
        return content.ToString();
    }

    private static int ReadInt(JsonElement usage, string property)
    {
        return usage.ValueKind == JsonValueKind.Object
            && usage.TryGetProperty(property, out JsonElement element)
            && element.TryGetInt32(out int value)
            ? value
            : 0;
    }
}

public sealed class AiTaskQueue : IAsyncDisposable
{
    private readonly AiService _service;
    private readonly SemaphoreSlim _slots = new(3, 3);
    private readonly CancellationTokenSource _queueCancellation = new();

    public AiTaskQueue(AiService service) { _service = service; }

    public async Task<AiResult> EnqueueAsync(
        Question question,
        AiRequestConfiguration configuration,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _queueCancellation.Token);
        await _slots.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return await _service.InferAsync(question, configuration, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    public void CancelAll() => _queueCancellation.Cancel();

    public ValueTask DisposeAsync()
    {
        _queueCancellation.Cancel();
        _queueCancellation.Dispose();
        _slots.Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class AiHttpException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class AiResponseException(string message, Exception? innerException = null)
    : Exception(message, innerException);
