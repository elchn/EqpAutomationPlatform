using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Microsoft.Extensions.Options;
using Stateless;

namespace Eqp.Core.Engine.Capibilities.Control;

public partial class GemControlModule : IModule
{
    public string Name => "GemControlModule";

    public GemControlModule(PriorityCentralMediator mediator, ControlState defaultControlState = ControlState.EQUIPMENT_OFFLINE, ControlState defaultOnlineSubstate = ControlState.REMOTE, ControlState commLostFallbackState = ControlState.HOST_OFFLINE, IOptionsMonitor<GemEcidOptions>? optionsMonitor = null)
    {
        _mediator = mediator;

        // 1. 初始化策略参数（优先从 IOptionsMonitor 读取，否则使用构造函数参数）
        if (_optionsMonitor != null)
        {
            ApplyControlOptions(_optionsMonitor.CurrentValue);
            _optionsSubscription = _optionsMonitor.OnChange(ApplyControlOptions);
        }
        else
        {
            _defaultControlState = NormalizeControlState(defaultControlState);
            _defaultOnlineSubstate = NormalizeOnlineSubstate(defaultOnlineSubstate);
            _commLostFallbackState = NormalizeFallbackState(commLostFallbackState);
        }
        _machine = new StateMachine<ControlState, ControlTrigger>(_defaultControlState);
        _defaultControlState = defaultControlState;
        ConfigureGemControlStateModel();
        RegisterStrongTypedSubscriptions();
    }

    public void Receive(string eventName, object payload)
    {
    }

}

