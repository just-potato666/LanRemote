namespace LanRemote.Services;

public enum ControlLeaseEndReason
{
	TakenOver,
	Released,
	ControllerDisconnected,
	HeartbeatTimeout,
	ServiceStopped
}
