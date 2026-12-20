using System;
using System.Collections.Generic;
using System.Text;

namespace Eqp.Core.Abstractions.Persistence;

/// <summary>
/// 原语 1：通用键值快照仓储（适用于配置、状态掩码、配方、Spooling H* 深历史）
/// </summary>
public interface IKeyValueSnapshotStore<TKey, TRecord> where TKey : notnull
{
    IReadOnlyDictionary<TKey, TRecord> LoadAll();

    void SaveChanges(
        IReadOnlyCollection<KeyValuePair<TKey, TRecord>> changedItems,
        IReadOnlyDictionary<TKey, TRecord> fullSnapshot);
}

/// <summary>
/// 原语 2：掉电非易失有界 FIFO 队列契约（专用于 Spooling 消息缓存与按序回放）
/// </summary>
public interface IPersistentQueueStore<TItem>
{
    IReadOnlyList<TItem> LoadAll();

    void Enqueue(TItem item, int maxCapacity, bool overwriteOnFull, out bool evictedOldest);

    void RemoveHead(long sequenceId);

    void Clear();
}

/// <summary>
/// 原语 3：只追加不可变流水日志契约（专用于审计追踪与历史报警归档）
/// </summary>
public interface IAppendOnlyLogStore<TEntry>
{
    void Append(TEntry entry);

    IReadOnlyList<TEntry> Query(DateTime fromUtc, DateTime toUtc, int limit = 500);
}