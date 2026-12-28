namespace WingRackSwitch;

/// <summary>Connection state behind the status dots; the status text next to it is for people only.</summary>
public enum LinkState
{
    Off,
    Waiting,
    Online,
    Error,
}
