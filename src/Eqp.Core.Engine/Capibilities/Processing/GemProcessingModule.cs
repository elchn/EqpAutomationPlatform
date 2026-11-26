using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Control;

namespace Eqp.Core.Engine.Capibilities.Processing;

public partial class GemProcessingModule : IModule
{
    public string Name => "GemProcessingModule";
    private readonly ControlGuard _controlGuard;

    public GemProcessingModule(PriorityCentralMediator mediator, ControlGuard controlGuard)
    {
        _mediator = mediator;
        _controlGuard = controlGuard;
        _machine = new GemProcessingStateMachine();
        _lastPath = _machine.GetFullStatePath();

        // 1. 监听复合状态机全路径冒泡事件 -> 发布总线状态通知 & 触发 GEM S6,F11 事件报告
        _machine.StatePathChanged += HandleFullPathChanged;

        // 2. 订阅强类型总线指令
        RegisterStrongTypedSubscriptions();
    }

    public void Receive(string eventName, object payload)
    {
    }
}
