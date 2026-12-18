using RemoteDesk.Core.Models;

namespace RemoteDesk.Host.Capture;

public sealed record CapturedFrame(
    byte[] BgraPixels,
    int Stride,
    int Width,
    int Height,
    long TimestampMs);

public interface IScreenCaptureSession : IDisposable
{
    string BackendName { get; }
    MonitorInfo Monitor { get; }
    int TargetFps { get; set; }
    event EventHandler<CapturedFrame>? FrameArrived;

    void Start();
    void Stop();
}

public interface IScreenCaptureFactory
{
    IReadOnlyList<MonitorDescriptor> GetMonitors();
    IScreenCaptureSession CreateCaptureSession(int monitorIndex, int targetFps);
}
