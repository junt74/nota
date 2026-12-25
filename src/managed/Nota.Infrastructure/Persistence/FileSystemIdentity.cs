// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// OS-specific filesystem identity inspection and write-excluded deletion for
// DirectoryCopyTransaction ownership verification.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Nota.Infrastructure;

internal readonly record struct FsObjectId(ulong Volume, ulong High, ulong Low);

internal readonly record struct PathSnapshot(
    bool Exists, bool IsRegularFile, bool IsDirectory, bool IsReparsePoint,
    FsObjectId? Identity, long Length, long LastWriteStamp)
{
    public static readonly PathSnapshot NotFound = default;
}

internal enum FileOwnership { Missing, Owned, Foreign, Blocked }

internal static unsafe partial class FileSystemIdentity
{
    public static PathSnapshot InspectNoFollow(string path)
    {
        if (OperatingSystem.IsLinux()) return InspectLinux(path);
        if (OperatingSystem.IsMacOS()) return InspectMac(path);
        if (OperatingSystem.IsWindows()) return InspectWindows(path);
        return InspectFallback(path);
    }

    public static bool MatchesFileMetadata(in PathSnapshot actual, PublishedFileRecord expected)
    {
        if (actual.IsReparsePoint || !actual.IsRegularFile) return false;
        if (expected.Identity is not { } expectedId || actual.Identity != expectedId)
            return false;
        return actual.Length == expected.Length && actual.LastWriteStamp == expected.LastWriteStamp;
    }

    public static FileOwnership InspectFileOwnership(string path, PublishedFileRecord record, out Exception? error)
    {
        error = null;
        try
        {
            var before = InspectNoFollow(path);
            if (!before.Exists) return FileOwnership.Missing;
            if (!MatchesFileMetadata(before, record)) return FileOwnership.Foreign;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length != record.Length) return FileOwnership.Foreign;
                string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (!string.Equals(sha, record.Sha256, StringComparison.Ordinal))
                    return FileOwnership.Foreign;
            }

            var after = InspectNoFollow(path);
            if (!after.Exists) return FileOwnership.Missing;
            return MatchesFileMetadata(after, record) ? FileOwnership.Owned : FileOwnership.Foreign;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileOwnership.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return FileOwnership.Blocked;
        }
    }

    public static FileOwnership TryVerifyAndDeleteOwned(string path, PublishedFileRecord record, out Exception? error)
    {
        error = null;
        try
        {
            if (OperatingSystem.IsLinux()) return TryVerifyAndDeleteLinux(path, record, out error);
            if (OperatingSystem.IsMacOS()) return TryVerifyAndDeleteMac(path, record, out error);
            if (OperatingSystem.IsWindows()) return TryVerifyAndDeleteWindows(path, record, out error);
            error = new IOException($"Cannot exclude concurrent writes before deleting '{path}' on this platform.");
            return FileOwnership.Blocked;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileOwnership.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return FileOwnership.Blocked;
        }
    }

    public static void ClearReadOnlyAttributesIfWindows(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
                ClearReadOnlyFileIfWindows(entry);
            ClearReadOnlyFileIfWindows(directory);
        }
        catch { /* best-effort */ }
    }

    public static void ClearReadOnlyFileIfWindows(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { /* best-effort */ }
    }

    private static bool VerifyStreamContent(SafeFileHandle handle, PublishedFileRecord record)
    {
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length != record.Length)
            return false;
        string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return string.Equals(sha, record.Sha256, StringComparison.Ordinal);
    }

    // --- Linux: statx + open(O_NOFOLLOW) + fcntl(F_SETLEASE, F_RDLCK) ------

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x0001u;
    private const uint StatxMtime = 0x0040u;
    private const uint StatxIno = 0x0100u;
    private const uint StatxSize = 0x0200u;
    private const int LinuxORdOnly = 0;
    private const int LinuxOCloExec = 0x80000;
    private const int LinuxFSetLease = 1024;
    private const int LinuxFRdLck = 0;
    private const int LinuxFUnlck = 2;

    private static int LinuxONoFollow
        => RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm
            ? 0x10000
            : 0x20000;

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxStatxTimestamp
    {
        public long Sec;
        public uint Nsec;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxStatx
    {
        public uint Mask;
        public uint Blksize;
        public ulong Attributes;
        public uint Nlink;
        public uint Uid;
        public uint Gid;
        public ushort Mode;
        public ushort Spare0;
        public ulong Ino;
        public ulong Size;
        public ulong Blocks;
        public ulong AttributesMask;
        public LinuxStatxTimestamp Atime;
        public LinuxStatxTimestamp Btime;
        public LinuxStatxTimestamp Ctime;
        public LinuxStatxTimestamp Mtime;
        public uint RdevMajor;
        public uint RdevMinor;
        public uint DevMajor;
        public uint DevMinor;
        public ulong MntId;
        public uint DioMemAlign;
        public uint DioOffsetAlign;
        public fixed ulong Spare3[12];
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinuxStatxCall(int dirfd, string pathname, int flags, uint mask, out LinuxStatx buf);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinuxOpen(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int LinuxClose(int fd);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int LinuxFcntlInt(int fd, int cmd, int arg);

    private static PathSnapshot SnapshotFromLinuxStatx(in LinuxStatx stx)
    {
        ushort kind = (ushort)(stx.Mode & 0xF000);
        bool isLink = kind == 0xA000;
        bool isDir = kind == 0x4000;
        bool isReg = kind == 0x8000;
        ulong dev = ((ulong)stx.DevMajor << 32) | stx.DevMinor;
        FsObjectId? id = (stx.Mask & StatxIno) != 0 && stx.Ino != 0 ? new FsObjectId(dev, 0, stx.Ino) : null;
        long mtime = unchecked(stx.Mtime.Sec * 1_000_000_000L + stx.Mtime.Nsec);
        return new PathSnapshot(true, isReg, isDir, isLink, id, (long)stx.Size, mtime);
    }

    private static PathSnapshot InspectLinux(string path)
    {
        const uint want = StatxType | StatxIno | StatxSize | StatxMtime;
        if (LinuxStatxCall(AtFdCwd, path, AtSymlinkNoFollow, want, out var stx) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (errno is 2 or 20) return PathSnapshot.NotFound; // ENOENT, ENOTDIR
            if (errno is 1 or 13) throw new UnauthorizedAccessException($"Access denied inspecting '{path}' (errno {errno}).");
            throw new IOException($"Failed inspecting '{path}' (errno {errno}).");
        }
        return SnapshotFromLinuxStatx(stx);
    }

    private static FileOwnership TryVerifyAndDeleteLinux(string path, PublishedFileRecord record, out Exception? error)
    {
        error = null;
        int fd = LinuxOpen(path, LinuxORdOnly | LinuxONoFollow | LinuxOCloExec);
        if (fd < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (errno is 2 or 20) return FileOwnership.Missing;
            if (errno == 40) return FileOwnership.Foreign; // ELOOP
            error = new IOException($"Failed opening '{path}' for verified delete (errno {errno}).");
            return FileOwnership.Blocked;
        }

        bool leaseHeld = false;
        try
        {
            // F_SETLEASE(F_RDLCK) succeeds only when no process holds a write fd on this inode,
            // and blocks new write opens while the lease is held.
            if (LinuxFcntlInt(fd, LinuxFSetLease, LinuxFRdLck) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                error = new IOException($"Cannot exclude concurrent writes before deleting '{path}' (errno {errno}).");
                return FileOwnership.Blocked;
            }
            leaseHeld = true;

            const uint want = StatxType | StatxIno | StatxSize | StatxMtime;
            if (LinuxStatxCall(fd, "", AtEmptyPath, want, out var beforeStx) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                error = new IOException($"Failed inspecting open descriptor for '{path}' (errno {errno}).");
                return FileOwnership.Blocked;
            }
            if (!MatchesFileMetadata(SnapshotFromLinuxStatx(beforeStx), record))
                return FileOwnership.Foreign;

            using (var nonOwning = new SafeFileHandle((nint)fd, ownsHandle: false))
            {
                if (!VerifyStreamContent(nonOwning, record))
                    return FileOwnership.Foreign;
            }

            if (LinuxStatxCall(fd, "", AtEmptyPath, want, out var afterStx) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                error = new IOException($"Failed re-inspecting open descriptor for '{path}' (errno {errno}).");
                return FileOwnership.Blocked;
            }
            if (!MatchesFileMetadata(SnapshotFromLinuxStatx(afterStx), record))
                return FileOwnership.Foreign;

            File.Delete(path);
            return FileOwnership.Owned;
        }
        finally
        {
            if (leaseHeld)
                _ = LinuxFcntlInt(fd, LinuxFSetLease, LinuxFUnlck);
            _ = LinuxClose(fd);
        }
    }

    // --- macOS: getattrlist(..., FSOPT_NOFOLLOW) + proc_pidfdinfo ----------

    private const string MacSystemLibrary = "/usr/lib/libSystem.B.dylib";
    private const ushort AttrBitMapCount = 5;
    private const uint AttrCmnDevId = 0x00000002u;
    private const uint AttrCmnObjType = 0x00000008u;
    private const uint AttrCmnFileId = 0x02000000u;
    private const uint FsOptNoFollow = 0x00000001u;
    private const int MacORdOnly = 0;
    private const int MacONoFollow = 0x0100;
    private const int MacOCloExec = 0x01000000;
    private const uint MacProcUidOnly = 4u;
    private const int MacProcPidListFds = 1;
    private const int MacProcPidFdVnodeInfo = 1;
    private const uint MacProxFdTypeVnode = 1u;
    private const uint MacFWrite = 0x0002u;

    [StructLayout(LayoutKind.Sequential)]
    private struct MacAttrList
    {
        public ushort BitmapCount;
        public ushort Reserved;
        public uint CommonAttr;
        public uint VolAttr;
        public uint DirAttr;
        public uint FileAttr;
        public uint ForkAttr;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MacAttrBuf
    {
        public uint Length;
        public int DevId;
        public uint ObjType;
        public ulong FileId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacProcFdInfo
    {
        public int ProcFd;
        public uint ProcFdType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacProcFileInfo
    {
        public uint FiOpenFlags;
        public uint FiStatus;
        public long FiOffset;
        public int FiType;
        public uint FiGuardFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacVinfoStat
    {
        public uint VstDev;
        public ushort VstMode;
        public ushort VstNlink;
        public ulong VstIno;
        public uint VstUid;
        public uint VstGid;
        public long VstAtime;
        public long VstAtimeNsec;
        public long VstMtime;
        public long VstMtimeNsec;
        public long VstCtime;
        public long VstCtimeNsec;
        public long VstBirthTime;
        public long VstBirthTimeNsec;
        public long VstSize;
        public long VstBlocks;
        public int VstBlkSize;
        public uint VstFlags;
        public uint VstGen;
        public uint VstRdev;
        public long VstQSpare0;
        public long VstQSpare1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacVnodeInfo
    {
        public MacVinfoStat ViStat;
        public int ViType;
        public int ViPad;
        public int ViFsid0;
        public int ViFsid1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacVnodeFdInfo
    {
        public MacProcFileInfo Pfi;
        public MacVnodeInfo Pvi;
    }

    [LibraryImport(MacSystemLibrary, EntryPoint = "getattrlist", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MacGetAttrList(string path, ref MacAttrList attrList, out MacAttrBuf attrBuf, nuint attrBufSize, uint options);

    [LibraryImport(MacSystemLibrary, EntryPoint = "fgetattrlist", SetLastError = true)]
    private static partial int MacFGetAttrList(int fd, ref MacAttrList attrList, out MacAttrBuf attrBuf, nuint attrBufSize, uint options);

    [LibraryImport(MacSystemLibrary, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MacOpen(string path, int flags);

    [LibraryImport(MacSystemLibrary, EntryPoint = "close", SetLastError = true)]
    private static partial int MacClose(int fd);

    [LibraryImport(MacSystemLibrary, EntryPoint = "geteuid")]
    private static partial uint MacGetEuid();

    [LibraryImport(MacSystemLibrary, EntryPoint = "proc_listpids", SetLastError = true)]
    private static partial int MacProcListPids(uint type, uint typeinfo, int* buffer, int buffersize);

    [LibraryImport(MacSystemLibrary, EntryPoint = "proc_pidinfo", SetLastError = true)]
    private static partial int MacProcPidInfo(int pid, int flavor, ulong arg, void* buffer, int buffersize);

    [LibraryImport(MacSystemLibrary, EntryPoint = "proc_pidfdinfo", SetLastError = true)]
    private static partial int MacProcPidFdInfo(int pid, int fd, int flavor, out MacVnodeFdInfo buffer, int buffersize);

    private static PathSnapshot InspectMac(string path)
    {
        var list = new MacAttrList
        {
            BitmapCount = AttrBitMapCount,
            CommonAttr = AttrCmnDevId | AttrCmnObjType | AttrCmnFileId,
        };
        if (MacGetAttrList(path, ref list, out var buf, (nuint)sizeof(MacAttrBuf), FsOptNoFollow) != 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (errno is 2 or 20) return PathSnapshot.NotFound;
            if (errno is 1 or 13) throw new UnauthorizedAccessException($"Access denied inspecting '{path}' (errno {errno}).");
            throw new IOException($"Failed inspecting '{path}' (errno {errno}).");
        }
        // fsobj_type_t in <sys/vnode.h>: VREG = 1, VDIR = 2, VLNK = 5
        bool isReg = buf.ObjType == 1;
        bool isDir = buf.ObjType == 2;
        bool isLink = buf.ObjType == 5;
        FsObjectId? id = buf.FileId != 0 ? new FsObjectId((uint)buf.DevId, 0, buf.FileId) : null;
        long length = 0, mtime = 0;
        if (isReg)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.LinkTarget is not null) return new PathSnapshot(true, false, false, true, id, 0, 0);
            length = fi.Length;
            mtime = fi.LastWriteTimeUtc.Ticks;
        }
        return new PathSnapshot(true, isReg, isDir, isLink, id, length, mtime);
    }

    private static bool MacHasOpenWriteDescriptor(uint dev, ulong ino)
    {
        uint uid = MacGetEuid();
        int pidBytes = MacProcListPids(MacProcUidOnly, uid, null, 0);
        if (pidBytes <= 0)
            return true;

        int[] pids = new int[(pidBytes / sizeof(int)) + 32];
        fixed (int* pidPtr = pids)
        {
            int actualBytes = MacProcListPids(MacProcUidOnly, uid, pidPtr, pids.Length * sizeof(int));
            if (actualBytes <= 0)
                return true;
            int pidCount = actualBytes / sizeof(int);
            for (int i = 0; i < pidCount; i++)
            {
                int pid = pids[i];
                if (pid <= 0) continue;
                int fdBytes = MacProcPidInfo(pid, MacProcPidListFds, 0, null, 0);
                if (fdBytes <= 0) continue;

                var fds = new MacProcFdInfo[(fdBytes / sizeof(MacProcFdInfo)) + 16];
                fixed (MacProcFdInfo* fdPtr = fds)
                {
                    int actualFdBytes = MacProcPidInfo(pid, MacProcPidListFds, 0, fdPtr, fds.Length * sizeof(MacProcFdInfo));
                    if (actualFdBytes <= 0) continue;
                    int fdCount = actualFdBytes / sizeof(MacProcFdInfo);
                    for (int j = 0; j < fdCount; j++)
                    {
                        if (fds[j].ProcFdType != MacProxFdTypeVnode) continue;
                        int res = MacProcPidFdInfo(pid, fds[j].ProcFd, MacProcPidFdVnodeInfo, out var info, sizeof(MacVnodeFdInfo));
                        if (res != sizeof(MacVnodeFdInfo)) continue;
                        if ((info.Pfi.FiOpenFlags & MacFWrite) != 0
                            && info.Pvi.ViStat.VstDev == dev
                            && info.Pvi.ViStat.VstIno == ino)
                        {
                            return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    private static FileOwnership TryVerifyAndDeleteMac(string path, PublishedFileRecord record, out Exception? error)
    {
        error = null;
        int fd = MacOpen(path, MacORdOnly | MacONoFollow | MacOCloExec);
        if (fd < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (errno is 2 or 20) return FileOwnership.Missing;
            if (errno == 62) return FileOwnership.Foreign; // ELOOP
            error = new IOException($"Failed opening '{path}' for verified delete (errno {errno}).");
            return FileOwnership.Blocked;
        }

        try
        {
            var list = new MacAttrList
            {
                BitmapCount = AttrBitMapCount,
                CommonAttr = AttrCmnDevId | AttrCmnObjType | AttrCmnFileId,
            };
            if (MacFGetAttrList(fd, ref list, out var buf, (nuint)sizeof(MacAttrBuf), 0) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                error = new IOException($"Failed inspecting open descriptor for '{path}' (errno {errno}).");
                return FileOwnership.Blocked;
            }
            if (buf.ObjType != 1 || buf.FileId == 0)
                return FileOwnership.Foreign;

            var id = new FsObjectId((uint)buf.DevId, 0, buf.FileId);
            if (record.Identity != id)
                return FileOwnership.Foreign;

            using (var nonOwning = new SafeFileHandle((nint)fd, ownsHandle: false))
            {
                if (File.GetLastWriteTimeUtc(nonOwning).Ticks != record.LastWriteStamp)
                    return FileOwnership.Foreign;
                if (!VerifyStreamContent(nonOwning, record))
                    return FileOwnership.Foreign;
                if (MacHasOpenWriteDescriptor((uint)buf.DevId, buf.FileId))
                {
                    error = new IOException($"Cannot exclude concurrent writes before deleting '{path}'.");
                    return FileOwnership.Blocked;
                }
                if (File.GetLastWriteTimeUtc(nonOwning).Ticks != record.LastWriteStamp)
                    return FileOwnership.Foreign;
                using var verifyLen = new FileStream(nonOwning, FileAccess.Read);
                if (verifyLen.Length != record.Length)
                    return FileOwnership.Foreign;
            }

            File.Delete(path);
            return FileOwnership.Owned;
        }
        finally
        {
            _ = MacClose(fd);
        }
    }

    // --- Windows: CreateFileW(..., BACKUP_SEMANTICS | OPEN_REPARSE_POINT) --

    private const uint WinGenericRead = 0x80000000u;
    private const uint WinShareReadDelete = 0x00000001u | 0x00000004u;
    private const uint WinShareAll = 0x00000001u | 0x00000002u | 0x00000004u;
    private const uint WinOpenExisting = 3u;
    private const uint WinFlagOpenReparsePoint = 0x00200000u;
    private const uint WinFlagBackupAndReparse = 0x02000000u | WinFlagOpenReparsePoint;
    private const uint WinAttrDirectory = 0x00000010u;
    private const uint WinAttrReparsePoint = 0x00000400u;
    private const int WinFileIdInfoClass = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinByHandleFileInfo
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinFileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong IdLow;
        public ulong IdHigh;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle WinCreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinGetFileInfo(SafeFileHandle hFile, out WinByHandleFileInfo lpFileInformation);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinGetFileInfoEx(
        SafeFileHandle hFile, int fileInformationClass, out WinFileIdInfo lpFileInformation, uint dwBufferSize);

    private static PathSnapshot InspectWindowsHandle(SafeFileHandle handle, string path)
    {
        if (!WinGetFileInfo(handle, out var info))
        {
            int err = Marshal.GetLastPInvokeError();
            throw new IOException($"GetFileInformationByHandle failed for '{path}' (Win32 {err}).");
        }
        bool isReparse = (info.FileAttributes & WinAttrReparsePoint) != 0;
        bool isDir = !isReparse && (info.FileAttributes & WinAttrDirectory) != 0;
        bool isReg = !isReparse && !isDir;
        long size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        long mtime = ((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow;

        FsObjectId? id = null;
        if (WinGetFileInfoEx(handle, WinFileIdInfoClass, out var id128, (uint)sizeof(WinFileIdInfo))
            && (id128.IdHigh != 0 || id128.IdLow != 0))
        {
            id = new FsObjectId(id128.VolumeSerialNumber, id128.IdHigh, id128.IdLow);
        }
        else
        {
            ulong idx = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            if (idx != 0) id = new FsObjectId(info.VolumeSerialNumber, 0, idx);
        }
        return new PathSnapshot(true, isReg, isDir, isReparse, id, size, mtime);
    }

    private static PathSnapshot InspectWindows(string path)
    {
        using var handle = WinCreateFile(path, 0, WinShareAll, nint.Zero, WinOpenExisting, WinFlagBackupAndReparse, nint.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err is 2 or 3) return PathSnapshot.NotFound;
            if (err == 5) throw new UnauthorizedAccessException($"Access denied inspecting '{path}' (Win32 {err}).");
            throw new IOException($"Failed inspecting '{path}' (Win32 {err}).");
        }
        return InspectWindowsHandle(handle, path);
    }

    private static FileOwnership TryVerifyAndDeleteWindows(string path, PublishedFileRecord record, out Exception? error)
    {
        error = null;
        // Opening without FILE_SHARE_WRITE fails with ERROR_SHARING_VIOLATION if any handle
        // already has write access, and blocks new write opens until this handle is closed.
        using var handle = WinCreateFile(
            path, WinGenericRead, WinShareReadDelete, nint.Zero, WinOpenExisting, WinFlagOpenReparsePoint, nint.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err is 2 or 3) return FileOwnership.Missing;
            error = new IOException($"Cannot exclude concurrent writes before deleting '{path}' (Win32 {err}).");
            return FileOwnership.Blocked;
        }

        var snap = InspectWindowsHandle(handle, path);
        if (!MatchesFileMetadata(snap, record))
            return FileOwnership.Foreign;

        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            using var nonOwning = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
            if (!VerifyStreamContent(nonOwning, record))
                return FileOwnership.Foreign;
        }
        finally
        {
            if (addedRef)
                handle.DangerousRelease();
        }

        ClearReadOnlyFileIfWindows(path);
        File.Delete(path);
        return FileOwnership.Owned;
    }

    private static PathSnapshot InspectFallback(string path)
    {
        var fi = new FileInfo(path);
        var di = new DirectoryInfo(path);
        if (fi.LinkTarget is not null || di.LinkTarget is not null)
            return new PathSnapshot(true, false, false, true, null, 0, 0);
        if (di.Exists)
        {
            bool reparse = (di.Attributes & FileAttributes.ReparsePoint) != 0;
            return new PathSnapshot(true, false, !reparse, reparse, null, 0, 0);
        }
        if (fi.Exists)
        {
            bool reparse = (fi.Attributes & FileAttributes.ReparsePoint) != 0;
            return new PathSnapshot(true, !reparse, false, reparse, null, fi.Length, fi.LastWriteTimeUtc.Ticks);
        }
        return PathSnapshot.NotFound;
    }
}
