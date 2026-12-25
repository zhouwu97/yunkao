using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using YunKao.Core.Updates;

namespace YunKao.Tests;

public sealed class VersionComparerTests
{
    [Theory]
    [InlineData("2.2.1", "2.2.0", 1)]
    [InlineData("v2.2.0", "2.2.0", 0)]
    [InlineData("V2.10.0", "2.9.9", 1)]
    [InlineData("2.2", "2.2.0", 0)]
    [InlineData("2.2.0", "2.2.0-beta.3", 1)]
    [InlineData("2.2.0-beta.3", "2.2.0-beta.10", -1)]
    [InlineData("2.2.0-beta.3", "2.2.0-rc.1", -1)]
    [InlineData("2.2.0-beta", "2.2.0-beta.1", -1)]
    [InlineData("2.2.0+build.7", "2.2.0", 0)]
    [InlineData("3.0.0", "2.99.99", 1)]
    public void ComparesSemanticVersions(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(VersionComparer.Compare(a, b)));
        Assert.Equal(-expected, Math.Sign(VersionComparer.Compare(b, a)));
    }

    [Theory]
    [InlineData("v2.2.0", true)]
    [InlineData("2.2.0", true)]
    [InlineData("v2.2.0-beta.3", false)]
    [InlineData("adapter-v1", false)]
    [InlineData("v2.2", false)]
    public void RecognisesStableTags(string tag, bool stable) => Assert.Equal(stable, VersionComparer.IsStableTag(tag));
}

public sealed class ReleaseParserTests
{
    private const string GitHubJson = """
    [
      {"tag_name":"v2.3.0-beta.1","prerelease":true,"draft":false,"html_url":"https://github.com/zhouwu97/yunkao/releases/tag/v2.3.0-beta.1","body":"beta","assets":[]},
      {"tag_name":"v2.2.1","prerelease":false,"draft":false,"html_url":"https://github.com/zhouwu97/yunkao/releases/tag/v2.2.1","published_at":"2026-12-01T08:00:00Z","body":"## 更新内容\n- 修复 **导出**\n\n**Full Changelog**: x",
       "assets":[
         {"name":"yunkao-desktop-v2.2.1-windows-x64.zip","size":152000000,"browser_download_url":"https://github.com/zhouwu97/yunkao/releases/download/v2.2.1/yunkao-desktop-v2.2.1-windows-x64.zip"},
         {"name":"SHA256SUMS.txt","size":100,"browser_download_url":"https://github.com/zhouwu97/yunkao/releases/download/v2.2.1/SHA256SUMS.txt"}
       ]},
      {"tag_name":"v2.2.0","prerelease":false,"draft":false,"html_url":"https://github.com/zhouwu97/yunkao/releases/tag/v2.2.0","assets":[]},
      {"tag_name":"v9.9.9","prerelease":false,"draft":true,"assets":[]}
    ]
    """;

    private const string GiteeJson = """
    [
      {"tag_name":"v2.2.1","prerelease":false,"created_at":"2026-12-01T16:00:00+08:00","body":"更新","assets":[
        {"name":"SHA256SUMS.txt","browser_download_url":"https://gitee.com/chunhezi/yunkao/releases/download/v2.2.1/SHA256SUMS.txt"},
        {"name":"yunkao-desktop-v2.2.1-windows-x64.zip.part02","browser_download_url":"https://gitee.com/chunhezi/yunkao/releases/download/v2.2.1/yunkao-desktop-v2.2.1-windows-x64.zip.part02"},
        {"name":"yunkao-desktop-v2.2.1-windows-x64.zip.part01","browser_download_url":"https://gitee.com/chunhezi/yunkao/releases/download/v2.2.1/yunkao-desktop-v2.2.1-windows-x64.zip.part01"},
        {"name":null,"browser_download_url":"https://gitee.com/chunhezi/yunkao/archive/refs/tags/v2.2.1.zip"}
      ]}
    ]
    """;

    [Fact]
    public void PicksHighestStableGitHubReleaseWithZip()
    {
        ReleaseInfo release = Assert.IsType<ReleaseInfo>(ReleaseParser.ParseGitHub(GitHubJson));
        Assert.Equal("2.2.1", release.Version);
        Assert.Equal("GitHub", release.Source);
        Assert.Equal("yunkao-desktop-v2.2.1-windows-x64.zip", release.PackageFileName);
        Assert.Single(release.DownloadAssets);
        Assert.False(release.IsSplit);
        Assert.Equal(152000000, release.TotalSize);
        Assert.True(release.CanAutoUpdate);
        Assert.EndsWith("SHA256SUMS.txt", release.ChecksumUrl);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero), release.PublishedAt);
    }

    [Fact]
    public void OrdersGiteeSplitPartsAndBuildsPageUrl()
    {
        ReleaseInfo release = Assert.IsType<ReleaseInfo>(ReleaseParser.ParseGitee(GiteeJson, "chunhezi/yunkao"));
        Assert.Equal("Gitee", release.Source);
        Assert.Equal("https://gitee.com/chunhezi/yunkao/releases/tag/v2.2.1", release.ReleasePageUrl);
        Assert.True(release.IsSplit);
        Assert.Null(release.TotalSize);
        Assert.Equal("yunkao-desktop-v2.2.1-windows-x64.zip", release.PackageFileName);
        Assert.Equal(
            ["yunkao-desktop-v2.2.1-windows-x64.zip.part01", "yunkao-desktop-v2.2.1-windows-x64.zip.part02"],
            release.DownloadAssets.Select(asset => asset.Name));
        Assert.True(release.CanAutoUpdate);
    }

    [Fact]
    public void RejectsGapsInSplitParts()
    {
        string json = """
        [{"tag_name":"v2.2.1","assets":[
          {"name":"SHA256SUMS.txt","browser_download_url":"https://gitee.com/a/SHA256SUMS.txt"},
          {"name":"yunkao-desktop-v2.2.1-windows-x64.zip.part01","browser_download_url":"https://gitee.com/a/p1"},
          {"name":"yunkao-desktop-v2.2.1-windows-x64.zip.part03","browser_download_url":"https://gitee.com/a/p3"}
        ]}]
        """;
        ReleaseInfo release = Assert.IsType<ReleaseInfo>(ReleaseParser.ParseGitee(json, "a/b"));
        Assert.Empty(release.DownloadAssets);
        Assert.False(release.CanAutoUpdate);
    }

    [Fact]
    public void ReleaseWithoutChecksumCannotAutoUpdate()
    {
        string json = """
        [{"tag_name":"v2.2.1","html_url":"https://github.com/x","assets":[
          {"name":"yunkao-desktop-v2.2.1-windows-x64.zip","browser_download_url":"https://github.com/a/z.zip"}
        ]}]
        """;
        ReleaseInfo release = Assert.IsType<ReleaseInfo>(ReleaseParser.ParseGitHub(json));
        Assert.False(release.CanAutoUpdate);
    }

    [Fact]
    public void FallsBackToLegacyShaFile()
    {
        string json = """
        [{"tag_name":"v2.2.1","html_url":"https://github.com/x","assets":[
          {"name":"yunkao-desktop-v2.2.1-windows-x64.zip","browser_download_url":"https://github.com/a/z.zip"},
          {"name":"yunkao-desktop-v2.2.1-windows-x64.zip.sha256","browser_download_url":"https://github.com/a/z.zip.sha256"}
        ]}]
        """;
        ReleaseInfo release = Assert.IsType<ReleaseInfo>(ReleaseParser.ParseGitHub(json));
        Assert.Equal("https://github.com/a/z.zip.sha256", release.ChecksumUrl);
    }

    [Fact]
    public void ReturnsNullWhenNoStableRelease()
    {
        Assert.Null(ReleaseParser.ParseGitHub("""[{"tag_name":"v2.3.0-beta.1","prerelease":true}]"""));
        Assert.Null(ReleaseParser.ParseGitee("[]", "a/b"));
    }

    [Fact]
    public void ParsesChecksumLines()
    {
        string hash = new('A', 64);
        string other = new('b', 64);
        string sums = $"\uFEFF{other}  yunkao-desktop-v2.2.1-windows-x64.zip.part01\r\n{hash} *yunkao-desktop-v2.2.1-windows-x64.zip\n";
        Assert.Equal(hash.ToLowerInvariant(), ReleaseParser.ChecksumFor(sums, "yunkao-desktop-v2.2.1-windows-x64.zip"));
        Assert.Null(ReleaseParser.ChecksumFor(sums, "missing.zip"));
        Assert.Equal(other, ReleaseParser.ChecksumFor(other + "\n", "anything.zip"));
    }

    [Fact]
    public void FormatsReleaseNotesAsPlainText()
    {
        string text = ReleaseParser.FormatReleaseNotes("## 更新内容\r\n\r\n\r\n- 修复 **导出** [详情](https://x)\n* `PDF` 提速\n\n**Full Changelog**: https://x");
        Assert.Equal("更新内容\n\n• 修复 导出 详情\n• PDF 提速", text);
    }
}

public sealed class ReleaseNotesTests
{
    [Fact]
    public void KeepsOnlyWhatTheUpdateDialogShows()
    {
        ReleaseNotes notes = ReleaseNotes.Parse("""
            # 融智云考桌面版 v2.4.0｜更新弹窗

            **旧题库请重新提取。** 说明

            ## 修复

            - 修复 **导出** [详情](https://x)
            ![图](https://x/a.png)

            ## 下载与升级

            - 不应显示
            """);
        Assert.Equal("更新弹窗", notes.Headline);
        Assert.Equal(
            [
                new(ReleaseNoteKind.Paragraph, "**旧题库请重新提取。** 说明"),
                new(ReleaseNoteKind.Heading, "修复"),
                new(ReleaseNoteKind.Bullet, "修复 **导出** 详情"),
            ],
            notes.Lines);
    }

    [Fact]
    public void ToleratesNotesOutsideTheStandard()
    {
        Assert.Empty(ReleaseNotes.Parse(null).Lines);
        ReleaseNotes notes = ReleaseNotes.Parse("只有一句话");
        Assert.Equal("", notes.Headline);
        Assert.Equal([new(ReleaseNoteKind.Paragraph, "只有一句话")], notes.Lines);
    }
}

public sealed class UpdateCheckStateStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ThrottlesAfterSuccessAndRetriesSoonerAfterFailure()
    {
        var state = new UpdateCheckState();
        Assert.True(UpdateCheckStateStore.IsAutoCheckDue(state, Now));

        UpdateCheckStateStore.RecordSuccess(state, Now, null);
        Assert.False(UpdateCheckStateStore.IsAutoCheckDue(state, Now.AddHours(23)));
        Assert.True(UpdateCheckStateStore.IsAutoCheckDue(state, Now.AddHours(24)));

        UpdateCheckStateStore.RecordFailure(state, Now);
        Assert.False(UpdateCheckStateStore.IsAutoCheckDue(state, Now.AddHours(5)));
        Assert.True(UpdateCheckStateStore.IsAutoCheckDue(state, Now.AddHours(6)));
        Assert.True(UpdateCheckStateStore.IsAutoCheckDue(state, Now.AddHours(-1)));
    }

    [Fact]
    public void SkipsChosenVersionAndStaysQuietAfterUpgrade()
    {
        var state = new UpdateCheckState();
        var release = new ReleaseInfo { Version = "2.2.1" };

        Assert.True(UpdateCheckStateStore.NoteRunningVersion(state, "2.2.0", Now));
        Assert.Null(state.NotBeforeUtc); // 首次运行不算升级
        Assert.True(UpdateCheckStateStore.ShouldPrompt(state, release, "2.2.0", Now));
        UpdateCheckStateStore.Snooze(state, Now);
        Assert.False(UpdateCheckStateStore.ShouldPrompt(state, release, "2.2.0", Now.AddHours(23)));
        Assert.True(UpdateCheckStateStore.ShouldPrompt(state, release, "2.2.0", Now.AddHours(24)));
        state.NotBeforeUtc = null;
        state.SkippedVersion = "2.2.1";
        Assert.True(UpdateCheckStateStore.ShouldPrompt(state, new ReleaseInfo { Version = "2.2.2" }, "2.2.0", Now));
        Assert.False(UpdateCheckStateStore.ShouldPrompt(state, release, "2.2.0", Now));
        Assert.False(UpdateCheckStateStore.ShouldPrompt(state, new ReleaseInfo { Version = "2.2.0" }, "2.2.0", Now));

        state.CachedRelease = release;
        Assert.True(UpdateCheckStateStore.NoteRunningVersion(state, "2.2.1", Now));
        Assert.Null(state.CachedRelease);
        Assert.False(UpdateCheckStateStore.NoteRunningVersion(state, "2.2.1", Now));
        var next = new ReleaseInfo { Version = "2.2.2" };
        Assert.False(UpdateCheckStateStore.ShouldPrompt(state, next, "2.2.1", Now.AddHours(23)));
        Assert.True(UpdateCheckStateStore.ShouldPrompt(state, next, "2.2.1", Now.AddHours(24)));
    }

    [Fact]
    public void PersistsStateAndToleratesCorruptFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "yunkao-update-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new UpdateCheckStateStore(Path.Combine(directory, "update-check.json"));
            var state = new UpdateCheckState
            {
                SkippedVersion = "2.2.1",
                CachedRelease = new ReleaseInfo
                {
                    Version = "2.2.1",
                    Source = "Gitee",
                    PackageFileName = "p.zip",
                    ChecksumUrl = "https://x/SHA256SUMS.txt",
                    DownloadAssets = [new ReleaseAsset("p.zip.part01", "https://x/1", null)],
                },
            };
            UpdateCheckStateStore.RecordSuccess(state, Now, state.CachedRelease);
            store.Save(state);

            UpdateCheckState loaded = store.Load();
            Assert.Equal("2.2.1", loaded.SkippedVersion);
            Assert.Equal(Now, loaded.LastSuccessUtc);
            Assert.True(loaded.CachedRelease?.CanAutoUpdate);
            Assert.Single(loaded.CachedRelease!.DownloadAssets);

            File.WriteAllText(store.Path, "{ broken");
            Assert.Null(store.Load().SkippedVersion);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}

public sealed class UpdateFeedTests
{
    private static readonly Uri GiteeApi = new("https://gitee.test/releases");
    private static readonly Uri GitHubApi = new("https://github.test/releases");

    private static string Release(string tag, string host) => $$"""
    [{"tag_name":"{{tag}}","html_url":"https://{{host}}/page","assets":[
      {"name":"yunkao-desktop-v{{tag.TrimStart('v')}}-windows-x64.zip","browser_download_url":"https://{{host}}/z.zip"},
      {"name":"SHA256SUMS.txt","browser_download_url":"https://{{host}}/SHA256SUMS.txt"}
    ]}]
    """;

    [Fact]
    public async Task KeepsBothSourcesForTheSameVersion()
    {
        var handler = new StubHandler(request => request.RequestUri == GiteeApi
            ? Json(Release("v2.3.0", "gitee.test"))
            : Json(Release("v2.3.0", "github.test")));
        UpdateCheckResult result = await new UpdateFeed(new HttpClient(handler), GiteeApi, GitHubApi).CheckAsync("2.2.0");
        Assert.True(result.IsNewer);
        Assert.Equal("Gitee", result.Latest?.Source);
        Assert.True(result.Latest?.HasMirror);
        Assert.Equal("GitHub", result.Latest?.Mirror?.Source);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task FallsBackToGitHubWhenGiteeFails()
    {
        var handler = new StubHandler(request => request.RequestUri == GiteeApi
            ? new HttpResponseMessage(HttpStatusCode.BadGateway)
            : Json(Release("v2.3.0", "github.test")));
        UpdateCheckResult result = await new UpdateFeed(new HttpClient(handler), GiteeApi, GitHubApi).CheckAsync("2.2.0");
        Assert.True(result.IsNewer);
        Assert.Equal("GitHub", result.Latest?.Source);
        Assert.False(result.Failed);
    }

    [Fact]
    public async Task PrefersGitHubWhenGiteeLagsBehind()
    {
        var handler = new StubHandler(request => request.RequestUri == GiteeApi
            ? Json(Release("v2.2.1", "gitee.test"))
            : Json(Release("v2.3.0", "github.test")));
        UpdateCheckResult result = await new UpdateFeed(new HttpClient(handler), GiteeApi, GitHubApi).CheckAsync("2.2.0");
        Assert.True(result.IsNewer);
        Assert.Equal("GitHub", result.Latest?.Source);
        Assert.Null(result.Latest?.Mirror);
    }

    [Fact]
    public async Task ReportsUpToDateWhenGitHubUnreachableButGiteeAnswered()
    {
        var handler = new StubHandler(request => request.RequestUri == GiteeApi
            ? Json(Release("v2.2.0", "gitee.test"))
            : throw new HttpRequestException("offline"));
        UpdateCheckResult result = await new UpdateFeed(new HttpClient(handler), GiteeApi, GitHubApi).CheckAsync("2.2.0");
        Assert.False(result.IsNewer);
        Assert.False(result.Failed);
        Assert.Equal("Gitee", result.Latest?.Source);
    }

    [Fact]
    public async Task ReportsFailureWhenBothSourcesFail()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));
        UpdateCheckResult result = await new UpdateFeed(new HttpClient(handler), GiteeApi, GitHubApi).CheckAsync("2.2.0");
        Assert.True(result.Failed);
        Assert.Contains("Gitee", result.ErrorMessage);
    }

    internal static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}

public sealed class UpdateDownloaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "yunkao-update-dl-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private static byte[] BuildPackageZip(string version)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            string root = $"yunkao-desktop-v{version}-windows-x64/";
            Write(archive, root + "YunKao.exe", "launcher");
            Write(archive, root + "README.txt", "readme");
            Write(archive, root + "app/YunKao.App.exe", "app");
            Write(archive, root + "app/VERSION", version + "\r\n");
        }
        return buffer.ToArray();

        static void Write(ZipArchive archive, string name, string content)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(content);
        }
    }

    private static ReleaseInfo SplitRelease(string version, int parts) => new()
    {
        Version = version,
        Source = "Gitee",
        PackageFileName = $"yunkao-desktop-v{version}-windows-x64.zip",
        ChecksumUrl = "https://gitee.test/SHA256SUMS.txt",
        DownloadAssets = Enumerable.Range(1, parts)
            .Select(i => new ReleaseAsset($"yunkao-desktop-v{version}-windows-x64.zip.part{i:00}", $"https://gitee.test/part{i:00}", null))
            .ToList(),
    };

    private static StubHandler Server(byte[] zip, int parts, string? sumsOverride = null)
    {
        int size = (int)Math.Ceiling(zip.Length / (double)parts);
        string hash = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        string sums = sumsOverride ?? $"{hash}  yunkao-desktop-v2.3.0-windows-x64.zip\n";
        return new StubHandler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/SHA256SUMS.txt") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) };
            int index = int.Parse(path["/part".Length..]) - 1;
            byte[] slice = zip.Skip(index * size).Take(size).ToArray();
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(slice) };
            response.Content.Headers.ContentLength = slice.Length;
            return response;
        });
    }

    [Fact]
    public async Task MergesSplitPartsVerifiesAndExtracts()
    {
        byte[] zip = BuildPackageZip("2.3.0");
        var handler = Server(zip, 3);
        var reports = new List<UpdateProgress>();
        string path = await new UpdateDownloader(new HttpClient(handler))
            .DownloadAsync(SplitRelease("2.3.0", 3), _directory, new SyncProgress(reports.Add));

        Assert.Equal(zip, File.ReadAllBytes(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_directory));
        Assert.Contains(reports, report => report.Stage == UpdateStage.Merging);
        UpdateProgress last = reports.Last(report => report.Stage == UpdateStage.Downloading);
        Assert.Equal(zip.Length, last.Downloaded);
        Assert.Equal(zip.Length, last.Total); // 探测时拿到的总大小
        Assert.Equal(1.0, last.Fraction);

        string root = UpdatePackage.ExtractAndLocate(path, Path.Combine(_directory, "staging"), "2.3.0");
        Assert.True(UpdatePackage.IsPackageRoot(root));
        Assert.EndsWith("yunkao-desktop-v2.3.0-windows-x64", root);
    }

    [Fact]
    public async Task RejectsTamperedPackage()
    {
        byte[] zip = BuildPackageZip("2.3.0");
        var handler = Server(zip, 2, new string('0', 64) + "  yunkao-desktop-v2.3.0-windows-x64.zip");
        await Assert.ThrowsAsync<UpdateVerificationException>(() =>
            new UpdateDownloader(new HttpClient(handler)).DownloadAsync(SplitRelease("2.3.0", 2), _directory));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task RefusesToDownloadWithoutChecksumLine()
    {
        byte[] zip = BuildPackageZip("2.3.0");
        var handler = Server(zip, 1, new string('0', 64) + "  other.zip\n" + new string('1', 64) + "  another.zip");
        await Assert.ThrowsAsync<UpdateVerificationException>(() =>
            new UpdateDownloader(new HttpClient(handler)).DownloadAsync(SplitRelease("2.3.0", 1), _directory));
        Assert.Single(handler.Requests); // 只请求了校验清单，没有下载安装包
    }

    private static ReleaseInfo SingleRelease(long size) => SplitRelease("2.3.0", 1) with
    {
        Source = "GitHub",
        ChecksumUrl = "https://github.test/SHA256SUMS.txt",
        DownloadAssets = [new ReleaseAsset("yunkao-desktop-v2.3.0-windows-x64.zip", "https://github.test/z.zip", size)],
    };

    private static HttpResponseMessage HashResponse(byte[] data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(Convert.ToHexString(SHA256.HashData(data))),
    };

    private static HttpResponseMessage Partial(byte[] data, RangeItemHeaderValue range)
    {
        int start = (int)range.From!.Value, end = (int)range.To!.Value;
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(data, start, end - start + 1),
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
        return response;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SixteenSimultaneousRangesMergeInOrder(bool split)
    {
        byte[] data = new byte[32 * 1024 * 1024 + 13];
        new Random(42).NextBytes(data);
        int middle = data.Length / 2;
        byte[][] parts = split ? [data[..middle], data[middle..]] : [data];
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        var handler = new AsyncHandler(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith(".txt")) return HashResponse(data);
            byte[] part = parts[path == "/part02" ? 1 : 0];
            var range = Assert.Single(request.Headers.Range!.Ranges);
            if (range.To == 0) return Partial(part, range);
            if (Interlocked.Increment(ref started) == 16) allStarted.SetResult();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (range.From == 0) await Task.Delay(30, token);
            return Partial(part, range);
        });

        var reports = new List<UpdateProgress>();
        var release = split ? SplitRelease("2.3.0", 2) : SingleRelease(data.Length);
        string path = await new UpdateDownloader(new HttpClient(handler))
            .DownloadAsync(release, _directory, new SyncProgress(reports.Add));
        Assert.Equal(16, started);
        Assert.Equal(data.Length, new FileInfo(path).Length);
        var progress = reports.Where(p => p.Stage == UpdateStage.Downloading).ToArray();
        Assert.All(progress, p => Assert.Equal(16, p.Connections));
        Assert.True(progress.Select(p => p.Downloaded).SequenceEqual(progress.Select(p => p.Downloaded).Order()));
        Assert.Equal(data.Length, progress[^1].Downloaded);
        Assert.Equal(16, progress[^1].PartIndex);
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallsBackToFullGetForIgnoredOrIncorrectRanges(bool malformed)
    {
        byte[] data = new byte[4 * 1024 * 1024 + 1];
        int whole = 0;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".txt")) return HashResponse(data);
            if (request.Headers.Range is null) Interlocked.Increment(ref whole);
            else if (malformed) return Partial(data, new RangeItemHeaderValue(0, 0));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        });
        string path = await new UpdateDownloader(new HttpClient(handler)).DownloadAsync(SingleRelease(data.Length), _directory);
        Assert.Equal(1, whole);
        Assert.Equal(data.Length, new FileInfo(path).Length);
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ThrottlingReducesConcurrency()
    {
        byte[] data = new byte[16 * 1024 * 1024];
        var reports = new List<UpdateProgress>();
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".txt")) return HashResponse(data);
            var range = Assert.Single(request.Headers.Range!.Ranges);
            if (range.To > 0 && range.To - range.From < 3 * 1024 * 1024)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            return Partial(data, range);
        });
        await new UpdateDownloader(new HttpClient(handler)).DownloadAsync(SingleRelease(data.Length), _directory, new SyncProgress(reports.Add));
        Assert.Contains(reports, p => p.Stage == UpdateStage.Retrying && p.Connections == 4);
        Assert.Contains(reports, p => p.Connections == 4 && p.Fraction == 1);
    }

    [Fact]
    public async Task CancellingParallelDownloadCleansFilesWithoutRetry()
    {
        byte[] data = new byte[8 * 1024 * 1024];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handler = new AsyncHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".txt")) return HashResponse(data);
            var range = Assert.Single(request.Headers.Range!.Ranges);
            if (range.From > 0) await Task.Delay(Timeout.Infinite, token);
            return Partial(data, range);
        });
        var reports = new SyncProgress(p => { if (p.Downloaded > 0) stop.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UpdateDownloader(new HttpClient(handler)).DownloadAsync(SingleRelease(data.Length), _directory, reports, stop.Token));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RacesPackageSamplesAndPinsChecksumOnFailover(bool failFirst, bool inconsistent)
    {
        byte[] data = BuildPackageZip("2.3.0");
        var release = SplitRelease("2.3.0", 1) with { Mirror = SingleRelease(data.Length) };
        var reports = new List<UpdateProgress>();
        int gitee = 0, github = 0;
        var handler = new AsyncHandler(async (request, token) =>
        {
            bool cn = request.RequestUri!.Host == "gitee.test";
            if (request.RequestUri.AbsolutePath.EndsWith(".txt"))
                return HashResponse(cn && inconsistent ? [0] : data);
            if (cn && Interlocked.Increment(ref gitee) == 1) await Task.Delay(Timeout.Infinite, token);
            if (!cn && Interlocked.Increment(ref github) > 1 && failFirst) throw new HttpRequestException("offline");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        });
        var task = new UpdateDownloader(new HttpClient(handler)).DownloadAsync(release, _directory, new SyncProgress(reports.Add));
        if (inconsistent)
        {
            await Assert.ThrowsAsync<UpdateVerificationException>(() => task);
            Assert.Empty(Directory.GetFiles(_directory));
            return;
        }
        Assert.Equal(data, File.ReadAllBytes(await task));
        Assert.Equal("GitHub", reports.First(p => p.Stage == UpdateStage.Downloading).Source);
        Assert.Equal(failFirst ? "Gitee" : "GitHub", reports[^1].Source);
    }

    [Fact]
    public void ProxyDetectionRespectsBypassForBothSites()
    {
        var release = SplitRelease("2.3.0", 2) with { Mirror = SingleRelease(100) };
        var proxy = new WebProxy("http://localhost:8080") { BypassList = ["gitee"] };
        Assert.True(UpdateDownloader.HasProxy(release, proxy));
        proxy.BypassList = ["gitee", "github"];
        Assert.False(UpdateDownloader.HasProxy(release, proxy));
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request, token);
    }

    [Fact]
    public void ExtractRejectsIncompletePackageAndVersionMismatch()
    {
        Directory.CreateDirectory(_directory);
        string bad = Path.Combine(_directory, "bad.zip");
        using (var archive = ZipFile.Open(bad, ZipArchiveMode.Create)) archive.CreateEntry("YunKao.exe");
        Assert.Throws<UpdateVerificationException>(() => UpdatePackage.ExtractAndLocate(bad, Path.Combine(_directory, "s1")));

        string good = Path.Combine(_directory, "good.zip");
        File.WriteAllBytes(good, BuildPackageZip("2.3.0"));
        Assert.Throws<UpdateVerificationException>(() => UpdatePackage.ExtractAndLocate(good, Path.Combine(_directory, "s2"), "2.4.0"));
    }

    private sealed class SyncProgress(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => report(value);
    }
}

internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add(request);
        if (request.Method == HttpMethod.Head)
        {
            HttpResponseMessage full = respond(new HttpRequestMessage(HttpMethod.Get, request.RequestUri));
            var head = new HttpResponseMessage(full.StatusCode) { Content = new ByteArrayContent([]) };
            head.Content.Headers.ContentLength = full.Content.Headers.ContentLength;
            return Task.FromResult(head);
        }
        return Task.FromResult(respond(request));
    }
}
