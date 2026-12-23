using System.Runtime.InteropServices;

namespace Nothing;

/// <summary>
/// Runtime PC hardware inspection so Nothing adapts local model selection, RAM budgets,
/// and status descriptions to any user's Windows machine instead of hardcoded specs.
/// </summary>
internal static class SystemHardwareInfo
{
    public sealed record HardwareProfile(
        long TotalRamBytes,
        long AvailableRamBytes,
        int LogicalCores,
        int BestGpuFreeMiB,
        string? BestGpuName)
    {
        public double TotalRamGb => TotalRamBytes / (1024.0 * 1024.0 * 1024.0);
        public double AvailableRamGb => AvailableRamBytes / (1024.0 * 1024.0 * 1024.0);

        /// <summary>
        /// Safe weight + projector footprint budget for automatic local model picking.
        /// Prefers leaving headroom for Windows, the target app, and KV cache.
        /// </summary>
        public long RecommendedLocalModelBudgetBytes
        {
            get
            {
                if (BestGpuFreeMiB >= 2048)
                    return (long)(BestGpuFreeMiB * 0.82) * 1024L * 1024L;
                long ramBudget = (long)(AvailableRamBytes * 0.45);
                return Math.Clamp(ramBudget, 1_500L * 1024 * 1024, 16_000L * 1024 * 1024);
            }
        }

        public string FormatShortSummary()
        {
            string ram = TotalRamBytes > 0 ? $"{TotalRamGb:0.#} GB RAM" : "Windows PC";
            string cpu = $"{LogicalCores} CPU threads";
            if (!string.IsNullOrWhiteSpace(BestGpuName) && BestGpuFreeMiB > 0)
            {
                string shortGpu = BestGpuName.Length <= 34 ? BestGpuName : BestGpuName[..33] + "…";
                return $"{shortGpu} ({BestGpuFreeMiB / 1024.0:0.#} GB free VRAM) · {ram} · {cpu}";
            }
            return $"{ram} · {cpu}";
        }
    }

    public static HardwareProfile Detect(int bestGpuFreeMiB = 0, string? bestGpuName = null)
    {
        var (total, avail) = ReadMemoryStatus();
        return new HardwareProfile(total, avail, Environment.ProcessorCount, bestGpuFreeMiB, bestGpuName);
    }

    public static (long TotalBytes, long AvailableBytes) ReadMemoryStatus()
    {
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem))
                return ((long)mem.ullTotalPhys, (long)mem.ullAvailPhys);
        }
        catch { }
        return (0, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
