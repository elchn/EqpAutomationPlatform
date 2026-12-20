using Eqp.Core.Abstractions.Persistence;
using System;
using System.Collections.Generic;
using System.Text;

namespace Eqp.Core.Engine.Persistence;

public enum DualWriteMigrationMode
{
    DualWriteWithAutoBackfill = 1, // 阶段 1：自动惰性回填 + 主备双写强一致
    PrimaryWithShadowBackup = 2    // 阶段 2：主库为准 + 备库影子灾备（备库异常仅告警不阻断）
}

public sealed class DualWriteSnapshotStore<TKey, TRecord> : IKeyValueSnapshotStore<TKey, TRecord>
    where TKey : notnull
{
    private readonly IKeyValueSnapshotStore<TKey, TRecord> _primaryStore;
    private readonly IKeyValueSnapshotStore<TKey, TRecord> _secondaryStore;
    private readonly DualWriteMigrationMode _mode;
    private readonly IEqualityComparer<TRecord> _valueComparer;
    private readonly Action<string>? _logger;

    public DualWriteSnapshotStore(
        IKeyValueSnapshotStore<TKey, TRecord> primaryStore,
        IKeyValueSnapshotStore<TKey, TRecord> secondaryStore,
        DualWriteMigrationMode mode = DualWriteMigrationMode.DualWriteWithAutoBackfill,
        IEqualityComparer<TRecord>? valueComparer = null,
        Action<string>? logger = null)
    {
        _primaryStore = primaryStore;
        _secondaryStore = secondaryStore;
        _mode = mode;
        _valueComparer = valueComparer ?? EqualityComparer<TRecord>.Default;
        _logger = logger;
    }

    public IReadOnlyDictionary<TKey, TRecord> LoadAll()
    {
        var primary = _primaryStore.LoadAll();
        var secondary = _secondaryStore.LoadAll();

        var merged = new Dictionary<TKey, TRecord>(primary);
        var backfill = new List<KeyValuePair<TKey, TRecord>>();

        foreach (var (key, legacyVal) in secondary)
        {
            if (!merged.TryGetValue(key, out var primaryVal))
            {
                merged[key] = legacyVal;
                backfill.Add(new KeyValuePair<TKey, TRecord>(key, legacyVal));
            }
            else if (!_valueComparer.Equals(primaryVal, legacyVal))
            {
                _logger?.Invoke($"[PERSISTENCE DRIFT] Key='{key}' mismatch between primary and secondary store.");
            }
        }

        if (backfill.Count > 0)
        {
            _logger?.Invoke($"[PERSISTENCE MIGRATION] Auto-backfilling {backfill.Count} item(s) to primary store.");
            _primaryStore.SaveChanges(backfill, merged);
        }

        return merged;
    }

    public void SaveChanges(
        IReadOnlyCollection<KeyValuePair<TKey, TRecord>> changedItems,
        IReadOnlyDictionary<TKey, TRecord> fullSnapshot)
    {
        if (changedItems.Count == 0) return;

        // 1. 主库优先提交
        _primaryStore.SaveChanges(changedItems, fullSnapshot);

        // 2. 备库同步双写
        try
        {
            _secondaryStore.SaveChanges(changedItems, fullSnapshot);
        }
        catch (Exception ex)
        {
            if (_mode == DualWriteMigrationMode.DualWriteWithAutoBackfill)
                throw;

            _logger?.Invoke($"[PERSISTENCE SHADOW WARN] Secondary write failed (ignored): {ex.Message}");
        }
    }
}
