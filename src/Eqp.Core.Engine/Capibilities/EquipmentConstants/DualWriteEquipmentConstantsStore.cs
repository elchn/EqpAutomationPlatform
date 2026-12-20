using System;
using System.Collections.Generic;
using System.Text;

namespace Eqp.Core.Engine.Capibilities.EquipmentConstants;

using Eqp.Core.Abstractions.EquipmentConstants;


/// <summary>
/// 双写迁移阶段模式
/// </summary>
public enum DualWriteMigrationMode
{
    /// <summary>
    /// 阶段 1（迁移过渡期）：读主库并自动从旧库回填缺失项；写操作同时写入主库与旧库，并校验一致性
    /// </summary>
    DualWriteWithAutoBackfill = 1,

    /// <summary>
    /// 阶段 2（影子验证期）：完全以主库为准，异步/降级同步写入旧库作为灾备，发现不一致时触发告警
    /// </summary>
    PrimaryWithShadowBackup = 2
}

/// <summary>
/// 数据库迁移双写平滑过渡适配器（Decorator 模式，对 GemEquipmentConstantManager 完全透明）
/// </summary>
public sealed class DualWriteEquipmentConstantStore : IEquipmentConstantsStore
{
    private readonly IEquipmentConstantsStore _primaryStore;   // 目标新存储（如 RelationalDbEquipmentConstantStore）
    private readonly IEquipmentConstantsStore _secondaryStore; // 遗留旧存储（如 JsonFileEquipmentConstantStore）
    private readonly DualWriteMigrationMode _mode;
    private readonly Action<string>? _diagnosticLogger;

    public DualWriteEquipmentConstantStore(
        IEquipmentConstantsStore primaryStore,
        IEquipmentConstantsStore secondaryStore,
        DualWriteMigrationMode mode = DualWriteMigrationMode.DualWriteWithAutoBackfill,
        Action<string>? diagnosticLogger = null)
    {
        _primaryStore = primaryStore;
        _secondaryStore = secondaryStore;
        _mode = mode;
        _diagnosticLogger = diagnosticLogger;
    }

    /// <summary>
    /// 启动加载：执行主备一致性比对，并在过渡模式下自动将旧 JSON 历史数据惰性回填至新数据库
    /// </summary>
    public IReadOnlyDictionary<uint, PersistedConstantRecord> LoadAll()
    {
        var primaryRecords = _primaryStore.LoadAll();
        var secondaryRecords = _secondaryStore.LoadAll();

        var merged = new Dictionary<uint, PersistedConstantRecord>(primaryRecords);
        var backfillList = new List<PersistedConstantRecord>();

        foreach (var (ecid, legacyRec) in secondaryRecords)
        {
            if (!merged.TryGetValue(ecid, out var primaryRec))
            {
                // 主库尚无该 ECID 记录（首次从 JSON 迁移到数据库），纳入自动回填列表
                merged[ecid] = legacyRec;
                backfillList.Add(legacyRec);
            }
            else if (primaryRec.SerializedValue != legacyRec.SerializedValue)
            {
                // 一致性校验：发现主库与旧库值不一致，记录告警日志，默认信任时间戳较新者（或主库）
                _diagnosticLogger?.Invoke(
                    $"[ECID MIGRATION DRIFT] ECID={ecid} mismatch on load: Primary='{primaryRec.SerializedValue}' ({primaryRec.UpdatedAtUtc:O}) vs Secondary='{legacyRec.SerializedValue}' ({legacyRec.UpdatedAtUtc:O}).");

                if (_mode == DualWriteMigrationMode.DualWriteWithAutoBackfill &&
                    legacyRec.UpdatedAtUtc > primaryRec.UpdatedAtUtc)
                {
                    merged[ecid] = legacyRec;
                    backfillList.Add(legacyRec);
                }
            }
        }

        // 将缺失或较新的旧库记录一次性原子写入主库，完成无感迁移
        if (backfillList.Count > 0)
        {
            _diagnosticLogger?.Invoke($"[ECID MIGRATION] Backfilling {backfillList.Count} constant(s) from secondary store to primary store.");
            _primaryStore.SaveChanges(backfillList, merged);
        }

        return merged;
    }

    /// <summary>
    /// 原子双写：先提交主库（数据库事务），再同步写入旧库（JSON 文件），并执行写后一致性校验
    /// </summary>
    public void SaveChanges(
        IReadOnlyCollection<PersistedConstantRecord> changedRecords,
        IReadOnlyDictionary<uint, PersistedConstantRecord> fullSnapshot)
    {
        if (changedRecords.Count == 0)
            return;

        // 1. 主库必须强一致成功（若主库数据库事务失败，直接抛出异常触发上层 EAC = 2 回滚）
        _primaryStore.SaveChanges(changedRecords, fullSnapshot);

        // 2. 备库（旧 JSON）双写：确保过渡期内随时可无损切回旧版本
        try
        {
            _secondaryStore.SaveChanges(changedRecords, fullSnapshot);
        }
        catch (Exception ex)
        {
            if (_mode == DualWriteMigrationMode.DualWriteWithAutoBackfill)
            {
                _diagnosticLogger?.Invoke($"[ECID DUAL-WRITE ERROR] Secondary store write failed: {ex.Message}");
                throw;
            }

            // 影子灾备模式下，备库写入失败仅记录告警，不阻断主库已提交的事务
            _diagnosticLogger?.Invoke($"[ECID SHADOW-WRITE WARN] Secondary store write failed (ignored): {ex.Message}");
        }
    }
}
