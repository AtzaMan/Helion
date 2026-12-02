using System.Runtime.InteropServices;

namespace Helion.Client;

public static partial class WinNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct TimeCaps
    {
        public uint wPeriodMin;
        public uint wPeriodMax;
    }

    const string WinMM = "winmm.dll";
    const string Avrt = "avrt.dll";
    const string Kernel32 = "kernel32.dll";

    private const int AVRT_PRIORITY_HIGH = 1;
    private const uint CREATE_WAITABLE_TIMER_MANUAL_RESET = 0x00000001;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_MODIFY_STATE = 0x0002;
    private const uint SYNCHRONIZE = 0x00100000;

    [LibraryImport(Avrt, EntryPoint = "AvSetMmThreadCharacteristicsW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint _AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);

    [LibraryImport(Avrt, EntryPoint = "AvSetMmThreadPriority", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool _AvSetMmThreadPriority(nint avrtHandle, int priority);

    [LibraryImport(Avrt, EntryPoint = "AvRevertMmThreadCharacteristics", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool _AvRevertMmThreadCharacteristics(nint avrtHandle);

    [LibraryImport(Kernel32, EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    private static partial nint _CreateWaitableTimerEx(nint lpTimerAttributes, nint lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [LibraryImport(Kernel32, EntryPoint = "SetWaitableTimer", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool _SetWaitableTimer(nint hTimer, ref long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [LibraryImport(Kernel32, EntryPoint = "WaitForSingleObject", SetLastError = true)]
    private static partial uint _WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport(Kernel32, EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool _CloseHandle(nint hObject);

    public static nint EnableGamesMultimediaClass()
    {
        uint taskIndex = 0;
        nint handle = _AvSetMmThreadCharacteristics("Games", ref taskIndex);
        if (handle != 0)
            _AvSetMmThreadPriority(handle, AVRT_PRIORITY_HIGH);
        return handle;
    }

    public static void DisableGamesMultimediaClass(nint handle)
    {
        if (handle != 0)
            _AvRevertMmThreadCharacteristics(handle);
    }

    public static nint CreateHighResolutionWaitableTimer()
    {
        return _CreateWaitableTimerEx(
            0,
            0,
            CREATE_WAITABLE_TIMER_MANUAL_RESET | CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            SYNCHRONIZE | TIMER_MODIFY_STATE);
    }

    public static bool WaitHighResolutionTimer(nint handle, double milliseconds)
    {
        if (handle == 0 || milliseconds <= 0)
            return false;

        long dueTime100Ns = -(long)(milliseconds * 10_000.0);
        if (dueTime100Ns >= 0)
            return false;

        if (!_SetWaitableTimer(handle, ref dueTime100Ns, 0, 0, 0, false))
            return false;

        uint timeoutMs = (uint)System.Math.Clamp((int)(milliseconds + 50.0), 50, 2000);
        return _WaitForSingleObject(handle, timeoutMs) == 0;
    }

    public static void CloseWinHandle(nint handle)
    {
        if (handle != 0)
            _CloseHandle(handle);
    }

    [LibraryImport(WinMM, EntryPoint = "timeBeginPeriod", SetLastError = true)]
    private static partial uint _TimeBeginPeriod(uint uMilliseconds);

    [LibraryImport(WinMM, EntryPoint = "timeEndPeriod", SetLastError = true)]
    private static partial uint _TimeEndPeriod(uint uMilliseconds);

    [LibraryImport(WinMM, EntryPoint = "timeGetDevCaps", SetLastError = true)]
    private static partial uint _TimeGetDevCaps(ref TimeCaps pTC, uint cbTC);

    public static bool TimeBeginPeriod(uint uMilliseconds)
    {
        return _TimeBeginPeriod(uMilliseconds) == 0;
    }

    public static bool TimeEndPeriod(uint uMilliseconds)
    {
        return _TimeEndPeriod(uMilliseconds) == 0;
    }

    public static bool TimeGetDevCaps(out TimeCaps timeCaps)
    {
        timeCaps = new TimeCaps();
        var result = _TimeGetDevCaps(ref timeCaps, (uint)Marshal.SizeOf<TimeCaps>());
        return result == 0;
    }
}
