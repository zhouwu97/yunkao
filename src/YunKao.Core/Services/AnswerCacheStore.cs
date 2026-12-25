using System.Text.Json;
using Microsoft.Data.Sqlite;
using YunKao.Core.Models;

namespace YunKao.Core.Services;

/// <summary>
/// 跨任务保存 AI 答案。只保存 AI 的作答，不保存平台答案。
/// 提示词、内置数据、模型或教材变化时缓存键随之变化，旧答案自然不再命中。
/// </summary>
public sealed class AnswerCacheStore(string databasePath)
{
    private readonly SqliteFile _file = new(databasePath, """
        CREATE TABLE IF NOT EXISTS ai_answer_cache (
            cache_key TEXT PRIMARY KEY,
            answer TEXT NOT NULL,
            analysis TEXT NOT NULL,
            diagram_svg TEXT NULL,
            provider TEXT NOT NULL,
            model TEXT NOT NULL,
            confidence REAL NOT NULL,
            verification_status TEXT NOT NULL,
            evidence_json TEXT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            hit_count INTEGER NOT NULL DEFAULT 0
        );
        """);

    // 整批题会同时读写。写入在本进程内排队，避免互相等锁。
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>读取并记一次命中。读取不加写锁，计数失败也不影响使用答案。</summary>
    public async Task<AiResult?> FindAsync(string key, CancellationToken cancellationToken = default)
    {
        AiResult result;
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT answer, analysis, diagram_svg, confidence, evidence_json FROM ai_answer_cache WHERE cache_key = $key;";
            command.Parameters.AddWithValue("$key", key);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
            // 不带用量。历史答案花掉的 Token 不能算进这次任务。
            result = new AiResult
            {
                Answer = reader.GetString(0),
                Analysis = reader.GetString(1),
                DiagramSvg = reader.IsDBNull(2) ? null : reader.GetString(2),
                Confidence = reader.GetDouble(3),
                Evidence = reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<AnswerEvidence>(reader.GetString(4)),
            };
        }
        try
        {
            await WriteAsync(connection, "UPDATE ai_answer_cache SET hit_count = hit_count + 1 WHERE cache_key = $key;",
                command => command.Parameters.AddWithValue("$key", key), cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException) { }
        return result;
    }

    private async Task WriteAsync(SqliteConnection connection, string sql, Action<SqliteCommand> bind, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            bind(command);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>重新作答时用新答案替换旧答案。</summary>
    public async Task SaveAsync(string key, AiResult result, CancellationToken cancellationToken = default)
    {
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, """
            INSERT INTO ai_answer_cache
                (cache_key, answer, analysis, diagram_svg, provider, model, confidence, verification_status, evidence_json, created_at, updated_at)
            VALUES ($key, $answer, $analysis, $diagram, $provider, $model, $confidence, $status, $evidence, $now, $now)
            ON CONFLICT(cache_key) DO UPDATE SET
                answer = excluded.answer, analysis = excluded.analysis, diagram_svg = excluded.diagram_svg,
                provider = excluded.provider, model = excluded.model, confidence = excluded.confidence,
                verification_status = excluded.verification_status, evidence_json = excluded.evidence_json,
                updated_at = excluded.updated_at, hit_count = 0;
            """, command =>
        {
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$answer", result.Answer);
            command.Parameters.AddWithValue("$analysis", result.Analysis);
            command.Parameters.AddWithValue("$diagram", (object?)result.DiagramSvg ?? DBNull.Value);
            command.Parameters.AddWithValue("$provider", result.Configuration?.Provider ?? "");
            command.Parameters.AddWithValue("$model", result.Configuration?.Model ?? "");
            command.Parameters.AddWithValue("$confidence", result.Confidence);
            command.Parameters.AddWithValue("$status", result.Evidence is { Supported: true } ? "supported" : "unverified");
            command.Parameters.AddWithValue("$evidence", result.Evidence is null
                ? DBNull.Value : JsonSerializer.Serialize(result.Evidence));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ai_answer_cache;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _file.OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, "DELETE FROM ai_answer_cache;", _ => { }, cancellationToken).ConfigureAwait(false);
    }
}
