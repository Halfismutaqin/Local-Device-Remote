using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace RemoteDesk.Host.Video;

public readonly record struct EncodedH264Packet(
    int Width,
    int Height,
    long TimestampMs,
    bool IsKeyFrame,
    byte[] Data);

/// <summary>
/// Windows Media Foundation H.264 encoder (uses built-in Microsoft H.264 Encoder MFT — no GPL/LGPL external codecs).
/// </summary>
public sealed class MediaFoundationH264Encoder : IDisposable
{
    private static readonly Guid ClsidCmsH264EncoderMft = new("6ca50344-051a-4ded-9779-a43305165e35");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfSampleExtensionCleanPoint = new("9cdf01d9-a0f0-43ba-b077-eaa06cbd728a");

    private static readonly Guid CodecApiAvLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CodecApiAvEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid CodecApiAvEncMpvGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");

    private static readonly int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private static readonly int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    private static readonly int MfENotAccepting = unchecked((int)0xC00D36B5);
    private static readonly int MfEBufferTooSmall = unchecked((int)0xC00D36B1);

    private static int _mfStarted;

    private readonly object _sync = new();
    private IMFTransform? _encoder;
    private ICodecApi? _codecApi;
    private byte[] _nv12Scratch = Array.Empty<byte>();
    private int _width;
    private int _height;
    private int _fps;
    private int _bitrateBps;
    private long _frameIndex;
    private bool _forceNextKeyFrame;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public int BitrateBps => _bitrateBps;
    public int Fps => _fps;

    public void Configure(int width, int height, int fps, int bitrateBps)
    {
        var evenWidth = Math.Max(16, width & ~1);
        var evenHeight = Math.Max(16, height & ~1);
        fps = Math.Clamp(fps, 5, 60);
        bitrateBps = Math.Clamp(bitrateBps, 500_000, 30_000_000);

        lock (_sync)
        {
            if (_encoder is not null
                && _width == evenWidth
                && _height == evenHeight
                && _fps == fps
                && _bitrateBps == bitrateBps)
            {
                return;
            }

            ReleaseEncoder();
            EnsureMediaFoundationStarted();

            _width = evenWidth;
            _height = evenHeight;
            _fps = fps;
            _bitrateBps = bitrateBps;
            _frameIndex = 0;
            _forceNextKeyFrame = true;
            _nv12Scratch = new byte[evenWidth * evenHeight * 3 / 2];

            _encoder = CreateTransform(ClsidCmsH264EncoderMft);

            // Best-effort ICodecAPI for low latency & GOP control
            TryConfigureCodecApi(_encoder, fps);

            // 1. Set Output Type (H.264 Annex-B) first — required by Microsoft H.264 MFT
            using (var outputType = MediaFactory.MFCreateMediaType())
            {
                outputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                outputType.Set(MediaTypeAttributeKeys.Subtype, MfVideoFormatH264);
                outputType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrateBps);
                outputType.Set(MediaTypeAttributeKeys.InterlaceMode, 2u); // Progressive
                outputType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)evenWidth, (uint)evenHeight));
                outputType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt64((uint)fps, 1u));
                outputType.Set(MediaTypeAttributeKeys.PixelAspectRatio, PackUInt64(1u, 1u));
                outputType.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66u); // Baseline profile (zero B-frame latency)
                _encoder.SetOutputType(0, outputType, 0);
            }

            // 2. Set Input Type (NV12)
            using (var inputType = MediaFactory.MFCreateMediaType())
            {
                inputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                inputType.Set(MediaTypeAttributeKeys.Subtype, MfVideoFormatNv12);
                inputType.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
                inputType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)evenWidth, (uint)evenHeight));
                inputType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt64((uint)fps, 1u));
                inputType.Set(MediaTypeAttributeKeys.PixelAspectRatio, PackUInt64(1u, 1u));
                _encoder.SetInputType(0, inputType, 0);
            }

            _encoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
    }

    public void RequestKeyFrame()
    {
        lock (_sync)
        {
            _forceNextKeyFrame = true;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            ReleaseEncoder();
            _width = 0;
            _height = 0;
            _forceNextKeyFrame = true;
        }
    }

    public IReadOnlyList<EncodedH264Packet> EncodeBgraFrame(
        ReadOnlySpan<byte> bgraPixels,
        int srcStride,
        int width,
        int height,
        long timestampMs)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_encoder is null)
            {
                throw new InvalidOperationException("Encoder must be configured before encoding frames.");
            }

            var evenWidth = Math.Min(_width, width & ~1);
            var evenHeight = Math.Min(_height, height & ~1);
            if (evenWidth < 16 || evenHeight < 16)
            {
                return Array.Empty<EncodedH264Packet>();
            }

            PixelFormatConverter.BgraToNv12(bgraPixels, srcStride, evenWidth, evenHeight, _nv12Scratch);

            if (_forceNextKeyFrame)
            {
                TryForceKeyFrame();
                _forceNextKeyFrame = false;
            }

            long duration100Ns = 10_000_000L / Math.Max(1, _fps);
            long sampleTime100Ns = _frameIndex * duration100Ns;
            _frameIndex++;

            var results = new List<EncodedH264Packet>(2);
            using (var sample = CreateInputSample(_nv12Scratch, sampleTime100Ns, duration100Ns))
            {
                try
                {
                    _encoder.ProcessInput(0, sample, 0);
                }
                catch (SharpGenException ex) when (ex.ResultCode.Code == MfENotAccepting)
                {
                    // Output queue full: drain pending packets first, then feed input
                    DrainEncodedPacketsInto(results, timestampMs);
                    _encoder.ProcessInput(0, sample, 0);
                }
            }

            DrainEncodedPacketsInto(results, timestampMs);
            return results;
        }
    }

    private unsafe void DrainEncodedPacketsInto(List<EncodedH264Packet> results, long timestampMs)
    {
        var encoder = _encoder!;
        nint mftPtr = encoder.NativePointer;
        var processOutput = (delegate* unmanaged[Stdcall]<nint, uint, uint, RawMftOutputDataBuffer*, uint*, int>)(*(nint*)(*(nint*)mftPtr + 25 * sizeof(nint)));

        var outInfo = encoder.GetOutputStreamInfo(0);
        bool mftProvidesSamples = (outInfo.Flags & ((int)OutputStreamInfoFlags.OutputStreamProvidesSamples | (int)OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
        int minBufSize = Math.Max(outInfo.Size, 2 * 1024 * 1024);

        for (int safety = 0; safety < 32; safety++)
        {
            IMFSample? callerSample = null;
            IMFMediaBuffer? callerBuffer = null;
            nint callerSamplePtr = IntPtr.Zero;
            if (!mftProvidesSamples)
            {
                callerSample = MediaFactory.MFCreateSample();
                callerBuffer = MediaFactory.MFCreateMemoryBuffer(minBufSize);
                callerSample.AddBuffer(callerBuffer);
                callerSamplePtr = callerSample.NativePointer;
            }

            var rawOutput = new RawMftOutputDataBuffer
            {
                StreamID = 0,
                Sample = callerSamplePtr,
                Status = 0,
                Events = IntPtr.Zero
            };

            try
            {
                uint status = 0;
                int hrCode = processOutput(mftPtr, 0u, 1u, &rawOutput, &status);
                if (hrCode == MfETransformNeedMoreInput)
                {
                    break;
                }

                if (hrCode == MfETransformStreamChange)
                {
                    outInfo = encoder.GetOutputStreamInfo(0);
                    mftProvidesSamples = (outInfo.Flags & ((int)OutputStreamInfoFlags.OutputStreamProvidesSamples | (int)OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
                    minBufSize = Math.Max(outInfo.Size, minBufSize);
                    continue;
                }

                if (hrCode == MfEBufferTooSmall && minBufSize < 16 * 1024 * 1024)
                {
                    minBufSize *= 2;
                    continue;
                }

                Marshal.ThrowExceptionForHR(hrCode);

                if (rawOutput.Sample != IntPtr.Zero)
                {
                    if (callerSample is not null && rawOutput.Sample == callerSamplePtr)
                    {
                        var bytes = CopySampleBytes(callerSample);
                        if (bytes.Length > 0)
                        {
                            bool isKeyFrame = IsKeyFrameSample(callerSample, bytes);
                            results.Add(new EncodedH264Packet(_width, _height, timestampMs, isKeyFrame, bytes));
                        }
                    }
                    else
                    {
                        using var mftSample = new IMFSample(rawOutput.Sample);
                        rawOutput.Sample = IntPtr.Zero;
                        var bytes = CopySampleBytes(mftSample);
                        if (bytes.Length > 0)
                        {
                            bool isKeyFrame = IsKeyFrameSample(mftSample, bytes);
                            results.Add(new EncodedH264Packet(_width, _height, timestampMs, isKeyFrame, bytes));
                        }
                    }
                }
            }
            finally
            {
                if (rawOutput.Sample != IntPtr.Zero && rawOutput.Sample != callerSamplePtr)
                {
                    Marshal.Release(rawOutput.Sample);
                }

                if (rawOutput.Events != IntPtr.Zero)
                {
                    Marshal.Release(rawOutput.Events);
                }

                callerBuffer?.Dispose();
                callerSample?.Dispose();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawMftOutputDataBuffer
    {
        public uint StreamID;
        public nint Sample;
        public uint Status;
        public nint Events;
    }

    private static unsafe IMFSample CreateInputSample(byte[] nv12Data, long sampleTime100Ns, long duration100Ns)
    {
        var sample = MediaFactory.MFCreateSample();
        using var buffer = MediaFactory.MFCreateMemoryBuffer(nv12Data.Length);

        buffer.Lock(out var ptr, out _, out _);
        try
        {
            Marshal.Copy(nv12Data, 0, ptr, nv12Data.Length);
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.CurrentLength = nv12Data.Length;
        sample.AddBuffer(buffer);
        sample.SampleTime = sampleTime100Ns;
        sample.SampleDuration = duration100Ns;
        return sample;
    }

    private static byte[] CopySampleBytes(IMFSample sample)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out var ptr, out _, out var currentLength);
        try
        {
            if (currentLength <= 0)
            {
                return Array.Empty<byte>();
            }

            var data = new byte[currentLength];
            Marshal.Copy(ptr, data, 0, currentLength);
            return data;
        }
        finally
        {
            buffer.Unlock();
        }
    }

    private static bool IsKeyFrameSample(IMFSample sample, byte[] h264Bytes)
    {
        try
        {
            if (sample.GetUInt32(MfSampleExtensionCleanPoint) != 0)
            {
                return true;
            }
        }
        catch
        {
            // Fallback to Annex-B NAL unit inspection
        }

        return ContainsIdrNalUnit(h264Bytes);
    }

    public static bool ContainsIdrNalUnit(ReadOnlySpan<byte> h264)
    {
        for (int i = 0; i < h264.Length - 4; i++)
        {
            if (h264[i] == 0 && h264[i + 1] == 0)
            {
                int nalIdx = -1;
                if (h264[i + 2] == 1)
                {
                    nalIdx = i + 3;
                }
                else if (h264[i + 2] == 0 && h264[i + 3] == 1 && i + 4 < h264.Length)
                {
                    nalIdx = i + 4;
                }

                if (nalIdx >= 0 && nalIdx < h264.Length)
                {
                    int nalType = h264[nalIdx] & 0x1F;
                    if (nalType is 5 or 7) // IDR or SPS
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private void TryConfigureCodecApi(IMFTransform encoder, int fps)
    {
        try
        {
            var unk = Marshal.GetObjectForIUnknown(encoder.NativePointer);
            if (unk is ICodecApi api)
            {
                _codecApi = api;
                object lowLatency = true;
                api.SetValue(CodecApiAvLowLatencyMode, ref lowLatency);

                object gopSize = (uint)(fps * 2);
                api.SetValue(CodecApiAvEncMpvGopSize, ref gopSize);
            }
        }
        catch
        {
            // Optional tuning
        }
    }

    private void TryForceKeyFrame()
    {
        if (_codecApi is null)
        {
            return;
        }

        try
        {
            object force = (uint)1;
            _codecApi.SetValue(CodecApiAvEncVideoForceKeyFrame, ref force);
        }
        catch
        {
            // Best effort
        }
    }

    private static IMFTransform CreateTransform(Guid clsid)
    {
        var type = Type.GetTypeFromCLSID(clsid)
            ?? throw new InvalidOperationException($"COM class {clsid} not found.");
        var instance = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException($"Failed to instantiate COM class {clsid}.");

        var unkPtr = Marshal.GetIUnknownForObject(instance);
        try
        {
            var iidTransform = typeof(IMFTransform).GUID;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unkPtr, ref iidTransform, out var mftPtr));
            return new IMFTransform(mftPtr);
        }
        finally
        {
            Marshal.Release(unkPtr);
            Marshal.FinalReleaseComObject(instance);
        }
    }

    private static void EnsureMediaFoundationStarted()
    {
        if (Interlocked.CompareExchange(ref _mfStarted, 1, 0) == 0)
        {
            Marshal.ThrowExceptionForHR(NativeMfStartup(0x00020070u, 0));
        }
    }

    [DllImport("mfplat.dll", EntryPoint = "MFStartup", ExactSpelling = true)]
    private static extern int NativeMfStartup(uint version, uint dwFlags);

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    private void ReleaseEncoder()
    {
        if (_codecApi is not null)
        {
            try
            {
                Marshal.ReleaseComObject(_codecApi);
            }
            catch
            {
                // Ignore
            }
            _codecApi = null;
        }

        if (_encoder is not null)
        {
            try
            {
                _encoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
                _encoder.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
            }
            catch
            {
                // Ignore
            }

            _encoder.Dispose();
            _encoder = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseEncoder();
        }
    }

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecApi
    {
        [PreserveSig] int IsSupported([In, MarshalAs(UnmanagedType.LPStruct)] Guid api);
        [PreserveSig] int IsModifiable([In, MarshalAs(UnmanagedType.LPStruct)] Guid api);
        [PreserveSig] int GetParameterRange([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out object valueMin, out object valueMax, out object steppingDelta);
        [PreserveSig] int GetParameterValues([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out IntPtr values, out uint valuesCount);
        [PreserveSig] int GetDefaultValue([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out object value);
        [PreserveSig] int GetValue([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out object value);
        [PreserveSig] int SetValue([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, [In] ref object value);
    }
}
