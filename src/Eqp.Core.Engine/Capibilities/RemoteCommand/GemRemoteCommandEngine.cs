using System;
using System.Collections.Generic;
using System.Text;
using Eqp.Core.Abstractions.RemoteControl;

namespace Eqp.Core.Engine.Capibilities.RemoteCommand;


public sealed class GemRemoteCommandEngine
{
    private readonly IControlStateProvider _controlState;
    private readonly Dictionary<string, RemoteCommandDefinition> _commands = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public GemRemoteCommandEngine(IControlStateProvider controlState)
    {
        _controlState = controlState;
    }

    /// <summary>
    /// 启动时由各设备子系统注册各自支持的远程指令（支持开闭原则扩展）
    /// </summary>
    public void RegisterCommand(RemoteCommandDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Rcmd))
            throw new ArgumentException("RCMD cannot be null or empty.", nameof(definition));

        lock (_lock)
        {
            if (!_commands.TryAdd(definition.Rcmd, definition))
                throw new InvalidOperationException($"Duplicate RCMD '{definition.Rcmd}' registered.");
        }
    }

    /// <summary>
    /// 处理主机下发的 S2,F41 (Host Command Send)，返回标准 S2,F42 响应
    /// </summary>
    public HostCommandAckResponse ExecuteHostCommand(HostCommandRequest request)
    {
        // 1. E30 §4.4.1 控制状态门控：仅 ONLINE_REMOTE 允许执行远程控制指令
        if (_controlState.CurrentControlState != GemControlState.OnlineRemote)
        {
            return new HostCommandAckResponse(Hcack: 2, Array.Empty<InvalidParameterAck>());
        }

        RemoteCommandDefinition? cmdDef;
        lock (_lock)
        {
            if (!_commands.TryGetValue(request.Rcmd, out cmdDef))
            {
                // HCACK = 1: Command does not exist
                return new HostCommandAckResponse(Hcack: 1, Array.Empty<InvalidParameterAck>());
            }
        }

        // 2. E30 §4.4.2.2 两阶段校验——阶段一：全量参数预检（严禁部分执行）
        var invalidParams = ValidateParameters(cmdDef, request.Parameters);
        if (invalidParams.Count > 0)
        {
            // HCACK = 3: At least one parameter is invalid
            return new HostCommandAckResponse(Hcack: 3, invalidParams);
        }

        // 3. 阶段二：参数全部合法，路由分发给具体执行器
        byte hcack = cmdDef.Handler(request.Parameters);
        return new HostCommandAckResponse(hcack, Array.Empty<InvalidParameterAck>());
    }

    private static List<InvalidParameterAck> ValidateParameters(
        RemoteCommandDefinition cmdDef,
        IReadOnlyDictionary<string, object> incomingParams)
    {
        var errors = new List<InvalidParameterAck>();
        var specMap = cmdDef.Parameters.ToDictionary(p => p.CpName, StringComparer.Ordinal);

        // 检查传入参数是否未定义、类型不匹配或越界
        foreach (var (cpName, cpVal) in incomingParams)
        {
            if (!specMap.TryGetValue(cpName, out var spec))
            {
                errors.Add(new InvalidParameterAck(cpName, Cpack: 1)); // 1 = Parameter name does not exist
                continue;
            }

            if (cpVal == null || !spec.ExpectedType.IsInstanceOfType(cpVal))
            {
                errors.Add(new InvalidParameterAck(cpName, Cpack: 3)); // 3 = Illegal format/type
                continue;
            }

            if (spec.CustomValidator != null && !spec.CustomValidator(cpVal))
            {
                errors.Add(new InvalidParameterAck(cpName, Cpack: 2)); // 2 = Illegal value
            }
        }

        // 检查必填参数是否缺失
        foreach (var spec in cmdDef.Parameters.Where(p => p.IsRequired))
        {
            if (!incomingParams.ContainsKey(spec.CpName))
            {
                errors.Add(new InvalidParameterAck(spec.CpName, Cpack: 1));
            }
        }

        return errors;
    }
}
