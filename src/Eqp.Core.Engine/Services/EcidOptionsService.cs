using Eqp.Core.Abstractions.Commands;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Microsoft.Extensions.Options;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Eqp.Core.Engine.Services;

public class EcidOptionsService : IModule
{
    public string Name => "EcidOptionsService";

    private readonly IOptionsMonitor<GemEcidOptions> _optionsMonitor;
    private readonly PriorityCentralMediator _mediator;
    private readonly string _jsonFilePath;
    private readonly object _writeLock = new();

    // 暴露给所有业务模块随时读取的最新配置快照（零锁、线程安全）
    public GemEcidOptions Current => _optionsMonitor.CurrentValue;

    public EcidOptionsService(
        IOptionsMonitor<GemEcidOptions> optionsMonitor,
        PriorityCentralMediator mediator,
        string jsonFilePath = "gem_ecid.json")
    {
        _optionsMonitor = optionsMonitor;
        _mediator = mediator;
        _jsonFilePath = jsonFilePath;

        // 监听磁盘文件变化（无论是程序内部修改还是工程师手动改文件，都会触发）
        _optionsMonitor.OnChange(updatedOptions =>
        {
            Console.WriteLine($"[OPTIONS MONITOR] 🔄 Hot-reloaded ECID config! Timeout={updatedOptions.EstablishCommunicationsTimeoutMs}ms");
            // 广播给总线，通知 StatelessCommModel 等模块应用新参数
            _mediator.Publish("ECID_CONFIG_RELOADED", updatedOptions, this);
        });
    }

    // 接收来自 Host (S2F15) 或 UI 的修改事件
    public void Receive(string eventName, object payload)
    {
        switch (eventName)
        {
            // 来源 1：外部工厂 Host (S2F15)
            case "S2F15_HOST_WRITE_REQ" when payload is HostEcidWriteRequest hostReq:
                TryUpdateAndPersist(hostReq, source: "HOST_S2F15", correlationId: hostReq.CorrelationId);
                break;

            // 来源 2：本地机台 UI 操作员
            case "UI_ECID_UPDATE_REQ" when payload is OperatorEcidUpdateRequest uiReq:
                TryUpdateAndPersist(uiReq, source: $"OPERATOR:{uiReq.OperatorId}", correlationId: null);
                break;
        }
    }

    public bool TryUpdateAndPersist(EcidUpdateCommand command, string source, Guid? correlationId = null)
    {
        lock (_writeLock)
        {
            try
            {
                // 1. 克隆当前配置副本进行草稿修改（避免污染正在读取的 CurrentValue）
                var json = JsonSerializer.Serialize(_optionsMonitor.CurrentValue);
                var draft = JsonSerializer.Deserialize<GemEcidOptions>(json)!;

                // 2. 根据 ECID 映射赋值
                switch (command.Ecid)
                {
                    case 100:
                        draft.DefaultCommState = Convert.ToByte(command.NewValue);
                        break;
                    case 101:
                        draft.EstablishCommunicationsTimeoutMs = Convert.ToInt32(command.NewValue);
                        break;
                    case 102:
                        draft.ProbeDownTimeoutMs = Convert.ToInt32(command.NewValue);
                        break;
                    default:
                        // EAC 1: Parameter does not exist
                        SendAck(command.Ecid, success: false, eacCode: 1, correlationId);
                        return false;
                }

                // 3. 执行 DataAnnotations 边界校验（拦截超出 [Range] 的非法参数）
                var validationResults = new List<ValidationResult>();
                if (!Validator.TryValidateObject(draft, new ValidationContext(draft), validationResults, validateAllProperties: true))
                {
                    string errorMsg = validationResults.FirstOrDefault()?.ErrorMessage ?? "Out of range";
                    Console.WriteLine($"[ECID REJECTED] Validation failed for ECID {command.Ecid}: {errorMsg}");

                    // EAC 3: Value out of range
                    SendAck(command.Ecid, success: false, eacCode: 3, correlationId);
                    return false;
                }

                // 4. 原子落盘（写临时文件 -> 替换原文件，触发 IOptionsMonitor 自动重载）
                string tempPath = _jsonFilePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(draft, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, _jsonFilePath, overwrite: true);

                Console.WriteLine($"[ECID SAVED] 💾 Updated ECID {command.Ecid} = {command.NewValue} (Source: {source})");

                // 5. 发布溯源审计事件（供 TraceabilityAuditModule 记录是谁在何时改了参数）
                _mediator.Publish("ECID_AUDIT_TRAIL", new { command.Ecid, command.NewValue, Source = source, TimestampUtc = DateTime.UtcNow }, this);

                // EAC 0: Ok
                SendAck(command.Ecid, success: true, eacCode: 0, correlationId);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ECID ERROR] Failed to update ECID {command.Ecid}: {ex.Message}");
                SendAck(command.Ecid, success: false, eacCode: 3, correlationId);
                return false;
            }
        }
    }

    private void SendAck(uint ecid, bool success, byte eacCode, Guid? correlationId)
    {
        if (correlationId.HasValue)
        {
            // 来源为 Host S2F15，携带 CorrelationId 以便通信适配器匹配 SystemBytes 回复 S2F16
            _mediator.Publish("S2F15_WRITE_ACK", new GemWriteAckPayload
            {
                Vid = ecid,
                Success = success,
                EacCode = eacCode,
                CorrelationId = correlationId
            }, this);
        }
        else
        {
            // 来源为本地 UI 操作员，通知界面刷新状态
            _mediator.Publish("UI_ECID_UPDATE_ACK", new GemWriteAckPayload
            {
                Vid = ecid,
                Success = success,
                EacCode = eacCode
            }, this);
        }
    }
}
