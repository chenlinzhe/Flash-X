using System.Runtime.InteropServices;

namespace FolderScope.Core;

public static class ScanResources
{
    private const long MiB = 1024 * 1024;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
        public ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    // Limit the managed heap, including any report already displayed. Keep room for
    // Windows, other programs, native UI allocations and the final directory index.
    public static long ManagedLimit(long configured)
    {
        var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (TryGetMemory(out var physical, out var available))
        {
            return ManagedLimit(configured, total > 0 ? Math.Min(physical, total) : physical,
                available, GC.GetTotalMemory(false));
        }
        return Math.Min(configured, total > 0 ? total / 4 : 1024 * MiB);
    }

    private static bool TryGetMemory(out long physical, out long available)
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var success = OperatingSystem.IsWindows() && GlobalMemoryStatusEx(ref status);
        physical = (long)status.TotalPhysical;
        available = (long)Math.Min(status.AvailablePhysical, status.AvailablePageFile);
        return success && physical > 0;
    }

    private static long Reserve(long total) => Math.Min(512 * MiB, total / 8);

    internal static bool UnderPressure() =>
        TryGetMemory(out var total, out var available) && available <= Reserve(total);

    internal static long ManagedLimit(long configured, long total, long available, long used)
    {
        var headroom = Math.Max(0, available - Reserve(total)) / 2;
        return Math.Max(1, Math.Min(configured, Math.Min(total / 4, used + headroom)));
    }

    internal static int ReaderLimit(int processors, long memoryBudget)
    {
        var cpuLimit = Math.Clamp(processors / 2, 1, 6);
        return (int)Math.Clamp(memoryBudget / (512 * MiB), 1, cpuLimit);
    }
}
