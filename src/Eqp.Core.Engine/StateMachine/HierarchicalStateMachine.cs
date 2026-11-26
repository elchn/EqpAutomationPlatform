using Eqp.Core.Abstractions.Interfaces;
using Stateless;

namespace Eqp.Core.Engine.StateMachine;

public abstract class CompositeStateMachine<TState, TTrigger> : ICompositeStateMachine<TState, TTrigger>
    where TState : notnull
    where TTrigger : notnull
{
    protected readonly StateMachine<TState, TTrigger> Machine;
    protected readonly object StateLock = new();

    private readonly Dictionary<TState, IStateMachineNode> _attachedSubMachines = new();
    private readonly Dictionary<TState, TState> _deepHistory = new();
    private readonly Dictionary<TState, TState> _defaultLeaves = new();

    private string _lastPublishedPath = string.Empty;
    private bool _isSuspended;

    public abstract string NodeName { get; }

    public TState CurrentState
    {
        get { lock (StateLock) return Machine.State; }
    }

    public event Action<string>? StatePathChanged;

    protected CompositeStateMachine(TState initialState)
    {
        Machine = new StateMachine<TState, TTrigger>(initialState);
        _lastPublishedPath = initialState.ToString()!;

        // 本级状态跃迁时自动向外冒泡最新完整路径
        Machine.OnTransitioned(_ => BubblePathChanged());
    }

    /// <summary>
    /// 核心组装接口：将独立设计的子状态机挂载到本级的某个宿主状态上（支持无限层递归嵌套）
    /// </summary>
    public ICompositeStateMachine<TState, TTrigger> AttachSubMachine(TState hostState, IStateMachineNode subMachine)
    {
        lock (StateLock)
        {
            _attachedSubMachines[hostState] = subMachine;

            // 1. 订阅子状态机的路径变更事件，自动向更上层父机冒泡
            subMachine.StatePathChanged += _ =>
            {
                if (EqualityComparer<TState>.Default.Equals(CurrentState, hostState))
                {
                    BubblePathChanged();
                }
            };

            // 2. 自动绑定宿主状态的进入/退出生命周期钩子
            Machine.Configure(hostState)
                .OnEntry(() => subMachine.ActivateOrRestore())
                .OnExit(transition =>
                {
                    if (IsPauseTrigger(transition.Trigger))
                    {
                        subMachine.SuspendAndSnapshot();
                    }
                    else
                    {
                        subMachine.DeactivateAndReset();
                    }
                });
        }

        return this; // 支持流式链式调用 (Fluent API)
    }

    /// <summary>
    /// 为本级复合父状态启用深历史记忆 (Deep History H*)
    /// </summary>
    protected void EnableDeepHistory(TState compositeParent, TState defaultLowestLeaf)
    {
        _defaultLeaves[compositeParent] = defaultLowestLeaf;
        _deepHistory[compositeParent] = defaultLowestLeaf;

        Machine.Configure(compositeParent)
            .OnExit(transition =>
            {
                if (IsPauseTrigger(transition.Trigger))
                {
                    _deepHistory[compositeParent] = transition.Source;
                }
            });
    }

    protected TState GetSavedLowestLeaf(TState compositeParent) =>
        _deepHistory.TryGetValue(compositeParent, out var leaf) ? leaf : _defaultLeaves[compositeParent];

    public string GetFullStatePath()
    {
        lock (StateLock)
        {
            var current = Machine.State;
            if (_attachedSubMachines.TryGetValue(current, out var child))
            {
                return $"{current}/{child.GetFullStatePath()}";
            }
            return current.ToString()!;
        }
    }

    public bool Fire(TTrigger trigger)
    {
        lock (StateLock)
        {
            if (!Machine.CanFire(trigger)) return false;
            Machine.Fire(trigger);
            return true;
        }
    }

    // =========================================================================
    // IStateMachineNode 生命周期协议实现（供父机自动调度）
    // =========================================================================
    void IStateMachineNode.ActivateOrRestore()
    {
        lock (StateLock)
        {
            if (_isSuspended)
            {
                _isSuspended = false;
                OnRestoreFromSnapshot();
            }
            else
            {
                OnActivateFresh();
            }

            if (_attachedSubMachines.TryGetValue(Machine.State, out var child))
            {
                child.ActivateOrRestore();
            }
        }
        BubblePathChanged();
    }

    void IStateMachineNode.SuspendAndSnapshot()
    {
        lock (StateLock)
        {
            if (_attachedSubMachines.TryGetValue(Machine.State, out var child))
            {
                child.SuspendAndSnapshot();
            }
            _isSuspended = true;
            OnSaveSnapshotAndSuspend();
        }
    }

    void IStateMachineNode.DeactivateAndReset()
    {
        lock (StateLock)
        {
            if (_attachedSubMachines.TryGetValue(Machine.State, out var child))
            {
                child.DeactivateAndReset();
            }
            _isSuspended = false;
            OnResetToDormant();
        }
    }

    private void BubblePathChanged()
    {
        var fullPath = GetFullStatePath();
        var prev = Interlocked.Exchange(ref _lastPublishedPath, fullPath);
        if (prev != fullPath)
        {
            StatePathChanged?.Invoke(fullPath);
        }
    }

    // 子状态机按需覆写的生命周期钩子（默认提供空实现，非嵌套根节点无需覆写）
    protected abstract bool IsPauseTrigger(TTrigger trigger);
    protected virtual void OnActivateFresh() { }
    protected virtual void OnSaveSnapshotAndSuspend() { }
    protected virtual void OnRestoreFromSnapshot() { }
    protected virtual void OnResetToDormant() { }
}