using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Eqp.Core.Abstractions.EquipmentConstants;

/// <summary>
/// 与存储介质无关的标准化持久化记录（JSON、SQLite、PostgreSQL 通用）
/// </summary>
public sealed record PersistedConstantRecord(
    uint Ecid,
    string SerializedValue,
    string TypeCode,
    string UpdatedBy,
    DateTime UpdatedAtUtc);

/// <summary>
/// 统一的可插拔持久化仓储契约
/// </summary>
public interface IEquipmentConstantsStore
{
    /// <summary>
    /// 原子保存全量或变更快照（数据库实现可使用单事务 UPSERT，文件实现可使用临时文件原子替换）
    /// </summary>
    void SaveChanges(
        IReadOnlyCollection<PersistedConstantRecord> changedRecords,
        IReadOnlyDictionary<uint, PersistedConstantRecord> fullSnapshot);

    /// <summary>
    /// 启动时加载全部历史持久化记录（返回空字典或 null 表示首次冷启动）
    /// </summary>
    IReadOnlyDictionary<uint, PersistedConstantRecord> LoadAll();
}

/// <summary>
/// 强类型值 <-> 跨存储介质字符串 编解码器（确保 int/uint/double/bool/string/数组 跨数据库不丢失精度）
/// </summary>
public static class ConstantValueCodec
{
    public static PersistedConstantRecord Encode(uint ecid, object value, Type dataType, string source)
    {
        string serialized = value switch
        {
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            string str => str,
            _ => JsonSerializer.Serialize(value, dataType)
        };

        return new PersistedConstantRecord(
            Ecid: ecid,
            SerializedValue: serialized,
            TypeCode: dataType.FullName ?? dataType.Name,
            UpdatedBy: source,
            UpdatedAtUtc: DateTime.UtcNow);
    }

    public static bool TryDecode(PersistedConstantRecord record, Type expectedType, out object? value)
    {
        value = null;
        try
        {
            if (expectedType == typeof(string))
            {
                value = record.SerializedValue;
                return true;
            }
            if (expectedType == typeof(uint))
            {
                value = uint.Parse(record.SerializedValue, CultureInfo.InvariantCulture);
                return true;
            }
            if (expectedType == typeof(int))
            {
                value = int.Parse(record.SerializedValue, CultureInfo.InvariantCulture);
                return true;
            }
            if (expectedType == typeof(double))
            {
                value = double.Parse(record.SerializedValue, CultureInfo.InvariantCulture);
                return true;
            }
            if (expectedType == typeof(bool))
            {
                value = bool.Parse(record.SerializedValue);
                return true;
            }
            if (expectedType == typeof(byte))
            {
                value = byte.Parse(record.SerializedValue, CultureInfo.InvariantCulture);
                return true;
            }

            value = JsonSerializer.Deserialize(record.SerializedValue, expectedType);
            return value != null;
        }
        catch
        {
            return false;
        }
    }
}