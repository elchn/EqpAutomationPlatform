namespace Eqp.Core.Abstractions.Models;

public enum ControlState
{
    // level 1

    OFFLINE,
    ONLINE,

    // level 2
    // 2.1 OFFLINE
    EQUIPMENT_OFFLINE,
    HOST_OFFLINE,
    ATTEMPT_ONLINE,

    // 2.2 ONLINE
    LOCAL,
    REMOTE
}

public enum ControlTrigger
{
    ATTEMPTING_ONLINE, // transition 3 EQUIPMENT_OFFLINE -> ATTEMPT_ONLINE
    GO_ONLINE, // transition 5 ATTEMPT_ONLINE  -> ONLINE
    GO_OFFLINE, // transition 6 ONLINE -> EQUIPMENT_OFFLINE

    LOCAL2REMOTE, // transition 8 LOCAL -> REMOTE
    REMOTE2LOCAL, // transition 9 REMOTE -> LOCAL

    REQUESTED2OFFLINE, // transition 10 ONLINE -> HOST_OFFLINE
    REQUESTED2ONLINE, // transition 11 HOST_OFFLINE -> ONLINE
    SWITCH2OFFLINE, // transition 12 HOST_OFFLINE -> EQUIPMENT_OFFLINE

    S1F1_SUCCEEDED,
    S1F1_FAILED,
    COMM_ESTABLISHED,
    COMM_LOST,
    COMM_DISABLED,
    ATTEMPT_TIMEOUT
}
