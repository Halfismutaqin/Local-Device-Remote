namespace RemoteDesk.Host.Video;

public static class PixelFormatConverter
{
    /// <summary>
    /// Converts BGRA32 (top-down) into packed NV12 (Y plane followed by interleaved UV plane).
    /// Width and height must be positive and even.
    /// </summary>
    public static unsafe void BgraToNv12(
        ReadOnlySpan<byte> bgra,
        int srcStride,
        int width,
        int height,
        Span<byte> nv12Destination)
    {
        var yPlaneSize = width * height;
        var requiredSize = yPlaneSize + (yPlaneSize / 2);
        if (nv12Destination.Length < requiredSize)
        {
            throw new ArgumentException($"NV12 destination buffer too small. Needed {requiredSize} bytes.", nameof(nv12Destination));
        }

        fixed (byte* srcBase = bgra)
        fixed (byte* dstBase = nv12Destination)
        {
            byte* yPlane = dstBase;
            byte* uvPlane = dstBase + yPlaneSize;

            for (int row = 0; row < height; row++)
            {
                byte* srcRow = srcBase + (row * srcStride);
                byte* yRow = yPlane + (row * width);
                bool writeUv = (row & 1) == 0;
                byte* uvRow = writeUv ? uvPlane + ((row >> 1) * width) : null;

                for (int col = 0; col < width; col++)
                {
                    int offset = col * 4;
                    int b = srcRow[offset];
                    int g = srcRow[offset + 1];
                    int r = srcRow[offset + 2];

                    // BT.601 studio swing
                    int y = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
                    yRow[col] = (byte)(y < 0 ? 0 : (y > 255 ? 255 : y));

                    if (writeUv && (col & 1) == 0)
                    {
                        int u = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                        int v = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                        uvRow![col] = (byte)(u < 0 ? 0 : (u > 255 ? 255 : u));
                        uvRow[col + 1] = (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));
                    }
                }
            }
        }
    }
}
