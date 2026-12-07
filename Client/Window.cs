using System;
using System.Collections.Generic;
using Helion.Client.Input;
using Helion.Client.Input.Controller;
using Helion.Geometry;
using Helion.Geometry.Vectors;
using Helion.Render;
using Helion.Render.OpenGL.Context;
using Helion.Resources.Archives.Collection;
using Helion.Strings;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Util.Profiling;
using Helion.Util.Profiling.Timers;
using Helion.Util.Timing;
using Helion.Window;
using Helion.Window.Input;
using Helion.World;
using NLog;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using static Helion.Util.Assertion.Assert;

namespace Helion.Client;

/// <summary>
/// A window that emits events and handles rendering.
/// </summary>
/// <remarks>
/// Allows us to override and extend the underlying game window as needed.
/// </remarks>
public class Window : GameWindow, IWindow
{
    const int WINDOW_RESIZE_GRACE_MS = 2000;

    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public Renderer Renderer { get; private set; }
    public IPresentationSurface? PresentationSurface => m_presentationSurface;
    public int MaxFps { get; private set; }
    public int EffectiveSwapInterval { get; private set; }
    private readonly IConfig m_config;
    private WinDxgiHdrPresenter? m_presentationSurface;
    private int m_currentRefreshRate;

    public IInputManager InputManager => m_inputManager;
    private readonly IInputManagement m_inputManagement;
    private readonly InputManager m_inputManager = new();
    private readonly SpanString m_textInput = new();
    public readonly ControllerAdapter JoystickAdapter;

    public Dimension ClientDimension
    {
        get
        {
            var size = m_isMacOS ? FramebufferSize : ClientSize;
            // See UpdateWindow BorderlessFullscreen case (only needed on legacy WGL without DXGI Flip-Model)
            if (IsWindowsLegacyBorderlessFullscreen)
                size.Y--;
            return new((int)(size.X * m_clientScaling.X), (int)(size.Y * m_clientScaling.Y));
        }
    }

    private bool m_firstResizeEvent = true;
    private bool m_loggedAdaptiveVsyncFallback;
    private CursorState m_cachedCursorState;
    private DateTime m_windowStateUpdateTimestamp;
    private readonly bool m_isLinuxWayland = OperatingSystem.IsLinux() && GLFW.GetPlatform() == Platform.Wayland;
    private readonly bool m_isLinuxX11 = OperatingSystem.IsLinux() && GLFW.GetPlatform() == Platform.X11;
    private readonly bool m_isWindows = OperatingSystem.IsWindows();
    private readonly bool m_isMacOS = OperatingSystem.IsMacOS();
    private Vec2F m_clientScaling = new(1, 1);
    private bool m_disposed;
    private RenderWindowState m_renderWindowState;
    private Vector2i? m_knownGoodWindowPos;
    private bool IsWindowsDxgiPresentationActive => m_isWindows && m_presentationSurface?.IsActive == true;
    private bool IsWindowsLegacyBorderlessFullscreen => m_isWindows && !IsWindowsDxgiPresentationActive && m_renderWindowState == RenderWindowState.BorderlessFullscreenWindow;

    private readonly ArchiveCollection m_archiveCollection;
    private readonly FpsTracker m_fpsTracker;
    private readonly Profiler m_profiler;

    public Window(string title, IConfig config, ArchiveCollection archiveCollection, FpsTracker tracker, Profiler profiler, IInputManagement inputManagement,
        int glMajor, int glMinor, GLContextFlags flags, Action onCreate) :
        base(MakeGameWindowSettings(), MakeNativeWindowSettings(config, title, glMajor, glMinor, flags))
    {
        Log.Debug("Creating client window");
        OpenTK.Graphics.OpenGL.GL.LoadBindings(new GLFWBindingsContext());
        onCreate();
        m_config = config;
        m_renderWindowState = config.Window.State;
        m_inputManagement = inputManagement;
        m_archiveCollection = archiveCollection;
        m_fpsTracker = tracker;
        m_profiler = profiler;

        m_cachedCursorState = config.Mouse.Focus ? CursorState.Grabbed : CursorState.Hidden;
        CursorState = m_cachedCursorState;

        if (OperatingSystem.IsWindows() && config.Window.DxgiPresentation.Value)
            m_presentationSurface = WinDxgiHdrPresenter.TryCreate(ClientDimension, config.Window.Hdr.Value);

        Renderer = new(this, config, archiveCollection, tracker, profiler);

        KeyDown += Window_KeyDown;
        KeyUp += Window_KeyUp;
        MouseDown += Window_MouseDown;
        MouseMove += Window_MouseMove;
        MouseUp += Window_MouseUp;
        MouseWheel += Window_MouseWheel;
        TextInput += Window_TextInput;

        JoystickAdapter = new ControllerAdapter(
            (float)m_config.Controller.GameControllerDeadZone.Value,
            m_config.Controller.EnableGameController,
            m_config.Controller.EnableRumble,
            m_config.Controller.GyroSmoothingEnabled,
            (float)m_config.Controller.GyroSmoothingThreshold,
            m_config.Controller.GyroNoise,
            m_config.Controller.GyroDrift,
            m_inputManager);
        m_config.Controller.GyroSmoothingEnabled.OnChanged += OnGyroSmoothEnableChanged;
        m_config.Controller.GyroSmoothingThreshold.OnChanged += OnGyroSmoothFactorChanged;

        m_config.Render.MaxFPS.OnChanged += OnMaxFpsChanged;
        m_config.Render.VSync.OnChanged += OnVSyncChanged;
        FocusedChanged += Window_FocusedChanged;
    }

    public void RecreateRenderer(IWorld? world)
    {
        Renderer.Dispose();
        Renderer = new(this, m_config, m_archiveCollection, m_fpsTracker, m_profiler);

        if (world != null)
        {
            world.SameAsPreviousMap = false;
            Renderer.UpdateToNewWorld(world);
        }
    }

    private void Window_FocusedChanged(FocusedChangedEventArgs e)
    {
        if (e.IsFocused)
            m_inputManager.RefreshKeyboardRepeatSettings();

        if (IsWindowsLegacyBorderlessFullscreen)
            AlwaysOnTop = e.IsFocused;

        m_presentationSurface?.InvalidateDisplayInfo();
    }

    public void PreparePresentFrame()
    {
        if (m_presentationSurface is { IsActive: true } surface && ClientDimension.HasPositiveArea)
            surface.PrepareFrame(ClientDimension, m_config.Window.Hdr.Value);
    }

    public void PresentFrame(double lastFrameMs)
    {
        if (m_presentationSurface is { IsActive: true } surface)
        {
            if (ClientDimension.HasPositiveArea && surface.BeginPresent(out int targetFbo, out Dimension targetDim))
            {
                var info = surface.DisplayInfo;
                var (paperWhite, peak, _) = HdrColorMath.ResolveEffectiveLuminance(
                    info.IsHdrEnabled,
                    m_config.Window.HdrPaperWhite.Value,
                    m_config.Window.HdrPeakBrightness.Value,
                    info.SdrWhiteNits,
                    info.MaxLuminanceNits);
                Renderer.PresentToExternalSurface(targetFbo, targetDim, surface.IsHdrActive, paperWhite, peak);
                surface.EndPresent(m_config.Render.VSync.Value, lastFrameMs, m_currentRefreshRate);
                return;
            }

            if (!surface.IsActive)
                base.SwapBuffers();

            return;
        }

        base.SwapBuffers();
    }

    public void RefreshHdrState()
    {
        if (m_presentationSurface is { IsActive: true } surface && ClientDimension.HasPositiveArea)
            surface.PrepareFrame(ClientDimension, m_config.Window.Hdr.Value, forceDisplayRefresh: true);
    }

    public override void Run()
    {
        UpdateWindow();
        base.Run();
    }

    public void SetMousePosition(Vec2I pos)
    {
        // Wayland does not support setting mouse position
        if (m_isLinuxWayland)
            return;

        MousePosition = (pos.X, pos.Y);
        InputManager.MousePosition = pos;
    }

    public void SetDisplay(int display)
    {
        if (IsWindowsDxgiPresentationActive)
        {
            if (m_renderWindowState == RenderWindowState.Normal)
                return;

            UpdateWindow();
            return;
        }

        // Setting the monitor will force to fullscreen
        if (WindowState != WindowState.Fullscreen)
            return;

        MakeFullscreen(GetMonitorHandle(display));
        UpdateWindow();
    }

    public List<MonitorData> GetMonitors(out MonitorData? currentMonitor)
    {
        currentMonitor = null;
        var currentHandle = Monitors.GetMonitorFromWindow(this);
        var windowMonitors = Monitors.GetMonitors();
        List<MonitorData> monitors = new(windowMonitors.Count);
        int i = 0;
        foreach (var info in windowMonitors)
        {
            var monitorData = new MonitorData(i, info.HorizontalResolution, info.VerticalResolution, info.CurrentVideoMode.RefreshRate, info.Handle);
            monitors.Add(monitorData);

            if (info.Handle.Pointer == currentHandle.Handle.Pointer)
                currentMonitor = monitorData;

            i++;
        }

        return monitors;
    }

    ~Window()
    {
        FailedToDispose(this);
        PerformDispose();
    }

    private static GameWindowSettings MakeGameWindowSettings()
    {
        return new GameWindowSettings
        {
            UpdateFrequency = 500
        };
    }

    public static NativeWindowSettings MakeNativeWindowSettings(IConfig config, string title, int glMajor, int glMinor, GLContextFlags flags)
    {
        (int windowWidth, int windowHeight) = config.Window.Dimension.Value;

        var settingsFlags = ContextFlags.Default;
        if ((flags & GLContextFlags.ForwardCompatible) != 0)
            settingsFlags |= ContextFlags.ForwardCompatible;
        if (config.Developer.Render.Debug)
            settingsFlags |= ContextFlags.Debug;

        bool useWindowsDxgiBorderlessStart = OperatingSystem.IsWindows() &&
            config.Window.DxgiPresentation.Value &&
            config.Window.State.Value is RenderWindowState.Fullscreen or RenderWindowState.BorderlessFullscreenWindow;

        var monitorHandle = GetMonitorHandle(config.Window.Display.Value);
        Vector2i initialSize = new(windowWidth, windowHeight);
        if (useWindowsDxgiBorderlessStart && TryGetMonitorResolution(config.Window.Display.Value, out int monW, out int monH))
            initialSize = new Vector2i(monW, monH);

        var settings = new NativeWindowSettings
        {
            Profile = ContextProfile.Core,
            APIVersion = new Version(glMajor, glMinor),
            Flags = settingsFlags,
            ClientSize = initialSize,
            Title = title,
            WindowBorder = useWindowsDxgiBorderlessStart ? WindowBorder.Hidden : config.Window.Border,
            WindowState = useWindowsDxgiBorderlessStart ? WindowState.Normal : GetWindowState(config.Window.State.Value),
            AutoLoadBindings = false
        };

        settings.CurrentMonitor = monitorHandle;
        return settings;
    }

    private static WindowState GetWindowState(RenderWindowState state)
    {
        return state switch
        {
            RenderWindowState.Fullscreen => WindowState.Fullscreen,
            _ => WindowState.Normal,
        };
    }


    private void UpdateScaling()
    {
        if (!m_isLinuxWayland)
        {
            return;
        }
        unsafe
        {
            // This mainly applies to Wayland on Linux, which uses some odd "virtual resolution" logic for window size.
            GLFW.GetWindowContentScale(WindowPtr, out float xScale, out float yScale);
            m_clientScaling = new(xScale, yScale);
        }
    }


    protected override void OnResize(ResizeEventArgs e)
    {
        if (m_firstResizeEvent)
        {
            // OpenTK fires a dummy window-resize event on startup.  Ignore whatever size the window is then.
            m_firstResizeEvent = false;
        }

        UpdateScaling();

        if ((DateTime.Now - m_windowStateUpdateTimestamp).TotalMilliseconds > WINDOW_RESIZE_GRACE_MS
            && m_config.Window.State.Value == RenderWindowState.Normal
            && WindowBorder == WindowBorder.Resizable)
        {
            // If the user resizes the window manually by dragging the handles, update the config file.
            // This allows the user to persist their window resize.
            Dimension scaledDimension = ((int)(m_clientScaling.X * e.Width), (int)(m_clientScaling.Y * e.Height));

            string resolutionString = $"{scaledDimension.Width}x{scaledDimension.Height}";
            m_config.Window.Dimension.Set(resolutionString, fireChangeEvents: false);
        }

        m_presentationSurface?.InvalidateDisplayInfo();
        base.OnResize(e);
    }

    /// <summary>
    /// Update the window, ensuring that all of the border/dimension/screen state parameters remain logically consistent
    /// </summary>
    public void UpdateWindow()
    {
        m_windowStateUpdateTimestamp = DateTime.Now;
        UpdateScaling();

        RenderWindowState oldWindowState = m_renderWindowState;
        m_renderWindowState = m_config.Window.State.Value;

        // We're using GLFW directly rather than going through OpenTK because there seem to be some quirks in
        // the WindowMode abstraction and how it caches the underlying window state.  Also, we can set resolution, 
        // position, and fullscreen/windowed in a single call, rather than one at a time.
        unsafe
        {
            MonitorHandle targetMonitorHandle = (IsWindowsDxgiPresentationActive && m_config.Window.Display.Value > 0)
                ? GetMonitorHandle(m_config.Window.Display.Value)
                : CurrentMonitor.Handle;
            Monitor* monitor = targetMonitorHandle.ToUnsafePtr<Monitor>();
            VideoMode* modePtr = GLFW.GetVideoMode(monitor);
            int windowX = 0, windowY = 0;

            // Wayland does not support querying window position
            if (!m_isLinuxWayland)
            {
                GLFW.GetWindowPos(WindowPtr, out windowX, out windowY);
            }

            // Keep a "known good" coordinate for transitions into Normal (windowed) mode, based on the last time we were in
            // Normal mode.
            if (oldWindowState == RenderWindowState.Normal || m_knownGoodWindowPos == null)
            {
                m_knownGoodWindowPos = new(windowX, windowY);
            }

            switch (m_renderWindowState)
            {
                case RenderWindowState.Fullscreen:
                    if (IsWindowsDxgiPresentationActive)
                    {
                        // Present via Windows DXGI DirectComposition Flip-Model at exact monitor dimensions
                        // (Hardware Composed: Independent Flip) instead of legacy Win32 exclusive fullscreen
                        // (ChangeDisplaySettingsEx), eliminating black-screen mode-switch flashes and broken
                        // Windows HDR/SDR desktop contrast. Avoid WS_EX_TOPMOST (AlwaysOnTop) so Windows Shell
                        // hides the taskbar while focused and yields cleanly on Alt+Tab without Z-order fights.
                        WindowBorder = WindowBorder.Hidden;
                        WindowState = WindowState.Normal;
                        AlwaysOnTop = false;
                        GLFW.GetMonitorPos(monitor, out int fsMonX, out int fsMonY);
                        GLFW.SetWindowMonitor(WindowPtr, null, fsMonX, fsMonY, modePtr->Width, modePtr->Height, GLFW.DontCare);
                        break;
                    }

                    GLFW.SetWindowMonitor(WindowPtr, monitor, 0, 0, modePtr->Width, modePtr->Height, modePtr->RefreshRate);
                    break;
                case RenderWindowState.BorderlessFullscreenWindow:
                    if (!OperatingSystem.IsWindows())
                    {
                        // Don't bother implementing "fullscreen window" on Linux/MacOS
                        GLFW.SetWindowMonitor(WindowPtr, monitor, 0, 0, modePtr->Width, modePtr->Height, modePtr->RefreshRate);
                        break;
                    }

                    // Hide border before going fullscreen, otherwise taskbar gets stuck on Windows
                    WindowBorder = WindowBorder.Hidden;
                    WindowState = WindowState.Normal;

                    // When DXGI DirectComposition Flip-Model is active, exact monitor dimensions qualify for
                    // Hardware Independent Flip without WS_EX_TOPMOST or legacy +1px height workarounds.
                    var addHeight = 0;
                    if (m_isWindows)
                    {
                        addHeight = IsWindowsDxgiPresentationActive ? 0 : 1;
                        AlwaysOnTop = !IsWindowsDxgiPresentationActive && IsFocused;
                    }

                    GLFW.GetMonitorPos(monitor, out int monitorX, out int monitorY);
                    GLFW.SetWindowMonitor(WindowPtr, null, monitorX, monitorY, modePtr->Width, modePtr->Height + addHeight, GLFW.DontCare);
                    break;
                case RenderWindowState.Normal:
                default:
                    Dimension windowDimension = m_config.Window.Dimension.Value;
                    AlwaysOnTop = false;
                    if (oldWindowState != RenderWindowState.Normal)
                    {
                        windowX = m_knownGoodWindowPos.Value.X;
                        windowY = m_knownGoodWindowPos.Value.Y;

                        if (!IsWindowsDxgiPresentationActive || WindowState != WindowState.Normal)
                            GLFW.RestoreWindow(WindowPtr);
                    }

                    // Note: Wayland (at least on Gnome, Ubuntu 24.04) seems to ignore window decor settings.
                    WindowBorder = m_config.Window.Border;
                    GLFW.SetWindowMonitor(WindowPtr, null, windowX, windowY, (int)(windowDimension.Width / m_clientScaling.X), (int)(windowDimension.Height / m_clientScaling.Y), GLFW.DontCare);

                    if (m_isWindows && (oldWindowState != RenderWindowState.Normal))
                    {
                        // Titlebar tends to get stuck off-screen; just center the window to ensure that doesn't happen
                        CenterWindow();
                    }
                    break;
            }
        }

        m_presentationSurface?.InvalidateDisplayInfo();
        SetSyncMode(m_config.Render.MaxFPS.Value, m_config.Render.VSync.Value);
    }

    private static bool TryGetMonitorResolution(int display, out int width, out int height)
    {
        var windowMonitors = Monitors.GetMonitors();
        if (windowMonitors.Count == 0)
        {
            width = 0;
            height = 0;
            return false;
        }

        int index = display <= 0 ? 0 : display - 1;
        if (index < 0 || index >= windowMonitors.Count)
            index = 0;

        var info = windowMonitors[index];
        width = info.HorizontalResolution;
        height = info.VerticalResolution;
        return width > 0 && height > 0;
    }

    private static MonitorHandle GetMonitorHandle(int display)
    {
        var windowMonitors = Monitors.GetMonitors();
        if (display <= 0)
            return windowMonitors[0].Handle;

        var index = display - 1;
        if (index < 0 || index >= windowMonitors.Count)
        {
            Log.Error($"Invalid display number: {display}");
            return windowMonitors[0].Handle;
        }

        return windowMonitors[index].Handle;
    }

    public void SetGrabCursor(bool set)
    {
        var desired = set ? CursorState.Grabbed : CursorState.Hidden;
        if (m_cachedCursorState == desired)
            return;

        m_cachedCursorState = desired;
        CursorState = desired;
    }

    public bool GrabCursor => m_cachedCursorState == CursorState.Grabbed;

    private void Window_KeyUp(KeyboardKeyEventArgs args)
    {
        Key key = OpenTKInputAdapter.ToKey(args.Key);
        if (key != Key.Unknown)
            m_inputManager.SetKeyUp(key);
    }

    private void Window_KeyDown(KeyboardKeyEventArgs args)
    {
        Key key = OpenTKInputAdapter.ToKey(args.Key);
        if (key != Key.Unknown)
            m_inputManager.SetKeyDown(key);
    }

    private void Window_MouseDown(MouseButtonEventArgs args)
    {
        Key key = OpenTKInputAdapter.ToMouseKey(args.Button);
        if (key != Key.Unknown)
            m_inputManager.SetKeyDown(key);
    }

    private void Window_MouseMove(MouseMoveEventArgs args)
    {
        m_inputManager.SetMousePosition(((int)(args.Position.X * m_clientScaling.X), (int)(args.Position.Y * m_clientScaling.Y)));
        if (!m_inputManagement.ShouldHandleMouseMovement())
            return;

        Vec2F movement = (-args.Delta.X, -args.Delta.Y);
        m_inputManager.AddMouseMovement(movement.Int);
    }

    private void Window_MouseUp(MouseButtonEventArgs args)
    {
        Key key = OpenTKInputAdapter.ToMouseKey(args.Button);
        if (key != Key.Unknown)
            m_inputManager.SetKeyUp(key);
    }

    private void Window_MouseWheel(MouseWheelEventArgs args)
    {
        m_inputManager.AddMouseScroll(args.OffsetY);
    }

    private void Window_TextInput(TextInputEventArgs args)
    {
        m_textInput.ConvertFromUtf32(args.Unicode);
        m_inputManager.AddTypedCharacters(m_textInput.AsSpan());
    }

    public void HandleRawMouseMovement(int x, int y)
    {
        m_inputManager.AddMouseMovement((x, y));
    }

    private void OnMaxFpsChanged(object? sender, int maxFps)
    {
        SetSyncMode(maxFps, m_config.Render.VSync.Value);
    }

    private void OnVSyncChanged(object? sender, RenderVsyncMode mode)
    {
        SetSyncMode(m_config.Render.MaxFPS, mode);
    }

    private void OnGyroSmoothEnableChanged(object? sender, bool e)
    {
        JoystickAdapter.SmoothingEnabled = e;
    }

    private void OnGyroSmoothFactorChanged(object? sender, double e)
    {
        JoystickAdapter.SmoothingThreshold = (float)e;
    }

    private static bool SupportsHardwareAdaptiveVsync() =>
        GLFW.ExtensionSupported("WGL_EXT_swap_control_tear") ||
        GLFW.ExtensionSupported("GLX_EXT_swap_control_tear");

    private static bool ShouldUseAdaptiveVsyncForNvidiaWindows() =>
        OperatingSystem.IsWindows() &&
        !string.IsNullOrEmpty(GLInfo.Vendor) &&
        GLInfo.Vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
        GLFW.ExtensionSupported("WGL_EXT_swap_control_tear");

    private static int GetDefaultVsyncMaxFps(int refreshRate, int effectiveSwapInterval)
    {
        if (effectiveSwapInterval != -1 || refreshRate < 90)
            return refreshRate;

        // Keep high-refresh adaptive VSync slightly below the scanout ceiling (~3.3%, e.g. 232 on 240 Hz,
        // 139 on 144 Hz, 116 on 120 Hz) so the driver swapchain flip queue stays drained instead of hitting
        // periodic multi-vblank backpressure stalls on Windows NVIDIA / VRR displays.
        int headroom = Math.Max(3, (int)Math.Round(refreshRate / 30.0));
        return Math.Max(60, refreshRate - headroom);
    }

    private void SetSyncMode(int maxFps, RenderVsyncMode vsync)
    {
        if (IsWindowsDxgiPresentationActive)
        {
            // Presentation and VSync are driven directly by DXGI Flip-Model (IDXGISwapChain3::Present),
            // so keep WGL swap interval at 0 on the unused WGL backbuffer.
            VSync = VSyncMode.Off;
            GLFW.SwapInterval(0);
            EffectiveSwapInterval = vsync switch
            {
                RenderVsyncMode.Off => 0,
                RenderVsyncMode.Adaptive => -1,
                _ => 1
            };
        }
        else
        {
            switch (vsync)
            {
                case RenderVsyncMode.Off:
                    VSync = VSyncMode.Off;
                    GLFW.SwapInterval(0);
                    EffectiveSwapInterval = 0;
                    break;
                case RenderVsyncMode.On:
                    if (ShouldUseAdaptiveVsyncForNvidiaWindows())
                    {
                        VSync = VSyncMode.Off;
                        GLFW.SwapInterval(-1);
                        EffectiveSwapInterval = -1;
                        if (!m_loggedAdaptiveVsyncFallback)
                        {
                            m_loggedAdaptiveVsyncFallback = true;
                            Log.Info("Using hardware adaptive swap control (GLFW.SwapInterval(-1) via WGL_EXT_swap_control_tear) for VSync on Windows NVIDIA.");
                        }
                    }
                    else
                    {
                        VSync = VSyncMode.On;
                        EffectiveSwapInterval = 1;
                    }
                    break;
                case RenderVsyncMode.Adaptive:
                    if (SupportsHardwareAdaptiveVsync())
                    {
                        VSync = VSyncMode.Off;
                        GLFW.SwapInterval(-1);
                        EffectiveSwapInterval = -1;
                    }
                    else
                    {
                        VSync = VSyncMode.Adaptive;
                        EffectiveSwapInterval = 1;
                    }
                    break;
                default:
                    break;
            }
        }


        UpdateFrequency = 0;

        _ = GetMonitors(out MonitorData? current);
        m_currentRefreshRate = current?.RefreshRate ?? 0;

        if (maxFps == 0)
        {
            MaxFps = m_currentRefreshRate > 0 && vsync != RenderVsyncMode.Off
                ? GetDefaultVsyncMaxFps(m_currentRefreshRate, EffectiveSwapInterval)
                : 0;
            return;
        }

        MaxFps = maxFps;
    }

    private void PerformDispose()
    {
        if (m_disposed || m_config == null)
            return;

        KeyDown -= Window_KeyDown;
        KeyUp -= Window_KeyUp;
        MouseDown -= Window_MouseDown;
        MouseMove -= Window_MouseMove;
        MouseUp -= Window_MouseUp;
        MouseWheel -= Window_MouseWheel;
        TextInput -= Window_TextInput;

        m_config.Render.MaxFPS.OnChanged -= OnMaxFpsChanged;
        m_config.Render.VSync.OnChanged -= OnVSyncChanged;

        m_config.Controller.GyroSmoothingEnabled.OnChanged -= OnGyroSmoothEnableChanged;
        m_config.Controller.GyroSmoothingThreshold.OnChanged -= OnGyroSmoothFactorChanged;

        Renderer.Dispose();
        m_presentationSurface?.Dispose();
        m_presentationSurface = null;
        JoystickAdapter.Dispose();

        m_disposed = true;
    }

    public new void Dispose()
    {
        GC.SuppressFinalize(this);
        // Release OpenGL + WGL_NV_DX_interop2 + DXGI resources while the WGL context is still current.
        PerformDispose();
        base.Dispose();
    }
}
