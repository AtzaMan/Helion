using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Helion.Geometry;
using Helion.Util.Configs.Components;
using Helion.Window;
using NLog;
using OpenTK.Graphics.OpenGL;

namespace Helion.Client;

/// <summary>
/// Presents Helion's OpenGL output through a Windows DXGI 1.6 Flip-Model swapchain
/// (<c>DXGI_SWAP_EFFECT_FLIP_DISCARD</c>) via <c>WGL_NV_DX_interop2</c> and an intermediate shared
/// <c>ID3D11Texture2D</c> + <c>CopyResource</c>.
/// <para>
/// Benefits on Windows 10/11:
/// 1. Native HDR10/scRGB FP16 output (<c>DXGI_FORMAT_R16G16B16A16_FLOAT</c> + <c>G10_NONE_P709</c>)
///    automatically matching Windows' active HDR state and SDR Content Brightness slider.
/// 2. Zero exclusive-fullscreen display mode switches (<c>ChangeDisplaySettingsEx</c>), eliminating
///    black-screen flashes and broken desktop contrast on Alt-Tab or exit while still qualifying for
///    Windows 11 Hardware: Independent Flip (DirectFlip) + VRR/G-Sync + tearing.
/// 3. Automatic Tier-2 fallback to DirectComposition (<c>CreateSwapChainForComposition</c>) if any
///    driver rejects <c>CreateSwapChainForHwnd</c> on a WGL-bound HWND, and graceful fallback to
///    standard OpenGL WGL if <c>WGL_NV_DX_interop2</c> is unavailable.
/// </para>
/// </summary>
public sealed unsafe partial class WinDxgiHdrPresenter : IPresentationSurface
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D_FEATURE_LEVEL_11_1 = 0xB100;
    private const uint D3D_FEATURE_LEVEL_11_0 = 0xB000;

    private const uint DXGI_FORMAT_R16G16B16A16_FLOAT = 10;
    private const uint DXGI_FORMAT_R8G8B8A8_UNORM = 28;
    private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
    private const uint DXGI_SCALING_STRETCH = 0;
    private const uint DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL = 3;
    private const uint DXGI_SWAP_EFFECT_FLIP_DISCARD = 4;
    private const uint DXGI_ALPHA_MODE_UNSPECIFIED = 0;
    private const uint DXGI_ALPHA_MODE_IGNORE = 3;
    private const uint DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING = 2048;
    private const uint DXGI_PRESENT_ALLOW_TEARING = 0x00000200;
    private const uint DXGI_MWA_NO_ALT_ENTER = 0x2;
    private const int DXGI_FEATURE_PRESENT_ALLOW_TEARING = 0;
    private const int DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709 = 0;
    private const int DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709 = 1;
    private const uint DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT = 0x1;

    private const uint D3D11_USAGE_DEFAULT = 0;
    private const uint D3D11_BIND_SHADER_RESOURCE = 0x8;
    private const uint D3D11_BIND_RENDER_TARGET = 0x20;

    private const uint GL_TEXTURE_2D_ENUM = 0x0DE1;
    private const uint WGL_ACCESS_WRITE_DISCARD_NV = 0x0002;
    private const uint SwapchainBufferCount = 3;

    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiFactory5 = new("7632e1f5-ee65-4dca-87fd-84cd75f8838d");
    private static readonly Guid IidDxgiSwapChain3 = new("94d99bdb-f1f8-4ab0-b236-7da0170edab1");
    private static readonly Guid IidD3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IidDCompDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SWAP_CHAIN_DESC1
    {
        public uint Width;
        public uint Height;
        public uint Format;
        public int Stereo;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint BufferUsage;
        public uint BufferCount;
        public uint Scaling;
        public uint SwapEffect;
        public uint AlphaMode;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromDC(nint hdc);

    // Dynamic native entry points (keeps Linux/macOS & Windows Native AOT completely linker-clean)
    private nint m_openglLib;
    private nint m_d3d11Lib;
    private nint m_dxgiLib;
    private nint m_dcompLib;

    private delegate* unmanaged[Stdcall]<nint> m_wglGetCurrentDC;
    private delegate* unmanaged[Stdcall]<byte*, nint> m_wglGetProcAddress;
    private delegate* unmanaged[Stdcall]<nint, nint> m_wglDXOpenDeviceNV;
    private delegate* unmanaged[Stdcall]<nint, int> m_wglDXCloseDeviceNV;
    private delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, nint> m_wglDXRegisterObjectNV;
    private delegate* unmanaged[Stdcall]<nint, nint, int> m_wglDXUnregisterObjectNV;
    private delegate* unmanaged[Stdcall]<nint, int, nint*, int> m_wglDXLockObjectsNV;
    private delegate* unmanaged[Stdcall]<nint, int, nint*, int> m_wglDXUnlockObjectsNV;

    private delegate* unmanaged[Stdcall]<nint, int, nint, uint, uint*, uint, uint, nint*, uint*, nint*, int> m_d3d11CreateDevice;
    private delegate* unmanaged[Stdcall]<uint, Guid*, nint*, int> m_createDxgiFactory2;
    private delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int> m_dcompCreateDevice;

    // COM & Interop state
    private nint m_hwnd;
    private nint m_d3dDevice;
    private nint m_d3dContext;
    private nint m_dxgiFactory5;
    private nint m_swapChain3;
    private nint m_dcompDevice;
    private nint m_dcompTarget;
    private nint m_dcompVisual;
    private nint m_wglDxDevice;
    private nint m_d3dSharedTex;
    private nint m_wglDxSharedObject;

    private int m_glSharedTexture;
    private int m_glPresentFbo;
    private bool m_objectLocked;

    private bool m_isActive;
    private bool m_isHdrActive;
    private bool m_allowTearing;
    private bool m_usingDirectComposition;
    private uint m_activeFormat;
    private uint m_swapChainFlags;
    private Dimension m_surfaceDim;
    private HdrDisplayInfo m_displayInfo = HdrDisplayInfo.DefaultSdr;
    private bool m_displayInfoDirty = true;
    private int m_framesSinceDisplayCheck;
    private int m_consecutivePresentFailures;
    private bool m_needInteropRebuild;
    private bool m_loggedHdrUnavailableHint;
    private bool m_disposed;

    public bool IsActive => m_isActive && !m_disposed;
    public bool IsHdrActive => m_isActive && m_isHdrActive && !m_disposed;
    public HdrDisplayInfo DisplayInfo => m_displayInfo;
    public nint Hwnd => m_hwnd;

    public static WinDxgiHdrPresenter? TryCreate(Dimension initialClientDimension, RenderHdrMode hdrMode)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var presenter = new WinDxgiHdrPresenter();
        if (presenter.Initialize(initialClientDimension, hdrMode))
            return presenter;

        presenter.Dispose();
        return null;
    }

    private WinDxgiHdrPresenter() { }

    private bool Initialize(Dimension initialDim, RenderHdrMode hdrMode)
    {
        try
        {
            if (!LoadNativeFunctions())
                return false;

            nint hdc = m_wglGetCurrentDC();
            if (hdc == 0)
            {
                Log.Warn("DXGI presenter: wglGetCurrentDC returned null; falling back to default OpenGL swapbuffers.");
                return false;
            }

            m_hwnd = WindowFromDC(hdc);
            if (m_hwnd == 0)
            {
                Log.Warn("DXGI presenter: WindowFromDC returned null; falling back to default OpenGL swapbuffers.");
                return false;
            }

            if (!ResolveWglDxInterop())
            {
                Log.Info("DXGI presenter: WGL_NV_DX_interop2 not supported by this OpenGL driver; using standard WGL presentation.");
                return false;
            }

            if (!CreateD3D11AndDxgiFactory())
                return false;

            // Never let DXGI trigger legacy exclusive fullscreen on Alt+Enter
            var makeWindowAssoc = (delegate* unmanaged[Stdcall]<nint, nint, uint, int>)(*(nint**)m_dxgiFactory5)[8];
            makeWindowAssoc(m_dxgiFactory5, m_hwnd, DXGI_MWA_NO_ALT_ENTER);

            m_allowTearing = QueryAllowTearingSupport(m_dxgiFactory5);

            m_wglDxDevice = m_wglDXOpenDeviceNV(m_d3dDevice);
            if (m_wglDxDevice == 0)
            {
                Log.Warn("DXGI presenter: wglDXOpenDeviceNV failed; falling back to standard WGL presentation.");
                return false;
            }

            int width = Math.Max(1, initialDim.Width);
            int height = Math.Max(1, initialDim.Height);

            RefreshDisplayInfo(hdrMode, out bool wantHdr);
            uint targetFormat = wantHdr ? DXGI_FORMAT_R16G16B16A16_FLOAT : DXGI_FORMAT_R8G8B8A8_UNORM;

            if (!CreateSwapChain(width, height, targetFormat, wantHdr))
                return false;

            if (!CreateSharedInteropSurface(width, height, m_activeFormat))
                return false;

            m_surfaceDim = new Dimension(width, height);
            m_isActive = true;
            RefreshDisplayInfo(hdrMode, out _);

            Log.Info(
                "Windows DXGI Flip-Model presenter active ({0}, format={1}, swapchainColorSpace={2}, displayColorSpace={3}, hdr={4}, tearing={5}, display={6}, sdrWhite={7:F0} nits, peak={8:F0} nits).",
                m_displayInfo.BackendName,
                m_displayInfo.SwapchainFormatName,
                m_displayInfo.SwapchainColorSpaceName,
                m_displayInfo.DisplayColorSpaceName,
                m_isHdrActive,
                m_allowTearing,
                string.IsNullOrEmpty(m_displayInfo.DeviceName) ? "unknown" : m_displayInfo.DeviceName,
                m_displayInfo.SdrWhiteNits,
                m_displayInfo.MaxLuminanceNits);

            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "DXGI Flip-Model presenter initialization failed; falling back to standard WGL presentation.");
            return false;
        }
    }

    private bool LoadNativeFunctions()
    {
        if (!NativeLibrary.TryLoad("opengl32.dll", out m_openglLib) ||
            !NativeLibrary.TryLoad("d3d11.dll", out m_d3d11Lib) ||
            !NativeLibrary.TryLoad("dxgi.dll", out m_dxgiLib))
        {
            return false;
        }

        if (!NativeLibrary.TryGetExport(m_openglLib, "wglGetCurrentDC", out nint pGetDc) ||
            !NativeLibrary.TryGetExport(m_openglLib, "wglGetProcAddress", out nint pGetProc) ||
            !NativeLibrary.TryGetExport(m_d3d11Lib, "D3D11CreateDevice", out nint pCreateDev) ||
            !NativeLibrary.TryGetExport(m_dxgiLib, "CreateDXGIFactory2", out nint pCreateFactory))
        {
            return false;
        }

        m_wglGetCurrentDC = (delegate* unmanaged[Stdcall]<nint>)pGetDc;
        m_wglGetProcAddress = (delegate* unmanaged[Stdcall]<byte*, nint>)pGetProc;
        m_d3d11CreateDevice = (delegate* unmanaged[Stdcall]<nint, int, nint, uint, uint*, uint, uint, nint*, uint*, nint*, int>)pCreateDev;
        m_createDxgiFactory2 = (delegate* unmanaged[Stdcall]<uint, Guid*, nint*, int>)pCreateFactory;
        return true;
    }

    private nint GetWglProc(ReadOnlySpan<byte> asciiNullTerminated)
    {
        fixed (byte* p = asciiNullTerminated)
            return m_wglGetProcAddress(p);
    }

    private bool ResolveWglDxInterop()
    {
        nint pOpen = GetWglProc("wglDXOpenDeviceNV\0"u8);
        nint pClose = GetWglProc("wglDXCloseDeviceNV\0"u8);
        nint pReg = GetWglProc("wglDXRegisterObjectNV\0"u8);
        nint pUnreg = GetWglProc("wglDXUnregisterObjectNV\0"u8);
        nint pLock = GetWglProc("wglDXLockObjectsNV\0"u8);
        nint pUnlock = GetWglProc("wglDXUnlockObjectsNV\0"u8);

        if (pOpen == 0 || pClose == 0 || pReg == 0 || pUnreg == 0 || pLock == 0 || pUnlock == 0)
            return false;

        m_wglDXOpenDeviceNV = (delegate* unmanaged[Stdcall]<nint, nint>)pOpen;
        m_wglDXCloseDeviceNV = (delegate* unmanaged[Stdcall]<nint, int>)pClose;
        m_wglDXRegisterObjectNV = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, nint>)pReg;
        m_wglDXUnregisterObjectNV = (delegate* unmanaged[Stdcall]<nint, nint, int>)pUnreg;
        m_wglDXLockObjectsNV = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)pLock;
        m_wglDXUnlockObjectsNV = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)pUnlock;
        return true;
    }

    private bool CreateD3D11AndDxgiFactory()
    {
        uint* featureLevels = stackalloc uint[2] { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        uint chosenLevel = 0;
        nint device = 0;
        nint context = 0;

        int hr = m_d3d11CreateDevice(
            0,
            D3D_DRIVER_TYPE_HARDWARE,
            0,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            featureLevels,
            2,
            D3D11_SDK_VERSION,
            &device,
            &chosenLevel,
            &context);

        if (hr < 0 || device == 0 || context == 0)
        {
            Log.Warn("DXGI presenter: D3D11CreateDevice failed (hr=0x{0:X8}).", hr);
            return false;
        }

        m_d3dDevice = device;
        m_d3dContext = context;

        // Retrieve IDXGIFactory5 matching the created D3D11 device's adapter
        nint dxgiDevice = 0;
        nint adapter = 0;
        try
        {
            Guid iidDev = IidDxgiDevice;
            var qiDev = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)m_d3dDevice)[0];
            if (qiDev(m_d3dDevice, &iidDev, &dxgiDevice) >= 0 && dxgiDevice != 0)
            {
                // IDXGIDevice::GetAdapter is slot 7
                var getAdapter = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)dxgiDevice)[7];
                if (getAdapter(dxgiDevice, &adapter) >= 0 && adapter != 0)
                {
                    // IDXGIAdapter1::GetParent is slot 6
                    Guid iidFac5 = IidDxgiFactory5;
                    var getParent = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)adapter)[6];
                    nint fac5 = 0;
                    if (getParent(adapter, &iidFac5, &fac5) >= 0 && fac5 != 0)
                        m_dxgiFactory5 = fac5;
                }
            }
        }
        finally
        {
            WinHdrDisplay.ReleaseCom(adapter);
            WinHdrDisplay.ReleaseCom(dxgiDevice);
        }

        if (m_dxgiFactory5 == 0)
        {
            Guid iidFac5 = IidDxgiFactory5;
            nint fac5 = 0;
            int hrF = m_createDxgiFactory2(0, &iidFac5, &fac5);
            if (hrF < 0 || fac5 == 0)
            {
                Log.Warn("DXGI presenter: CreateDXGIFactory2(IDXGIFactory5) failed (hr=0x{0:X8}).", hrF);
                return false;
            }
            m_dxgiFactory5 = fac5;
        }

        return true;
    }

    private static bool QueryAllowTearingSupport(nint dxgiFactory5)
    {
        if (dxgiFactory5 == 0)
            return false;

        int allowTearing = 0;
        // IDXGIFactory5::CheckFeatureSupport is slot 28
        var checkFeature = (delegate* unmanaged[Stdcall]<nint, int, void*, uint, int>)(*(nint**)dxgiFactory5)[28];
        int hr = checkFeature(dxgiFactory5, DXGI_FEATURE_PRESENT_ALLOW_TEARING, &allowTearing, sizeof(int));
        return hr >= 0 && allowTearing != 0;
    }

    private bool CreateSwapChain(int width, int height, uint format, bool wantHdr)
    {
        // Tier 1: DirectComposition Flip-Model SwapChain bound to m_hwnd via IDCompositionTarget(topmost=TRUE).
        // Because GLFW's HWND already owns a WGL OpenGL SetPixelFormat surface, attaching CreateSwapChainForHwnd
        // directly to the same HWND collides with the OpenGL ICD in DWM and can freeze on Alt+Tab or Alt+Enter.
        // DirectComposition isolates the DXGI Flip-Model surface into its own DWM visual while still promoting to
        // Windows 10/11 Hardware Composed: Independent Flip (DirectFlip) + VRR/G-Sync + native FP16 scRGB HDR.
        nint swapChain1 = 0;
        if (TryCreateDirectCompositionSwapChain(width, height, format, out swapChain1))
        {
            m_usingDirectComposition = true;
            m_allowTearing = false;
            m_swapChainFlags = 0;
        }
        else
        {
            // Tier 2 fallback: Direct HWND Flip-Model SwapChain if dcomp.dll is unavailable
            Log.Info("DXGI presenter: DirectComposition unavailable; falling back to HWND Flip-Model SwapChain.");
            uint hwndFlags = m_allowTearing ? DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0;
            DXGI_SWAP_CHAIN_DESC1 desc = new()
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = format,
                Stereo = 0,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = SwapchainBufferCount,
                Scaling = DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD,
                AlphaMode = DXGI_ALPHA_MODE_UNSPECIFIED,
                Flags = hwndFlags
            };

            // IDXGIFactory5::CreateSwapChainForHwnd is slot 15
            var createForHwnd = (delegate* unmanaged[Stdcall]<nint, nint, nint, DXGI_SWAP_CHAIN_DESC1*, nint, nint, nint*, int>)(*(nint**)m_dxgiFactory5)[15];
            int hr = createForHwnd(m_dxgiFactory5, m_d3dDevice, m_hwnd, &desc, 0, 0, &swapChain1);
            if (hr < 0 || swapChain1 == 0)
            {
                Log.Warn("DXGI presenter: CreateSwapChainForHwnd failed (hr=0x{0:X8}).", hr);
                return false;
            }

            m_usingDirectComposition = false;
            m_swapChainFlags = hwndFlags;
        }

        try
        {
            Guid iidSc3 = IidDxgiSwapChain3;
            var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)swapChain1)[0];
            nint sc3 = 0;
            int hrQi = qi(swapChain1, &iidSc3, &sc3);
            if (hrQi < 0 || sc3 == 0)
            {
                Log.Warn("DXGI presenter: QueryInterface(IDXGISwapChain3) failed (hr=0x{0:X8}).", hrQi);
                return false;
            }
            m_swapChain3 = sc3;
        }
        finally
        {
            WinHdrDisplay.ReleaseCom(swapChain1);
        }

        m_activeFormat = format;
        ApplySwapChainColorSpace(wantHdr);
        return true;
    }

    private bool TryCreateDirectCompositionSwapChain(int width, int height, uint format, out nint swapChain1)
    {
        swapChain1 = 0;

        if (m_dcompLib == 0)
        {
            if (!NativeLibrary.TryLoad("dcomp.dll", out m_dcompLib) ||
                !NativeLibrary.TryGetExport(m_dcompLib, "DCompositionCreateDevice", out nint pDComp))
                return false;
            m_dcompCreateDevice = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)pDComp;
        }

        nint dxgiDevice = 0;
        try
        {
            Guid iidDev = IidDxgiDevice;
            var qiDev = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)m_d3dDevice)[0];
            if (qiDev(m_d3dDevice, &iidDev, &dxgiDevice) < 0 || dxgiDevice == 0)
                return false;

            Guid iidDComp = IidDCompDevice;
            nint dcompDev = 0;
            if (m_dcompCreateDevice(dxgiDevice, &iidDComp, &dcompDev) < 0 || dcompDev == 0)
                return false;
            m_dcompDevice = dcompDev;
        }
        finally
        {
            WinHdrDisplay.ReleaseCom(dxgiDevice);
        }

        DXGI_SWAP_CHAIN_DESC1 compDesc = new()
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = format,
            Stereo = 0,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = SwapchainBufferCount,
            Scaling = DXGI_SCALING_STRETCH,
            SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD,
            AlphaMode = DXGI_ALPHA_MODE_IGNORE,
            Flags = 0
        };

        // IDXGIFactory5::CreateSwapChainForComposition is slot 24
        var createForComp = (delegate* unmanaged[Stdcall]<nint, nint, DXGI_SWAP_CHAIN_DESC1*, nint, nint*, int>)(*(nint**)m_dxgiFactory5)[24];
        nint sc1 = 0;
        int hrSc = createForComp(m_dxgiFactory5, m_d3dDevice, &compDesc, 0, &sc1);
        if (hrSc < 0 || sc1 == 0)
        {
            compDesc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
            hrSc = createForComp(m_dxgiFactory5, m_d3dDevice, &compDesc, 0, &sc1);
            if (hrSc < 0 || sc1 == 0)
            {
                Log.Warn("DXGI presenter: CreateSwapChainForComposition failed (hr=0x{0:X8}).", hrSc);
                return false;
            }
        }

        // IDCompositionDevice: Commit=3, WaitForCommitCompletion=4, GetFrameStatistics=5, CreateTargetForHwnd=6, CreateVisual=7
        var createTarget = (delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)(*(nint**)m_dcompDevice)[6];
        var createVisual = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)m_dcompDevice)[7];
        var commit = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)m_dcompDevice)[3];

        nint target = 0;
        nint visual = 0;
        if (createTarget(m_dcompDevice, m_hwnd, 1, &target) < 0 || target == 0 ||
            createVisual(m_dcompDevice, &visual) < 0 || visual == 0)
        {
            WinHdrDisplay.ReleaseCom(visual);
            WinHdrDisplay.ReleaseCom(target);
            WinHdrDisplay.ReleaseCom(sc1);
            return false;
        }

        m_dcompTarget = target;
        m_dcompVisual = visual;

        // IDCompositionVisual::SetContent is slot 15; IDCompositionTarget::SetRoot is slot 3
        var setContent = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)m_dcompVisual)[15];
        var setRoot = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)m_dcompTarget)[3];
        if (setContent(m_dcompVisual, sc1) < 0 || setRoot(m_dcompTarget, m_dcompVisual) < 0 || commit(m_dcompDevice) < 0)
        {
            WinHdrDisplay.ReleaseCom(sc1);
            return false;
        }

        swapChain1 = sc1;
        return true;
    }

    private void ApplySwapChainColorSpace(bool wantHdr)
    {
        if (m_swapChain3 == 0)
            return;

        if (wantHdr && m_activeFormat == DXGI_FORMAT_R16G16B16A16_FLOAT)
        {
            // IDXGISwapChain3::CheckColorSpaceSupport is slot 37, SetColorSpace1 is slot 38
            var checkCs = (delegate* unmanaged[Stdcall]<nint, int, uint*, int>)(*(nint**)m_swapChain3)[37];
            var setCs = (delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)m_swapChain3)[38];

            uint support = 0;
            if (checkCs(m_swapChain3, DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709, &support) >= 0 &&
                (support & DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT) != 0 &&
                setCs(m_swapChain3, DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709) >= 0)
            {
                m_isHdrActive = true;
                return;
            }

            Log.Warn("DXGI presenter: scRGB HDR color space (G10_NONE_P709) rejected by swapchain; using SDR color space.");
        }

        var setSdrCs = (delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)m_swapChain3)[38];
        setSdrCs(m_swapChain3, DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        m_isHdrActive = false;
    }

    private bool CreateSharedInteropSurface(int width, int height, uint format)
    {
        ReleaseSharedInteropSurface();

        D3D11_TEXTURE2D_DESC texDesc = new()
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = 0
        };

        // ID3D11Device::CreateTexture2D is slot 5
        var createTex2D = (delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)(*(nint**)m_d3dDevice)[5];
        nint tex = 0;
        int hr = createTex2D(m_d3dDevice, &texDesc, 0, &tex);
        if (hr < 0 || tex == 0)
        {
            Log.Warn("DXGI presenter: ID3D11Device::CreateTexture2D failed (hr=0x{0:X8}, fmt={1}).", hr, format);
            return false;
        }

        m_d3dSharedTex = tex;
        m_glSharedTexture = GL.GenTexture();
        m_wglDxSharedObject = m_wglDXRegisterObjectNV(
            m_wglDxDevice,
            m_d3dSharedTex,
            (uint)m_glSharedTexture,
            GL_TEXTURE_2D_ENUM,
            WGL_ACCESS_WRITE_DISCARD_NV);

        if (m_wglDxSharedObject == 0)
        {
            Log.Warn("DXGI presenter: wglDXRegisterObjectNV failed (fmt={0}).", format);
            ReleaseSharedInteropSurface();
            return false;
        }

        // Attach to GL FBO while locked so we verify hardware FBO completeness upfront
        nint obj = m_wglDxSharedObject;
        if (m_wglDXLockObjectsNV(m_wglDxDevice, 1, &obj) == 0)
        {
            Log.Warn("DXGI presenter: initial wglDXLockObjectsNV failed.");
            ReleaseSharedInteropSurface();
            return false;
        }

        try
        {
            m_glPresentFbo = GL.GenFramebuffer();
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, m_glPresentFbo);
            GL.FramebufferTexture2D(
                FramebufferTarget.Framebuffer,
                FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D,
                m_glSharedTexture,
                0);

            var status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);

            if (status != FramebufferErrorCode.FramebufferComplete)
            {
                Log.Warn("DXGI presenter: interop FBO incomplete ({0}).", status);
                return false;
            }
        }
        finally
        {
            m_wglDXUnlockObjectsNV(m_wglDxDevice, 1, &obj);
        }

        return true;
    }

    private void ReleaseSharedInteropSurface()
    {
        if (m_objectLocked && m_wglDxDevice != 0 && m_wglDxSharedObject != 0)
        {
            nint obj = m_wglDxSharedObject;
            m_wglDXUnlockObjectsNV(m_wglDxDevice, 1, &obj);
            m_objectLocked = false;
        }

        if (m_glPresentFbo != 0)
        {
            GL.DeleteFramebuffer(m_glPresentFbo);
            m_glPresentFbo = 0;
        }

        if (m_wglDxSharedObject != 0 && m_wglDxDevice != 0)
        {
            m_wglDXUnregisterObjectNV(m_wglDxDevice, m_wglDxSharedObject);
            m_wglDxSharedObject = 0;
        }

        if (m_glSharedTexture != 0)
        {
            GL.DeleteTexture(m_glSharedTexture);
            m_glSharedTexture = 0;
        }

        if (m_d3dSharedTex != 0)
        {
            WinHdrDisplay.ReleaseCom(m_d3dSharedTex);
            m_d3dSharedTex = 0;
        }
    }

    public void InvalidateDisplayInfo()
    {
        m_displayInfoDirty = true;
    }

    private void EnsureCurrentDxgiFactory()
    {
        if (m_dxgiFactory5 == 0)
            return;

        // IDXGIFactory5::IsCurrent is slot 13
        var isCurrent = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)m_dxgiFactory5)[13];
        if (isCurrent(m_dxgiFactory5) != 0)
            return;

        Guid iidFac5 = IidDxgiFactory5;
        nint newFac = 0;
        if (m_createDxgiFactory2(0, &iidFac5, &newFac) >= 0 && newFac != 0)
        {
            WinHdrDisplay.ReleaseCom(m_dxgiFactory5);
            m_dxgiFactory5 = newFac;
            m_displayInfoDirty = true;
        }
    }

    private void RefreshDisplayInfo(RenderHdrMode hdrMode, out bool wantHdr)
    {
        EnsureCurrentDxgiFactory();

        string backendName = m_usingDirectComposition
            ? "DXGI 1.6 Flip-Model (DirectComposition + WGL_NV_DX_interop2)"
            : "DXGI 1.6 Flip-Model (HWND Independent Flip + WGL_NV_DX_interop2)";
        string formatName = m_activeFormat == DXGI_FORMAT_R16G16B16A16_FLOAT
            ? "R16G16B16A16_FLOAT (FP16 scRGB)"
            : "R8G8B8A8_UNORM (8-bit SDR)";
        string swapchainColorSpaceName = m_isHdrActive
            ? "scRGB Linear HDR (G10 P709)"
            : "sRGB (G22 P709)";

        m_displayInfo = OperatingSystem.IsWindows()
            ? WinHdrDisplay.QueryForWindow(m_hwnd, m_dxgiFactory5, formatName, swapchainColorSpaceName, m_allowTearing, backendName)
            : HdrDisplayInfo.DefaultSdr;
        m_displayInfoDirty = false;
        m_framesSinceDisplayCheck = 0;

        wantHdr = hdrMode switch
        {
            RenderHdrMode.Off => false,
            RenderHdrMode.Auto => m_displayInfo.IsHdrEnabled,
            RenderHdrMode.On => m_displayInfo.IsHdrEnabled || m_displayInfo.IsHdrSupported,
            _ => false
        };

        if (hdrMode == RenderHdrMode.On && !m_displayInfo.IsHdrEnabled && !m_loggedHdrUnavailableHint)
        {
            m_loggedHdrUnavailableHint = true;
            string displayName = string.IsNullOrEmpty(m_displayInfo.DeviceName) ? "this display" : m_displayInfo.DeviceName;
            if (m_displayInfo.IsHdrSupported)
            {
                Log.Info(
                    "HDR Output is set to On while Windows HDR is disabled on {0}; using 16-bit FP16 scRGB output at SDR reference white (80 nits). Enable Windows HDR (Win+Alt+B) for full {1:F0}-nit HDR highlights.",
                    displayName,
                    m_displayInfo.MaxLuminanceNits);
            }
            else
            {
                Log.Info(
                    "HDR Output is set to On, but {0} does not report HDR support; staying in zero-flash DXGI Flip-Model SDR.",
                    displayName);
            }
        }
        else if (m_displayInfo.IsHdrEnabled || hdrMode != RenderHdrMode.On)
        {
            m_loggedHdrUnavailableHint = false;
        }
    }

    public bool PrepareFrame(Dimension clientDimension, RenderHdrMode hdrMode, bool forceDisplayRefresh = false)
    {
        if (!IsActive || !clientDimension.HasPositiveArea)
            return false;

        bool needDisplayCheck = forceDisplayRefresh || m_displayInfoDirty || (++m_framesSinceDisplayCheck >= 60);
        bool wantHdr = m_isHdrActive;
        if (needDisplayCheck)
            RefreshDisplayInfo(hdrMode, out wantHdr);

        uint targetFormat = wantHdr ? DXGI_FORMAT_R16G16B16A16_FLOAT : DXGI_FORMAT_R8G8B8A8_UNORM;
        bool needResize = clientDimension != m_surfaceDim || targetFormat != m_activeFormat;
        bool needColorSpaceSwitch = wantHdr != m_isHdrActive;

        if (!needResize && !needColorSpaceSwitch)
        {
            if (m_needInteropRebuild)
            {
                m_needInteropRebuild = false;
                if (!CreateSharedInteropSurface(m_surfaceDim.Width, m_surfaceDim.Height, m_activeFormat))
                {
                    Log.Warn("DXGI presenter: failed to rebuild shared interop surface; falling back to WGL.");
                    m_isActive = false;
                    return false;
                }
            }
            return true;
        }

        m_needInteropRebuild = false;
        if (!ResizeSwapChainAndSurface(clientDimension.Width, clientDimension.Height, targetFormat, wantHdr, hdrMode))
            return false;

        return true;
    }

    private bool ResizeSwapChainAndSurface(int width, int height, uint targetFormat, bool wantHdr, RenderHdrMode hdrMode)
    {
        if (width <= 0 || height <= 0 || m_swapChain3 == 0)
            return false;

        ReleaseSharedInteropSurface();

        // Flush D3D11 immediate context (slot 111) so no backbuffer references remain before ResizeBuffers
        var flush = (delegate* unmanaged[Stdcall]<nint, void>)(*(nint**)m_d3dContext)[111];
        flush(m_d3dContext);

        // IDXGISwapChain3::ResizeBuffers is slot 13
        var resizeBuffers = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int>)(*(nint**)m_swapChain3)[13];
        int hr = resizeBuffers(m_swapChain3, SwapchainBufferCount, (uint)width, (uint)height, targetFormat, m_swapChainFlags);
        if (hr < 0)
        {
            // If FP16 resize failed for any reason, retry with safe 8-bit SDR format
            if (targetFormat == DXGI_FORMAT_R16G16B16A16_FLOAT)
            {
                Log.Warn("DXGI presenter: ResizeBuffers(FP16) failed (hr=0x{0:X8}); falling back to R8G8B8A8_UNORM.", hr);
                targetFormat = DXGI_FORMAT_R8G8B8A8_UNORM;
                wantHdr = false;
                hr = resizeBuffers(m_swapChain3, SwapchainBufferCount, (uint)width, (uint)height, targetFormat, m_swapChainFlags);
            }

            if (hr < 0)
            {
                Log.Warn("DXGI presenter: ResizeBuffers failed (hr=0x{0:X8}); disabling DXGI presenter.", hr);
                m_isActive = false;
                return false;
            }
        }

        m_activeFormat = targetFormat;
        ApplySwapChainColorSpace(wantHdr);
        CommitDirectComposition();

        if (!CreateSharedInteropSurface(width, height, m_activeFormat))
        {
            if (m_activeFormat == DXGI_FORMAT_R16G16B16A16_FLOAT)
            {
                Log.Warn("DXGI presenter: FP16 interop surface failed; falling back to R8G8B8A8_UNORM.");
                m_activeFormat = DXGI_FORMAT_R8G8B8A8_UNORM;
                resizeBuffers(m_swapChain3, SwapchainBufferCount, (uint)width, (uint)height, m_activeFormat, m_swapChainFlags);
                ApplySwapChainColorSpace(false);
                CommitDirectComposition();
                if (!CreateSharedInteropSurface(width, height, m_activeFormat))
                {
                    m_isActive = false;
                    return false;
                }
            }
            else
            {
                m_isActive = false;
                return false;
            }
        }

        m_surfaceDim = new Dimension(width, height);
        RefreshDisplayInfo(hdrMode, out _);

        Log.Info(
            "DXGI Flip-Model surface updated: {0}x{1}, format={2}, hdr={3}, sdrWhite={4:F0} nits, peak={5:F0} nits.",
            width,
            height,
            m_displayInfo.SwapchainFormatName,
            m_isHdrActive,
            m_displayInfo.SdrWhiteNits,
            m_displayInfo.MaxLuminanceNits);

        return true;
    }

    private void CommitDirectComposition()
    {
        if (!m_usingDirectComposition || m_dcompDevice == 0)
            return;

        // IDCompositionDevice::Commit is slot 3
        var commit = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)m_dcompDevice)[3];
        commit(m_dcompDevice);
    }

    public bool BeginPresent(out int glFramebufferName, out Dimension targetDimension)
    {
        glFramebufferName = 0;
        targetDimension = default;

        if (!IsActive || m_wglDxSharedObject == 0 || m_glPresentFbo == 0)
            return false;

        nint obj = m_wglDxSharedObject;
        if (m_wglDXLockObjectsNV(m_wglDxDevice, 1, &obj) == 0)
        {
            m_consecutivePresentFailures++;
            m_needInteropRebuild = true;
            if (m_consecutivePresentFailures >= 3)
            {
                Log.Warn("DXGI presenter: wglDXLockObjectsNV failed {0} times in a row; falling back to WGL.", m_consecutivePresentFailures);
                m_isActive = false;
            }
            return false;
        }

        m_objectLocked = true;
        glFramebufferName = m_glPresentFbo;
        targetDimension = m_surfaceDim;
        return true;
    }

    public void EndPresent(RenderVsyncMode vsyncMode, double lastFrameMs, int refreshRateHz)
    {
        if (!IsActive || m_swapChain3 == 0)
            return;

        if (m_objectLocked)
        {
            GL.Flush();
            nint obj = m_wglDxSharedObject;
            m_wglDXUnlockObjectsNV(m_wglDxDevice, 1, &obj);
            m_objectLocked = false;
        }

        // IDXGISwapChain3::GetBuffer is slot 9
        var getBuffer = (delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)(*(nint**)m_swapChain3)[9];
        Guid iidTex2D = IidD3D11Texture2D;
        nint backBuffer = 0;
        int hrBuf = getBuffer(m_swapChain3, 0, &iidTex2D, &backBuffer);
        if (hrBuf >= 0 && backBuffer != 0)
        {
            try
            {
                // ID3D11DeviceContext::CopyResource is slot 47
                var copyResource = (delegate* unmanaged[Stdcall]<nint, nint, nint, void>)(*(nint**)m_d3dContext)[47];
                copyResource(m_d3dContext, backBuffer, m_d3dSharedTex);
            }
            finally
            {
                WinHdrDisplay.ReleaseCom(backBuffer);
            }
        }

        uint syncInterval;
        uint presentFlags = 0;
        switch (vsyncMode)
        {
            case RenderVsyncMode.Off:
                syncInterval = 0;
                if (m_allowTearing)
                    presentFlags = DXGI_PRESENT_ALLOW_TEARING;
                break;
            case RenderVsyncMode.Adaptive:
                double vblankMs = refreshRateHz > 0 ? (1000.0 / refreshRateHz) : (1000.0 / 60.0);
                if (lastFrameMs > vblankMs * 1.05)
                {
                    syncInterval = 0;
                    if (m_allowTearing)
                        presentFlags = DXGI_PRESENT_ALLOW_TEARING;
                }
                else
                {
                    syncInterval = 1;
                }
                break;
            case RenderVsyncMode.On:
            default:
                syncInterval = 1;
                break;
        }

        // IDXGISwapChain3::Present is slot 8
        var present = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)(*(nint**)m_swapChain3)[8];
        int hrPresent = present(m_swapChain3, syncInterval, presentFlags);
        if (hrPresent < 0)
        {
            m_consecutivePresentFailures++;
            // DXGI_ERROR_DEVICE_REMOVED (0x887A0005) / DXGI_ERROR_DEVICE_RESET (0x887A0007)
            const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
            const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
            if (hrPresent == DXGI_ERROR_DEVICE_REMOVED || hrPresent == DXGI_ERROR_DEVICE_RESET || m_consecutivePresentFailures >= 3)
            {
                Log.Warn("DXGI presenter: Present failed (hr=0x{0:X8}, failures={1}); falling back to WGL.", hrPresent, m_consecutivePresentFailures);
                m_isActive = false;
            }
        }
        else
        {
            m_consecutivePresentFailures = 0;
        }
    }

    public void Dispose()
    {
        if (m_disposed)
            return;

        m_isActive = false;
        m_isHdrActive = false;

        try
        {
            ReleaseSharedInteropSurface();

            if (m_wglDxDevice != 0 && m_wglDXCloseDeviceNV != null)
            {
                m_wglDXCloseDeviceNV(m_wglDxDevice);
                m_wglDxDevice = 0;
            }

            if (m_dcompTarget != 0)
            {
                WinHdrDisplay.ReleaseCom(m_dcompTarget);
                m_dcompTarget = 0;
            }
            if (m_dcompVisual != 0)
            {
                WinHdrDisplay.ReleaseCom(m_dcompVisual);
                m_dcompVisual = 0;
            }
            if (m_dcompDevice != 0)
            {
                WinHdrDisplay.ReleaseCom(m_dcompDevice);
                m_dcompDevice = 0;
            }
            if (m_swapChain3 != 0)
            {
                WinHdrDisplay.ReleaseCom(m_swapChain3);
                m_swapChain3 = 0;
            }
            if (m_dxgiFactory5 != 0)
            {
                WinHdrDisplay.ReleaseCom(m_dxgiFactory5);
                m_dxgiFactory5 = 0;
            }
            if (m_d3dContext != 0)
            {
                WinHdrDisplay.ReleaseCom(m_d3dContext);
                m_d3dContext = 0;
            }
            if (m_d3dDevice != 0)
            {
                WinHdrDisplay.ReleaseCom(m_d3dDevice);
                m_d3dDevice = 0;
            }
        }
        finally
        {
            if (m_dcompLib != 0) { NativeLibrary.Free(m_dcompLib); m_dcompLib = 0; }
            if (m_dxgiLib != 0) { NativeLibrary.Free(m_dxgiLib); m_dxgiLib = 0; }
            if (m_d3d11Lib != 0) { NativeLibrary.Free(m_d3d11Lib); m_d3d11Lib = 0; }
            if (m_openglLib != 0) { NativeLibrary.Free(m_openglLib); m_openglLib = 0; }
            m_disposed = true;
        }
    }
}
