namespace RemoteDesk.Viewer.Video;

public static class Nv12ToBgraConverter
{
    /// <summary>
    /// Converts NV12 (with explicit row stride and plane height) to packed BGRA32 (allocating a new array).
    /// </summary>
    public static byte[] Convert(
        ReadOnlySpan<byte> nv12,
        int width,
        int height,
        int yStride,
        int planeHeight)
    {
        if (width <= 0 || height <= 0 || yStride < width || nv12.IsEmpty)
        {
            return Array.Empty<byte>();
        }

        var output = new byte[width * height * 4];
        return ConvertInto(nv12, width, height, yStride, planeHeight, output) ? output : Array.Empty<byte>();
    }

    /// <summary>
    /// Converts NV12 into a caller-owned reusable BGRA32 buffer (zero per-frame LOH allocation) with strict bounds checks.
    /// </summary>
    public static unsafe bool ConvertInto(
        ReadOnlySpan<byte> nv12,
        int width,
        int height,
        int yStride,
        int planeHeight,
        byte[] output)
    {
        if (width <= 0 || height <= 0 || yStride < width || nv12.IsEmpty)
        {
            return false;
        }

        int requiredOut = width * height * 4;
        if (output is null || output.Length < requiredOut)
        {
            return false;
        }

        long yBytesRequired = (long)(height - 1) * yStride + width;
        if (nv12.Length < yBytesRequired)
        {
            return false;
        }

        long uvPlaneOffset = (long)yStride * Math.Max(height, planeHeight);
        int uvRows = height / 2;
        long uvBytesNeeded = uvRows > 0 ? (long)(uvRows - 1) * yStride + ((width + 1) & ~1) : 0;

        if (uvPlaneOffset + uvBytesNeeded > nv12.Length)
        {
            uvPlaneOffset = (long)yStride * height;
        }

        bool hasValidUv = uvRows > 0 && uvPlaneOffset + uvBytesNeeded <= nv12.Length;
        int maxUvByteIndex = hasValidUv ? (int)(nv12.Length - uvPlaneOffset) : 0;

        fixed (byte* srcBase = nv12)
        fixed (byte* dstBase = output)
        {
            byte* yPlane = srcBase;
            byte* uvPlane = hasValidUv ? srcBase + uvPlaneOffset : null;

            for (int row = 0; row < height; row++)
            {
                byte* yRow = yPlane + ((long)row * yStride);
                long uvRowOffset = (long)(row >> 1) * yStride;
                byte* uvRow = hasValidUv && (uvRowOffset + width <= maxUvByteIndex)
                    ? uvPlane + uvRowOffset
                    : null;
                byte* dstRow = dstBase + ((long)row * width * 4);

                for (int col = 0; col < width; col++)
                {
                    int c = yRow[col] - 16;
                    if (c < 0) c = 0;

                    int d = 0;
                    int e = 0;
                    if (uvRow is not null)
                    {
                        int uvCol = col & ~1;
                        if (uvCol + 1 < yStride)
                        {
                            d = uvRow[uvCol] - 128;
                            e = uvRow[uvCol + 1] - 128;
                        }
                    }

                    int r = (298 * c + 409 * e + 128) >> 8;
                    int g = (298 * c - 100 * d - 208 * e + 128) >> 8;
                    int b = (298 * c + 516 * d + 128) >> 8;

                    int dstOffset = col * 4;
                    dstRow[dstOffset] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
                    dstRow[dstOffset + 1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
                    dstRow[dstOffset + 2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
                    dstRow[dstOffset + 3] = 255;
                }
            }
        }

        return true;
    }
}
