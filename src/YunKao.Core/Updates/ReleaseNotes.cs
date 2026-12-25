using System.Text.RegularExpressions;

namespace YunKao.Core.Updates;

public enum ReleaseNoteKind
{
    Heading,
    Paragraph,
    Bullet,
}

/// <summary>更新说明的一段。Text 只保留 ** 加粗标记，由界面渲染。</summary>
public sealed record ReleaseNoteLine(ReleaseNoteKind Kind, string Text);

/// <summary>
/// 更新弹窗使用的 Release 正文。格式约定见仓库根目录 AGENTS.md：
/// 一级标题「｜」后面是一句话概括，「## 下载与升级」及其后的内容只给网页看，弹窗不显示。
/// </summary>
public sealed partial record ReleaseNotes(string Headline, IReadOnlyList<ReleaseNoteLine> Lines)
{
    public const string DownloadSection = "下载与升级";

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*[-*+]\s+(.+)$")]
    private static partial Regex BulletRegex();

    public static ReleaseNotes Parse(string? markdown)
    {
        string headline = "";
        var lines = new List<ReleaseNoteLine>();
        foreach (string raw in (markdown ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            string line = ReleaseParser.StripLinks(raw).Replace("`", "").Trim();
            if (line.Length == 0 || line.StartsWith("**Full Changelog**", StringComparison.Ordinal)) continue;

            if (HeadingRegex().Match(line) is { Success: true } heading)
            {
                string text = heading.Groups[2].Value.Replace("**", "").Trim();
                if (text == DownloadSection) break;
                if (heading.Groups[1].Length == 1 && headline.Length == 0 && lines.Count == 0)
                    headline = text[(text.IndexOf('｜') + 1)..].Trim();
                else
                    lines.Add(new(ReleaseNoteKind.Heading, text));
            }
            else if (BulletRegex().Match(line) is { Success: true } bullet)
                lines.Add(new(ReleaseNoteKind.Bullet, bullet.Groups[1].Value));
            else
                lines.Add(new(ReleaseNoteKind.Paragraph, line));
        }
        return new ReleaseNotes(headline, lines);
    }
}
