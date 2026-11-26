namespace Eqp.Core.Abstractions.Interfaces;

/// <summary>
/// 1. 子状态机节点标准契约 (Child Node Contract)
/// 任何状态机只要实现此接口，即可被任意父级状态机以乐高积木方式嵌套挂载。
/// </summary>
public interface IStateMachineNode
{
    string NodeName { get; }

    /// <summary>
    /// 当前节点及其所有活跃子节点的完整层级路径（例如 "EXECUTING/PROBE_DOWN/MERCURY_MEASURING"）
    /// </summary>
    string GetFullStatePath();

    /// <summary>
    /// 当本节点或内部任意深度的子节点发生状态跃迁时触发冒泡通知
    /// </summary>
    event Action<string>? StatePathChanged;

    /// <summary>
    /// 父级进入宿主状态时激活本子状态机（若存在暂停快照则自动深历史恢复，否则从默认入口启动）
    /// </summary>
    void ActivateOrRestore();

    /// <summary>
    /// 父级因 PAUSE 离开宿主状态时，通知本子状态机递归保存深历史快照并挂起
    /// </summary>
    void SuspendAndSnapshot();

    /// <summary>
    /// 父级因完成/中止离开宿主状态时，通知本子状态机递归重置回休眠态
    /// </summary>
    void DeactivateAndReset();
}

/// <summary>
/// 2. 复合状态机宿主机接口 (Composite Host Interface)
/// 供子状态机与主状态机设计者调用，将多个独立子状态机组装成树形复合状态机。
/// </summary>
public interface ICompositeStateMachine<TState, TTrigger> : IStateMachineNode
    where TState : notnull
    where TTrigger : notnull
{
    TState CurrentState { get; }

    /// <summary>
    /// 声明式挂载接口：将任意实现了 IStateMachineNode 的子状态机嵌入本机的指定宿主状态中
    /// </summary>
    ICompositeStateMachine<TState, TTrigger> AttachSubMachine(TState hostState, IStateMachineNode subMachine);

    /// <summary>
    /// 触发本级状态机跃迁
    /// </summary>
    bool Fire(TTrigger trigger);
}

