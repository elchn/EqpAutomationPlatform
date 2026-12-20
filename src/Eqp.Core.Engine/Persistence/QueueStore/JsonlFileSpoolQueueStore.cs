using Eqp.Core.Abstractions.Persistence;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eqp.Core.Engine.Persistence;

/// <summary>
/// 原语 2 的本地 JSONL 有界 FIFO 队列实现（支持容量淘汰、按 SequenceId 精准移除头部、原子压缩）
/// </summary>
public sealed class JsonlFilePersistentQueueStore<TItem> : IPersistentQueueStore<TItem>
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly List<TItem> _cache = new();
    private static readonly PropertyInfo? SeqProp = typeof(TItem).GetProperty("SequenceId");

    public JsonlFilePersistentQueueStore(string filePath, JsonSerializerOptions? jsonOptions = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));

        _filePath = filePath;
        _jsonOptions = jsonOptions ?? PersistenceJsonDefaults.CreateOptions();

        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        LoadFromDiskIntoCache();
    }

    private void LoadFromDiskIntoCache()
    {
        _cache.Clear();
        if (!File.Exists(_filePath)) return;

        foreach (var line in File.ReadLines(_filePath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var item = JsonSerializer.Deserialize<TItem>(line, _jsonOptions);
                if (item is not null) _cache.Add(item);
            }
            catch (JsonException) { /* 忽略半截损坏尾行 */ }
        }
    }

    public IReadOnlyList<TItem> LoadAll()
    {
        lock (_lock)
        {
            return _cache.ToArray();
        }
    }

    public void Enqueue(TItem item, int maxCapacity, bool overwriteOnFull, out bool evictedOldest)
    {
        lock (_lock)
        {
            evictedOldest = false;

            if (_cache.Count >= maxCapacity)
            {
                if (!overwriteOnFull)
                    return;

                while (_cache.Count >= maxCapacity && _cache.Count > 0)
                {
                    _cache.RemoveAt(0);
                    evictedOldest = true;
                }

                _cache.Add(item);
                RewriteFileAtomicLocked();
            }
            else
            {
                _cache.Add(item);
                string line = JsonSerializer.Serialize(item, _jsonOptions) + Environment.NewLine;
                File.AppendAllText(_filePath, line, Encoding.UTF8);
            }
        }
    }

    public void RemoveHead(long sequenceId)
    {
        lock (_lock)
        {
            if (_cache.Count == 0) return;

            int removeIndex = -1;
            if (SeqProp != null)
            {
                removeIndex = _cache.FindIndex(x => Convert.ToInt64(SeqProp.GetValue(x)) == sequenceId);
            }
            else
            {
                removeIndex = 0;
            }

            if (removeIndex >= 0)
            {
                _cache.RemoveAt(removeIndex);
                RewriteFileAtomicLocked();
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
            if (File.Exists(_filePath))
                File.Delete(_filePath);
        }
    }

    private void RewriteFileAtomicLocked()
    {
        string tempPath = _filePath + ".tmp";
        using (var writer = new StreamWriter(tempPath, append: false, Encoding.UTF8))
        {
            foreach (var entry in _cache)
            {
                writer.WriteLine(JsonSerializer.Serialize(entry, _jsonOptions));
            }
            writer.Flush();
        }
        File.Move(tempPath, _filePath, overwrite: true);
    }
}

internal static class PersistenceJsonDefaults
{
    public static JsonSerializerOptions CreateOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Converters = { new SecsDynamicObjectJsonConverter() }
    };

    private sealed class SecsDynamicObjectJsonConverter : JsonConverter<object>
    {
        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    return null;
                case JsonTokenType.True:
                    return true;
                case JsonTokenType.False:
                    return false;
                case JsonTokenType.String:
                    return reader.GetString()!;
                case JsonTokenType.Number:
                    if (reader.TryGetUInt32(out uint u32)) return u32;
                    if (reader.TryGetInt32(out int i32)) return i32;
                    if (reader.TryGetInt64(out long i64)) return i64;
                    return reader.GetDouble();
                case JsonTokenType.StartArray:
                    var list = new List<object>();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        var item = Read(ref reader, typeof(object), options);
                        if (item != null) list.Add(item);
                    }
                    return list;
                case JsonTokenType.StartObject:
                    var rawEntries = new List<(string Key, object? Val)>();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        string propName = reader.GetString()!;
                        reader.Read();
                        object? val = Read(ref reader, typeof(object), options);
                        rawEntries.Add((propName, val));
                    }

                    // 若所有键均可解析为整数（如 S6,F11 的 REPORTS 字典），自动还原为 Dictionary<int, object>
                    if (rawEntries.Count > 0 && rawEntries.All(e => int.TryParse(e.Key, out _)))
                    {
                        var intDict = new Dictionary<int, object>();
                        foreach (var (k, v) in rawEntries)
                            intDict[int.Parse(k)] = v!;
                        return intDict;
                    }

                    var strDict = new Dictionary<string, object>();
                    foreach (var (k, v) in rawEntries)
                        strDict[k] = v!;
                    return strDict;
                default:
                    throw new JsonException($"Unsupported token type: {reader.TokenType}");
            }
        }

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            if (value is System.Collections.IDictionary dict)
            {
                writer.WriteStartObject();
                foreach (System.Collections.DictionaryEntry entry in dict)
                {
                    writer.WritePropertyName(entry.Key?.ToString() ?? string.Empty);
                    if (entry.Value is null) writer.WriteNullValue();
                    else JsonSerializer.Serialize(writer, entry.Value, entry.Value.GetType(), options);
                }
                writer.WriteEndObject();
                return;
            }

            JsonSerializer.Serialize(writer, value, value.GetType(), options);
        }
    }
}