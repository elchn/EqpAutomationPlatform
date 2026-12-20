using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Text;
using Eqp.Core.Abstractions.EqupimentConstants;

namespace Eqp.Core.Engine.Capibilities.EquipmentConstants;

public sealed class RelationalDbEquipmentConstantsStore : IEquipmentConstantsStore
{
    private readonly Func<DbConnection> _connectionFactory;

    public RelationalDbEquipmentConstantsStore(Func<DbConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS gem_equipment_constants (
                ecid INTEGER PRIMARY KEY,
                serialized_value TEXT NOT NULL,
                type_code TEXT NOT NULL,
                updated_by TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void SaveChanges(
        IReadOnlyCollection<PersistedConstantRecord> changedRecords,
        IReadOnlyDictionary<uint, PersistedConstantRecord> fullSnapshot)
    {
        if (changedRecords.Count == 0) return;

        using var conn = _connectionFactory();
        conn.Open();
        using var tx = conn.BeginTransaction();

        try
        {
            foreach (var rec in changedRecords)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                // 标准 SQL UPSERT（兼容 SQLite 3.24+ & PostgreSQL 9.5+）
                cmd.CommandText = """
                    INSERT INTO gem_equipment_constants (ecid, serialized_value, type_code, updated_by, updated_at_utc)
                    VALUES (@ecid, @val, @type, @by, @at)
                    ON CONFLICT(ecid) DO UPDATE SET
                        serialized_value = excluded.serialized_value,
                        type_code = excluded.type_code,
                        updated_by = excluded.updated_by,
                        updated_at_utc = excluded.updated_at_utc;
                    """;

                AddParam(cmd, "@ecid", (long)rec.Ecid);
                AddParam(cmd, "@val", rec.SerializedValue);
                AddParam(cmd, "@type", rec.TypeCode);
                AddParam(cmd, "@by", rec.UpdatedBy);
                AddParam(cmd, "@at", rec.UpdatedAtUtc.ToString("O"));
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

    public IReadOnlyDictionary<uint, PersistedConstantRecord> LoadAll()
    {
        var result = new Dictionary<uint, PersistedConstantRecord>();
        using var conn = _connectionFactory();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ecid, serialized_value, type_code, updated_by, updated_at_utc FROM gem_equipment_constants;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            uint ecid = (uint)reader.GetInt64(0);
            result[ecid] = new PersistedConstantRecord(
                Ecid: ecid,
                SerializedValue: reader.GetString(1),
                TypeCode: reader.GetString(2),
                UpdatedBy: reader.GetString(3),
                UpdatedAtUtc: DateTime.Parse(reader.GetString(4)).ToUniversalTime());
        }

        return result;
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}

