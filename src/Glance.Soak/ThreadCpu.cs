using System.Runtime.InteropServices;

namespace Glance.Soak;

/// <summary>CPU time consumed by the calling thread (soak.md M5 asks for CPU time; wall time of a ~1 ms loop on a shared
/// laptop is scheduler noise). macOS: clock_gettime_nsec_np(CLOCK_THREAD_CPUTIME_ID); Linux: clock_gettime. Falls back to
/// wall time (reported as such) where neither is available.</summary>
internal static class ThreadCpu
{
    [DllImport("libc", EntryPoint = "clock_gettime_nsec_np")]
    private static extern ulong ClockGettimeNsecNp(int clockId);

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public long Sec; public long Nsec; }

    [DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGettime(int clockId, out Timespec ts);

    [DllImport("libc", EntryPoint = "pthread_set_qos_class_self_np")]
    private static extern int PthreadSetQosClassSelf(uint qosClass, int relativePriority);

    /// <summary>macOS: ask the scheduler for the foreground-app class (QOS_CLASS_USER_INTERACTIVE), which is what the game's
    /// main thread gets, so the harness is not timed on an efficiency core. Returns whether the call was accepted.</summary>
    public static bool PreferPerformanceCores()
    {
        try
        {
            return OperatingSystem.IsMacOS() && PthreadSetQosClassSelf(0x21, 0) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static string Source { get; private set; } = "unprobed";

    public static double NowMs()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Source = "thread CPU time (clock_gettime_nsec_np CLOCK_THREAD_CPUTIME_ID)";
                return ClockGettimeNsecNp(16) / 1e6;
            }
            if (OperatingSystem.IsLinux() && ClockGettime(3, out var ts) == 0)
            {
                Source = "thread CPU time (clock_gettime CLOCK_THREAD_CPUTIME_ID)";
                return (ts.Sec * 1e3) + (ts.Nsec / 1e6);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        Source = "WALL time (no thread CPU clock available here)";
        return System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }
}
