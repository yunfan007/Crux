using System.Runtime.InteropServices;

namespace Crux.Core;

/// <summary>
/// 全机 CPU / 内存读数（右栏、状态栏共用）。
/// 只走 kernel32 的 GetSystemTimes / GlobalMemoryStatusEx，单次采样为毫秒级；
/// 不使用 WMI / PerformanceCounter，避免首次查询 4–7 秒阻塞 UI 主循环。
/// </summary>
public static class SysMetrics
{
    public readonly record struct Snapshot(int CpuPercent, double TotalGb, double UsedGb);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    private static readonly object Gate = new();
    private static Snapshot _last = new(-1, 0, 0);
    private static DateTime _lastAt = DateTime.MinValue;
    private static long _prevIdle;
    private static long _prevKernel;
    private static long _prevUser;
    private static bool _hasPrev;

    /// <summary>2 秒缓存；首次只建立基线，CPU 返回 -1（显示为 —）。</summary>
    public static Snapshot Cached()
    {
        lock (Gate)
        {
            if ((DateTime.UtcNow - _lastAt).TotalSeconds < 2 && _lastAt != DateTime.MinValue)
                return _last;

            _last = ReadCore();
            _lastAt = DateTime.UtcNow;
            return _last;
        }
    }

    private static Snapshot ReadCore()
    {
        if (!OperatingSystem.IsWindows()) return new Snapshot(-1, 0, 0);

        int cpu = -1;
        double totalGb = 0;
        double usedGb = 0;

        try
        {
            if (GetSystemTimes(out long idle, out long kernel, out long user))
            {
                if (_hasPrev)
                {
                    long dIdle = idle - _prevIdle;
                    long dTotal = (kernel - _prevKernel) + (user - _prevUser);
                    if (dTotal > 0)
                    {
                        cpu = (int)Math.Round((1.0 - dIdle / (double)dTotal) * 100);
                        cpu = Math.Clamp(cpu, 0, 100);
                    }
                }
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasPrev = true;
            }
        }
        catch
        {
            // 采样失败只影响本次读数，不能让主循环崩。
        }

        try
        {
            var mem = new MemoryStatusEx
            {
                Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
            };
            if (GlobalMemoryStatusEx(ref mem))
            {
                totalGb = Math.Round(mem.TotalPhys / 1073741824.0, 1);
                usedGb = Math.Round((mem.TotalPhys - mem.AvailPhys) / 1073741824.0, 1);
            }
        }
        catch
        {
            // 同上：内存读数失败时返回 0，界面显示 —。
        }

        return new Snapshot(cpu, totalGb, usedGb);
    }
}
