namespace Eqp.Core.Abstractions.Models;

public class SecsMessagePacket
{
    public byte Stream { get; set; }
    public byte Function { get; set; }
    public bool ReplyExpected { get; set; }
    public uint SystemBytes { get; set; }
    public Dictionary<string, object> BodyItems { get; set; } = new();

    /// <summary>
    /// 保留底层协议栈原始消息对象引用，供 SendReplyAsync 精准匹配底层事务上下文
    /// </summary>
    public object? NativeTag { get; set; }
}

