namespace Clippy;

internal enum RecordingState { Buffering, Recording, Pausing, Paused, Recovering, Degraded, Unavailable }

/// <summary>One observation for both the menu and the native notification area.</summary>
internal readonly record struct RecordingStatus(RecordingState State, double Seconds = 0)
{
    public bool IsPaused => State == RecordingState.Paused;
    public bool CanSave => Seconds > 0 && State is RecordingState.Recording or RecordingState.Degraded;
    public string ToggleLabel => IsPaused ? "Resume Recording" : State == RecordingState.Pausing ? "Pausing..." : "Pause Recording";

    public string Label => State switch
    {
        RecordingState.Paused => "Paused",
        RecordingState.Pausing => "Stopping capture",
        RecordingState.Recovering => "Recovering capture",
        RecordingState.Unavailable => "Capture unavailable",
        RecordingState.Degraded => $"Hybrid degraded — {History}",
        _ when CanSave => $"Recording — {History}",
        _ => "Buffering",
    };

    // Never round up across a second the user cannot save yet.
    private string History => !CanSave ? "buffering" :
        Seconds < 1 ? "<1s available" : $"{NotificationCenter.ClipStamp((int)Seconds)} available";
}
