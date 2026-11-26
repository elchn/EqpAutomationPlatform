namespace Eqp.Core.Abstractions.Models;

public enum CommunicationsState
{
    // layer 1
    DISABLED,
    ENABLED,

    // layer 2
    NOT_COMMUNICATING,
    COMMUNICATING

}
public enum HostInitiatedCommunicationsState
{
    WAIT_CR_FROM_HOST,
}
public enum EquipInitiatedCommunicationsState
{
    WAIT_DELAY,
    WAIT_CRA
}
public enum CommunicationsTrigger
{
    ENABLE, // transition 2 DISABLED -> ENABLED
    DISABLE,// transition 3 ENABLED -> DISABLED
    CONNECTED, // transition 4 NOT_COMMUNICATING -> COMMUNICATING
    CONNECTION_TRANSACTION_FAILURE, // transition 6 WAIT_CRA -> WAIT_DELAY
    COMMDELAY_TIMER_EXPIRED, // transition 7 WAIT_DELAY -> WAIT_CRA
    NONS1F13MESSAGE_RECEIVED, // transition 8 WAIT_DELAY -> WAIT_CRA
    S1F14COMMACK0_RECEIVED, // transition 9 WAIT_CRA -> COMMUNICATING
    COMMUNICATION_FAILED, // transition 14 COMMUNICATING -> NOT_COMMUNICATING
    S1F13_RECEIVED, // transition 15 WAIT_CR_FROM_HOST -> COMMUNICATING
}

