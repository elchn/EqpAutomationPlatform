using Eqp.Core.Abstractions.Persistence;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Eqp.Core.Engine.Persistence;

public sealed class JsonFileSnapshotStore<TKey, TRecord> : IKeyValueSnapshotStore<TKey, TRecord>
    where TKey : notnull
{
    private readonly string _filePath;
    private readonly object _ioLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public JsonFileSnapshotStore(string filePath)
    {
        _filePath = filePath;
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    public IReadOnlyDictionary<TKey, TRecord> LoadAll()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_filePath))
                return new Dictionary<TKey, TRecord>();

            string json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<Dictionary<TKey, TRecord>>(json)
                   ?? new Dictionary<TKey, TRecord>();
        }
    }

    public void SaveChanges(
        IReadOnlyCollection<KeyValuePair<TKey, TRecord>> changedItems,
        IReadOnlyDictionary<TKey, TRecord> fullSnapshot)
    {
        lock (_ioLock)
        {
            // 先写临时文件再原子覆盖替换，杜绝掉电写一半导致文件损坏
            string tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(fullSnapshot, JsonOpts));
            File.Move(tempPath, _filePath, overwrite: true);
        }
    }
}
