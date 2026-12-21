using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class AiServiceTests
{
    [Theory]
    [InlineData("单项选择")]
    [InlineData("多选题")]
    [InlineData("不定项选择")]
    public async Task Missing_options_never_send_a_guess_request(string type)
    {
        var handler = new StubHandler(_ => throw new Exception("Unexpected HTTP call"));
        using var client = new HttpClient(handler);
        var service = new AiService(client);
        var q = new Question { Title = "缺少选项", QuestionType = type };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InferAsync(q, MockConfig(), CancellationToken.None));
        Assert.Null(handler.LastBody);
    }

    [Theory]
    [InlineData("画图题", "直角三角形", true)]
    [InlineData("简答题", "画出函数图像", true)]
    [InlineData("选择题", "画出的图像正确的是", false)]
    [InlineData("简答题", "简述定义", false)]
    public async Task Diagram_is_requested_and_saved_only_for_drawing_questions(string type, string title, bool draw)
    {
        const string svg = "<svg viewBox='0 0 100 100'><circle r='20'/></svg>";
        var content = JsonSerializer.Serialize(new { answer = "参考步骤", diagram_svg = svg });
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } })),
        });
        using var client = new HttpClient(handler);
        var q = new Question { Title = title, QuestionType = type, Options = type == "选择题" ? ["A. 是", "B. 否"] : [] };
        q.ApplyAiResult(await new AiService(client).InferAsync(q, MockConfig(), CancellationToken.None));
        var prompt = handler.LastBody!.Value.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Equal(draw, prompt.Contains("diagram_svg"));
        var restored = JsonSerializer.Deserialize<Question>(JsonSerializer.Serialize(q.Clone()))!;
        Assert.Equal("参考步骤", restored.Answer);
        Assert.Equal(draw ? svg : null, restored.DiagramSvg);
    }

    private static AiRequestConfiguration MockConfig(bool images = false) => new()
    {
        BaseUrl = "https://api.example.com/v1", Model = "mock", ApiKey = "test", SupportsImages = images,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Formula_prompt_includes_mathml_in_place_without_embedded_fonts_or_image_bytes(bool images)
    {
        const string math = "<math><mfrac><mn>1</mn><mi>x</mi></mfrac></math>";
        string svg = $"<svg><!--MathML: {math}--><defs>embedded-font</defs></svg>";
        var q = new Question
        {
            Title = $"设![img]<data:image/svg+xml;charset=utf8,{Uri.EscapeDataString(svg)}|w:30px>，求值",
            Options = [$"A. ![img]<data:image/svg+xml;base64,{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg))}>"],
            Answer = "略",
            Analysis = "详见解析",
        };
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"{\"answer\":2,\"confidence\":\"0.95\"}"}}]}"""),
        });
        using var client = new HttpClient(handler);
        var result = await new AiService(client).InferAsync(q, MockConfig(images), CancellationToken.None);
        string prompt = handler.LastBody!.Value.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains($"设{math}，求值", prompt);
        Assert.Contains($"A. {math}", prompt);
        Assert.DoesNotContain("data:image", prompt);
        Assert.DoesNotContain("embedded-font", prompt);
        Assert.DoesNotContain("详见解析", prompt);
        Assert.Equal("2", result.Answer);
        Assert.Equal(0.95, result.Confidence);
    }

    [Theory]
    [InlineData("略")]
    [InlineData("（略）")]
    [InlineData("")]
    [InlineData("暂无答案")]
    public async Task Missing_model_answer_is_a_failure_that_can_be_retried(string answer)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = System.Text.Json.JsonSerializer.Serialize(new { answer }) } } },
            })),
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<AiResponseException>(() =>
            new AiService(client).InferAsync(new Question { Title = "测试" }, MockConfig(), CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"data":[{"id":" a "},{"id":"a"},null,{"id":12},{"id":"b"}]}""")]
    [InlineData("""{"models":[{"name":"a"},{"name":"b"}]}""")]
    [InlineData("""["a","b"," "]""")]
    public async Task Model_list_preserves_order_and_discards_duplicates_and_invalid_entries(string json)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        using var client = new HttpClient(handler);
        var result = await new AiService(client).GetModelsAsync(MockConfig());
        Assert.True(result.Success);
        Assert.Equal(["a", "b"], result.Models);
    }

    [Theory]
    [InlineData("https://www.cctrcloud.net/assets/question.png")]
    [InlineData("data:image/png;base64,aGVsbG8=")]
    public async Task Vision_request_preserves_the_complete_image_url(string imageUrl)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{"content":"{\"answer\":\"A\"}"}}]}"""),
        });
        using var client = new HttpClient(handler);
        await new AiService(client).InferAsync(
            new Question { Title = $"图片题 ![img]<{imageUrl}|w:48px>" },
            new AiRequestConfiguration { BaseUrl = "https://api.example.com/v1", Model = "vision", ApiKey = "test", SupportsImages = true },
            CancellationToken.None);
        var content = handler.LastBody!.Value.GetProperty("messages")[0].GetProperty("content");
        Assert.DoesNotContain(imageUrl, content[0].GetProperty("text").GetString());
        Assert.Contains("[图1]", content[0].GetProperty("text").GetString());
        Assert.Equal(imageUrl, content[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task Sends_openai_compatible_request_and_parses_json_result()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"```json\\n{\\\"answer\\\":\\\"A\\\",\\\"analysis\\\":\\\"因为 A\\\",\\\"confidence\\\":0.86}\\n```\"}}],\"usage\":{\"total_tokens\":12}}"),
        });
        using var httpClient = new HttpClient(handler);
        var service = new AiService(httpClient);
        var settings = new AiRequestConfiguration
        {
            Provider = "custom",
            BaseUrl = "https://api.example.com/v1",
            Model = "test-model",
            ApiKey = "secret",
        };

        AiResult result = await service.InferAsync(
            new Question { QuestionType = "单选题", Title = "测试题", Options = ["A. 是", "B. 否"] },
            settings,
            CancellationToken.None);

        Assert.Equal("A", result.Answer);
        Assert.Equal(0.86, result.Confidence, 2);
        Assert.Equal("Bearer secret", handler.LastRequest!.Headers.Authorization!.ToString());
        Assert.Equal("test-model", handler.LastBody!.Value.GetProperty("model").GetString());
    }

    [Fact]
    public async Task Queue_limits_parallel_ai_requests_to_three()
    {
        var handler = new DelayedHandler();
        using var httpClient = new HttpClient(handler);
        var queue = new AiTaskQueue(new AiService(httpClient));
        var settings = new AiRequestConfiguration
        {
            Provider = "custom",
            BaseUrl = "https://api.example.com/v1",
            Model = "test-model",
            ApiKey = "secret",
        };
        try
        {
            Task<AiResult>[] tasks = Enumerable.Range(0, 8)
                .Select(index => queue.EnqueueAsync(
                    new Question { Title = $"测试题 {index}" }, settings, CancellationToken.None))
                .ToArray();
            await Task.WhenAll(tasks);
            Assert.Equal(3, handler.MaximumConcurrency);
        }
        finally
        {
            await queue.DisposeAsync();
        }
    }

    [Fact]
    public async Task TestConnectionAsync_returns_success_on_valid_response()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"pong\"}}]}"),
        });
        using var httpClient = new HttpClient(handler);
        var service = new AiService(httpClient);
        var config = new AiRequestConfiguration
        {
            Provider = "openai",
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-4o-mini",
            ApiKey = "sk-test",
        };

        AiConnectionTestResult result = await service.TestConnectionAsync(config);
        Assert.True(result.Success);
        Assert.Contains("连接成功", result.Message);
        Assert.Equal("Bearer sk-test", handler.LastRequest!.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task GetModelsAsync_parses_model_list_correctly()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":[{\"id\":\"gpt-4o\"},{\"id\":\"gpt-4o-mini\"},{\"id\":\"o3-mini\"}]}"),
        });
        using var httpClient = new HttpClient(handler);
        var service = new AiService(httpClient);
        var config = new AiRequestConfiguration
        {
            Provider = "openai",
            BaseUrl = "https://api.openai.com/v1",
            Model = "",
            ApiKey = "sk-test",
        };

        AiModelsResult result = await service.GetModelsAsync(config);
        Assert.True(result.Success);
        Assert.Equal(3, result.Models.Count);
        Assert.Equal("gpt-4o", result.Models[0]);
        Assert.Equal("gpt-4o-mini", result.Models[1]);
    }

    [Fact]
    public async Task GetModelsAsync_returns_friendly_message_on_404()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var httpClient = new HttpClient(handler);
        var service = new AiService(httpClient);
        var config = new AiRequestConfiguration
        {
            Provider = "custom",
            BaseUrl = "https://api.example.com/v1",
            Model = "",
            ApiKey = "sk-test",
        };

        AiModelsResult result = await service.GetModelsAsync(config);
        Assert.False(result.Success);
        Assert.Contains("不支持自动获取模型列表", result.Message);
        Assert.Empty(result.Models);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public System.Text.Json.JsonElement? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is not null)
            {
                LastBody = System.Text.Json.JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
            }
            return handler(request);
        }
    }

    private sealed class DelayedHandler : HttpMessageHandler
    {
        private int _inFlight;
        private int _maximumConcurrency;

        public int MaximumConcurrency => _maximumConcurrency;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int current = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                int previous = _maximumConcurrency;
                if (current <= previous || Interlocked.CompareExchange(ref _maximumConcurrency, current, previous) == previous) break;
            }
            try
            {
                await Task.Delay(35, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"{\\\"answer\\\":\\\"A\\\",\\\"analysis\\\":\\\"解析\\\",\\\"confidence\\\":0.9}\"}}]}"),
                };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
