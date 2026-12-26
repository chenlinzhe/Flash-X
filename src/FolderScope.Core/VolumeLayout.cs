using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FolderScope.Core;

internal static class VolumeLayout
{
    private const uint GetVolumeDiskExtents = 0x00560000;
    private const uint StorageQueryProperty = 0x002D1400;
    private const uint StorageDeviceSeekPenaltyProperty = 7;

    internal readonly record struct Device(int Number, bool? IncursSeekPenalty)
    {
        internal int ReaderLimit => IncursSeekPenalty switch { true => 1, false => 4, null => 2 };
    }

    internal sealed record Plan((DirectoryInfo Root, int Queue)[] Volumes, int[] Readers,
        DriveInfo[] Deferred, int DiskCount)
    {
        internal string Description
        {
            get
            {
                if (DiskCount == 0) return "磁盘归属未知 · 逐盘扫描";
                var mode = Readers.Length > 1 ? $"最多 {Readers.Length} 盘并行" : "逐盘扫描";
                var deferred = Deferred.Length > 0 ? $" · 另有 {Deferred.Length} 个盘符单独排队" : "";
                return $"识别到 {DiskCount} 块物理盘 · {mode} · {Readers.Sum()} 个读取线程{deferred}";
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct DiskExtent
    {
        public uint DiskNumber;
        public long StartingOffset;
        public long ExtentLength;
    }

    // VOLUME_DISK_EXTENTS includes padding before its first aligned DISK_EXTENT.
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct VolumeExtents
    {
        public uint Count;
        public DiskExtent First;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle volume, uint code, IntPtr input, uint inputSize,
        out VolumeExtents output, uint outputSize, out uint returned, IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageQuery
    {
        public uint PropertyId, QueryType;
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SeekDescriptor
    {
        public uint Version, Size;
        public byte IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle volume, uint code, in StorageQuery input, uint inputSize,
        out SeekDescriptor output, uint outputSize, out uint returned, IntPtr overlapped);

    internal static Device? Identify(DriveInfo drive)
    {
        try { return ReadDevice(drive); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException) { return null; }
    }

    private static Device? ReadDevice(DriveInfo drive)
    {
        if (!OperatingSystem.IsWindows() || drive.DriveType != DriveType.Fixed || !drive.IsReady) return null;
        var path = @"\\.\" + drive.Name.TrimEnd('\\');
        using var volume = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        if (volume.IsInvalid) return null;

        var size = (uint)Marshal.SizeOf<VolumeExtents>();
        if (!DeviceIoControl(volume, GetVolumeDiskExtents, IntPtr.Zero, 0,
                out var extents, size, out var returned, IntPtr.Zero)
            || returned != size || extents.Count != 1 || extents.First.DiskNumber > int.MaxValue
            || extents.First.StartingOffset < 0 || extents.First.ExtentLength <= 0)
            return null;

        var query = new StorageQuery { PropertyId = StorageDeviceSeekPenaltyProperty };
        var descriptorSize = (uint)Marshal.SizeOf<SeekDescriptor>();
        bool? seekPenalty = null;
        if (DeviceIoControl(volume, StorageQueryProperty, in query, (uint)Marshal.SizeOf<StorageQuery>(),
            out var descriptor, descriptorSize, out returned, IntPtr.Zero)
            && returned >= descriptorSize && descriptor.Version >= descriptorSize && descriptor.Size >= descriptorSize
            && descriptor.IncursSeekPenalty <= 1)
            seekPenalty = descriptor.IncursSeekPenalty != 0;
        return new Device((int)extents.First.DiskNumber, seekPenalty);
    }

    internal static Plan CreatePlan(DriveInfo[] drives, int processorCount, Func<DriveInfo, Device?> identify,
        CancellationToken token, long memoryBudget = long.MaxValue)
    {
        var known = new List<(DriveInfo Drive, Device Device)>();
        var deferred = new List<DriveInfo>();
        foreach (var drive in drives)
        {
            token.ThrowIfCancellationRequested();
            if (identify(drive) is Device device) known.Add((drive, device));
            else deferred.Add(drive);
        }
        token.ThrowIfCancellationRequested();

        // Schedule whole physical devices together, even when there are more disks than workers.
        var disks = known.Select(v => v.Device.Number).Distinct().ToArray();
        var budget = ScanResources.ReaderLimit(processorCount, memoryBudget);
        var queueCount = Math.Min(disks.Length, budget);
        if (queueCount == 0) return new Plan([], [], drives, 0);
        var readers = Enumerable.Repeat(Math.Min(4, budget / queueCount), queueCount).ToArray();
        var volumes = new (DirectoryInfo Root, int Queue)[known.Count];
        for (var i = 0; i < known.Count; i++)
        {
            var (drive, device) = known[i];
            var queue = Array.IndexOf(disks, device.Number) % queueCount;
            readers[queue] = Math.Min(readers[queue], device.ReaderLimit);
            volumes[i] = (drive.RootDirectory, queue);
        }
        return new Plan(volumes, readers, deferred.ToArray(), disks.Length);
    }
}
