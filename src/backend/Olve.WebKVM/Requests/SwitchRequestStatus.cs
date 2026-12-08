namespace Olve.WebKVM.Requests;

/// <summary>Where a <see cref="SwitchRequest"/> is; the last three are final.</summary>
public enum SwitchRequestStatus
{
    Pending,
    Pressing,
    Done,
    Superseded,
    Failed,
}
