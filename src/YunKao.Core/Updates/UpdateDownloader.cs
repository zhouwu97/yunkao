using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace YunKao.Core.Updates;

public enum UpdateStage
{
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
    double BytesPerSecond)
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

    /// <summary>下载并校验完整 zip，返回校验通过的 zip 路径。</summary>
    public async Task<string> DownloadAsync(
        ReleaseInfo release,
        string workDirectory,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (!release.CanAutoUpdate || release.PackageFileName is null || release.ChecksumUrl is null)
            throw new InvalidOperationException("这个版本缺少安装包或校验清单，请前往发布页手动下载。");
        string packageName = SafeFileName(release.PackageFileName);
        int partCount = release.DownloadAssets.Count;
        Directory.CreateDirectory(workDirectory);

        progress?.Report(new UpdateProgress(UpdateStage.Checksum, 0, release.TotalSize, 0, partCount, 0));
        string sums = await GetTextAsync(new Uri(release.ChecksumUrl), ChecksumLimitBytes, cancellationToken).ConfigureAwait(false);
        string expected = ReleaseParser.ChecksumFor(sums, packageName)
            ?? throw new UpdateVerificationException($"校验清单里没有 {packageName} 的 SHA256。");

        string zipPath = Path.Combine(workDirectory, packageName);
        if (File.Exists(zipPath))
        {
            // 之前已经下载并校验过（例如上次点了「稍后重启」），直接复用。
            if (await UpdatePackage.ComputeSha256Async(zipPath, cancellationToken).ConfigureAwait(false) == expected) return zipPath;
            File.Delete(zipPath);
        }

        long? total = release.TotalSize ?? await ProbeTotalSizeAsync(release, cancellationToken).ConfigureAwait(false);
        var downloadedParts = new List<string>();
        long done = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            for (int index = 0; index < partCount; index++)
            {
                ReleaseAsset asset = release.DownloadAssets[index];
                string target = Path.Combine(workDirectory, SafeFileName(asset.Name) + ".download");
                long before = done;
                await DownloadFileAsync(new Uri(asset.Url), target, bytes =>
                {
                    done = before + bytes;
                    double seconds = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
                    progress?.Report(new UpdateProgress(UpdateStage.Downloading, done, total, index + 1, partCount, done / seconds));
                }, cancellationToken).ConfigureAwait(false);
                downloadedParts.Add(target);
            }

            string assembled = zipPath + ".assembling";
            if (downloadedParts.Count == 1)
            {
                File.Move(downloadedParts[0], assembled, true);
            }
            else
            {
                progress?.Report(new UpdateProgress(UpdateStage.Merging, done, total, partCount, partCount, 0));
                await UpdatePackage.MergePartsAsync(downloadedParts, assembled, cancellationToken).ConfigureAwait(false);
            }

            progress?.Report(new UpdateProgress(UpdateStage.Verifying, done, total, partCount, partCount, 0));
            string actual = await UpdatePackage.ComputeSha256Async(assembled, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(assembled);
                throw new UpdateVerificationException("安装包 SHA256 校验失败，文件可能在下载中损坏或被篡改，已删除。");
            }
            File.Move(assembled, zipPath, true);
            return zipPath;
        }
        finally
        {
            foreach (string part in downloadedParts) TryDelete(part);
            foreach (string leftover in Directory.EnumerateFiles(workDirectory, "*.download")) TryDelete(leftover);
            TryDelete(zipPath + ".assembling");
        }
    }

    private async Task<long?> ProbeTotalSizeAsync(ReleaseInfo release, CancellationToken cancellationToken)
    {
        long sum = 0;
        foreach (ReleaseAsset asset in release.DownloadAssets)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var request = CreateRequest(HttpMethod.Head, new Uri(asset.Url));
                using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is not > 0) return null;
                sum += response.Content.Headers.ContentLength.Value;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }
        return sum;
    }

    private async Task DownloadFileAsync(Uri uri, string target, Action<long> onProgress, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, uri);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? expectedLength = response.Content.Headers.ContentLength;
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        long written = 0;
        await using (var destination = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            byte[] buffer = new byte[1 << 16];
            long lastReport = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                written += read;
                if (written - lastReport >= 256 * 1024)
                {
                    lastReport = written;
                    onProgress(written);
                }
            }
        }
        onProgress(written);
        if (expectedLength is { } length && length != written)
            throw new IOException($"下载不完整：预期 {length} 字节，实际 {written} 字节。");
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
