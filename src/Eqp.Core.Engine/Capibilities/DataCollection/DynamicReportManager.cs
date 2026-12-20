using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Abstractions.Persistence;

namespace Eqp.Core.Engine.Capibilities.DataCollection;

/// <summary>
/// 实现 E30 §4.2.1 & §4.2.2：支持 S2F33/35/37 动态配置、S6F11 瞬时报告组装、S6F15/19 被动查询及通用快照持久化
/// </summary>
public sealed class DynamicReportManager
{
    private const string SnapshotKey = "active_report_config";

    private readonly IVariableRegistry _registry;
    private readonly IKeyValueSnapshotStore<string, ReportConfigSnapshot> _snapshotStore;
    private readonly object _configLock = new();

    private Dictionary<uint, List<uint>> _reportDefinitions = new(); // RPTID -> VIDs
    private Dictionary<uint, List<uint>> _eventReportLinks = new();  // CEID -> RPTIDs
    private HashSet<uint> _enabledCeids = new();
    private readonly Dictionary<uint, EventReportOutboxPayload> _lastEventReports = new();
    private uint _nextDataId;

    public DynamicReportManager(
        IVariableRegistry registry,
        IKeyValueSnapshotStore<string, ReportConfigSnapshot> snapshotStore)
    {
        _registry = registry;
        _snapshotStore = snapshotStore;
        RestoreFromPersistentStore();
    }

    private void RestoreFromPersistentStore()
    {
        var all = _snapshotStore.LoadAll();
        if (all.TryGetValue(SnapshotKey, out var saved))
        {
            lock (_configLock)
            {
                _reportDefinitions = saved.ReportDefinitions.ToDictionary(k => k.Key, v => new List<uint>(v.Value));
                _eventReportLinks = saved.EventReportLinks.ToDictionary(k => k.Key, v => new List<uint>(v.Value));
                _enabledCeids = new HashSet<uint>(saved.EnabledCeids);
            }
        }
    }

    /// <summary>
    /// 响应 Host S2,F33 (Define Report): 定义或清空报告
    /// </summary>
    public byte DefineReports(IReadOnlyDictionary<uint, List<uint>> definitions, bool deleteAllIfEmpty)
    {
        lock (_configLock)
        {
            if (deleteAllIfEmpty && definitions.Count == 0)
            {
                _reportDefinitions.Clear();
                _eventReportLinks.Clear(); // E30: 删除全部报告时同步解除关联
            }
            else
            {
                // 先全量校验，保证原子性（避免部分写入后才发现某个 VID 不存在）
                foreach (var (_, vids) in definitions)
                {
                    foreach (var vid in vids)
                    {
                        if (!_registry.TryGetMetadata(vid, out _))
                            return 4; // DRACK = 4: 至少一个 VID 不存在
                    }
                }

                foreach (var (rptid, vids) in definitions)
                {
                    if (vids.Count == 0)
                    {
                        _reportDefinitions.Remove(rptid);
                        foreach (var links in _eventReportLinks.Values)
                            links.Remove(rptid);
                    }
                    else
                    {
                        _reportDefinitions[rptid] = new List<uint>(vids);
                    }
                }
            }

            SaveSnapshotLocked();
            return 0; // DRACK = 0: Accept
        }
    }

    /// <summary>
    /// 响应 Host S2,F35 (Link Event Report)
    /// </summary>
    public byte LinkEventReports(IReadOnlyDictionary<uint, List<uint>> links)
    {
        lock (_configLock)
        {
            // 先全量校验 RPTID 存在性，保证原子性
            foreach (var (_, rptids) in links)
            {
                foreach (var rptid in rptids)
                {
                    if (!_reportDefinitions.ContainsKey(rptid))
                        return 4; // LRACK = 4: 至少一个 RPTID 未定义
                }
            }

            foreach (var (ceid, rptids) in links)
            {
                if (rptids.Count == 0)
                    _eventReportLinks.Remove(ceid);
                else
                    _eventReportLinks[ceid] = new List<uint>(rptids);
            }

            SaveSnapshotLocked();
            return 0; // LRACK = 0: Accept
        }
    }

    /// <summary>
    /// 响应 Host S2,F37 (Enable/Disable Event Report)
    /// </summary>
    public byte SetEventReportingEnabled(bool enable, IReadOnlyCollection<uint> ceids, bool applyToAllIfEmpty)
    {
        lock (_configLock)
        {
            if (applyToAllIfEmpty && ceids.Count == 0)
            {
                if (!enable) _enabledCeids.Clear();
                else foreach (var ceid in _eventReportLinks.Keys) _enabledCeids.Add(ceid);
            }
            else
            {
                foreach (var ceid in ceids)
                {
                    if (enable) _enabledCeids.Add(ceid);
                    else _enabledCeids.Remove(ceid);
                }
            }

            SaveSnapshotLocked();
            return 0; // ERACK = 0: Accept
        }
    }

    /// <summary>
    /// 事件触发瞬间立即采样并构建 S6,F11 报告（若该 CEID 未使能则返回 null）
    /// </summary>
    public EventReportOutboxPayload? BuildEventReportOnTrigger(CollectionEventTriggerPayload trigger)
    {
        lock (_configLock)
        {
            if (!_enabledCeids.Contains(trigger.Ceid))
                return null;

            var blocks = new List<ReportDataBlock>();
            if (_eventReportLinks.TryGetValue(trigger.Ceid, out var rptids))
            {
                foreach (var rptid in rptids)
                {
                    if (_reportDefinitions.TryGetValue(rptid, out var vids))
                    {
                        var values = SampleVariables(vids, trigger.DiscreteDvValues);
                        blocks.Add(new ReportDataBlock(rptid, values));
                    }
                }
            }

            var dataId = Interlocked.Increment(ref _nextDataId);
            var payload = new EventReportOutboxPayload(dataId, trigger.Ceid, blocks);
            _lastEventReports[trigger.Ceid] = payload;
            return payload;
        }
    }

    /// <summary>
    /// 响应 Host S6,F15 (Event Report Request): 查询指定 CEID 最近一次触发的事件报告
    /// </summary>
    public EventReportOutboxPayload? QueryLastEventReport(uint ceid)
    {
        lock (_configLock)
        {
            return _lastEventReports.TryGetValue(ceid, out var payload) ? payload : null;
        }
    }

    /// <summary>
    /// 响应 Host S6,F19 (Individual Report Request): 实时查询指定 RPTID 变量值
    /// </summary>
    public ReportDataBlock? QueryIndividualReport(uint rptid)
    {
        lock (_configLock)
        {
            if (!_reportDefinitions.TryGetValue(rptid, out var vids))
                return null;

            var values = SampleVariables(vids, discreteDvValues: null, allowMissingDv: true);
            return new ReportDataBlock(rptid, values);
        }
    }

    private List<object> SampleVariables(
        IEnumerable<uint> vids,
        IReadOnlyDictionary<uint, object>? discreteDvValues,
        bool allowMissingDv = false)
    {
        var result = new List<object>();
        foreach (var vid in vids)
        {
            if (discreteDvValues != null && discreteDvValues.TryGetValue(vid, out var dvVal))
            {
                result.Add(dvVal);
            }
            else if (allowMissingDv && _registry.TryGetMetadata(vid, out var meta) && meta.Class == VariableClass.DVVAL)
            {
                result.Add(Array.Empty<object>()); // E30 §4.2.2.3 零长度项规范
            }
            else
            {
                result.Add(_registry.GetValue(vid));
            }
        }
        return result;
    }

    private void SaveSnapshotLocked()
    {
        var snapshot = new ReportConfigSnapshot(
            _reportDefinitions.ToDictionary(k => k.Key, v => new List<uint>(v.Value)),
            _eventReportLinks.ToDictionary(k => k.Key, v => new List<uint>(v.Value)),
            new HashSet<uint>(_enabledCeids));

        var entry = new KeyValuePair<string, ReportConfigSnapshot>(SnapshotKey, snapshot);
        _snapshotStore.SaveChanges(new[] { entry }, new Dictionary<string, ReportConfigSnapshot> { [SnapshotKey] = snapshot });
    }
}
