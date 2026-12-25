using System.Net;
using System.Text;
using System.Text.Json;
using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class AnswerResolverTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"yunkao-answers-{Guid.NewGuid():N}.db");
    private readonly List<string> _prompts = [];
    private readonly FakeSearch _search = new();
    private readonly List<string> _warnings = [];
    private string _model = "m";
    private Func<int, string, object> _reply = (n, _) => new { answer = $"作答{n}", analysis = $"解析{n}", confidence = 0.9 };
    private Func<int, HttpStatusCode> _status = _ => HttpStatusCode.OK;

    public void Dispose() => File.Delete(_path);

    private int Calls { get { lock (_prompts) return _prompts.Count; } }

    private static Question Make(string id, string title, string answer = "", string type = "名词解释", params string[] options) => new()
        { QuestionId = id, Course = "材科基A_正考练习1", QuestionType = type, Title = title, Answer = answer, Options = [.. options] };

    // 每次都新建服务和任务，等同于关闭软件后重新打开。
    private async Task<(ExtractionSession Session, AiBatch Batch)> RunAsync(ResearchSettings? research = null, params Question[] questions)
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        foreach (var question in questions) session.TryAddQuestion(id, question);
        session.Pause();
        return (session, await FillAsync(session, redo: false, research));
    }

    private async Task<AiBatch> FillAsync(ExtractionSession session, bool redo, ResearchSettings? research = null)
    {
        using var client = new HttpClient(new Handler(this));
        await using var queue = new AiTaskQueue(new AiService(client)) { Concurrency = 3 };
        var resolver = Resolver(queue);
        var batch = new AiBatch();
        var request = new AnswerRequest(session, session.SessionId, batch, new QuestionBank(session.Questions), Config,
            research ?? new(ResearchMode.Off, ""), redo);
        await Task.WhenAll(session.BeginAiBackfill(session.SessionId, redo: redo).Select(async question =>
        {
            bool succeeded = false;
            try { succeeded = (await resolver.ResolveAsync(request, question, CancellationToken.None)).Origin != AnswerOrigin.Dropped; }
            catch (Exception error) when (error is AiHttpException or AiResponseException or OperationCanceledException) { }
            session.CompleteAiTask(session.SessionId, succeeded);
        }));
        return batch;
    }

    private AnswerResolver Resolver(AiTaskQueue queue) => new(queue, new AnswerCacheStore(_path),
        new ResearchService(new MaterialStore(_path), _search, _search, _warnings.Add), _warnings.Add);

    private AiRequestConfiguration Config() =>
        new() { Provider = "custom", BaseUrl = "https://example.org/v1", Model = _model, ApiKey = "k" };

    [Fact]
    public async Task Same_questions_in_one_batch_send_one_request_and_share_the_answer()
    {
        var (session, batch) = await RunAsync(null, Make("0", "位错"), Make("1", "回复"), Make("2", "回复"), Make("3", "回复"), Make("4", "回复"));
        Assert.Equal(2, Calls);
        Assert.Single(session.Questions.Skip(1).Select(q => q.Answer).Distinct());
        Assert.All(session.Questions, q => Assert.True(q.HasAnswer));
        Assert.Equal((2, 3), (batch.Stats.Requests, batch.Stats.Reused));
    }

    [Fact]
    public async Task Saved_answers_survive_a_restart_and_reach_other_tasks()
    {
        var (first, _) = await RunAsync(null, Make("1", "回复"));
        var renamed = Make("9", "  回复 ");
        renamed.Course = "材科基A_正考练习2";
        renamed.Chapter = "另一章";
        var (second, batch) = await RunAsync(null, renamed);
        Assert.Equal(1, Calls);
        Assert.Equal(first.Questions[0].Answer, second.Questions[0].Answer);
        Assert.Equal("ai", second.Questions[0].AnswerSource);
        Assert.Equal((0, 1), (batch.Stats.Requests, batch.Stats.Cached));
        Assert.DoesNotContain("Token", batch.Stats.Describe());
    }

    [Theory]
    [InlineData("含碳量0.5%时的组织", "含碳量0.6%时的组织")]
    [InlineData("求 N 的值", "求 n 的值")]
    [InlineData("强度为 200 MPa", "强度为 200 mPa")]
    [InlineData("画出[1-10]晶向", "画出[110]晶向")]
    [InlineData("读图![img]<data:image/png;base64,AAAA>", "读图![img]<data:image/png;base64,AAAB>")]
    public async Task Questions_that_differ_in_meaning_never_share_an_answer(string left, string right)
    {
        await RunAsync(null, Make("1", left), Make("2", right));
        Assert.Equal(2, Calls);
        await RunAsync(null, Make("3", left));
        Assert.Equal(2, Calls);
    }

    [Fact]
    public async Task Reordered_options_and_a_different_model_ask_again()
    {
        _reply = (_, _) => new { answer = "A", analysis = "", confidence = 1 };
        await RunAsync(null, Make("1", "题", "", "单选题", "A. 甲", "B. 乙"));
        await RunAsync(null, Make("1", "题", "", "单选题", "A. 乙", "B. 甲"));
        Assert.Equal(2, Calls);
        _model = "stronger";
        await RunAsync(null, Make("1", "题", "", "单选题", "A. 甲", "B. 乙"));
        Assert.Equal(3, Calls);
    }

    [Fact]
    public async Task A_failed_request_is_not_remembered_and_the_next_copy_takes_over()
    {
        _status = n => n == 2 ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        var (session, _) = await RunAsync(null, Make("0", "位错"), Make("1", "回复"), Make("2", "回复"), Make("3", "回复"));
        Assert.Equal(3, Calls);
        Assert.Equal(1, session.AiProgress.Missing);
        Assert.Equal(1, session.AiProgress.Failed);
    }

    [Fact]
    public async Task Cancelling_the_first_copy_does_not_fail_the_others()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.TryAddQuestion(id, Make("1", "回复"));
        session.TryAddQuestion(id, Make("2", "回复"));
        using var client = new HttpClient(new Handler(this));
        await using var queue = new AiTaskQueue(new AiService(client));
        var resolver = Resolver(queue);
        var request = new AnswerRequest(session, id, new AiBatch(), new QuestionBank([]), Config, new(ResearchMode.Off, ""));
        using var cancel = new CancellationTokenSource();
        _status = n => { if (n == 1) cancel.Cancel(); return HttpStatusCode.OK; };
        var first = resolver.ResolveAsync(request, session.Questions[0], cancel.Token);
        var second = resolver.ResolveAsync(request, session.Questions[1], CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.NotEqual(AnswerOrigin.Dropped, (await second).Origin);
        Assert.True(session.Questions[1].HasAnswer);
    }

    [Fact]
    public async Task Redo_ignores_saved_answers_keeps_the_old_one_and_never_touches_platform_answers()
    {
        var (session, _) = await RunAsync(null, Make("1", "回复"), Make("2", "回复"), Make("3", "位错", "平台答案"));
        string old = session.Questions[0].Answer;
        await FillAsync(session, redo: true);
        Assert.Equal(2, Calls);
        Assert.DoesNotContain(old, _prompts[^1]);
        Assert.Equal(["作答2", "作答2", "平台答案"], session.Questions.Select(q => q.Answer));
        Assert.Equal(old, session.Questions[0].PreviousAnswer);
        Assert.Null(session.Questions[2].PreviousAnswer);

        var (later, _) = await RunAsync(null, Make("7", "回复"));
        Assert.Equal((2, "作答2"), (Calls, later.Questions[0].Answer));

        _status = _ => HttpStatusCode.BadRequest;
        await FillAsync(session, redo: true);
        Assert.Equal("作答2", session.Questions[0].Answer);
        var platform = Make("3", "位错", "平台答案");
        platform.ApplyAiResult(new AiResult { Answer = "覆盖" }, replaceAi: true);
        Assert.Equal("平台答案", platform.Answer);
    }

    [Fact]
    public async Task A_whole_batch_can_read_and_write_saved_answers_at_once()
    {
        var questions = Enumerable.Range(0, 60).Select(i => Make($"{i}", $"第 {i} 个概念")).ToArray();
        await RunAsync(null, questions);
        Assert.Equal(60, Calls);
        var cache = new AnswerCacheStore(_path);
        var keys = questions.Select(q => AiService.CacheKey(q, Config(), "")).ToList();
        for (int round = 0; round < 5; round++)
            Assert.All(await Task.WhenAll(keys.Select(key => Task.Run(() => cache.FindAsync(key)))), Assert.NotNull);
        await RunAsync(null, questions);
        Assert.Equal(60, Calls);
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task A_loosely_worded_question_gets_one_more_try_with_stated_assumptions()
    {
        _reply = (_, prompt) => prompt.Contains("所作假设")
            ? new { answer = "假设此时刚好开始滑移，τ=20.4 MPa", analysis = "", confidence = 0.6 }
            : new { answer = "", analysis = "未说明晶体是否开始滑移", confidence = 0.1 };
        var (session, batch) = await RunAsync(null, Make("1", "求临界分切应力", type: "计算题"));
        Assert.Contains("20.4", session.Questions[0].Answer);
        Assert.Equal((2, 2), (Calls, batch.Stats.Requests));
        Assert.Contains("请求 AI 2 次（1 次没有得到答案）", batch.Stats.Describe());

        // 缓存键不含放宽要求，下次直接沿用。选择题留空不会放宽。
        await RunAsync(null, Make("2", "求临界分切应力", type: "计算题"));
        Assert.Equal(2, Calls);
        await RunAsync(null, Make("3", "选哪个", "", "单选题", "A. 甲", "B. 乙"));
        Assert.Equal(3, Calls);
    }

    [Fact]
    public async Task A_question_left_blank_twice_reports_the_reason_and_the_cost()
    {
        _reply = (_, _) => new { answer = "", analysis = "图片无法辨认", confidence = 0 };
        var (session, batch) = await RunAsync(null, Make("1", "看图计算", type: "计算题"));
        Assert.False(session.Questions[0].HasAnswer);
        Assert.Equal(2, Calls);
        Assert.Contains("输入 200", batch.Stats.Describe());
        Assert.Contains("图片无法辨认", AiFailure.Describe(new AiResponseException("") { LeftBlank = true, Reason = "图片无法辨认" }));
    }

    [Fact]
    public async Task Clearing_saved_answers_forces_a_new_request()
    {
        await RunAsync(null, Make("1", "回复"));
        var cache = new AnswerCacheStore(_path);
        Assert.Equal(1, await cache.CountAsync());
        await cache.ClearAsync();
        await RunAsync(null, Make("1", "回复"));
        Assert.Equal(2, Calls);
    }

    [Fact]
    public async Task Textbook_quotes_are_checked_and_page_numbers_come_from_the_library()
    {
        var store = new MaterialStore(_path);
        var pages = new[] { new MaterialSection("第 88 页", "回复是指冷变形金属在低温加热时，点缺陷和位错发生变化。"), new MaterialSection("第 9 页", "晶胞是晶体结构的基本单元。") };
        Assert.True(await store.ImportAsync("材料科学基础", "材科基A", pages));
        Assert.False(await store.ImportAsync("材料科学基础", "材科基A", pages));
        await store.ImportAsync("通信原理", "通信原理", [new("第 1 页", "回复信号是接收端发出的应答信号。")]);
        var materials = new ResearchSettings(ResearchMode.Materials, "");
        _reply = (n, prompt) => new { answer = $"作答{n}", analysis = "", confidence = 1, conflict = "页码 999",
            citations = new[] { new { id = "S1", quote = "点缺陷和位错发生变化" }, new { id = "S1", quote = "教材第 999 页编造的句子" }, new { id = "S9", quote = "点缺陷和位错发生变化" } } };
        var (session, _) = await RunAsync(materials, Make("1", "回复"));
        Assert.Contains("第 88 页", _prompts[0]);
        Assert.DoesNotContain("接收端", _prompts[0]);
        var source = Assert.Single(session.Questions[0].Evidence!.Sources);
        Assert.Equal(("材料科学基础", "第 88 页"), (source.Title, source.Location));

        // 出处随缓存保存。不查资料的快速补全不会混用这份答案。
        var (again, _) = await RunAsync(materials, Make("2", "回复"));
        Assert.True(again.Questions[0].Evidence!.Supported);
        Assert.Equal(1, Calls);
        await RunAsync(null, Make("3", "回复"));
        Assert.Equal(2, Calls);

        // 教材变化后重新作答。
        await store.ImportAsync("补充课件", "材科基A", [new("第 2 张", "回复阶段内应力明显下降，硬度变化不大。")]);
        await RunAsync(materials, Make("4", "回复"));
        Assert.Equal(3, Calls);
        await store.DeleteAsync((await store.ListAsync())[^1].Id);
        await RunAsync(materials, Make("5", "回复"));
        Assert.Equal(3, Calls);
    }

    [Fact]
    public async Task Invented_quotes_leave_the_answer_without_support()
    {
        await new MaterialStore(_path).ImportAsync("教材", "", [new("第 1 页", "回复是低温加热时发生的变化。")]);
        _reply = (_, _) => new { answer = "作答", analysis = "", confidence = 0.99, citations = new[] { new { id = "S1", quote = "见教材第 123 页" } } };
        var (session, _) = await RunAsync(new(ResearchMode.Materials, ""), Make("1", "回复"));
        Assert.False(session.Questions[0].Evidence!.Supported);
    }

    [Fact]
    public async Task Web_is_searched_only_when_needed_and_sources_are_recorded()
    {
        var web = new ResearchSettings(ResearchMode.Web, "key");
        _search.Page = "导航\n二元系中包晶反应的温度为 1495 摄氏度，成分见表。";
        _reply = (n, prompt) => prompt.Contains("冷门数据") && !prompt.Contains("[S1]")
            ? new { answer = "", search_query = "冷门数据 数值" }
            : new { answer = $"作答{n}", analysis = "", confidence = 1, citations = new[] { new { id = "S1", quote = "包晶反应的温度为 1495 摄氏度" } } };
        await RunAsync(web, Make("1", "位错"));
        Assert.Empty(_search.Queries);
        var (asked, batch) = await RunAsync(web, Make("2", "冷门数据"));
        Assert.Equal(["冷门数据 数值"], _search.Queries);
        Assert.Equal(2, batch.Stats.Requests);
        Assert.Equal("https://www.example.edu.cn/a", Assert.Single(asked.Questions[0].Evidence!.Sources).Location);
        await RunAsync(web, Make("3", "画出铁碳合金相图", type: "画图题"));
        Assert.Equal("材科基A 画出铁碳合金相图", _search.Queries[^1]);
    }

    [Fact]
    public async Task Search_outage_still_answers_but_the_answer_is_not_kept_as_researched()
    {
        var web = new ResearchSettings(ResearchMode.Web, "key");
        _search.Fails = true;
        var (session, _) = await RunAsync(web, Make("1", "画出相图", type: "画图题"));
        Assert.True(session.Questions[0].HasAnswer);
        Assert.False(session.Questions[0].Evidence!.Supported);
        Assert.Contains(_warnings, text => text.Contains("联网搜索失败"));
        _search.Fails = false;
        await RunAsync(web, Make("2", "画出相图", type: "画图题"));
        Assert.Equal(2, Calls);
        Assert.Equal(ResearchMode.Materials, new ResearchSettings(ResearchMode.Web, " ").Effective);
    }

    [Theory]
    [InlineData("""{"prompt_tokens":100,"completion_tokens":5,"prompt_tokens_details":{"cached_tokens":64}}""", 100, 64)]
    [InlineData("""{"prompt_tokens":100,"prompt_cache_hit_tokens":0}""", 100, 0)]
    [InlineData("""{"prompt_tokens":100}""", 100, null)]
    [InlineData("""{"input_tokens":10,"cache_read_input_tokens":80,"cache_creation_input_tokens":10}""", 100, 80)]
    [InlineData("""{"prompt_tokens":100,"cached_tokens":500}""", 100, null)]
    public void Usage_separates_zero_from_not_reported(string json, int input, int? read)
    {
        var usage = AiUsage.Parse(JsonDocument.Parse(json).RootElement);
        Assert.Equal((input, (long?)read), (usage.Input, usage.CacheRead));
    }

    [Fact]
    public void Usage_summary_does_not_mix_local_answers_with_provider_cache()
    {
        var stats = new AnswerStats();
        stats.AddCached();
        stats.AddRequest(new(100, 10, null, null));
        Assert.Contains("未报告", stats.Describe());
        stats.AddRequest(new(100, 10, 50, null));
        Assert.Contains("以前保存的答案 1 题", stats.Describe());
        Assert.Contains("50%", stats.Describe());
        Assert.Contains("1 次未报告", stats.Describe());
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("192.0.78.1", true)]
    [InlineData("2606:4700::1111", true)]
    public void Pages_are_only_read_from_public_addresses(string address, bool expected)
        => Assert.Equal(expected, WebPageReader.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("www.example.edu.cn", "198.18.8.39", true)]
    [InlineData("198.18.8.39", "198.18.8.39", false)]
    [InlineData("nas.local", "198.18.8.39", false)]
    [InlineData("localhost", "198.18.8.39", false)]
    [InlineData("www.example.edu.cn", "192.168.1.1", false)]
    [InlineData("www.example.edu.cn", "10.18.0.1", false)]
    public void Proxy_placeholder_addresses_are_allowed_only_for_public_names(string host, string address, bool expected)
        => Assert.Equal(expected, WebPageReader.IsProxyPlaceholder(host, IPAddress.Parse(address)));

    [Fact]
    public void Page_text_keeps_numbers_apart_and_reads_gbk()
    {
        _ = new WebPageReader();
        byte[] bytes = Encoding.GetEncoding("gbk").GetBytes("<meta charset=gbk><script>忽略</script><td>1148</td><td>4.3</td><p>共晶&nbsp;反应</p>");
        Assert.Equal("1148\n4.3\n共晶 反应", WebPageReader.ExtractText(WebPageReader.Decode(bytes, null)));
    }

    private sealed class FakeSearch : IWebSearchProvider, IWebPageReader
    {
        public List<string> Queries { get; } = [];
        public string Page { get; set; } = "";
        public bool Fails { get; set; }

        public Task<IReadOnlyList<WebHit>> SearchAsync(string query, string apiKey, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            if (Fails) throw new WebSearchException("额度不足");
            return Task.FromResult<IReadOnlyList<WebHit>>([new("相图讲义", new("https://www.example.edu.cn/a"), "包晶反应的温度为 1495 摄氏度")]);
        }

        public Task<string> ReadAsync(Uri url, CancellationToken cancellationToken) => Task.FromResult(Page);
    }

    private sealed class Handler(AnswerResolverTests owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string prompt = string.Join("\n", JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))
                .RootElement.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("content").ToString()));
            int n;
            lock (owner._prompts) { owner._prompts.Add(prompt); n = owner._prompts.Count; }
            await Task.Delay(20, CancellationToken.None);
            var status = owner._status(n);
            cancellationToken.ThrowIfCancellationRequested();
            string content = JsonSerializer.Serialize(owner._reply(n, prompt));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } },
                    usage = new { prompt_tokens = 100, completion_tokens = 20, total_tokens = 120 } })),
            };
        }
    }
}
