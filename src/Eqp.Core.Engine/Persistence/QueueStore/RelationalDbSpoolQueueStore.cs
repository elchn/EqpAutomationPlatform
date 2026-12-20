using System.Data;
using System.Reflection;
using System.Text.Json;
using Eqp.Core.Abstractions.Persistence;

namespace Eqp.Core.Engine.Persistence;

/// <summary>
/// 原语 2 的关系型数据库有界 FIFO 队列实现（支持单事务容量淘汰与按 SequenceId 精准移除头部）
/// </summary>
public sealed class RelationalDbPersistentQueueStore<TItem> : IPersistentQueueStore<TItem>
{
    private readonly Func<IDbConnection> _connectionFactory;
    private readonly string _tableName;
    private readonly object _dbLock = new();
    private readonly JsonSerializerOptions _jsonOptions;
    private static readonly PropertyInfo? SeqProp = typeof(TItem).GetProperty("SequenceId");

    public RelationalDbPersistentQueueStore(
        Func<IDbConnection> connectionFactory,
        string tableName,
        JsonSerializerOptions? jsonOptions = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _tableName = SanitizeIdentifier(tableName);
        _jsonOptions = jsonOptions ?? PersistenceJsonDefaults.CreateOptions();

        EnsureTableCreated();
    }

    private void EnsureTableCreated()
    {
        lock (_dbLock)
        {
            using var conn = _connectionFactory();
            if (conn.State != ConnectionState.Open) conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE IF NOT EXISTS {_tableName} (
                    RowId INTEGER PRIMARY KEY AUTOINCREMENT,
                    SequenceId INTEGER NOT NULL,
                    PayloadJson TEXT NOT NULL
                );";
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<TItem> LoadAll()
    {
        lock (_dbLock)
        {
            using var conn = _connectionFactory();
            if (conn.State != ConnectionState.Open) conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT PayloadJson FROM {_tableName} ORDER BY RowId ASC;";

            var result = new List<TItem>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var item = JsonSerializer.Deserialize<TItem>(reader.GetString(0), _jsonOptions);
                if (item is not null) result.Add(item);
            }
            return result;
        }
    }

    public void Enqueue(TItem item, int maxCapacity, bool overwriteOnFull, out bool evictedOldest)
    {
        lock (_dbLock)
        {
            evictedOldest = false;
            using var conn = _connectionFactory();
            if (conn.State != ConnectionState.Open) conn.Open();

            using var tx = conn.BeginTransaction();
            try
            {
                long currentCount;
                using (var countCmd = conn.CreateCommand())
                {
                    countCmd.Transaction = tx;
                    countCmd.CommandText = $"SELECT COUNT(1) FROM {_tableName};";
                    currentCount = Convert.ToInt64(countCmd.ExecuteScalar());
                }

                if (currentCount >= maxCapacity)
                {
                    if (!overwriteOnFull)
                    {
                        tx.Commit();
                        return;
                    }

                    long toDelete = currentCount - maxCapacity + 1;
                    using var delCmd = conn.CreateCommand();
                    delCmd.Transaction = tx;
                    delCmd.CommandText = $@"
                        DELETE FROM {_tableName}
                        WHERE RowId IN (SELECT RowId FROM {_tableName} ORDER BY RowId ASC LIMIT {toDelete});";
                    delCmd.ExecuteNonQuery();
                    evictedOldest = true;
                }

                long seqId = SeqProp != null ? Convert.ToInt64(SeqProp.GetValue(item)) : 0L;
                using (var insCmd = conn.CreateCommand())
                {
                    insCmd.Transaction = tx;
                    insCmd.CommandText = $"INSERT INTO {_tableName} (SequenceId, PayloadJson) VALUES (@seq, @payload);";

                    var pSeq = insCmd.CreateParameter();
                    pSeq.ParameterName = "@seq";
                    pSeq.Value = seqId;
                    insCmd.Parameters.Add(pSeq);

                    var pPayload = insCmd.CreateParameter();
                    pPayload.ParameterName = "@payload";
                    pPayload.Value = JsonSerializer.Serialize(item, _jsonOptions);
                    insCmd.Parameters.Add(pPayload);

                    insCmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    public void RemoveHead(long sequenceId)
    {
        lock (_dbLock)
        {
            using var conn = _connectionFactory();
            if (conn.State != ConnectionState.Open) conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {_tableName} WHERE SequenceId = @seq;";
            var pSeq = cmd.CreateParameter();
            pSeq.ParameterName = "@seq";
            pSeq.Value = sequenceId;
            cmd.Parameters.Add(pSeq);
            cmd.ExecuteNonQuery();
        }
    }

    public void Clear()
    {
        lock (_dbLock)
        {
            using var conn = _connectionFactory();
            if (conn.State != ConnectionState.Open) conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {_tableName};";
            cmd.ExecuteNonQuery();
        }
    }

    private static string SanitizeIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !name.All(c => char.IsLetterOrDigit(c) || c == '_'))
            throw new ArgumentException($"Invalid SQL table identifier: '{name}'.", nameof(name));
        return name;
    }
}
