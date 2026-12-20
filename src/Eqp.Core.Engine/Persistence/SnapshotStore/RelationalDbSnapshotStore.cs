using Eqp.Core.Abstractions.Persistence;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Text.Json;

namespace Eqp.Core.Engine.Persistence;

/// <summary>
/// 单表多租户隔离存储：通过 namespace_name 隔离 ecid / alarms / recipes / spool_history 等所有模块
/// 内置 WAL 模式开启与进程内写串行锁，彻底消除高并发多线程下的 SQLITE_BUSY (Error 5) 锁定异常
/// </summary>
public sealed class RelationalDbSnapshotStore<TKey, TRecord> : IKeyValueSnapshotStore<TKey, TRecord>
    where TKey : notnull
{
    private readonly Func<DbConnection> _connectionFactory;
    private readonly string _namespace;
    private readonly Func<TKey, string> _keyFormatter;
    private readonly Func<string, TKey> _keyParser;
    private readonly object _writeLock = new();

    public RelationalDbSnapshotStore(
        Func<DbConnection> connectionFactory,
        string @namespace,
        Func<TKey, string> keyFormatter,
        Func<string, TKey> keyParser)
    {
        _connectionFactory = connectionFactory;
        _namespace = @namespace;
        _keyFormatter = keyFormatter;
        _keyParser = keyParser;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        lock (_writeLock)
        {
            using var conn = _connectionFactory();
            conn.Open();

            // 开启 SQLite WAL 模式，允许读写完全并发；非 SQLite 数据库若不支持会自动忽略
            try
            {
                using var pragmaCmd = conn.CreateCommand();
                pragmaCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
                pragmaCmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore if underlying DbConnection is PostgreSQL / SQL Server
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS gem_kv_snapshots (
                    namespace_name TEXT NOT NULL,
                    record_key TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    updated_at_utc TEXT NOT NULL,
                    PRIMARY KEY (namespace_name, record_key)
                );
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyDictionary<TKey, TRecord> LoadAll()
    {
        // WAL 模式下读操作无需获取 _writeLock，支持多线程完全并发读取
        var result = new Dictionary<TKey, TRecord>();
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT record_key, payload_json FROM gem_kv_snapshots WHERE namespace_name = @ns;";
        AddParam(cmd, "@ns", _namespace);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            TKey key = _keyParser(reader.GetString(0));
            var record = JsonSerializer.Deserialize<TRecord>(reader.GetString(1));
            if (record != null)
                result[key] = record;
        }
        return result;
    }

    public void SaveChanges(
        IReadOnlyCollection<KeyValuePair<TKey, TRecord>> changedItems,
        IReadOnlyDictionary<TKey, TRecord> fullSnapshot)
    {
        if (changedItems.Count == 0) return;

        // 进程内写事务串行化，避免 16 线程同时争抢 SQLite 单文件写锁触发 SQLITE_BUSY
        lock (_writeLock)
        {
            using var conn = _connectionFactory();
            conn.Open();
            using var tx = conn.BeginTransaction();
            try
            {
                string nowUtc = DateTime.UtcNow.ToString("O");
                foreach (var (key, record) in changedItems)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO gem_kv_snapshots (namespace_name, record_key, payload_json, updated_at_utc)
                        VALUES (@ns, @key, @payload, @at)
                        ON CONFLICT(namespace_name, record_key) DO UPDATE SET
                            payload_json = excluded.payload_json,
                            updated_at_utc = excluded.updated_at_utc;
                        """;

                    AddParam(cmd, "@ns", _namespace);
                    AddParam(cmd, "@key", _keyFormatter(key));
                    AddParam(cmd, "@payload", JsonSerializer.Serialize(record));
                    AddParam(cmd, "@at", nowUtc);
                    cmd.ExecuteNonQuery();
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

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
