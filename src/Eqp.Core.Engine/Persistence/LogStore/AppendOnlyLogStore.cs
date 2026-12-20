using Eqp.Core.Abstractions.Persistence;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Text;
using System.Text.Json;

namespace Eqp.Core.Engine.Persistence;

/// <summary>
/// 关系型数据库只追加流水实现（适用于 ECID 审计追踪、历史报警记录）
/// </summary>
public sealed class RelationalDbAppendLogStore<TEntry> : IAppendOnlyLogStore<TEntry>
{
    private readonly Func<DbConnection> _connectionFactory;
    private readonly string _category;
    private readonly Func<TEntry, DateTime> _timestampSelector;

    public RelationalDbAppendLogStore(
        Func<DbConnection> connectionFactory,
        string category,
        Func<TEntry, DateTime> timestampSelector)
    {
        _connectionFactory = connectionFactory;
        _category = category;
        _timestampSelector = timestampSelector;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS gem_append_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                category TEXT NOT NULL,
                occurred_at_utc TEXT NOT NULL,
                payload_json TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_gem_logs_cat_time ON gem_append_logs(category, occurred_at_utc);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Append(TEntry entry)
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO gem_append_logs (category, occurred_at_utc, payload_json)
            VALUES (@cat, @ts, @payload);
            """;
        AddParam(cmd, "@cat", _category);
        AddParam(cmd, "@ts", _timestampSelector(entry).ToUniversalTime().ToString("O"));
        AddParam(cmd, "@payload", JsonSerializer.Serialize(entry));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<TEntry> Query(DateTime fromUtc, DateTime toUtc, int limit = 500)
    {
        var results = new List<TEntry>();
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT payload_json FROM gem_append_logs
            WHERE category = @cat AND occurred_at_utc >= @from AND occurred_at_utc <= @to
            ORDER BY occurred_at_utc DESC LIMIT @lim;
            """;
        AddParam(cmd, "@cat", _category);
        AddParam(cmd, "@from", fromUtc.ToUniversalTime().ToString("O"));
        AddParam(cmd, "@to", toUtc.ToUniversalTime().ToString("O"));
        AddParam(cmd, "@lim", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var item = JsonSerializer.Deserialize<TEntry>(reader.GetString(0));
            if (item != null) results.Add(item);
        }
        return results;
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
