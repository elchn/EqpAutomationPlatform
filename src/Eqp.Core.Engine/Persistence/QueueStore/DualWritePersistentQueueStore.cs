using Eqp.Core.Abstractions.Persistence;

namespace Eqp.Core.Engine.Persistence;

/// <summary>
/// 双写平滑迁移队列仓储：首次加载若主库为空且旧 JSONL 存在数据，自动将历史队列迁入主库；运行期双写保持零停机回滚能力
/// </summary>
public sealed class DualWritePersistentQueueStore<TItem> : IPersistentQueueStore<TItem>
{
    private readonly IPersistentQueueStore<TItem> _primary;
    private readonly IPersistentQueueStore<TItem> _secondary;
    private readonly object _syncLock = new();

    public DualWritePersistentQueueStore(
        IPersistentQueueStore<TItem> primary,
        IPersistentQueueStore<TItem> secondary)
    {
        _primary = primary;
        _secondary = secondary;
    }

    public IReadOnlyList<TItem> LoadAll()
    {
        lock (_syncLock)
        {
            var primaryItems = _primary.LoadAll();
            if (primaryItems.Count > 0)
                return primaryItems;

            var secondaryItems = _secondary.LoadAll();
            if (secondaryItems.Count > 0)
            {
                foreach (var item in secondaryItems)
                {
                    _primary.Enqueue(item, int.MaxValue, overwriteOnFull: false, out _);
                }
                return secondaryItems;
            }

            return Array.Empty<TItem>();
        }
    }

    public void Enqueue(TItem item, int maxCapacity, bool overwriteOnFull, out bool evictedOldest)
    {
        lock (_syncLock)
        {
            _primary.Enqueue(item, maxCapacity, overwriteOnFull, out evictedOldest);
            _secondary.Enqueue(item, maxCapacity, overwriteOnFull, out _);
        }
    }

    public void RemoveHead(long sequenceId)
    {
        lock (_syncLock)
        {
            _primary.RemoveHead(sequenceId);
            _secondary.RemoveHead(sequenceId);
        }
    }

    public void Clear()
    {
        lock (_syncLock)
        {
            _primary.Clear();
            _secondary.Clear();
        }
    }
}
