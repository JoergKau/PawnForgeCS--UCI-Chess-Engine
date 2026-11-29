using System;
using System.Runtime.InteropServices;

namespace PawnForge.Core.TranspositionTable;

/// <summary>
/// Large-page (2 MB) memory for the transposition table, Windows only.
///
/// WHY: the table is hundreds of megabytes and is read at random. With 4 KB pages almost every access
/// misses the translation cache and pays a page-table walk that itself misses the data caches; the
/// walk is paid by the prefetch instruction in front of every child node (about a tenth of the whole
/// search time on a Zen 4 host). A 2 MB page covers 512 ordinary pages, so the page-table entries of a
/// 256 MB table shrink from 128 K to 128.
///
/// REQUIREMENT: Windows grants large pages only to accounts holding the "Lock pages in memory"
/// privilege (Local Security Policy, User Rights Assignment) - an administrator has to assign it and the
/// user has to sign in again. Without it, or on any other operating system, <see cref="TryAllocate"/>
/// returns false and the caller uses ordinary memory, so asking for large pages is always safe.
/// </summary>
internal static class LargePageMemory
{
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemLargePages = 0x20000000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;

    private const uint TokenAdjustPrivileges = 0x20;
    private const uint TokenQuery = 0x8;
    private const uint SePrivilegeEnabled = 0x2;

    private static bool _privilegeTried;
    private static bool _privilegeGranted;

    /// <summary>Tries to allocate <paramref name="bytes"/> (rounded up to the large-page size) of committed,
    /// zeroed large-page memory. Returns false when the platform or the account does not allow it.</summary>
    public static bool TryAllocate(long bytes, out IntPtr address)
    {
        address = IntPtr.Zero;
        if (!OperatingSystem.IsWindows() || bytes <= 0) return false;
        try
        {
            long page = (long)GetLargePageMinimum();
            if (page <= 0 || !EnablePrivilege()) return false;
            long rounded = (bytes + page - 1) / page * page;
            IntPtr p = VirtualAlloc(IntPtr.Zero, (UIntPtr)(ulong)rounded, MemCommit | MemReserve | MemLargePages, PageReadWrite);
            if (p == IntPtr.Zero) return false;
            address = p;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Releases memory obtained from <see cref="TryAllocate"/>.</summary>
    public static void Free(IntPtr address)
    {
        if (address != IntPtr.Zero) VirtualFree(address, UIntPtr.Zero, MemRelease);
    }

    /// <summary>Enables SeLockMemoryPrivilege in the process token (once). False when the account lacks it.</summary>
    private static bool EnablePrivilege()
    {
        if (_privilegeTried) return _privilegeGranted;
        _privilegeTried = true;

        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out IntPtr token)) return false;
        try
        {
            if (!LookupPrivilegeValue(null, "SeLockMemoryPrivilege", out long luid)) return false;
            var privileges = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero)) return false;
            // AdjustTokenPrivileges succeeds even when the privilege is not held; only the last error tells.
            _privilegeGranted = Marshal.GetLastWin32Error() == 0;
            return _privilegeGranted;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GetLargePageMinimum();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint freeType);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges newState,
        uint bufferLength, IntPtr previous, IntPtr returnLength);
}
