using System.Runtime.InteropServices;
using RemoteDesk.Core.Models;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace RemoteDesk.Viewer.Video;

/// <summary>
/// Windows Media Foundation H.264 decoder (built-in Microsoft H.264 Decoder MFT — no external GPL/LGPL binaries).
/// Uses pooled BGRA ring buffers and reusable NV12/COM buffers to eliminate LOH memory churn during 1080p high-motion streaming.
/// </summary>
public sealed class MediaFoundationH264Decoder : IDisposable
{
    private static readonly Guid ClsidCmsH264DecoderMft = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid CodecApiAvLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    private static readonly int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private static readonly int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    private static readonly int MfENotAccepting = unchecked((int)0xC00D36B5);

    private static int _mfStarted;

    private readonly object _sync = new();
    private IMFTransform? _decoder;
    private byte[] _nv12Scratch = Array.Empty<byte>();
    private readonly byte[]?[] _bgraRing = new byte[4][];
    private int _bgraRingIndex;
    private int _bgraRingBufferBytes;

    private int _configuredWidth;
    private int _configuredHeight;
    private int _outputWidth;
    private int _outputHeight;
    private int _outputStride;
    private int _outputPlaneHeight;
    private long _frameCounter;
    private bool _disposed;

    public void Reset()
    {
        lock (_sync)
        {
            ReleaseDecoder();
            _configuredWidth = 0;
            _configuredHeight = 0;
        }
    }

    public IReadOnlyList<DecodedVideoFrame> DecodeFrame(
        byte[] h264Data,
        int width,
        int height,
        long timestampMs,
        bool isKeyFrame)
    {
        if (h264Data is null || h264Data.Length == 0 || width < 16 || height < 16)
        {
            return Array.Empty<DecodedVideoFrame>();
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return Array.Empty<DecodedVideoFrame>();
            }

            var evenWidth = Math.Max(16, width & ~1);
            var evenHeight = Math.Max(16, height & ~1);

            if (_decoder is null || _configuredWidth != evenWidth || _configuredHeight != evenHeight)
            {
                InitializeDecoder(evenWidth, evenHeight);
            }

            var results = new List<DecodedVideoFrame>(2);
            using (var sample = CreateInputSample(h264Data, _frameCounter++ * 333_333L))
            {
                try
                {
                    _decoder!.ProcessInput(0, sample, 0);
                }
                catch (SharpGenException ex) when (ex.ResultCode.Code == MfENotAccepting)
                {
                    DrainDecodedFramesInto(results, evenWidth, evenHeight, timestampMs, isKeyFrame);
                    _decoder!.ProcessInput(0, sample, 0);
                }
            }

            DrainDecodedFramesInto(results, evenWidth, evenHeight, timestampMs, isKeyFrame);
            return results;
        }
    }

    private void InitializeDecoder(int width, int height)
    {
        ReleaseDecoder();
        EnsureMediaFoundationStarted();

        _configuredWidth = width;
        _configuredHeight = height;
        _outputWidth = width;
        _outputHeight = height;
        _outputStride = width;
        _outputPlaneHeight = height;
        _frameCounter = 0;

        _decoder = CreateTransform(ClsidCmsH264DecoderMft);

        try
        {
            using var attrs = _decoder.Attributes;
            attrs.Set(CodecApiAvLowLatencyMode, 1u);
        }
        catch
        {
            // Optional low-latency attribute
        }

        using (var inputType = MediaFactory.MFCreateMediaType())
        {
            inputType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            inputType.Set(MediaTypeAttributeKeys.Subtype, MfVideoFormatH264);
            inputType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)width, (uint)height));
            inputType.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
            _decoder.SetInputType(0, inputType, 0);
        }

        SelectNv12OutputType(_decoder, width, height);

        _decoder.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _decoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    private void SelectNv12OutputType(IMFTransform decoder, int fallbackWidth, int fallbackHeight)
    {
        for (int index = 0; index < 32; index++)
        {
            IMFMediaType? candidate;
            try
            {
                candidate = decoder.GetOutputAvailableType(0, index);
            }
            catch
            {
                break;
            }

            using (candidate)
            {
                var subtype = candidate.GetGUID(MediaTypeAttributeKeys.Subtype);
                if (subtype == MfVideoFormatNv12)
                {
                    decoder.SetOutputType(0, candidate, 0);
                    ReadOutputGeometry(candidate, fallbackWidth, fallbackHeight);
                    return;
                }
            }
        }

        using var explicitNv12 = MediaFactory.MFCreateMediaType();
        explicitNv12.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        explicitNv12.Set(MediaTypeAttributeKeys.Subtype, MfVideoFormatNv12);
        explicitNv12.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)fallbackWidth, (uint)fallbackHeight));
        decoder.SetOutputType(0, explicitNv12, 0);
        ReadOutputGeometry(explicitNv12, fallbackWidth, fallbackHeight);
    }

    private void ReadOutputGeometry(IMFMediaType outputType, int fallbackWidth, int fallbackHeight)
    {
        _outputWidth = fallbackWidth;
        _outputHeight = fallbackHeight;
        _outputPlaneHeight = fallbackHeight;
        _outputStride = fallbackWidth;

        try
        {
            var packedSize = outputType.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            int mfWidth = (int)(packedSize >> 32);
            int mfHeight = (int)(packedSize & 0xFFFFFFFF);
            if (mfWidth > 0 && mfHeight > 0)
            {
                _outputPlaneHeight = mfHeight;
                _outputWidth = Math.Min(fallbackWidth, mfWidth);
                _outputHeight = Math.Min(fallbackHeight, mfHeight);
                _outputStride = mfWidth;
            }
        }
        catch
        {
            // Keep fallback
        }

        try
        {
            var stride = unchecked((int)outputType.GetUInt32(MediaTypeAttributeKeys.DefaultStride));
            if (Math.Abs(stride) >= _outputWidth)
            {
                _outputStride = Math.Abs(stride);
            }
        }
        catch
        {
            // Use mfWidth as stride
        }
    }

    private unsafe void DrainDecodedFramesInto(
        List<DecodedVideoFrame> results,
        int targetWidth,
        int targetHeight,
        long timestampMs,
        bool isKeyFrame)
    {
        var decoder = _decoder!;
        nint mftPtr = decoder.NativePointer;
        var processOutput = (delegate* unmanaged[Stdcall]<nint, uint, uint, RawMftOutputDataBuffer*, uint*, int>)(*(nint*)(*(nint*)mftPtr + 25 * sizeof(nint)));

        for (int safety = 0; safety < 16; safety++)
        {
            var outInfo = decoder.GetOutputStreamInfo(0);
            bool mftRequiresOwnSamples = (outInfo.Flags & ((int)OutputStreamInfoFlags.OutputStreamProvidesSamples | (int)OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
            int minBufSize = Math.Max(outInfo.Size, _outputStride * _outputPlaneHeight * 3 / 2 + 4096);

            IMFSample? callerSample = null;
            IMFMediaBuffer? callerBuffer = null;
            nint callerSamplePtr = IntPtr.Zero;
            if (!mftRequiresOwnSamples)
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
                    SelectNv12OutputType(decoder, targetWidth, targetHeight);
                    continue;
                }

                Marshal.ThrowExceptionForHR(hrCode);

                if (rawOutput.Sample != IntPtr.Zero && _outputWidth > 0 && _outputHeight > 0)
                {
                    int nv12Len;
                    if (callerSample is not null && rawOutput.Sample == callerSamplePtr)
                    {
                        nv12Len = CopySampleBytesIntoScratch(callerSample);
                    }
                    else
                    {
                        using var mftSample = new IMFSample(rawOutput.Sample);
                        rawOutput.Sample = IntPtr.Zero; // Ownership transferred to mftSample
                        nv12Len = CopySampleBytesIntoScratch(mftSample);
                    }

                    if (nv12Len > 0)
                    {
                        var bgra = RentBgraRingBuffer(_outputWidth * _outputHeight * 4);
                        if (Nv12ToBgraConverter.ConvertInto(
                                _nv12Scratch.AsSpan(0, nv12Len),
                                _outputWidth,
                                _outputHeight,
                                _outputStride,
                                _outputPlaneHeight,
                                bgra))
                        {
                            results.Add(new DecodedVideoFrame(_outputWidth, _outputHeight, _outputWidth * 4, bgra, timestampMs, isKeyFrame));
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

    private byte[] RentBgraRingBuffer(int requiredBytes)
    {
        if (_bgraRingBufferBytes != requiredBytes)
        {
            for (int i = 0; i < _bgraRing.Length; i++)
            {
                _bgraRing[i] = new byte[requiredBytes];
            }

            _bgraRingBufferBytes = requiredBytes;
            _bgraRingIndex = 0;
        }

        var buffer = _bgraRing[_bgraRingIndex]!;
        _bgraRingIndex = (_bgraRingIndex + 1) % _bgraRing.Length;
        return buffer;
    }

    private static IMFSample CreateInputSample(byte[] h264Data, long sampleTime100Ns)
    {
        var sample = MediaFactory.MFCreateSample();
        using var buffer = MediaFactory.MFCreateMemoryBuffer(h264Data.Length);

        buffer.Lock(out var ptr, out _, out _);
        try
        {
            Marshal.Copy(h264Data, 0, ptr, h264Data.Length);
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.CurrentLength = h264Data.Length;
        sample.AddBuffer(buffer);
        sample.SampleTime = sampleTime100Ns;
        sample.SampleDuration = 333_333;
        return sample;
    }

    private int CopySampleBytesIntoScratch(IMFSample sample)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out var ptr, out _, out var currentLength);
        try
        {
            if (currentLength <= 0)
            {
                return 0;
            }

            if (_nv12Scratch.Length < currentLength)
            {
                _nv12Scratch = new byte[currentLength];
            }

            Marshal.Copy(ptr, _nv12Scratch, 0, currentLength);
            return currentLength;
        }
        finally
        {
            buffer.Unlock();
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

    private void ReleaseDecoder()
    {
        if (_decoder is not null)
        {
            try
            {
                _decoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
            }
            catch
            {
                // Ignore
            }

            _decoder.Dispose();
            _decoder = null;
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
            ReleaseDecoder();
        }
    }
}
