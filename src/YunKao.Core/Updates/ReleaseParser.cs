using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YunKao.Core.Updates;

/// <summary>
/// 统一解析 Gitee API v5 与 GitHub API 的 Release 列表，挑出最高的正式版并识别安装包附件。
/// </summary>
public static partial class ReleaseParser
{
    public const string ChecksumFileName = "SHA256SUMS.txt";
    private const string PackagePrefix = "yunkao-desktop-v";
    private const string PackageSuffix = "-windows-x64.zip";

    [GeneratedRegex(@"^(?<zip>yunkao-desktop-v.+-windows-x64\.zip)\.part(?<n>\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex PartRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$")]
    private static partial Regex ChecksumLineRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex BareHashRegex();

    public static string ExpectedPackageName(string version)
        => $"{PackagePrefix}{VersionComparer.Normalize(version)}{PackageSuffix}";

    public static ReleaseInfo? ParseGitHub(string json, bool includePrerelease = false)
        => Pick(json, ReleaseInfo.SourceGitHub, includePrerelease,
            (release, _) => GetString(release, "html_url") ?? "");

    /// <summary>Gitee 的接口没有 html_url、附件不带大小，发布时间叫 created_at。</summary>
    public static ReleaseInfo? ParseGitee(string json, string repository, bool includePrerelease = false)
        => Pick(json, ReleaseInfo.SourceGitee, includePrerelease,
            (_, tag) => $"https://gitee.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}");

    private static ReleaseInfo? Pick(
        string json,
        string source,
        bool includePrerelease,
        Func<JsonElement, string, string> pageUrl)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return null;

        JsonElement? best = null;
        string? bestTag = null;
        foreach (JsonElement release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object) continue;
            if (GetBool(release, "draft")) continue;
            if (!includePrerelease && GetBool(release, "prerelease")) continue;
            string? tag = GetString(release, "tag_name")?.Trim();
            if (string.IsNullOrEmpty(tag)) continue;
            if (!includePrerelease && !VersionComparer.IsStableTag(tag)) continue;
            if (bestTag is null || VersionComparer.IsNewer(tag, bestTag))
            {
                best = release;
                bestTag = tag;
            }
        }
        if (best is not { } chosen || bestTag is null) return null;

        string version = VersionComparer.Normalize(bestTag);
        List<ReleaseAsset> assets = ReadAssets(chosen);
        (string? packageName, List<ReleaseAsset> downloads) = SelectPackage(assets, version);
        string? checksumUrl = assets.FirstOrDefault(asset =>
                string.Equals(asset.Name, ChecksumFileName, StringComparison.OrdinalIgnoreCase))?.Url
            ?? (packageName is null
                ? null
                : assets.FirstOrDefault(asset =>
                    string.Equals(asset.Name, packageName + ".sha256", StringComparison.OrdinalIgnoreCase))?.Url);

        return new ReleaseInfo
        {
            Version = version,
            Tag = bestTag,
            ReleasePageUrl = pageUrl(chosen, bestTag),
            Notes = (GetString(chosen, "body") ?? "").Trim(),
            PublishedAt = ParseDate(GetString(chosen, "published_at") ?? GetString(chosen, "created_at")),
            Source = source,
            ChecksumUrl = checksumUrl,
            PackageFileName = packageName,
            DownloadAssets = downloads,
        };
    }

    private static List<ReleaseAsset> ReadAssets(JsonElement release)
    {
        var assets = new List<ReleaseAsset>();
        if (!release.TryGetProperty("assets", out JsonElement list) || list.ValueKind != JsonValueKind.Array) return assets;
        foreach (JsonElement asset in list.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object) continue;
            string? name = GetString(asset, "name");
            string? url = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) continue;
            long? size = asset.TryGetProperty("size", out JsonElement sizeElement)
                && sizeElement.ValueKind == JsonValueKind.Number
                && sizeElement.TryGetInt64(out long value)
                && value > 0 ? value : null;
            assets.Add(new ReleaseAsset(name.Trim(), url, size));
        }
        return assets;
    }

    /// <summary>
    /// 1. 优先完整 zip（版本号与标签一致的优先）；2. 否则收集同一个 zip 的 part01..N 分卷，序号必须连续。
    /// </summary>
    private static (string? PackageName, List<ReleaseAsset> Downloads) SelectPackage(List<ReleaseAsset> assets, string version)
    {
        string expected = ExpectedPackageName(version);
        List<ReleaseAsset> zips = assets
            .Where(asset => asset.Name.StartsWith(PackagePrefix, StringComparison.OrdinalIgnoreCase)
                && asset.Name.EndsWith(PackageSuffix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        ReleaseAsset? zip = zips.FirstOrDefault(asset => string.Equals(asset.Name, expected, StringComparison.OrdinalIgnoreCase))
            ?? zips.FirstOrDefault();
        if (zip is not null) return (zip.Name, [zip]);

        var groups = assets
            .Select(asset => (Asset: asset, Match: PartRegex().Match(asset.Name)))
            .Where(item => item.Match.Success)
            .GroupBy(item => item.Match.Groups["zip"].Value, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => string.Equals(group.Key, expected, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var group in groups)
        {
            var ordered = group
                .Select(item => (item.Asset, Index: int.TryParse(item.Match.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : -1))
                .OrderBy(item => item.Index)
                .ToList();
            bool contiguous = ordered.Select((item, i) => item.Index == i + 1).All(ok => ok);
            if (ordered.Count > 0 && contiguous)
            {
                return (group.Key, ordered.Select(item => item.Asset).ToList());
            }
        }
        return (null, []);
    }

    /// <summary>
    /// 从 SHA256SUMS.txt 里找出某个文件的摘要（小写十六进制）。兼容只有一行哈希的旧 *.sha256 文件。
    /// </summary>
    public static string? ChecksumFor(string sums, string fileName)
    {
        string[] lines = (sums ?? "").Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string line in lines)
        {
            Match match = ChecksumLineRegex().Match(line.TrimStart('\uFEFF'));
            if (match.Success && string.Equals(Path.GetFileName(match.Groups[2].Value.Trim()), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return match.Groups[1].Value.ToLowerInvariant();
            }
        }
        if (lines.Length == 1)
        {
            string only = lines[0].TrimStart('\uFEFF');
            if (BareHashRegex().IsMatch(only)) return only.ToLowerInvariant();
        }
        return null;
    }

    /// <summary>
    /// 把 Release 的 Markdown 说明整理成纯文本：去掉标题井号、列表符号换成圆点、
    /// 链接只留文字，删掉 GitHub 自动附加的对比链接行。
    /// </summary>
    public static string FormatReleaseNotes(string? markdown)
    {
        var lines = new List<string>();
        foreach (string raw in (markdown ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.StartsWith("**Full Changelog**", StringComparison.Ordinal)) continue;
            line = Regex.Replace(line, @"^#{1,6}\s*", "");
            line = Regex.Replace(line, @"^(\s*)[-*+]\s+", "$1• ");
            line = StripLinks(line);
            line = Regex.Replace(line, @"\*\*|__|`", "");
            lines.Add(line);
        }
        string text = string.Join("\n", lines);
        return Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
    }

    /// <summary>去掉图片，链接只留文字。</summary>
    internal static string StripLinks(string line)
        => Regex.Replace(Regex.Replace(line, @"!\[[^\]]*\]\([^)]+\)", ""), @"\[([^\]]+)\]\([^)]+\)", "$1");

    private static DateTimeOffset? ParseDate(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset date) ? date : null;

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool GetBool(JsonElement element, string name)
        => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
}
