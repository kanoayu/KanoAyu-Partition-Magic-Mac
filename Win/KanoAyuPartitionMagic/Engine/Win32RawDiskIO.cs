using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public enum AccessMode
{
    ReadOnly,
    ReadWrite
}

public sealed class DiskIOException : IOException
{
    public int Win32ErrorCode { get; }

    public DiskIOException(string message, int win32ErrorCode = 0)
        : base(message)
    {
        Win32ErrorCode = win32ErrorCode;
    }
}

public interface IRandomAccessDiskIO : IDisposable
{
    ulong TotalSizeBytes { get; }
    uint LogicalBlockSize { get; }
    AccessMode Mode { get; }

    byte[] ReadBytes(ulong offset, int length);
    void WriteBytes(ulong offset, ReadOnlySpan<byte> data);
    void Flush();
}

public sealed class Win32RawDiskIO : IRandomAccessDiskIO
{
    private const uint GenericRead = 0x8000_0000u;
    private const uint GenericWrite = 0x4000_0000u;
    private const uint FileShareRead = 0x0000_0001u;
    private const uint FileShareWrite = 0x0000_0002u;
    private const uint OpenExisting = 3u;
    private const uint FileAttributeNormal = 0x0000_0080u;
    private const uint FileFlagNoBuffering = 0x2000_0000u;
    private const uint FileFlagWriteThrough = 0x8000_0000u;

    private const uint IoctlDiskGetDriveGeometryEx = 0x0007_00A0u;
    private const uint IoctlDiskGetLengthInfo = 0x0007_405Cu;
    private const uint IoctlDiskUpdateProperties = 0x0007_0140u;
    private const uint FsctlAllowExtendedDasdIo = 0x0009_0083u;
    private const int MaxChunkSize = 4 * 1024 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly bool _isDevice;
    private bool _disposed;

    public string DevicePath { get; }
    public ulong TotalSizeBytes { get; }
    public uint LogicalBlockSize { get; }
    public AccessMode Mode { get; }

    public Win32RawDiskIO(
        string path,
        AccessMode mode,
        ulong? knownSizeBytes = null,
        uint blockSize = 512)
    {
        DevicePath = path;
        Mode = mode;
        _isDevice = path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal);

        uint access = mode == AccessMode.ReadWrite ? (GenericRead | GenericWrite) : GenericRead;
        uint flags = _isDevice && mode == AccessMode.ReadWrite
            ? (FileFlagNoBuffering | FileFlagWriteThrough)
            : FileAttributeNormal;

        _handle = NativeDiskApi.CreateFileW(
            path,
            access,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero);

        if (_handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 5)
            {
                throw new DiskIOException($"アクセス権限が不足しています (管理者権限が必要です): {path}", err);
            }

            throw new DiskIOException($"デバイスを開けません: {path} (Win32 error {err}: {new Win32Exception(err).Message})", err);
        }

        if (_isDevice)
        {
            NativeDiskApi.DeviceIoControl(_handle, FsctlAllowExtendedDasdIo, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }

        LogicalBlockSize = DetectBlockSize(_handle, _isDevice, blockSize);
        TotalSizeBytes = DetectTotalSize(_handle, _isDevice, path, knownSizeBytes);

        if (TotalSizeBytes == 0)
        {
            _handle.Dispose();
            throw new DiskIOException($"ディスクサイズを取得できませんでした: {path}");
        }
    }

    public byte[] ReadBytes(ulong offset, int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (length < 0)
        {
            throw new DiskIOException($"読み取り長が不正です: {length}");
        }

        if (length == 0)
        {
            return [];
        }

        ulong end = offset + (ulong)length;
        if (end > TotalSizeBytes)
        {
            throw new DiskIOException($"ディスク範囲外の読み取り要求です (offset={offset}, len={length}, total={TotalSizeBytes})");
        }

        ulong blk = LogicalBlockSize;
        ulong alignedStart = ByteFormatter.AlignDown(offset, blk);
        ulong alignedEnd = Math.Min(TotalSizeBytes, ByteFormatter.AlignUp(end, blk));
        int alignedLen = (int)(alignedEnd - alignedStart);

        byte[] raw = ReadAligned(alignedStart, alignedLen);
        int sliceStart = (int)(offset - alignedStart);

        if (sliceStart == 0 && alignedLen == length)
        {
            return raw;
        }

        byte[] sliced = new byte[length];
        Buffer.BlockCopy(raw, sliceStart, sliced, 0, length);
        return sliced;
    }

    public void WriteBytes(ulong offset, ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Mode != AccessMode.ReadWrite)
        {
            throw new DiskIOException("読み取り専用モードのため書き込みできません。");
        }

        if (data.IsEmpty)
        {
            return;
        }

        ulong end = offset + (ulong)data.Length;
        if (end > TotalSizeBytes)
        {
            throw new DiskIOException($"ディスク範囲外の書き込み要求です (offset={offset}, len={data.Length}, total={TotalSizeBytes})");
        }

        ulong blk = LogicalBlockSize;
        bool isAligned = (offset % blk == 0) && ((ulong)data.Length % blk == 0);

        if (isAligned)
        {
            WriteAligned(offset, data.ToArray());
            return;
        }

        ulong alignedStart = ByteFormatter.AlignDown(offset, blk);
        ulong alignedEnd = ByteFormatter.AlignUp(end, blk);
        int bounceLen = (int)(alignedEnd - alignedStart);

        byte[] bounce = ReadAligned(alignedStart, bounceLen);
        int innerStart = (int)(offset - alignedStart);
        data.CopyTo(bounce.AsSpan(innerStart, data.Length));
        WriteAligned(alignedStart, bounce);
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Mode == AccessMode.ReadWrite)
        {
            NativeDiskApi.FlushFileBuffers(_handle);
        }
    }

    public void UpdateDiskProperties()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_isDevice)
        {
            return;
        }

        NativeDiskApi.DeviceIoControl(_handle, IoctlDiskUpdateProperties, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle.Dispose();
    }

    private byte[] ReadAligned(ulong offset, int length)
    {
        byte[] result = new byte[length];
        int totalRead = 0;

        while (totalRead < length)
        {
            int chunkSize = Math.Min(MaxChunkSize, length - totalRead);
            SeekTo(offset + (ulong)totalRead);

            byte[] temp = new byte[chunkSize];
            bool ok = NativeDiskApi.ReadFile(_handle, temp, (uint)chunkSize, out uint bytesRead, IntPtr.Zero);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                throw new DiskIOException($"読み取りに失敗しました (offset={offset + (ulong)totalRead}, Win32 error {err})", err);
            }

            if (bytesRead == 0)
            {
                throw new DiskIOException($"予期しない EOF に達しました (offset={offset + (ulong)totalRead})");
            }

            Buffer.BlockCopy(temp, 0, result, totalRead, (int)bytesRead);
            totalRead += (int)bytesRead;
        }

        return result;
    }

    private void WriteAligned(ulong offset, byte[] data)
    {
        int totalWritten = 0;

        while (totalWritten < data.Length)
        {
            int chunkSize = Math.Min(MaxChunkSize, data.Length - totalWritten);
            SeekTo(offset + (ulong)totalWritten);

            byte[] chunk = new byte[chunkSize];
            Buffer.BlockCopy(data, totalWritten, chunk, 0, chunkSize);

            bool ok = NativeDiskApi.WriteFile(_handle, chunk, (uint)chunkSize, out uint bytesWritten, IntPtr.Zero);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                throw new DiskIOException($"書き込みに失敗しました (offset={offset + (ulong)totalWritten}, Win32 error {err}: {new Win32Exception(err).Message})", err);
            }

            totalWritten += (int)bytesWritten;
        }
    }

    private void SeekTo(ulong offset)
    {
        if (!NativeDiskApi.SetFilePointerEx(_handle, (long)offset, out _, 0))
        {
            int err = Marshal.GetLastWin32Error();
            throw new DiskIOException($"シークに失敗しました (offset={offset}, Win32 error {err})", err);
        }
    }

    private static uint DetectBlockSize(SafeFileHandle handle, bool isDevice, uint fallback)
    {
        if (!isDevice)
        {
            return Math.Max(512u, fallback);
        }

        byte[] outBuf = new byte[64];
        bool ok = NativeDiskApi.DeviceIoControl(
            handle,
            IoctlDiskGetDriveGeometryEx,
            IntPtr.Zero,
            0,
            outBuf,
            (uint)outBuf.Length,
            out uint returned,
            IntPtr.Zero);

        if (ok && returned >= 24)
        {
            uint bps = outBuf.ReadU32LE(20) ?? 512u;
            if (bps is 512 or 1024 or 2048 or 4096)
            {
                return bps;
            }
        }

        return Math.Max(512u, fallback);
    }

    private static ulong DetectTotalSize(SafeFileHandle handle, bool isDevice, string path, ulong? knownSize)
    {
        if (knownSize.HasValue && knownSize.Value > 0)
        {
            return knownSize.Value;
        }

        if (isDevice)
        {
            byte[] lenBuf = new byte[8];
            bool ok = NativeDiskApi.DeviceIoControl(
                handle,
                IoctlDiskGetLengthInfo,
                IntPtr.Zero,
                0,
                lenBuf,
                8,
                out uint returned,
                IntPtr.Zero);

            if (ok && returned >= 8)
            {
                return lenBuf.ReadU64LE(0) ?? 0;
            }

            return 0;
        }

        if (!NativeDiskApi.GetFileSizeEx(handle, out long fileSize) || fileSize <= 0)
        {
            return 0;
        }

        ulong rawLen = (ulong)fileSize;
        if (path.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase) && rawLen >= 1024)
        {
            if (IsFixedVhdFooterPresent(handle, rawLen))
            {
                return rawLen - 512;
            }
        }

        return rawLen;
    }

    private static bool IsFixedVhdFooterPresent(SafeFileHandle handle, ulong fileLength)
    {
        if (!NativeDiskApi.SetFilePointerEx(handle, (long)(fileLength - 512), out _, 0))
        {
            return false;
        }

        byte[] footer = new byte[512];
        bool ok = NativeDiskApi.ReadFile(handle, footer, 512, out uint read, IntPtr.Zero);
        if (!ok || read < 512)
        {
            return false;
        }

        string cookie = footer.ReadAscii(0, 8);
        uint diskType = footer.ReadU32BE(0x3C) ?? 0;
        return cookie == "conectix" && diskType == 2;
    }
}

public sealed class SliceDiskIO : IRandomAccessDiskIO
{
    private readonly IRandomAccessDiskIO _parent;
    private readonly ulong _baseOffset;

    public ulong TotalSizeBytes { get; }
    public uint LogicalBlockSize => _parent.LogicalBlockSize;
    public AccessMode Mode => _parent.Mode;

    public SliceDiskIO(IRandomAccessDiskIO parent, ulong baseOffset, ulong sizeBytes)
    {
        if (baseOffset + sizeBytes > parent.TotalSizeBytes)
        {
            throw new DiskIOException($"スライス範囲が親ディスクを超えています (base={baseOffset}, size={sizeBytes}, parent={parent.TotalSizeBytes})");
        }

        _parent = parent;
        _baseOffset = baseOffset;
        TotalSizeBytes = sizeBytes;
    }

    public byte[] ReadBytes(ulong offset, int length)
    {
        if (length < 0 || offset + (ulong)length > TotalSizeBytes)
        {
            throw new DiskIOException($"スライス範囲外の読み取り要求です (offset={offset}, len={length}, total={TotalSizeBytes})");
        }

        return _parent.ReadBytes(_baseOffset + offset, length);
    }

    public void WriteBytes(ulong offset, ReadOnlySpan<byte> data)
    {
        if (offset + (ulong)data.Length > TotalSizeBytes)
        {
            throw new DiskIOException($"スライス範囲外の書き込み要求です (offset={offset}, len={data.Length}, total={TotalSizeBytes})");
        }

        _parent.WriteBytes(_baseOffset + offset, data);
    }

    public void Flush()
    {
        _parent.Flush();
    }

    public void Dispose()
    {
        // Slice does not own parent lifecycle.
    }
}

public sealed class Win32VolumeLockSession : IDisposable
{
    private const uint GenericRead = 0x8000_0000u;
    private const uint GenericWrite = 0x4000_0000u;
    private const uint FileShareRead = 0x0000_0001u;
    private const uint FileShareWrite = 0x0000_0002u;
    private const uint OpenExisting = 3u;
    private const uint IoctlVolumeGetDiskExtents = 0x0056_0000u;
    private const uint FsctlLockVolume = 0x0009_0018u;
    private const uint FsctlDismountVolume = 0x0009_0020u;

    private readonly List<SafeFileHandle> _lockedHandles = [];
    private bool _disposed;

    public int LockedVolumeCount => _lockedHandles.Count;

    public static Win32VolumeLockSession LockDiskVolumes(int diskNumber, Action<string>? onLog = null)
    {
        Win32VolumeLockSession session = new();
        List<string> volumes = FindVolumesOnDisk(diskNumber);

        foreach (string volPath in volumes)
        {
            SafeFileHandle hVol = NativeDiskApi.CreateFileW(
                volPath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (hVol.IsInvalid)
            {
                continue;
            }

            bool locked = TryLockWithRetry(hVol);
            if (!locked)
            {
                hVol.Dispose();
                continue;
            }

            NativeDiskApi.DeviceIoControl(hVol, FsctlDismountVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            session._lockedHandles.Add(hVol);
            onLog?.Invoke($"ボリュームをロック・アンマウントしました: {volPath}");
        }

        return session;
    }

    public static HashSet<int> GetDiskNumbersForDrive(char driveLetter)
    {
        HashSet<int> diskNums = [];
        string path = $@"\\.\{char.ToUpperInvariant(driveLetter)}:";

        using SafeFileHandle handle = NativeDiskApi.CreateFileW(
            path,
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return diskNums;
        }

        CollectExtentDisks(handle, diskNums);
        return diskNums;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (SafeFileHandle handle in _lockedHandles)
        {
            handle.Dispose();
        }

        _lockedHandles.Clear();
    }

    private static bool TryLockWithRetry(SafeFileHandle handle)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (NativeDiskApi.DeviceIoControl(handle, FsctlLockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                return true;
            }

            Thread.Sleep(150);
        }

        return false;
    }

    private static List<string> FindVolumesOnDisk(int targetDiskNumber)
    {
        List<string> matches = [];
        StringBuilder nameBuf = new(1024);

        IntPtr findHandle = NativeDiskApi.FindFirstVolumeW(nameBuf, (uint)nameBuf.Capacity);
        if (findHandle == new IntPtr(-1))
        {
            return matches;
        }

        try
        {
            while (true)
            {
                string trimmed = nameBuf.ToString().TrimEnd('\\');
                if (VolumeBelongsToDisk(trimmed, targetDiskNumber))
                {
                    matches.Add(trimmed);
                }

                nameBuf.Clear();
                if (!NativeDiskApi.FindNextVolumeW(findHandle, nameBuf, (uint)nameBuf.Capacity))
                {
                    break;
                }
            }
        }
        finally
        {
            NativeDiskApi.FindVolumeClose(findHandle);
        }

        return matches;
    }

    private static bool VolumeBelongsToDisk(string volumePath, int targetDiskNumber)
    {
        using SafeFileHandle handle = NativeDiskApi.CreateFileW(
            volumePath,
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return false;
        }

        HashSet<int> disks = [];
        CollectExtentDisks(handle, disks);
        return disks.Contains(targetDiskNumber);
    }

    private static void CollectExtentDisks(SafeFileHandle handle, HashSet<int> diskNums)
    {
        byte[] buf = new byte[1024];
        bool ok = NativeDiskApi.DeviceIoControl(
            handle,
            IoctlVolumeGetDiskExtents,
            IntPtr.Zero,
            0,
            buf,
            (uint)buf.Length,
            out uint returned,
            IntPtr.Zero);

        if (!ok || returned < 16)
        {
            return;
        }

        uint count = buf.ReadU32LE(0) ?? 0;
        for (int i = 0; i < count; i++)
        {
            int offset = 8 + i * 24;
            if (offset + 4 > buf.Length)
            {
                break;
            }

            uint num = buf.ReadU32LE(offset) ?? uint.MaxValue;
            if (num != uint.MaxValue)
            {
                diskNums.Add((int)num);
            }
        }
    }
}

public static class Win32PrivilegeHelper
{
    public static bool IsElevated()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        WindowsPrincipal principal = new(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
}

internal static class NativeDiskApi
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ReadFile(
        SafeFileHandle hFile,
        [Out] byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WriteFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetFilePointerEx(
        SafeFileHandle hFile,
        long liDistanceToMove,
        out long lpNewFilePointer,
        uint dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FlushFileBuffers(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileSizeEx(SafeFileHandle hFile, out long lpFileSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstVolumeW([Out] StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindNextVolumeW(IntPtr hFindVolume, [Out] StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindVolumeClose(IntPtr hFindVolume);
}
