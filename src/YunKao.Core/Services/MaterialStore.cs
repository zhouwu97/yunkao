using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using YunKao.Core.Models;

namespace YunKao.Core.Services;

/// <summary>Worker 解析出的一页或一节。Location 会原样显示为出处，例如“第 12 页”。</summary>
public sealed record MaterialSection(
    [property: JsonPropertyName("location")] string Location,
    [property: JsonPropertyName("text")] string Text);

/// <param name="Course">适用课程，空表示所有课程。</param>
public sealed record CourseMaterial(long Id, string Title, string Course, int SectionCount, DateTimeOffset ImportedAt);

/// <summary>用户导入的教材和课件。只在本机保存文字和出处，检索使用 SQLite 全文索引。</summary>
public sealed class MaterialStore(string databasePath)
{
    private const int ChunkLength = 700;
    private const int ChunkOverlap = 80;
    private readonly SqliteFile _file = new(databasePath, """
        CREATE TABLE IF NOT EXISTS course_materials (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            title TEXT NOT NULL,
            course TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            section_count INTEGER NOT NULL,
            imported_at TEXT NOT NULL,
            UNIQUE(content_hash, course)
        );
        CREATE VIRTUAL TABLE IF NOT EXISTS course_material_chunks USING fts5(
            terms, material_id UNINDEXED, location UNINDEXED, body UNINDEXED, tokenize = 'unicode61');
        """);

    /// <summary>导入一份资料。同一门课重复导入相同内容时返回 false。</summary>
    public async Task<bool> ImportAsync(string title, string course, IReadOnlyList<MaterialSection> sections,
        CancellationToken cancellationToken = default)
    {
        var chunks = sections.SelectMany(section => Split(section.Text).Select(text => (section.Location, Text: text))).ToList();
        if (chunks.Count == 0) throw new InvalidOperationException("没有可读取的文字，文件可能是扫描件。");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", sections.Select(section => section.Location + "\t" + section.Text)))));
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO course_materials(title, course, content_hash, section_count, imported_at)
            VALUES ($title, $course, $hash, $count, $now) ON CONFLICT DO NOTHING RETURNING id;
            """;
        insert.Parameters.AddWithValue("$title", title);
        insert.Parameters.AddWithValue("$course", QuestionKeyBuilder.CourseName(course));
        insert.Parameters.AddWithValue("$hash", hash);
        insert.Parameters.AddWithValue("$count", sections.Count);
        insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        if (await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long id) return false;

        await using var add = connection.CreateCommand();
        add.Transaction = transaction;
        add.CommandText = "INSERT INTO course_material_chunks(terms, material_id, location, body) VALUES ($terms, $id, $location, $body);";
        var terms = add.Parameters.Add("$terms", SqliteType.Text);
        add.Parameters.AddWithValue("$id", id);
        var location = add.Parameters.Add("$location", SqliteType.Text);
        var body = add.Parameters.Add("$body", SqliteType.Text);
        foreach (var chunk in chunks)
        {
            (terms.Value, location.Value, body.Value) = (string.Join(' ', QuestionBank.Terms(chunk.Text)), chunk.Location, chunk.Text);
            await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<CourseMaterial>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, title, course, section_count, imported_at FROM course_materials ORDER BY id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<CourseMaterial>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                DateTimeOffset.Parse(reader.GetString(4))));
        return rows;
    }

    /// <summary>只删除导入的文字和索引，不动原文件。</summary>
    public async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM course_material_chunks WHERE material_id = $id; DELETE FROM course_materials WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>这门课当前可用资料的指纹。增删资料后指纹变化，依赖旧资料的答案不再命中缓存。</summary>
    public async Task<string> FingerprintAsync(string course, CancellationToken cancellationToken = default)
    {
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT content_hash FROM course_materials WHERE course IN ('', $course) ORDER BY content_hash;";
        command.Parameters.AddWithValue("$course", QuestionKeyBuilder.CourseName(course));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var hashes = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) hashes.Add(reader.GetString(0));
        return string.Join(',', hashes);
    }

    public async Task<IReadOnlyList<EvidenceItem>> SearchAsync(Question question, int limit = 4,
        CancellationToken cancellationToken = default)
    {
        HashSet<string> terms = SearchTerms(question.Title);
        if (terms.Count == 0) return [];
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.title, c.location, c.body FROM course_material_chunks c
            JOIN course_materials m ON m.id = c.material_id
            WHERE course_material_chunks MATCH $query AND m.course IN ('', $course)
            ORDER BY bm25(course_material_chunks) LIMIT 24;
            """;
        // 词只含汉字、字母和数字，加引号后不会被当成查询语法。
        command.Parameters.AddWithValue("$query", string.Join(" OR ", terms.Select(term => $"\"{term}\"")));
        command.Parameters.AddWithValue("$course", QuestionKeyBuilder.CourseName(question.Course));
        var found = new List<(double Coverage, string Title, string Location, string Body)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string body = reader.GetString(2);
                found.Add((Coverage(terms, body), reader.GetString(0), reader.GetString(1), body));
            }
        // 全文检索只要有一个词相同就会返回。覆盖太少的段落多半无关，不交给模型。
        return found.Where(row => row.Coverage >= 0.34).OrderByDescending(row => row.Coverage).Take(limit)
            .Select((row, index) => new EvidenceItem($"S{index + 1}", EvidenceItem.Material, row.Title, row.Location, row.Body))
            .ToList();
    }

    internal static HashSet<string> SearchTerms(string title)
    {
        string text = Regex.Replace(title, @"!\[img\]<[^>]*>", " ");
        text = Regex.Replace(text, "请|试|简述|试述|说明|画出|绘制|什么是|什么|为什么|如何|怎样|并且|以及|各自|分别|名词解释", " ");
        return QuestionBank.Terms(text);
    }

    internal static double Coverage(HashSet<string> terms, string text)
    {
        var found = QuestionBank.Terms(text);
        return terms.Count == 0 ? 0 : (double)terms.Count(found.Contains) / terms.Count;
    }

    private static IEnumerable<string> Split(string text)
    {
        text = Regex.Replace(text, @"[ \t\u00a0\u3000]+", " ").Trim();
        for (int start = 0; start < text.Length;)
        {
            int end = Math.Min(text.Length, start + ChunkLength);
            if (end < text.Length)
            {
                // 尽量在句末断开，并与下一段重叠一点，避免一句话被切成两半后引用不到。
                int stop = text.LastIndexOfAny(['。', '；', '\n'], end - 1, ChunkLength / 2);
                if (stop > start) end = stop + 1;
            }
            string chunk = text[start..end].Trim();
            if (chunk.Length > 0) yield return chunk;
            if (end >= text.Length) yield break;
            start = Math.Max(start + 1, end - ChunkOverlap);
        }
    }
}
