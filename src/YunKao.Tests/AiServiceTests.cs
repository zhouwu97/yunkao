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
        var answer = type == "选择题" ? "A" : "参考步骤";
        var content = JsonSerializer.Serialize(new { answer, diagram_svg = svg });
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
        Assert.Equal(answer, restored.Answer);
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
            new Question { Course = "通信原理", Chapter = "数字调制", BankContext = "平台答案：示例", QuestionType = "单选题", Title = "测试题", Options = ["A. 是", "B. 否"] },
            settings,
            CancellationToken.None);

        string prompt = handler.LastBody!.Value.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("通信原理", prompt);
        Assert.Contains("数字调制", prompt);
        Assert.Contains("平台答案：示例", prompt);
        Assert.Equal("A", result.Answer);
        Assert.Equal(0.86, result.Confidence, 2);
        Assert.Equal("Bearer secret", handler.LastRequest!.Headers.Authorization!.ToString());
        Assert.Equal("test-model", handler.LastBody!.Value.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    public async Task Queue_limits_parallel_ai_requests_to_the_configured_count(int concurrency)
    {
        var handler = new DelayedHandler();
        using var httpClient = new HttpClient(handler);
        var queue = new AiTaskQueue(new AiService(httpClient)) { Concurrency = concurrency };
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
                    new Question { Title = $"测试题 {index}" }, () => settings, CancellationToken.None))
                .ToArray();
            await Task.WhenAll(tasks);
            Assert.Equal(concurrency, handler.MaximumConcurrency);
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

    private const string ValidResponse = "{\"choices\":[{\"message\":{\"content\":\"{\\\"answer\\\":\\\"参考作答\\\"}\"}}]}";

    [Fact]
    public async Task Queued_and_rejected_questions_use_the_new_configuration_after_switching()
    {
        var old = MockConfig();
        var next = new AiRequestConfiguration { BaseUrl = old.BaseUrl, Model = "new", ApiKey = "new-key" };
        var current = old;
        var models = new List<string>();
        var handler = new StubHandler(request =>
        {
            string body = request.Content!.ReadAsStringAsync().Result;
            bool isNew = body.Contains("\"model\":\"new\"");
            models.Add(isNew ? "new" : "old");
            current = next;
            return new HttpResponseMessage(isNew ? HttpStatusCode.OK : HttpStatusCode.Unauthorized) { Content = new StringContent(ValidResponse) };
        });
        using var client = new HttpClient(handler);
        await using var queue = new AiTaskQueue(new AiService(client)) { Concurrency = 1 };
        await Task.WhenAll(Enumerable.Range(0, 3).Select(i =>
            queue.EnqueueAsync(new Question { Title = $"题 {i}" }, () => current, CancellationToken.None)));
        Assert.Equal(["old", "new", "new", "new"], models);
    }

    // 模拟一批补答，返回每题的结果类型。
    private static async Task<int> RunBatchAsync(AiTaskQueue queue, AiBatch batch, int count)
    {
        int succeeded = 0;
        await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
        {
            try
            {
                await batch.RunAsync(async token => await queue.EnqueueAsync(
                    new Question { Title = $"题 {i}" }, () => MockConfig(), token), CancellationToken.None);
                Interlocked.Increment(ref succeeded);
            }
            catch (Exception error) when (error is AiHttpException or OperationCanceledException or AiResponseException) { }
        }));
        return succeeded;
    }

    private static HttpResponseMessage Failure(int status, string body = "")
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    [Theory]
    [InlineData(400, "", 1)]
    [InlineData(401, "", 1)]
    [InlineData(429, "insufficient_quota", 1)]
    [InlineData(429, "", 2)]
    [InlineData(502, "", 2)]
    public async Task First_question_failure_stops_all_49_questions(int status, string body, int expectedCalls)
    {
        int calls = 0;
        using var client = new HttpClient(new StubHandler(_ => { Interlocked.Increment(ref calls); return Failure(status, body); }));
        await using var queue = new AiTaskQueue(new AiService(client)) { Concurrency = 10 };
        var batch = new AiBatch();
        Assert.Equal(0, await RunBatchAsync(queue, batch, 49));
        Assert.Equal(expectedCalls, calls);
        Assert.NotNull(batch.StopReason);
        Assert.True(batch.TryAnnounceStop());
        Assert.False(batch.TryAnnounceStop());
    }

    [Fact]
    public async Task Concurrency_opens_only_after_the_first_success()
    {
        var release = new TaskCompletionSource();
        var started = new SemaphoreSlim(0);
        using var client = new HttpClient(new GateHandler(started, release.Task));
        await using var queue = new AiTaskQueue(new AiService(client)) { Concurrency = 5 };
        var batch = new AiBatch();
        var work = RunBatchAsync(queue, batch, 12);
        Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await started.WaitAsync(100));
        release.SetResult();
        Assert.Equal(12, await work);
        Assert.True(batch.Verified);

        var delayed = new DelayedHandler();
        using var delayedClient = new HttpClient(delayed);
        await using var delayedQueue = new AiTaskQueue(new AiService(delayedClient)) { Concurrency = 5 };
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => batch.RunAsync(async token => await delayedQueue.EnqueueAsync(
            new Question { Title = $"题 {i}" }, () => MockConfig(), token), CancellationToken.None)));
        Assert.Equal(5, delayed.MaximumConcurrency);
    }

    [Fact]
    public async Task Verified_batch_stops_after_three_consecutive_service_failures()
    {
        int calls = 0;
        using var client = new HttpClient(new StubHandler(_ => Interlocked.Increment(ref calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidResponse) } : Failure(502)));
        await using var queue = new AiTaskQueue(new AiService(client)) { Concurrency = 1 };
        var batch = new AiBatch();
        Assert.Equal(1, await RunBatchAsync(queue, batch, 49));
        Assert.Equal(1 + AiBatch.FailureLimit * 2, calls);
    }

    [Fact]
    public async Task Reused_answers_do_not_count_as_a_successful_request()
    {
        var batch = new AiBatch();
        Assert.Null(await batch.RunAsync(_ => Task.FromResult<AiResult?>(null), CancellationToken.None));
        Assert.False(batch.Verified);
    }

    [Theory]
    [InlineData("计算含碳量为0.45%的铁碳合金的组织组成物", true)]
    [InlineData("简述位错的类型", false)]
    public async Task Iron_carbon_questions_use_the_shared_phase_diagram_values(string title, bool expected)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidResponse) });
        using var client = new HttpClient(handler);
        await new AiService(client).InferAsync(new Question { Title = title }, MockConfig(), CancellationToken.None);
        string prompt = handler.LastBody!.Value.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Equal(expected, prompt.Contains("共晶 1148℃") && prompt.Contains("包晶 1495℃"));
    }

    [Fact]
    public async Task Failed_request_is_retried_once_and_can_recover()
    {
        int calls = 0;
        using var client = new HttpClient(new StubHandler(_ => ++calls == 1 ? Failure(502)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidResponse) }));
        var result = await new AiService(client).InferAsync(new Question { Title = "题" }, MockConfig(), CancellationToken.None);
        Assert.Equal("参考作答", result.Answer);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Connection_test_and_answers_adapt_to_models_with_fixed_parameters()
    {
        var bodies = new List<JsonElement>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.Clone();
            bodies.Add(body);
            foreach (string name in new[] { "max_tokens", "temperature" })
                if (body.TryGetProperty(name, out _))
                    return Failure(400, $"{{\"error\":{{\"message\":\"Unsupported parameter: '{name}'\"}}}}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidResponse) };
        }));
        var service = new AiService(client);
        Assert.True((await service.TestConnectionAsync(MockConfig())).Success);
        Assert.Equal(2, bodies.Count);
        await service.InferAsync(new Question { Title = "题" }, MockConfig(), CancellationToken.None);
        Assert.Equal(3, bodies.Count);
        Assert.All(bodies, body => Assert.False(body.TryGetProperty("max_tokens", out _)));
    }

    [Fact]
    public async Task Long_retry_after_fails_without_waiting()
    {
        int calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return response;
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<AiHttpException>(() =>
            new AiService(client).InferAsync(new Question { Title = "题" }, MockConfig(), CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Raising_concurrency_releases_waiting_questions()
    {
        var release = new TaskCompletionSource();
        var started = new SemaphoreSlim(0);
        using var client = new HttpClient(new GateHandler(started, release.Task));
        await using var queue = new AiTaskQueue(new AiService(client)) { Concurrency = 1 };
        var work = Task.WhenAll(Enumerable.Range(0, 2).Select(i =>
            queue.EnqueueAsync(new Question { Title = $"题 {i}" }, () => MockConfig(), CancellationToken.None)));
        Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await started.WaitAsync(100));
        queue.Concurrency = 2;
        Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(5)));
        release.SetResult();
        await work;
    }

    private sealed class GateHandler(SemaphoreSlim started, Task release) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            started.Release();
            await release.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ValidResponse) };
        }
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
