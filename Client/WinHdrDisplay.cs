using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helion.Window;

namespace Helion.Client;

/// <summary>
/// Queries live Windows display HDR capabilities (Windows CCD DisplayConfig + DXGI Output6)
/// for the monitor containing a given Win32 HWND, including the user's exact Windows
/// SDR Content Brightness slider level (DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL).
/// Zero external dependencies and 100% Native AOT / trimming compatible.
/// </summary>
internal static unsafe partial class WinHdrDisplay
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL = 11;

    private const int DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        public fixed char szDevice[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public fixed char viewGdiDeviceName[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
        public uint colorEncoding;
        public uint bitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SDR_WHITE_LEVEL
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint SDRWhiteLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTPUT_DESC1
    {
        public fixed char DeviceName[32];
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public nint Monitor;
        public uint BitsPerColor;
        public int ColorSpace;
        public float RedPrimary0;
        public float RedPrimary1;
        public float GreenPrimary0;
        public float GreenPrimary1;
        public float BluePrimary0;
        public float BluePrimary1;
        public float WhitePoint0;
        public float WhitePoint1;
        public float MinLuminance;
        public float MaxLuminance;
        public float MaxFullFrameLuminance;
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint hMonitor, MONITORINFOEXW* lpmi);

    [LibraryImport("user32.dll")]
    private static partial int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [LibraryImport("user32.dll")]
    private static partial int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        DISPLAYCONFIG_PATH_INFO* pathArray,
        ref uint numModeInfoArrayElements,
        DISPLAYCONFIG_MODE_INFO* modeInfoArray,
        nint currentTopologyId);

    [LibraryImport("user32.dll")]
    private static partial int DisplayConfigGetDeviceInfo(void* requestPacket);

    public static HdrDisplayInfo QueryForWindow(
        nint hwnd,
        nint dxgiFactory5,
        string swapchainFormatName,
        string swapchainColorSpaceName,
        bool allowTearing,
        string backendName)
    {
        if (!OperatingSystem.IsWindows())
            return HdrDisplayInfo.DefaultSdr;

        nint hMonitor = hwnd != 0 ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) : 0;
        string monitorDeviceName = GetMonitorDeviceName(hMonitor);

        bool hdrSupported = false;
        bool hdrEnabled = false;
        int bitsPerColor = 8;
        double sdrWhiteNits = 80.0;
        double maxLuminance = 250.0;
        double maxFullFrameLuminance = 250.0;
        double minLuminance = 0.0;
        string colorSpaceName = "sRGB (G22 P709)";

        QueryDisplayConfigInfo(monitorDeviceName, ref hdrSupported, ref hdrEnabled, ref bitsPerColor, ref sdrWhiteNits);

        if (dxgiFactory5 != 0 && TryQueryDxgiOutput6(dxgiFactory5, hMonitor, monitorDeviceName, out DXGI_OUTPUT_DESC1 desc))
        {
            if (string.IsNullOrEmpty(monitorDeviceName))
                monitorDeviceName = ReadFixedString(desc.DeviceName, 32);

            if (desc.BitsPerColor >= 8)
                bitsPerColor = (int)desc.BitsPerColor;

            if (desc.MaxLuminance > 0.0f)
                maxLuminance = desc.MaxLuminance;
            if (desc.MaxFullFrameLuminance > 0.0f)
                maxFullFrameLuminance = desc.MaxFullFrameLuminance;
            if (desc.MinLuminance >= 0.0f)
                minLuminance = desc.MinLuminance;

            if (desc.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020)
            {
                hdrSupported = true;
                hdrEnabled = true;
                colorSpaceName = "HDR10 / PQ (G2084 P2020)";
            }
            else if (hdrEnabled)
            {
                colorSpaceName = "scRGB HDR (G10 P709)";
            }
        }
        else if (hdrEnabled)
        {
            colorSpaceName = "HDR (Windows Advanced Color)";
            maxLuminance = HdrColorMath.DefaultFallbackPeakNits;
            maxFullFrameLuminance = HdrColorMath.DefaultFallbackPeakNits;
        }

        return new HdrDisplayInfo(
            DeviceName: monitorDeviceName,
            IsHdrSupported: hdrSupported,
            IsHdrEnabled: hdrEnabled,
            SdrWhiteNits: sdrWhiteNits,
            MaxLuminanceNits: maxLuminance,
            MaxFullFrameLuminanceNits: maxFullFrameLuminance,
            MinLuminanceNits: minLuminance,
            BitsPerColor: bitsPerColor,
            DisplayColorSpaceName: colorSpaceName,
            SwapchainColorSpaceName: swapchainColorSpaceName,
            SwapchainFormatName: swapchainFormatName,
            AllowTearing: allowTearing,
            BackendName: backendName);
    }

    private static string GetMonitorDeviceName(nint hMonitor)
    {
        if (hMonitor == 0)
            return string.Empty;

        MONITORINFOEXW info = default;
        info.cbSize = (uint)sizeof(MONITORINFOEXW);
        if (!GetMonitorInfoW(hMonitor, &info))
            return string.Empty;

        return ReadFixedString(info.szDevice, 32);
    }

    private static string ReadFixedString(char* ptr, int maxChars)
    {
        int len = 0;
        while (len < maxChars && ptr[len] != '\0')
            len++;
        return len > 0 ? new string(ptr, 0, len) : string.Empty;
    }

    private static void QueryDisplayConfigInfo(
        string targetDeviceName,
        ref bool hdrSupported,
        ref bool hdrEnabled,
        ref int bitsPerColor,
        ref double sdrWhiteNits)
    {
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
            return;

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[Math.Max(1u, modeCount)];

        fixed (DISPLAYCONFIG_PATH_INFO* pPaths = paths)
        fixed (DISPLAYCONFIG_MODE_INFO* pModes = modes)
        {
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, pPaths, ref modeCount, pModes, 0) != 0)
                return;

            for (int i = 0; i < pathCount; i++)
            {
                DISPLAYCONFIG_SOURCE_DEVICE_NAME srcName = default;
                srcName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                srcName.header.size = (uint)sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME);
                srcName.header.adapterId = pPaths[i].sourceInfo.adapterId;
                srcName.header.id = pPaths[i].sourceInfo.id;

                string devName = string.Empty;
                if (DisplayConfigGetDeviceInfo(&srcName) == 0)
                    devName = ReadFixedString(srcName.viewGdiDeviceName, 32);

                if (!string.IsNullOrEmpty(targetDeviceName) &&
                    !string.Equals(devName, targetDeviceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO adv = default;
                adv.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
                adv.header.size = (uint)sizeof(DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO);
                adv.header.adapterId = pPaths[i].targetInfo.adapterId;
                adv.header.id = pPaths[i].targetInfo.id;
                if (DisplayConfigGetDeviceInfo(&adv) == 0)
                {
                    hdrSupported = (adv.value & 1u) != 0;
                    bool forceDisabled = (adv.value & 8u) != 0;
                    hdrEnabled = (adv.value & 2u) != 0 && !forceDisabled;
                    if (adv.bitsPerColorChannel >= 8)
                        bitsPerColor = (int)adv.bitsPerColorChannel;
                }

                DISPLAYCONFIG_SDR_WHITE_LEVEL sdr = default;
                sdr.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL;
                sdr.header.size = (uint)sizeof(DISPLAYCONFIG_SDR_WHITE_LEVEL);
                sdr.header.adapterId = pPaths[i].targetInfo.adapterId;
                sdr.header.id = pPaths[i].targetInfo.id;
                if (DisplayConfigGetDeviceInfo(&sdr) == 0 && sdr.SDRWhiteLevel >= 1000)
                {
                    sdrWhiteNits = (sdr.SDRWhiteLevel / 1000.0) * HdrColorMath.ScRgbReferenceWhiteNits;
                }

                return;
            }
        }
    }

    private static bool TryQueryDxgiOutput6(nint dxgiFactory5, nint hMonitor, string monitorDeviceName, out DXGI_OUTPUT_DESC1 matchedDesc)
    {
        matchedDesc = default;
        bool foundFallback = false;

        Guid iidOutput6 = new("068346e8-aaec-4b84-add7-137f513f77a1");

        // IDXGIFactory5::EnumAdapters1 is vtable slot 12
        var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)dxgiFactory5)[12];

        for (uint ai = 0; ; ai++)
        {
            nint adapter = 0;
            int hrA = enumAdapters1(dxgiFactory5, ai, &adapter);
            if (hrA < 0 || adapter == 0)
                break;

            try
            {
                // IDXGIAdapter1::EnumOutputs is vtable slot 7
                var enumOutputs = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)adapter)[7];
                for (uint oi = 0; ; oi++)
                {
                    nint output = 0;
                    int hrO = enumOutputs(adapter, oi, &output);
                    if (hrO < 0 || output == 0)
                        break;

                    try
                    {
                        nint output6 = 0;
                        var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)output)[0];
                        if (qi(output, &iidOutput6, &output6) >= 0 && output6 != 0)
                        {
                            try
                            {
                                // IDXGIOutput6::GetDesc1 is vtable slot 27
                                var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DXGI_OUTPUT_DESC1*, int>)(*(nint**)output6)[27];
                                DXGI_OUTPUT_DESC1 desc = default;
                                if (getDesc1(output6, &desc) >= 0 && desc.AttachedToDesktop != 0)
                                {
                                    bool exactMatch = (hMonitor != 0 && desc.Monitor == hMonitor) ||
                                        (!string.IsNullOrEmpty(monitorDeviceName) &&
                                         string.Equals(ReadFixedString(desc.DeviceName, 32), monitorDeviceName, StringComparison.OrdinalIgnoreCase));
                                    if (exactMatch)
                                    {
                                        matchedDesc = desc;
                                        return true;
                                    }

                                    if (!foundFallback)
                                    {
                                        matchedDesc = desc;
                                        foundFallback = true;
                                    }
                                }
                            }
                            finally
                            {
                                ReleaseCom(output6);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseCom(output);
                    }
                }
            }
            finally
            {
                ReleaseCom(adapter);
            }
        }

        return foundFallback;
    }

    internal static void ReleaseCom(nint ptr)
    {
        if (ptr == 0)
            return;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)ptr)[2];
        release(ptr);
    }
}
