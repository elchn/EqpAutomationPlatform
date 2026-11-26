using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Microsoft.Extensions.Options;
using Secs4Net;
using System.Collections;
using System.Collections.Concurrent;
using static Secs4Net.Item;

namespace Eqp.Drivers.Secs4Net;

public sealed class Secs4NetDriverAdapter : ISecsDriverStack
{
    private readonly SecsGemOptions _options;
    private readonly ISecsGemLogger _logger;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private HsmsConnection? _hsmsConnection;
    private SecsGem? _secsGem;
    private CancellationTokenSource? _receiveLoopCts;
    private Task? _receiveLoopTask;

    // 保留 File 8 优秀设计：按 SystemBytes 缓存入站 Wrapper，便于回复与 Disable 时统一释放非托管内存
    private readonly ConcurrentDictionary<uint, PrimaryMessageWrapper> _activeInboundWrappers = new();

    public event Action<SecsMessagePacket>? OnPrimaryMessageReceived;
    public event Action<bool>? OnHsmsConnectionStateChanged;

    public Secs4NetDriverAdapter(SecsGemOptions options, ISecsGemLogger? logger = null)
    {
        _options = options;
        _logger = logger ?? new ConsoleSecsLogger();
    }

    // =========================================================================
    // 1. 链路生命周期管理 (带异步互斥锁防并发启停竞态)
    // =========================================================================
    public async Task EnableLinkAsync(CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_hsmsConnection != null) return;

            var optionsWrapper = Options.Create(_options);
            _hsmsConnection = new HsmsConnection(optionsWrapper, _logger);
            _secsGem = new SecsGem(optionsWrapper, _hsmsConnection, _logger);

            _hsmsConnection.ConnectionChanged += HandleNativeConnectionChanged;

            _receiveLoopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _hsmsConnection.Start(_receiveLoopCts.Token);

            _receiveLoopTask = Task.Run(() => ConsumePrimaryMessagesAsync(_receiveLoopCts.Token), _receiveLoopCts.Token);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task DisableAndFlushLinkAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            _receiveLoopCts?.Cancel();

            // 释放所有挂起未回复的入站报文非托管缓冲区
            foreach (var key in _activeInboundWrappers.Keys)
            {
                if (_activeInboundWrappers.TryRemove(key, out var wrapper))
                {
                    wrapper.PrimaryMessage.Dispose();
                }
            }
            _activeInboundWrappers.Clear();

            if (_receiveLoopTask != null)
            {
                try { await _receiveLoopTask; } catch (OperationCanceledException) { }
                _receiveLoopTask = null;
            }

            if (_secsGem != null)
            {
                _secsGem.Dispose();
                _secsGem = null;
            }

            if (_hsmsConnection != null)
            {
                _hsmsConnection.ConnectionChanged -= HandleNativeConnectionChanged;
                await _hsmsConnection.DisposeAsync();
                _hsmsConnection = null;
            }

            _receiveLoopCts?.Dispose();
            _receiveLoopCts = null;

            OnHsmsConnectionStateChanged?.Invoke(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void HandleNativeConnectionChanged(object? sender, ConnectionState state)
    {
        OnHsmsConnectionStateChanged?.Invoke(state == ConnectionState.Selected);
    }

    // =========================================================================
    // 2. 入站 Primary 报文消费循环 (Host -> EQP)
    // =========================================================================
    private async Task ConsumePrimaryMessagesAsync(CancellationToken ct)
    {
        if (_secsGem == null) return;

        try
        {
            await foreach (PrimaryMessageWrapper wrapper in _secsGem.GetPrimaryMessageAsync(ct))
            {
                SecsMessage nativeMsg = wrapper.PrimaryMessage;
                uint sysBytes = (uint)wrapper.Id;

                if (nativeMsg.ReplyExpected)
                {
                    _activeInboundWrappers[sysBytes] = wrapper;
                    var packet = MapToPacket(nativeMsg, sysBytes);
                    OnPrimaryMessageReceived?.Invoke(packet);
                }
                else
                {
                    using (nativeMsg)
                    {
                        var packet = MapToPacket(nativeMsg, sysBytes);
                        OnPrimaryMessageReceived?.Invoke(packet);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // =========================================================================
    // 3. 出站 Primary & Secondary 发送器 (EQP -> Host)
    // =========================================================================
    public async Task SendPrimaryAsync(SecsMessagePacket message, CancellationToken ct)
    {
        if (_secsGem == null) throw new InvalidOperationException("SecsGem stack is disabled.");

        message.ReplyExpected = false;
        using SecsMessage nativeMsg = MapToSecsMessage(message);
        await _secsGem.SendAsync(nativeMsg, ct);
    }

    public async Task<SecsMessagePacket> SendPrimaryAndWaitReplyAsync(SecsMessagePacket message, CancellationToken ct)
    {
        if (_secsGem == null) throw new InvalidOperationException("SecsGem stack is disabled.");

        message.ReplyExpected = true;
        using SecsMessage nativeMsg = MapToSecsMessage(message);
        using SecsMessage reply = await _secsGem.SendAsync(nativeMsg, ct);

        return MapToPacket(reply, message.SystemBytes);
    }

    public async Task SendReplyAsync(SecsMessagePacket primaryMessage, SecsMessagePacket replyMessage, CancellationToken ct)
    {
        if (_activeInboundWrappers.TryRemove(primaryMessage.SystemBytes, out PrimaryMessageWrapper? wrapper))
        {
            using (wrapper.PrimaryMessage)
            {
                replyMessage.ReplyExpected = false;
                using SecsMessage nativeReply = MapToSecsMessage(replyMessage);
                await wrapper.TryReplyAsync(nativeReply, ct);
            }
        }
    }

    // =========================================================================
    // 4. 全量 SEMI E5 协议编解码映射 (与 GemCommunicationModule 契约 100% 对齐)
    // =========================================================================
    private static SecsMessagePacket MapToPacket(SecsMessage secsMsg, uint systemBytes)
    {
        var packet = new SecsMessagePacket
        {
            Stream = secsMsg.S,
            Function = secsMsg.F,
            ReplyExpected = secsMsg.ReplyExpected,
            SystemBytes = systemBytes
        };

        Item? root = secsMsg.SecsItem;
        if (root == null) return packet;

        switch ((secsMsg.S, secsMsg.F))
        {
            case (1, 14): // S1F14: L,2 { B COMMACK, L,2 { A MDLN, A SOFTREV } }
                if (root.Count >= 1) packet.BodyItems["COMMACK"] = root.Items[0].FirstValue<byte>();
                break;

            case (1, 3): // S1F3: L,n { U4 SVID ... } -> 与 RouteToMediator 约定 List<uint>
                var svids = new List<uint>();
                foreach (var item in root.Items) svids.Add(ExtractUInt32(item));
                packet.BodyItems["SVID_LIST"] = svids;
                break;

            case (2, 13): // S2F13: L,n { U4 ECID ... }
                var ecids = new List<uint>();
                foreach (var item in root.Items) ecids.Add(ExtractUInt32(item));
                packet.BodyItems["ECID_LIST"] = ecids;
                break;

            case (2, 15): // S2F15: L,n { L,2 { U4 ECID, <any> ECV } }
                if (root.Count > 0 && root.Items[0].Count >= 2)
                {
                    var pair = root.Items[0];
                    packet.BodyItems["ECID"] = ExtractUInt32(pair.Items[0]);
                    packet.BodyItems["ECV"] = ExtractPrimitiveValue(pair.Items[1]);
                }
                break;

            case (2, 31): // S2F31: A TIME
                packet.BodyItems["TIME"] = root.GetString();
                break;

            case (2, 41): // S2F41: L,2 { A RCMD, L,n { L,2 { A CPNAME, <any> CPVAL } } }
                if (root.Count >= 1)
                {
                    packet.BodyItems["RCMD"] = root.Items[0].GetString();
                    var cpList = new Dictionary<string, object>();
                    if (root.Count >= 2)
                    {
                        foreach (var cpPair in root.Items[1].Items)
                        {
                            if (cpPair.Count >= 2)
                                cpList[cpPair.Items[0].GetString()] = ExtractPrimitiveValue(cpPair.Items[1]);
                        }
                    }
                    packet.BodyItems["CP_LIST"] = cpList;
                }
                break;

            case (6, 12): // S6F12: B ACKC6
                packet.BodyItems["ACKC6"] = root.FirstValue<byte>();
                break;

            case (5, 2):  // S5F2: B ACKC5
                packet.BodyItems["ACKC5"] = root.FirstValue<byte>();
                break;

            case (6, 23): // S6F23: U1 RSDC
                packet.BodyItems["RSDC"] = root.FirstValue<byte>();
                break;

            case (10, 3): // S10F3: L,2 { B TID, A TEXT }
                if (root.Count >= 2)
                {
                    packet.BodyItems["TID"] = root.Items[0].FirstValue<byte>();
                    packet.BodyItems["TEXT"] = root.Items[1].GetString();
                }
                break;
        }

        return packet;
    }

    private static SecsMessage MapToSecsMessage(SecsMessagePacket packet)
    {
        var body = packet.BodyItems ?? new Dictionary<string, object>();

        Item? rootItem = (packet.Stream, packet.Function) switch
        {
            (1, 2) or (1, 13) => L(
            A(body.GetValueOrDefault("MDLN")?.ToString() ?? "CV_METROLOGY_01"),
            A(body.GetValueOrDefault("SOFTREV")?.ToString() ?? "1.0.0")),
            (1, 14) => L(
            B(Convert.ToByte(body.GetValueOrDefault("COMMACK") ?? 0)),
            L(
            A(body.GetValueOrDefault("MDLN")?.ToString() ?? "CV_METROLOGY_01"),
            A(body.GetValueOrDefault("SOFTREV")?.ToString() ?? "1.0.0"))),
            (1, 4) => EncodeObjectList(body.GetValueOrDefault("SV_LIST") as IEnumerable),
            (2, 14) => EncodeObjectList(body.GetValueOrDefault("ECV_LIST") as IEnumerable),
            (2, 16) => B(Convert.ToByte(body.GetValueOrDefault("EAC") ?? 0)),
            (1, 16) => B(Convert.ToByte(body.GetValueOrDefault("OFLACK") ?? 0)),
            (1, 18) => B(Convert.ToByte(body.GetValueOrDefault("ONLACK") ?? 0)),
            (6, 24) => B(Convert.ToByte(body.GetValueOrDefault("RSDA") ?? 0)),
            (2, 42) => EncodeS2F42(body),
            // Stream 9 (S9Fx): 10 字节 MHEAD 错误诊断头
            (9, _) when body.TryGetValue("MHEAD", out var mheadObj) && mheadObj is byte[] mheadBytes
            => B(mheadBytes),
            // 保留 File 8 的动态报表打包逻辑
            (6, 11) => EncodeS6F11(body),
            (5, 1) => L(
            B(Convert.ToByte(body.GetValueOrDefault("ALCD") ?? 0x80)),
            U4(Convert.ToUInt32(body.GetValueOrDefault("ALID") ?? 0u)),
            A(body.GetValueOrDefault("ALTX")?.ToString() ?? string.Empty)),
            _ => null
        };
        return new SecsMessage(packet.Stream, packet.Function, packet.ReplyExpected)
        {
            SecsItem = rootItem
        };
    }
    private static Item EncodeS6F11(Dictionary<string, object> body)
    {
        uint ceid = Convert.ToUInt32(body.GetValueOrDefault("CEID") ?? 0u);
        var vars = body.GetValueOrDefault("REPORTS") as Dictionary<int, object> ?? new();
        var reportItems = vars.Select(kvp => ToSecsItem(kvp.Value)).ToArray();
        return L(
        U4(1),
        U4(ceid),
        L(L(U4(100), L(reportItems)))
        );
    }
    private static Item EncodeS2F42(Dictionary<string, object> body)
    {
        byte hcAck = Convert.ToByte(body.GetValueOrDefault("HCACK") ?? 0);
        var rejected = body.GetValueOrDefault("CP_ERR_LIST") as Dictionary<string, byte>;
        if (rejected == null || rejected.Count == 0) return L(B(hcAck), L());
        var errItems = rejected.Select(kv => L(A(kv.Key), B(kv.Value))).ToArray();
        return L(B(hcAck), L(errItems));
    }
    private static Item EncodeObjectList(IEnumerable? values)
    {
        if (values == null) return L();
        return L(values.Cast<object?>().Select(ToSecsItem).ToArray());
    }
    private static Item ToSecsItem(object? val) => val switch
    {
        null => L(),
        string s => A(s),
        bool b => Boolean(b),
        byte u1 => U1(u1),
        ushort u2 => U2(u2),
        uint u4 => U4(u4),
        ulong u8 => U8(u8),
        sbyte i1 => I1(i1),
        short i2 => I2(i2),
        int i4 => I4(i4),
        long i8 => I8(i8),
        float f4 => F4(f4),
        double f8 => F8(f8),
        byte[] bytes => B(bytes),
        _ => A(val.ToString() ?? string.Empty)
    };
    private static uint ExtractUInt32(Item item) => item.Format switch
    {
        SecsFormat.U1 => item.FirstValue<byte>(),
        SecsFormat.U2 => item.FirstValue<ushort>(),
        SecsFormat.U4 => item.FirstValue<uint>(),
        SecsFormat.I2 => (uint)item.FirstValue<short>(),
        SecsFormat.I4 => (uint)item.FirstValue<int>(),
        _ => Convert.ToUInt32(item.GetString())
    };

    private static object ExtractPrimitiveValue(Item item) => item.Format switch
    {
        SecsFormat.ASCII => item.GetString(),
        SecsFormat.Boolean => item.FirstValue<bool>(),
        SecsFormat.Binary => item.GetMemory<byte>().ToArray(),
        SecsFormat.U1 => item.FirstValue<byte>(),
        SecsFormat.U2 => item.FirstValue<ushort>(),
        SecsFormat.U4 => item.FirstValue<uint>(),
        SecsFormat.U8 => item.FirstValue<ulong>(),
        SecsFormat.I1 => item.FirstValue<sbyte>(),
        SecsFormat.I2 => item.FirstValue<short>(),
        SecsFormat.I4 => item.FirstValue<int>(),
        SecsFormat.I8 => item.FirstValue<long>(),
        SecsFormat.F4 => item.FirstValue<float>(),
        SecsFormat.F8 => item.FirstValue<double>(),
        _ => item.ToString()
    };

    public async ValueTask DisposeAsync()
    {
        await DisableAndFlushLinkAsync();
        _lifecycleLock.Dispose();
    }
}
public class ConsoleSecsLogger : ISecsGemLogger
{
    public void MessageIn(SecsMessage msg, int id) => Console.WriteLine($"[HSMS IN]  S{msg.S}F{msg.F} (ID:{id})");
    public void MessageOut(SecsMessage msg, int id) => Console.WriteLine($"[HSMS OUT] S{msg.S}F{msg.F} (ID:{id})");
    public void Info(string msg) => Console.WriteLine($"[HSMS INFO] {msg}");
    public void Warning(string msg) => Console.WriteLine($"[HSMS WARN] {msg}");
    public void Error(string msg, SecsMessage? msg2, Exception? ex) => Console.WriteLine($"[HSMS ERR] {msg} {ex?.Message}");
    public void Debug(string msg) { }
}