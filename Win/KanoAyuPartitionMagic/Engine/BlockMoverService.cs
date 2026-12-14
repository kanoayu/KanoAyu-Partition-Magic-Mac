namespace KanoAyuPartitionMagic.Engine;

public sealed class BlockMoverException : Exception
{
    public BlockMoverException(string message) : base(message) { }
}

public static class BlockMoverService
{
    public const int DefaultChunkBytes = 4 * 1024 * 1024;

    public static void MoveRange(
        IRandomAccessDiskIO io,
        ulong srcOffset,
        ulong dstOffset,
        ulong byteCount,
        Action<double>? onProgress = null)
    {
        if (byteCount == 0)
        {
            throw new BlockMoverException("移動サイズまたはオフセットが不正です。");
        }

        if (srcOffset + byteCount > io.TotalSizeBytes || dstOffset + byteCount > io.TotalSizeBytes)
        {
            throw new BlockMoverException("移動先がディスク容量の範囲を超えています。");
        }

        if (srcOffset == dstOffset)
        {
            onProgress?.Invoke(1.0);
            return;
        }

        ulong chunk = DefaultChunkBytes;
        ulong copied = 0;

        if (dstOffset < srcOffset)
        {
            CopyForward(io, srcOffset, dstOffset, byteCount, chunk, ref copied, onProgress);
        }
        else
        {
            CopyBackward(io, srcOffset, dstOffset, byteCount, chunk, ref copied, onProgress);
        }

        io.Flush();
    }

    private static void CopyForward(
        IRandomAccessDiskIO io,
        ulong srcOffset,
        ulong dstOffset,
        ulong byteCount,
        ulong chunk,
        ref ulong copied,
        Action<double>? onProgress)
    {
        while (copied < byteCount)
        {
            int len = (int)Math.Min(chunk, byteCount - copied);
            byte[] data = io.ReadBytes(srcOffset + copied, len);
            io.WriteBytes(dstOffset + copied, data);
            copied += (ulong)len;
            onProgress?.Invoke((double)copied / byteCount);
        }
    }

    private static void CopyBackward(
        IRandomAccessDiskIO io,
        ulong srcOffset,
        ulong dstOffset,
        ulong byteCount,
        ulong chunk,
        ref ulong copied,
        Action<double>? onProgress)
    {
        while (copied < byteCount)
        {
            ulong remaining = byteCount - copied;
            int len = (int)Math.Min(chunk, remaining);
            ulong srcPos = srcOffset + remaining - (ulong)len;
            ulong dstPos = dstOffset + remaining - (ulong)len;
            byte[] data = io.ReadBytes(srcPos, len);
            io.WriteBytes(dstPos, data);
            copied += (ulong)len;
            onProgress?.Invoke((double)copied / byteCount);
        }
    }
}
