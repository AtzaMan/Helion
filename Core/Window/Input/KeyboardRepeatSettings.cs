using System;
using System.Runtime.InteropServices;

namespace Helion.Window.Input;

/// <summary>
/// Reads the OS keyboard repeat delay and repeat speed (Windows SPI_GETKEYBOARDDELAY / SPI_GETKEYBOARDSPEED)
/// and derives comfortable discrete menu navigation cadence.
/// </summary>
public static partial class KeyboardRepeatSettings
{
    public const int DefaultDelayMs = 500;
    public const int DefaultIntervalMs = 33;
    public const double MenuRepeatMultiplier = 2.5;
    public const int MinMenuIntervalMs = 70;
    public const int MaxMenuIntervalMs = 400;

    private const uint SPI_GETKEYBOARDSPEED = 0x000A;
    private const uint SPI_GETKEYBOARDDELAY = 0x0016;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint uiAction, uint uiParam, ref int pvParam, uint fWinIni);

    /// <summary>
    /// Converts Windows SPI_GETKEYBOARDDELAY (0..3) to milliseconds: 0=250ms, 1=500ms, 2=750ms, 3=1000ms.
    /// </summary>
    public static int ConvertWindowsDelayToMs(int spiDelay) =>
        (Math.Clamp(spiDelay, 0, 3) + 1) * 250;

    /// <summary>
    /// Converts Windows SPI_GETKEYBOARDSPEED (0..31) linearly from ~2.5 Hz (400ms) to ~30 Hz (33ms).
    /// </summary>
    public static int ConvertWindowsSpeedToIntervalMs(int spiSpeed)
    {
        int clamped = Math.Clamp(spiSpeed, 0, 31);
        double repeatsPerSecond = 2.5 + (clamped / 31.0) * (30.0 - 2.5);
        return Math.Max(16, (int)Math.Round(1000.0 / repeatsPerSecond));
    }

    /// <summary>
    /// Scales the raw keyboard repeat interval for discrete menu item stepping (~12 items/sec at Windows default 30 Hz,
    /// matching UX guidelines of 8-12 items/sec while still scaling proportionally if the user lowers Windows repeat speed).
    /// </summary>
    public static int ComputeMenuIntervalMs(int repeatIntervalMs) =>
        Math.Clamp((int)Math.Round(repeatIntervalMs * MenuRepeatMultiplier, MidpointRounding.AwayFromZero), MinMenuIntervalMs, MaxMenuIntervalMs);

    public static void QuerySystemSettings(out int delayMs, out int intervalMs)
    {
        delayMs = DefaultDelayMs;
        intervalMs = DefaultIntervalMs;

        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            int rawDelay = 0;
            if (SystemParametersInfo(SPI_GETKEYBOARDDELAY, 0, ref rawDelay, 0))
                delayMs = ConvertWindowsDelayToMs(rawDelay);

            int rawSpeed = 0;
            if (SystemParametersInfo(SPI_GETKEYBOARDSPEED, 0, ref rawSpeed, 0))
                intervalMs = ConvertWindowsSpeedToIntervalMs(rawSpeed);
        }
        catch
        {
            delayMs = DefaultDelayMs;
            intervalMs = DefaultIntervalMs;
        }
    }
}
