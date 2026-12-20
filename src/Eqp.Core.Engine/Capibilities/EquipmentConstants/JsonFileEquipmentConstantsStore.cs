using Eqp.Core.Abstractions.EqupimentConstants;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Eqp.Core.Engine.Capibilities.EquipmentConstants;

public sealed class JsonFileEquipmentConstantsStore : IEquipmentConstantsStore
{
    private readonly string _filePath;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public JsonFileEquipmentConstantsStore(string filePath = "gem_ecid.json")
    {
        _filePath = filePath;
    }

    public void SaveChanges(
        IReadOnlyCollection<PersistedConstantRecord> changedRecords,
        IReadOnlyDictionary<uint, PersistedConstantRecord> fullSnapshot)
    {
        string tempPath = _filePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(fullSnapshot, JsonOpts));
        File.Move(tempPath, _filePath, overwrite: true);
    }

    public IReadOnlyDictionary<uint, PersistedConstantRecord> LoadAll()
    {
        if (!File.Exists(_filePath))
            return new Dictionary<uint, PersistedConstantRecord>();

        string json = File.ReadAllText(_filePath);
        return JsonSerializer.Deserialize<Dictionary<uint, PersistedConstantRecord>>(json)
               ?? new Dictionary<uint, PersistedConstantRecord>();
    }
}
