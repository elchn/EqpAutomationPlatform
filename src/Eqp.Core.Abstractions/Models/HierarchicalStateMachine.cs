//namespace Eqp.Core.Engine.StateMachines;

///// <summary>
///// 层级状态机节点统一接口：支持任意深度嵌套、全路径状态查询、暂停快照与递归深历史恢复
///// </summary>
//public interface IStateMachineNode
//{
//    string NodeName { get; }

//    /// <summary>
//    /// 获取从顶层到当前最底层叶子状态的完整层级路径（例如 "EXECUTING/PROBE_DOWN/MERCURY_CONTACT"）
//    /// </summary>
//    string GetFullStatePath();

//    /// <summary>
//    /// 父级收到 PAUSE 时向下递归传递暂停信号，并捕获当前子树的深历史快照
//    /// </summary>
//    void OnParentPaused();

//    /// <summary>
//    /// 父级收到 RESUME 时向下递归恢复到暂停前的最底层叶子子状态
//    /// </summary>
//    void OnParentResumed();

//    /// <summary>
//    /// 父级收到 ABORT / STOP 时向下递归强制终止内部子状态机
//    /// </summary>
//    void OnParentAborted();
//}

///// <summary>
///// 支持“深历史恢复 + 内部继续嵌套子状态机”的通用组合状态机基类
///// </summary>
//public abstract class CompositeStateMachine<TState, TTrigger> : IStateMachineNode
//    where TState : notnull
//    where TTrigger : notnull
//{
//    protected readonly StateMachine<TState, TTrigger> Machine;
//    protected readonly object StateLock = new();

//    // 挂载在特定本级状态下的内部子状态机字典（支持一个父状态动态挂载子状态机）
//    private readonly Dictionary<TState, IStateMachineNode> _nestedMachines = new();

//    // 本级深历史快照：记录离开复合父状态时的最底层叶子状态
//    private readonly Dictionary<TState, TState> _deepHistory = new();
//    private readonly Dictionary<TState, TState> _defaultLeaves = new();

//    public abstract string NodeName { get; }

//    public TState CurrentState
//    {
//        get { lock (StateLock) return Machine.State; }
//    }

//    protected CompositeStateMachine(TState initialState)
//    {
//        Machine = new StateMachine<TState, TTrigger>(initialState);
//    }

//    /// <summary>
//    /// 将一个独立的内部子状态机挂载到本级的某个宿主状态上（建立父子生命周期联动）
//    /// </summary>
//    protected void AttachNestedMachine(TState hostState, IStateMachineNode childMachine)
//    {
//        _nestedMachines[hostState] = childMachine;

//        Machine.Configure(hostState)
//            .OnEntry(() =>
//            {
//                // 进入宿主状态时，唤醒内部子状态机（若刚从暂停恢复，则还原其深历史）
//                childMachine.OnParentResumed();
//            })
//            .OnExit(transition =>
//            {
//                // 若因 PAUSE 离开宿主状态，通知内部子状态机保存深历史快照；否则通知其终止
//                if (IsPauseTrigger(transition.Trigger))
//                {
//                    childMachine.OnParentPaused();
//                }
//                else
//                {
//                    childMachine.OnParentAborted();
//                }
//            });
//    }

//    /// <summary>
//    /// 为本级复合父状态开启深历史追踪 (Deep History H*)
//    /// </summary>
//    protected void EnableDeepHistory(TState compositeParent, TState defaultLowestLeaf)
//    {
//        _defaultLeaves[compositeParent] = defaultLowestLeaf;
//        _deepHistory[compositeParent] = defaultLowestLeaf;

//        Machine.Configure(compositeParent)
//            .OnExit(transition =>
//            {
//                if (IsPauseTrigger(transition.Trigger))
//                {
//                    // Stateless 的 transition.Source 天然是本级最底层的具体叶子状态
//                    _deepHistory[compositeParent] = transition.Source;
//                }
//            });
//    }

//    protected TState GetSavedLowestLeaf(TState compositeParent) =>
//        _deepHistory.TryGetValue(compositeParent, out var leaf) ? leaf : _defaultLeaves[compositeParent];

//    /// <summary>
//    /// 递归拼接完整层级状态路径（支持任意多层嵌套追踪）
//    /// </summary>
//    public string GetFullStatePath()
//    {
//        lock (StateLock)
//        {
//            var current = Machine.State;
//            if (_nestedMachines.TryGetValue(current, out var activeChild))
//            {
//                return $"{current}/{activeChild.GetFullStatePath()}";
//            }
//            return current.ToString()!;
//        }
//    }

//    public virtual void OnParentPaused()
//    {
//        lock (StateLock)
//        {
//            if (_nestedMachines.TryGetValue(Machine.State, out var activeChild))
//            {
//                activeChild.OnParentPaused();
//            }
//            OnPausedInternal();
//        }
//    }

//    public virtual void OnParentResumed()
//    {
//        lock (StateLock)
//        {
//            OnResumedInternal();
//            if (_nestedMachines.TryGetValue(Machine.State, out var activeChild))
//            {
//                activeChild.OnParentResumed();
//            }
//        }
//    }

//    public virtual void OnParentAborted()
//    {
//        lock (StateLock)
//        {
//            if (_nestedMachines.TryGetValue(Machine.State, out var activeChild))
//            {
//                activeChild.OnParentAborted();
//            }
//            OnAbortedInternal();
//        }
//    }

//    protected abstract bool IsPauseTrigger(TTrigger trigger);
//    protected virtual void OnPausedInternal() { }
//    protected virtual void OnResumedInternal() { }
//    protected virtual void OnAbortedInternal() { }

//    public bool Fire(TTrigger trigger)
//    {
//        lock (StateLock)
//        {
//            if (!Machine.CanFire(trigger)) return false;
//            Machine.Fire(trigger);
//            return true;
//        }
//    }
//}
