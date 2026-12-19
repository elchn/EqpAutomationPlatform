using System.Collections.Concurrent;
using Eqp.Core.Abstractions.DataCollection;

namespace Eqp.Core.Engine.Capabilities.DataCollection;

public sealed class LimitsMonitor
{
    private readonly IVariableRegistry _registry;
    private readonly IDataCollectionStore _store;
    private readonly Action<uint, IReadOnlyList<uint>, byte> _onZoneTransition; // (VID, CrossedLimitIds, TransitionType)

    private readonly ConcurrentDictionary<uint, VariableLimitTracker> _trackers = new();

    public LimitsMonitor(
        IVariableRegistry registry,
        IDataCollectionStore store,
        Action<uint, IReadOnlyList<uint>, byte> onZoneTransition)
    {
        _registry = registry;
        _store = store;
        _onZoneTransition = onZoneTransition;

        RestoreFromPersistentStore();
        _registry.VariableValueChanged += OnVariableValueChanged;
    }

    private void RestoreFromPersistentStore()
    {
        var saved = _store.LoadLimitsConfig();
        foreach (var (vid, specs) in saved)
        {
            var tracker = _trackers.GetOrAdd(vid, _ => new VariableLimitTracker());
            tracker.ConfigureLimits(specs);
        }
    }

    /// <summary>
    /// 响应 Host S2,F45 (Define Variable Limit Attributes)
    /// </summary>
    public bool DefineLimits(uint vid, IReadOnlyList<VariableLimitSpec> specs)
    {
        // E30 §4.2.4.3.2 合法性校验: LIMITMAX >= UPPERDB >= LOWERDB >= LIMITMIN，且必须成对定义或成对未定义
        foreach (var s in specs)
        {
            if (s.LowerDb.HasValue != s.UpperDb.HasValue) return false;
            if (s.LowerDb.HasValue && s.UpperDb.HasValue)
            {
                if (!(s.LimitMax >= s.UpperDb.Value && s.UpperDb.Value >= s.LowerDb.Value && s.LowerDb.Value >= s.LimitMin))
                    return false;
            }
        }

        var tracker = _trackers.GetOrAdd(vid, _ => new VariableLimitTracker());
        tracker.ConfigureLimits(specs);

        // 若当前已有最新采样值，立即评估初始区间（如死区内进入 NO_ZONE）
        try
        {
            var currentVal = Convert.ToDouble(_registry.GetValue(vid));
            tracker.Evaluate(currentVal, emitEvents: false);
        }
        catch { /* 忽略初始无值状态 */ }

        PersistLimitsAsync();
        return true;
    }

    private void OnVariableValueChanged(uint vid, object rawValue)
    {
        if (!_trackers.TryGetValue(vid, out var tracker))
            return;

        double numericVal = rawValue is bool b ? (b ? 1.0 : 0.0) : Convert.ToDouble(rawValue);
        var transitions = tracker.Evaluate(numericVal, emitEvents: true);

        // E30 §4.2.4.2: 支持单次采样同时跨越多个相同或相近限值合并上报 EventLimit 列表
        foreach (var group in transitions.GroupBy(t => t.TransitionType))
        {
            var limitIds = group.Select(g => g.LimitId).ToList();
            _onZoneTransition(vid, limitIds, group.Key);
        }
    }

    private void PersistLimitsAsync()
    {
        var snapshot = _trackers.ToDictionary(k => k.Key, v => v.Value.GetSpecsSnapshot());
        _ = _store.SaveLimitsConfigAsync(snapshot);
    }

    private sealed class VariableLimitTracker
    {
        private readonly object _lock = new();
        private readonly Dictionary<uint, (VariableLimitSpec Spec, LimitZoneState State)> _limits = new();

        public void ConfigureLimits(IReadOnlyList<VariableLimitSpec> specs)
        {
            lock (_lock)
            {
                if (specs.Count == 0)
                {
                    _limits.Clear();
                    return;
                }

                foreach (var spec in specs)
                {
                    var initialState = spec.LowerDb.HasValue ? LimitZoneState.NoZone : LimitZoneState.Disabled;
                    _limits[spec.LimitId] = (spec, initialState);
                }
            }
        }

        public List<(uint LimitId, byte TransitionType)> Evaluate(double val, bool emitEvents)
        {
            var triggered = new List<(uint LimitId, byte TransitionType)>();

            lock (_lock)
            {
                foreach (var limitId in _limits.Keys.ToList())
                {
                    var (spec, state) = _limits[limitId];
                    if (state == LimitZoneState.Disabled || !spec.LowerDb.HasValue || !spec.UpperDb.HasValue)
                        continue;

                    double upper = spec.UpperDb.Value;
                    double lower = spec.LowerDb.Value;
                    LimitZoneState nextState = state;

                    // E30 Table 4.2 状态迁移规则与死区滞回保护
                    if (val >= upper && state != LimitZoneState.AboveLimit)
                    {
                        nextState = LimitZoneState.AboveLimit;
                        if (emitEvents) triggered.Add((limitId, 0)); // TransitionType = 0: Lower -> Upper
                    }
                    else if (val <= lower && state != LimitZoneState.BelowLimit)
                    {
                        nextState = LimitZoneState.BelowLimit;
                        if (emitEvents) triggered.Add((limitId, 1)); // TransitionType = 1: Upper -> Lower
                    }

                    _limits[limitId] = (spec, nextState);
                }
            }

            return triggered;
        }

        public List<VariableLimitSpec> GetSpecsSnapshot()
        {
            lock (_lock) return _limits.Values.Select(v => v.Spec).ToList();
        }
    }
}
