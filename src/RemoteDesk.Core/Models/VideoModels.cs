namespace RemoteDesk.Core.Models;

public enum VideoQualityPreset
{
    Low = 0,
    Balanced = 1,
    High = 2,
    Ultra = 3
}

public static class VideoQualityProfiles
{
    public static (int BitrateBps, int TargetFps, string Label) GetProfile(VideoQualityPreset preset) => preset switch
    {
        VideoQualityPreset.Low => (1_500_000, 15, "Rendah (1.5 Mbps / 15 FPS)"),
        VideoQualityPreset.Balanced => (4_000_000, 30, "Seimbang (4 Mbps / 30 FPS)"),
        VideoQualityPreset.High => (8_000_000, 30, "Tinggi (8 Mbps / 30 FPS)"),
        VideoQualityPreset.Ultra => (14_000_000, 60, "Ultra (14 Mbps / 60 FPS)"),
        _ => (4_000_000, 30, "Seimbang (4 Mbps / 30 FPS)")
    };
}

public sealed record MonitorInfo(
    int Index,
    string DeviceName,
    string FriendlyName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary);

public sealed record DecodedVideoFrame(
    int Width,
    int Height,
    int Stride,
    byte[] BgraPixels,
    long TimestampMs,
    bool IsKeyFrame);

public sealed record StreamStatsSnapshot(
    int Width,
    int Height,
    double Fps,
    double BitrateKbps,
    string CodecName,
    string CaptureBackend,
    int ActiveMonitorIndex);
