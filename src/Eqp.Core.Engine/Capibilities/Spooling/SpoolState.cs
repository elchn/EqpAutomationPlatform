namespace Eqp.Core.Engine.Capibilities.Spooling;
// 持久化报文信封
//public class SpooledMessageRecord
//{
//    public long SequenceId { get; set; }
//    public DateTime TimestampUtc { get; set; }
//    public byte Stream { get; set; }
//    public byte Function { get; set; }
//    public string SerializedBodyJson { get; set; }
//}

public enum SpoolState { SpoolInactive, SpoolActive, SpoolNotFull, SpoolFull, TransmitSpool }
public enum SpoolTrigger { CommLost, CommRestored, HostStartTransmit, TransmitComplete, SpoolCapacityReached }
