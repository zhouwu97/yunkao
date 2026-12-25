using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace YunKao.Core.Updates;

public enum UpdateStage
{
    Selecting,
    Preparing,
    Switching,
    Retrying,
    Checksum,
    Downloading,
    Merging,
    Verifying,
    Extracting,
}

public sealed record UpdateProgress(
    UpdateStage Stage,
    long Downloaded,
    long? Total,
    int PartIndex,
    int PartCount,
    double BytesPerSecond,
    string? Source = null,
    int Connections = 1)
{
    public double? Fraction => Total is > 0 ? Math.Clamp((double)Downloaded / Total.Value, 0, 1) : null;
}

/// <summary>安装包校验失败：摘要不符、缺少校验行或包结构不完整。不会改动程序目录。</summary>
public sealed class UpdateVerificationException(string message) : Exception(message);

/// <summary>
/// 下载、合并、校验安装包。必须先拿到 SHA256SUMS.txt 里的摘要才开始下载安装包，
/// 摘要不符立即删除，绝不把未校验的文件交给后续的替换步骤。
/// </summary>
public sealed class UpdateDownloader
{
    private const int ChecksumLimitBytes = 256 * 1024;
    private readonly HttpClient _http;

    public UpdateDownloader(HttpClient http) => _http = http ?? throw new ArgumentNullException(nameof(http));

    /// <summary>遵循 .NET 的系统代理、环境变量和例外规则，不扫描本地端口。</summary>
    public static bool HasProxy(ReleaseInfo release, IWebProxy proxy)
    {
        bool IsProxied(ReleaseInfo site)
        {
            try
            {
                var uri = new Uri(site.DownloadAssets[0].Url);
                return !proxy.IsBypassed(uri) && proxy.GetProxy(uri) is { } address && address != uri;
            }
            catch (Exception)
            {
                // 自动代理脚本解析失败时，仍允许按默认网络设置下载。
                return false;
            }
        }
        return release.CanAutoUpdate && (IsProxied(release) || release.HasMirror && IsProxied(release.Mirror!));
    }

    /// <summary>下载并校验完整 zip，返回校验通过的 zip 路径。</summary>
    public async Task<string> DownloadAsync(
        ReleaseInfo release,
        string workDirectory,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!release.CanAutoUpdate)
            throw new InvalidOperationException("这个版本缺少安装包或校验清单，请前往发布页手动下载。");
        string packageName = SafeFileName(release.PackageFileName!);
        Directory.CreateDirectory(workDirectory);
        string zipPath = Path.Combine(workDirectory, packageName);

        ReleaseInfo selected = release;
        ReleaseInfo? alternate = null;
        string expected;
        if (release.HasMirror)
        {
            progress?.Report(new UpdateProgress(UpdateStage.Selecting, 0, null, 0, 0, 0));
            (selected, expected) = await SelectSourceAsync(release, release.Mirror!, cancellationToken).ConfigureAwait(false);
            alternate = ReferenceEquals(selected, release) ? release.Mirror : release;
        }
        else
        {
            progress?.Report(new UpdateProgress(UpdateStage.Checksum, 0, release.TotalSize, 0, 0, 0, release.Source));
            expected = await ChecksumAsync(release, cancellationToken).ConfigureAwait(false);
        }

        if (File.Exists(zipPath))
        {
            progress?.Report(new UpdateProgress(UpdateStage.Verifying, 0, selected.TotalSize, 0, 0, 0, selected.Source));
            if (await UpdatePackage.ComputeSha256Async(zipPath, cancellationToken).ConfigureAwait(false) == expected) return zipPath;
            File.Delete(zipPath);
        }

        try
        {
            return await DownloadPackageAsync(selected, expected, zipPath, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (alternate is not null && !cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or TimeoutException or UpdateVerificationException)
        {
            // 切换下载源时重新下载所有分块，并锁定首次选中的摘要。
            progress?.Report(new UpdateProgress(UpdateStage.Switching, 0, null, 0, 0, 0, alternate.Source));
            if (await ChecksumAsync(alternate, cancellationToken).ConfigureAwait(false) != expected)
                throw new UpdateVerificationException("两个下载源的安装包 SHA256 不一致，已停止更新。");
            return await DownloadPackageAsync(alternate, expected, zipPath, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> ChecksumAsync(ReleaseInfo release, CancellationToken token)
    {
        string sums = await GetTextAsync(new Uri(release.ChecksumUrl!), ChecksumLimitBytes, token).ConfigureAwait(false);
        return ReleaseParser.ChecksumFor(sums, release.PackageFileName!)
            ?? throw new UpdateVerificationException($"校验清单里没有 {release.PackageFileName} 的 SHA256。");
    }

    // 只在用户点击下载后比较两站从获取清单到读完首段的耗时，避免后台检查消耗下载流量。
    private async Task<(ReleaseInfo Release, string Hash)> SelectSourceAsync(
        ReleaseInfo primary, ReleaseInfo mirror, CancellationToken token)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        race.CancelAfter(TimeSpan.FromSeconds(15));
        var first = ProbeAsync(primary, race.Token);
        var second = ProbeAsync(mirror, race.Token);
        var winner = await Task.WhenAny(first, second).ConfigureAwait(false);
        var result = await winner.ConfigureAwait(false);
        if (result.Hash is null)
            result = await (winner == first ? second : first).ConfigureAwait(false);
        race.Cancel();
        token.ThrowIfCancellationRequested();
        if (result.Hash is null)
            throw new HttpRequestException($"两个下载源均不可用。{primary.Source}：{(await first.ConfigureAwait(false)).Error}；{mirror.Source}：{(await second.ConfigureAwait(false)).Error}");
        return (result.Release, result.Hash);
    }

    private async Task<(ReleaseInfo Release, string? Hash, string? Error)> ProbeAsync(ReleaseInfo release, CancellationToken token)
    {
        try
        {
            string hash = await ChecksumAsync(release, token).ConfigureAwait(false);
            using var request = CreateRequest(HttpMethod.Get, new Uri(release.DownloadAssets[0].Url));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType == "text/html")
                throw new HttpRequestException("下载地址返回了网页。");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            const int sample = 128 * 1024;
            int length = (int)Math.Min(response.Content.Headers.ContentLength ?? sample, sample);
            if (length == 0) throw new HttpRequestException("安装包为空。");
            int read = await stream.ReadAtLeastAsync(new byte[length], length, throwOnEndOfStream: false, token).ConfigureAwait(false);
            if (read == 0 || (response.Content.Headers.ContentLength.HasValue && read < length))
                throw new HttpRequestException("测速时下载连接中断。");
            return (release, hash, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UpdateVerificationException)
        {
            return (release, null, ex is OperationCanceledException ? "连接超时" : ex.Message);
        }
    }

    private async Task<string> DownloadPackageAsync(ReleaseInfo release, string expected, string zipPath,
        IProgress<UpdateProgress>? progress, CancellationToken token)
    {
        progress?.Report(new UpdateProgress(UpdateStage.Preparing, 0, release.TotalSize, 0, 0, 0, release.Source));
        var assets = new AssetInfo[release.DownloadAssets.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, assets.Length),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConnections, CancellationToken = token },
            async (i, ct) => assets[i] = await InspectAssetAsync(release.DownloadAssets[i], ct).ConfigureAwait(false))
            .ConfigureAwait(false);
        long? total = assets.All(a => a.File.Size > 0) ? assets.Sum(a => a.File.Size) : null;
        string assembled = zipPath + ".assembling";
        try
        {
            int concurrency = MaxConnections;
            var blocks = Plan(assets, concurrency);
            while (true)
            {
                try
                {
                    await TransferAsync(release.Source, blocks, assembled, total, concurrency, progress, token).ConfigureAwait(false);
                    break;
                }
                catch (HttpRequestException ex) when (concurrency > 1 && !token.IsCancellationRequested)
                {
                    bool busy = ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
                    bool usedRanges = blocks.Count > assets.Length;
                    if (!busy && !usedRanges) throw;
                    if (busy) concurrency = concurrency == MaxConnections && blocks.Count > 4 ? 4 : 1;
                    blocks = Plan(assets, busy && usedRanges ? concurrency : 1);
                    progress?.Report(new UpdateProgress(UpdateStage.Retrying, 0, total, 0, blocks.Count, 0,
                        release.Source, Math.Min(concurrency, blocks.Count)));
                    if (busy) await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                }
            }

            int count = blocks.Count;
            long size = new FileInfo(assembled).Length;
            progress?.Report(new UpdateProgress(UpdateStage.Verifying, size, total, count, count, 0, release.Source));
            string actual = await UpdatePackage.ComputeSha256Async(assembled, token).ConfigureAwait(false);
            if (actual != expected)
                throw new UpdateVerificationException("安装包 SHA256 校验失败，文件可能在下载中损坏或被篡改，已删除。");
            token.ThrowIfCancellationRequested();
            File.Move(assembled, zipPath, true);
            return zipPath;
        }
        finally
        {
            TryDelete(assembled);
        }
    }

    private const int MaxConnections = 16;
    private const int MinBlockBytes = 2 * 1024 * 1024;
    private sealed record AssetInfo(ReleaseAsset File, bool SupportsRanges);
    private sealed record Block(ReleaseAsset Asset, long? From = null, long? To = null);

    // 每个附件至少一个任务。把剩余连接分给当前分块最大的附件，保持每块至少 2 MiB。
    private static List<Block> Plan(AssetInfo[] assets, int concurrency)
    {
        int[] counts = Enumerable.Repeat(1, assets.Length).ToArray();
        long NextSize(int i) => assets[i].SupportsRanges ? assets[i].File.Size.GetValueOrDefault() / (counts[i] + 1) : 0;
        for (int n = assets.Length; n < concurrency; n++)
        {
            int index = Enumerable.Range(0, assets.Length).MaxBy(NextSize);
            if (NextSize(index) < MinBlockBytes) break;
            counts[index]++;
        }

        var result = new List<Block>();
        for (int i = 0; i < assets.Length; i++)
        {
            ReleaseAsset asset = assets[i].File;
            if (counts[i] == 1)
            {
                result.Add(new Block(asset));
                continue;
            }
            long length = asset.Size!.Value / counts[i];
            for (int j = 0; j < counts[i]; j++)
                result.Add(new Block(asset, j * length, j + 1 == counts[i] ? asset.Size - 1 : (j + 1) * length - 1));
        }
        return result;
    }

    private async Task TransferAsync(string source, List<Block> blocks, string assembled, long? total,
        int concurrency, IProgress<UpdateProgress>? progress, CancellationToken token)
    {
        int count = blocks.Count;
        int connections = Math.Min(concurrency, count);
        string[] files = Enumerable.Range(0, count).Select(i => $"{assembled}.{i}.download").ToArray();
        long done = 0;
        int completed = 0;
        var gate = new object();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var options = new ParallelOptions { MaxDegreeOfParallelism = connections, CancellationToken = token };
        void Report(long delta, bool finished)
        {
            lock (gate)
            {
                done += delta;
                if (finished) completed++;
                double speed = done / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
                progress?.Report(new UpdateProgress(UpdateStage.Downloading, done, total, completed, count, speed, source, connections));
            }
        }

        try
        {
            Report(0, false);
            await Parallel.ForEachAsync(Enumerable.Range(0, count), options, async (index, ct) =>
            {
                await DownloadFileAsync(blocks[index], files[index], Report, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);

            if (count == 1) File.Move(files[0], assembled, true);
            else
            {
                progress?.Report(new UpdateProgress(UpdateStage.Merging, done, total, count, count, 0, source));
                await UpdatePackage.MergePartsAsync(files, assembled, token).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (string file in files) TryDelete(file);
        }
    }

    // 用一个字节同时探测长度和 Range 支持，兼容拒绝 HEAD 的下载站。
    private async Task<AssetInfo> InspectAssetAsync(ReleaseAsset asset, CancellationToken token)
    {
        if (asset.Size is > 0 and < 2 * MinBlockBytes) return new(asset, false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = CreateRequest(HttpMethod.Get, new Uri(asset.Url));
        request.Headers.Range = new RangeHeaderValue(0, 0);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0, Length: > 0 } range
                && (asset.Size is null || range.Length == asset.Size))
                return new(asset with { Size = range.Length }, true);
            if (response.StatusCode == HttpStatusCode.OK && asset.Size is null)
                asset = asset with { Size = response.Content.Headers.ContentLength };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // 探测失败仍可尝试按原始附件下载。
        }
        return new(asset, false);
    }

    private async Task DownloadFileAsync(Block block, string target, Action<long, bool> report, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var idle = TimeSpan.FromSeconds(30);
        timeout.CancelAfter(idle);
        using var request = CreateRequest(HttpMethod.Get, new Uri(block.Asset.Url));
        if (block.From.HasValue) request.Headers.Range = new RangeHeaderValue(block.From, block.To);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            long? expected = response.Content.Headers.ContentLength;
            if (block.From.HasValue)
            {
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes"
                    || range.From != block.From || range.To != block.To || range.Length != block.Asset.Size)
                    throw new HttpRequestException("服务器未返回请求的文件分段。");
                expected = block.To - block.From + 1;
            }
            await using Stream source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var destination = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            byte[] buffer = new byte[1 << 16];
            long written = 0;
            long lastReport = 0;
            while (true)
            {
                timeout.CancelAfter(idle);
                int read;
                try { read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false); }
                catch (IOException ex) { throw new HttpRequestException("下载连接中断。", ex); }
                if (read == 0) break;
                written += read;
                if (written > expected) throw new HttpRequestException("下载数据超出请求范围。");
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                if (written - lastReport >= 256 * 1024)
                {
                    report(written - lastReport, false);
                    lastReport = written;
                }
            }
            if (expected is { } length && length != written)
                throw new HttpRequestException($"下载不完整：预期 {length} 字节，实际 {written} 字节。");
            report(written - lastReport, true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("下载连接长时间没有响应。");
        }
    }

    private async Task<string> GetTextAsync(Uri uri, int limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = CreateRequest(HttpMethod.Get, uri);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > limit) throw new UpdateVerificationException("校验清单过大。");
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("不支持的下载地址：" + uri);
        var request = new HttpRequestMessage(method, uri);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue(UpdateFeed.UserAgent, "1.0"));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.Accept.ParseAdd("application/octet-stream");
        request.Headers.Accept.ParseAdd("*/*");
        return request;
    }

    private static string SafeFileName(string name)
    {
        string file = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(file) || file != name || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new UpdateVerificationException("附件文件名不合法：" + name);
        return file;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

/// <summary>安装包的合并、摘要与解压验证，均为纯文件操作，便于单元测试。</summary>
public static class UpdatePackage
{
    public const string LauncherFileName = "YunKao.exe";
    public const string AppDirectoryName = "app";
    public const string AppExecutableName = "YunKao.App.exe";

    public static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>按给定顺序把分卷拼接成一个文件。</summary>
    public static async Task MergePartsAsync(IReadOnlyList<string> parts, string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0) throw new ArgumentException("没有可合并的分卷。", nameof(parts));
        await using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        foreach (string part in parts)
        {
            await using var input = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 解压到 staging 目录并返回包根目录（同时含 YunKao.exe 与 app\YunKao.App.exe）。
    /// 兼容顶层多一层 yunkao-desktop-v*-windows-x64\ 包裹目录。expectedVersion 不为空时核对 app\VERSION。
    /// </summary>
    public static string ExtractAndLocate(string zipPath, string stagingDirectory, string? expectedVersion = null)
    {
        if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, recursive: true);
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            // .NET 的 ExtractToDirectory 会拒绝 ..\ 之类越界路径。
            ZipFile.ExtractToDirectory(zipPath, stagingDirectory, overwriteFiles: true);
        }
        catch (InvalidDataException exception)
        {
            throw new UpdateVerificationException("安装包不是有效的 zip：" + exception.Message);
        }

        string root = FindPackageRoot(stagingDirectory)
            ?? throw new UpdateVerificationException("安装包结构不完整：没有找到 YunKao.exe 和 app\\YunKao.App.exe。");
        if (!string.IsNullOrWhiteSpace(expectedVersion))
        {
            string versionFile = Path.Combine(root, AppDirectoryName, "VERSION");
            if (File.Exists(versionFile))
            {
                string packaged = File.ReadAllText(versionFile).Trim().TrimStart('\uFEFF');
                if (VersionComparer.Compare(packaged, expectedVersion) != 0)
                    throw new UpdateVerificationException($"安装包版本（{packaged}）与发布版本（{expectedVersion}）不一致。");
            }
        }
        return root;
    }

    public static string? FindPackageRoot(string directory)
    {
        if (IsPackageRoot(directory)) return directory;
        string[] children = Directory.GetDirectories(directory);
        foreach (string child in children)
        {
            if (IsPackageRoot(child)) return child;
        }
        return null;
    }

    public static bool IsPackageRoot(string directory)
        => File.Exists(Path.Combine(directory, LauncherFileName))
            && File.Exists(Path.Combine(directory, AppDirectoryName, AppExecutableName));
}
