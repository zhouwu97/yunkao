using Microsoft.Data.Sqlite;

namespace YunKao.Core.Services;

/// <summary>打开数据库连接，首次使用时建表。各存储共用一个数据库文件，但只管理自己的表。</summary>
internal sealed class SqliteFile(string path, string schema)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _ready;

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (!_ready) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (_ready) return connection;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_ready) return connection;
                await using var command = connection.CreateCommand();
                command.CommandText = schema;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                _ready = true;
            }
            finally { _gate.Release(); }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
