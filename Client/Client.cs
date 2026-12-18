using Helion.Audio;
using Helion.Audio.Impl;
using Helion.Audio.Sounds;
using Helion.Client.Discord;
using Helion.Client.Input;
using Helion.Client.Music;
using Helion.Graphics;
using Helion.Layer;
using Helion.Layer.IwadSelection;
using Helion.Layer.Worlds;
using Helion.Models;
using Helion.Render.OpenGL.Context;
using Helion.Render.OpenGL.Renderers.Legacy.World.Shader;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Locator;
using Helion.Resources.Definitions.MapInfo;
using Helion.Util;
using Helion.Util.CommandLine;
using Helion.Util.Configs;
using Helion.Util.Configs.Components;
using Helion.Util.Configs.Impl;
using Helion.Util.Consoles;
using Helion.Util.Consoles.Commands;
using Helion.Util.Extensions;
using Helion.Util.Loggers;
using Helion.Util.Profiling;
using Helion.Util.RandomGenerators;
using Helion.Util.Timing;
using Helion.World;
using Helion.World.Entities.Players;
using Helion.World.Save;
using NLog;
using OpenTK.Audio.OpenAL;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using static Helion.Util.Assertion.Assert;

namespace Helion.Client;

public partial class Client : IDisposable, IInputManagement
{
    private sealed record class OnLoadMapComplete(Action<object?> OnComplete, object? CompleteParam);
    private sealed record class LoadMapResult(WorldLayer? WorldLayer, WorldModel? WorldModel, LevelChangeEvent? EventContext, IList<Player> Players, IRandom Random, int StartRandomIndex, Exception? Exception = null);
    private sealed record class QueueLoadMapParams(MapInfoDef MapInfoDef, WorldModel? WorldModel, IWorld? PreviousWorld, LevelChangeEvent EventContext, bool Transition);

    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private static readonly AppInfo AppInfo = new();

    private readonly ArchiveCollection m_archiveCollection;
    private readonly IAudioSystem m_audioSystem;
    private readonly CommandLineArgs m_commandLineArgs;
    private readonly PathsManager m_pathsManager;
    private readonly IConfig m_config;
    private readonly HelionConsole m_console;
    private readonly GameLayerManager m_layerManager;
    private readonly SoundManager m_soundManager;
    private readonly SaveGameManager m_saveGameManager;
    private readonly Window m_window;
    private readonly FpsTracker m_fpsTracker = new();
    private readonly ConsoleCommands m_consoleCommands = new();
    private readonly ZDoomHudScaleController m_zdoomHudScale = new();
    private readonly Profiler m_profiler = new();
    private readonly Ticker m_ticker = new(Constants.TicksPerSecond);
    private readonly SaveGameScreenshotGenerator m_screenshotGenerator;
    private readonly DiscordHandler m_discord = new();
    private readonly Stopwatch m_stopwatch = Stopwatch.StartNew();
    private readonly FrameLimiter m_frameLimiter = new();
    private readonly IClipboard m_clipboard;
    private readonly AppState<EnvironmentAppState> m_envAppState;
    private readonly AppState<InstallAppState> m_installAppState;
    private bool m_disposed;
    private bool m_takeScreenshot;
    private bool m_loadComplete;
    private bool m_filesLoaded;
    private bool m_invalidateRng;
    private bool m_recreateRenderer;
    private bool m_updateEmulateInvul;
    private bool m_renderStateDelay;
    private bool m_playtestBotEnabled;
    private string? m_botAssistDir;
    private Helion.World.Impl.SinglePlayer.PlaytestBot? m_pausedPlaytestBot;
    private uint m_minTimerResolution = 1;
    private nint m_mmcssHandle;
    private long m_lastFrameEndTicks;
    private int m_lastGc0;
    private int m_lastGc1;
    private int m_lastGc2;
    private long m_lastTotalAllocatedBytes;
    private double m_lastFrameDrawMs;
    private double m_lastFrameSwapMs;
    private double m_lastFrameLimitMs;
    private OnLoadMapComplete? m_onLoadMapComplete;
    private LoadMapResult? m_loadMapResult;
    private QueueLoadMapParams? m_queueMapLoad;
    private int m_lastLogicGameTick = -1;
    private bool m_updateDisplayTimer;

    record struct VersionTest(int Major, int Minor);
    private static readonly VersionTest[] Versions =
    [
        new VersionTest(4, 5),
        new VersionTest(4, 4),
        new VersionTest(3, 3)
    ];

    private Client(CommandLineArgs commandLineArgs, PathsManager pathsManager, IConfig config, HelionConsole console, IAudioSystem audioSystem,
        ArchiveCollection archiveCollection, AppState<EnvironmentAppState> envAppState, AppState<InstallAppState> installAppState)
    {
        m_commandLineArgs = commandLineArgs;
        m_pathsManager = pathsManager;
        m_config = config;
        m_envAppState = envAppState;
        m_installAppState = installAppState;
        m_console = console;
        m_audioSystem = audioSystem;
        m_archiveCollection = archiveCollection;

        InitTimer();
        InitGpuPreference();

        m_saveGameManager = new SaveGameManager(config, m_pathsManager, m_archiveCollection, commandLineArgs.SaveDir);
        m_soundManager = new SoundManager(audioSystem, archiveCollection);

        m_config.Window.LaptopGpu.Set(LaptopGpuSettings.GetGpuMode(AppInfo, out _));
        m_config.Window.LaptopGpu.OnChanged += LaptopGpu_OnChanged;

        m_config.Game.Rng.OnChanged += Rng_OnChanged;
        m_config.Render.PixelGapCorrection.OnChanged += PixelGapCorrection_OnChanged;
        m_config.Render.EmulateInvulnerabilityColorMap.OnChanged += EmulateInvulnerabilityColorMap_OnChanged;
        m_config.Hud.Scale.OnChanged += Scale_OnChanged;

        GLFWProvider.EnsureInitialized();
        GLFWProvider.SetErrorCallback(GLFWErrorCallback);

        if (commandLineArgs.GlVersion.HasValue)
        {
            GlVersion.Major = commandLineArgs.GlVersion.Value / 10;
            GlVersion.Minor = commandLineArgs.GlVersion.Value - GlVersion.Major * 10;
        }
        else
        {
            SetOpenGLVersion(config);
        }

        GLFW.WindowHint(WindowHintString.WaylandAppID, "Helion");
        m_window = new Window(AppInfo.ApplicationName, config, archiveCollection, m_fpsTracker, m_profiler, this, GlVersion.Major, GlVersion.Minor, GlVersion.Flags, 
            () => CheckOpenGLSupport(!commandLineArgs.GlVersion.HasValue));
        m_screenshotGenerator = new(m_window.Renderer);
        m_soundManager.SoundCreated += m_window.JoystickAdapter.RumbleForSoundCreated;
        SetIcon(m_window);

        m_clipboard = new GlfwClipboard(m_window);

        m_layerManager = new GameLayerManager(config, m_window, console, m_consoleCommands, archiveCollection,
            m_pathsManager, m_soundManager, m_saveGameManager, m_profiler, m_screenshotGenerator, m_clipboard);

        m_layerManager.GameLayerAdded += GameLayerManager_GameLayerAdded;
        m_saveGameManager.GameSaved += SaveGameManager_GameSaved;

        m_consoleCommands.RegisterMethodsOrThrow(this);
        m_console.OnConsoleCommandEvent += Console_OnCommand;
        EnsureDefaultAltAttackBinding();
        m_archiveCollection.Definitions.KeyConf.ApplyDefaultBinds(m_config.Keys, IsKeyConfCommandActive);
        m_window.RenderFrame += Window_MainLoop;
        m_window.FramebufferResize += Window_FramebufferResize;

        SetMouseRawInput();
        RegisterConfigChanges();
        UpdateVolume();
        m_ticker.Start();

        m_profiler.TimeThresholdTriggered += Profiler_TimeThresholdTriggered;
        m_config.Window.ColorMode.OnChanged += ColorMode_OnChanged;
        m_config.Render.VanillaRender.OnChanged += VanillaRender_OnChanged;
    }

    private void EnsureDefaultAltAttackBinding()
    {
        var mapping = m_config.Keys.GetKeyMapping();
        bool hasAltAttack = false;
        bool hasMouseRight = false;
        for (int i = 0; i < mapping.Count; i++)
        {
            if (mapping[i].Command.Equals(Constants.Input.AltAttack, StringComparison.OrdinalIgnoreCase))
                hasAltAttack = true;
            if (mapping[i].Key == Helion.Window.Input.Key.MouseRight)
                hasMouseRight = true;
        }

        if (!hasAltAttack && !hasMouseRight)
            m_config.Keys.Add(Helion.Window.Input.Key.MouseRight, Constants.Input.AltAttack);
    }

    private bool IsKeyConfCommandActive(string segment)
    {
        int space = segment.IndexOf(' ');
        string verb = space >= 0 ? segment[..space] : segment;
        if (string.IsNullOrEmpty(verb))
            return false;

        // event / netevent only apply when the active mod defines ZScript EventHandlers.
        if (verb.Equals("netevent", StringComparison.OrdinalIgnoreCase) ||
            verb.Equals("event", StringComparison.OrdinalIgnoreCase))
            return m_archiveCollection.HasZScriptEventHandlers();

        if (m_archiveCollection.IsModCommandActive(segment))
            return true;

        if (m_consoleCommands.TryGet(verb, out _))
            return true;

        if (m_config.TryGetComponent(verb, out _))
            return true;

        return false;
    }

    private void VanillaRender_OnChanged(object? sender, bool e) =>
        RecreateRenderer();

    private void ColorMode_OnChanged(object? sender, RenderColorMode e) =>
        RecreateRenderer();

    private void RecreateRenderer()
    {
        AddLoadingLayer("Reloading...");
        m_recreateRenderer = true;
        m_renderStateDelay = true;
    }

    private void EmulateInvulnerabilityColorMap_OnChanged(object? sender, bool value)
    {
        ShaderVars.EmulateInvulnerabilityColorMap = value;
        AddLoadingLayer("Reloading...");
        m_updateEmulateInvul = true;
        m_renderStateDelay = true;
    }

    private void Window_FramebufferResize(FramebufferResizeEventArgs args)
    {
        CalculateHudScale();
    }

    private void Profiler_TimeThresholdTriggered(object? sender, ProfileTriggerTimeArgs e)
    {
        Log.Info("Time Trigger: " + FormatProfilerPath(e.Path));
        Log.Info("----------");
        foreach (var path in e.Path.Parent.Profilers)
        {
            if (path == e.Path)
                continue;
            Log.Info(FormatProfilerPath(path));
        }
    }

    private string FormatProfilerPath(ProfilerPath path)
    {
        return $"{path.Name} ms={path.Stopwatch.FrameMilliseconds} {m_stopwatch.Elapsed}";
    }

    private void InitTimer()
    {
        if (OperatingSystem.IsWindows())
        {
            if (WinNative.TimeGetDevCaps(out var timeCaps))
                m_minTimerResolution = timeCaps.wPeriodMin;

            if (!WinNative.TimeBeginPeriod(m_minTimerResolution))
                HelionLog.Error("TimeBeginPeriod error");

            m_mmcssHandle = WinNative.EnableGamesMultimediaClass();
            if (m_mmcssHandle == 0)
            {
                try
                {
                    System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.AboveNormal;
                }
                catch
                {
                }
            }
        }
    }

    private void InitGpuPreference()
    {
        var state = m_envAppState.Data;
        if (!OperatingSystem.IsWindows() || !state.ShouldSetGpuPreference || state.InstallPaths.Contains(AppInfo.ApplicationExeFullPath))
            return;

        state.InstallPaths.Add(AppInfo.ApplicationExeFullPath);

        if (m_commandLineArgs.Restarted)
        {
            Log.Info("Restart flag set");
            return;
        }

        var result = LaptopGpuSettings.InitGpuModeIfNotExists(AppInfo, LaptopGpuMode.HighPerformance, out var error);

        // Verify the key was actually written. This can fail when it's not a laptop or user doesn't have permission.
        LaptopGpuSettings.GetGpuMode(AppInfo, out var keyExists);
        if (!keyExists)
        {
            // Flag to not retry since writing the key did not succeed.
            state.ShouldSetGpuPreference = false;
            return;
        }

        if (result == InitGpuResult.SuccessDidNotExist)
        {
            ExecuteRestart();
            return;
        }

        if (result == InitGpuResult.Error)
            Log.Error("LaptopGpuSettings Init Error: {error}", error);
    }

    private void LaptopGpu_OnChanged(object? sender, LaptopGpuMode mode)
    {
        LaptopGpuSettings.SetGpuMode(AppInfo, mode);
    }

    private void Scale_OnChanged(object? sender, double e)
    {
        // Changing hud.scale isn't prevented in the console. Autoscale needs to be turned off.
        // Otherwise it will be reset on restart because hud.autoscale is on.
        if (m_configValueFromConsole == m_config.Hud.Scale)
        {
            m_zdoomHudScale.ResetReference(m_config.Hud);
            if (m_config.Hud.AutoScale.Value)
                m_config.Hud.AutoScale.Set(false);
        }
    }

    private static void GLFWErrorCallback(ErrorCode error, string description)
    {
        // Don't log version error since higher versions are tested for lower version support
        if (error != ErrorCode.VersionUnavailable)
            Log.Error($"GLFW error: {error}: {description}");
    }

    private void PixelGapCorrection_OnChanged(object? sender, bool e)
    {
        m_lastLoadedMap = null;
        m_lastMapName = string.Empty;
    }

    private void Rng_OnChanged(object? sender, RngMethod e) =>  m_invalidateRng = true;

    private static void SetOpenGLVersion(IConfig config)
    {
        // MacOS is opposite from Windows/Linux. Request 3.3 with ForwardCompatible and MacOS will return the highest available (The M series appears to return 4.1).
        // Running the tests below appears to generate a hard crash so just force it here.
        if (OperatingSystem.IsMacOS())
        {
            Log.Info("MacOS: Requesting OpenGL 3.3 with ForwardCompatible");
            GlVersion.Major = 3;
            GlVersion.Minor = 3;
            GlVersion.Flags = GLContextFlags.ForwardCompatible;
            return;
        }

        // Helion supports a minimum of 3.3 but will use features from newer versions / extensions if supported.
        // Checks for 4.5 / ClipControl extension for reverse-z projection.
        // Checks for 4.4 to use MapPersistentBit. Specifically required for AMD Vega cards as they do not do this automatically.
        // AMD used to map persistent automatically, NVIDIA apparently always does.
        foreach (var version in Versions)
        {
            var settings = Window.MakeNativeWindowSettings(config, string.Empty, version.Major, version.Minor, GLContextFlags.Default);
            if (GlVersionTest.Test(settings))
            {
                GlVersion.Major = version.Major;
                GlVersion.Minor = version.Minor;
                return;
            }
        }

        var minVersion = Versions[^1];
        GlVersion.Major = minVersion.Major;
        GlVersion.Minor = minVersion.Minor;
    }

    private void CheckOpenGLSupport(bool checkExtensions)
    {
        GLInfo.DebugLabel = m_config.Developer.DebugLabel;
        GLInfo.ClipControlSupported = GlVersion.IsVersionSupported(4, 5) || (checkExtensions && GLExtensions.Supports("GL_ARB_clip_control"));
        GLInfo.MapPersistentBitSupported = GlVersion.IsVersionSupported(4, 4) || (checkExtensions && GLExtensions.Supports("GL_ARB_buffer_storage"));
        GLInfo.MemoryBarrierSupported = GlVersion.IsVersionSupported(4, 2) || (checkExtensions && GLExtensions.Supports("GL_ARB_shader_image_load_store"));
    }

    private static void SetIcon(Window window)
    {
        try
        {
            int size = (int)Math.Sqrt(HelionIcon.Pixels.Length / 4);
            var image = new OpenTK.Windowing.Common.Input.Image(size, size, HelionIcon.Pixels);
            window.Icon = new([image]);
        }
        catch { }
    }

    private unsafe void SetMouseRawInput()
    {
        if (GLFW.RawMouseMotionSupported())
            GLFW.SetInputMode(m_window.WindowPtr, RawMouseMotionAttribute.RawMouseMotion, true);
    }

    private void GameLayerManager_GameLayerAdded(object? sender, IGameLayer e)
    {
        if (e is WorldLayer)
            m_ticker.Restart();
    }

    ~Client()
    {
        FailedToDispose(this);
        PerformDispose();

    }

    [Conditional("DEBUG")]
    private void CheckForErrorsIfDebug()
    {
        m_audioSystem.ThrowIfErrorCheckFails();
    }

    private void RunLogic()
    {
        m_profiler.Logic.Start();
        var tickerInfo = m_ticker.GetTickerInfo();
        m_layerManager.RunLogic(tickerInfo);
        if (tickerInfo.Ticks > 0)
            TickPendingCommandSequences(tickerInfo.Ticks);
        m_updateDisplayTimer = ShouldUpdateLogicTimer();
        m_profiler.Logic.Stop(m_updateDisplayTimer);
    }

    // Only update the display timer if the game tick has changed while the world is running.
    // Entity tick timers are update on game ticks so this makes the logic total and global total make more sense since they would be out of sync on frames not during a game tick.
    private bool ShouldUpdateLogicTimer()
    {
        if (m_layerManager.WorldLayer == null)
            return true;

        if (m_lastLogicGameTick != m_layerManager.WorldLayer.World.GameTicker)
        {
            m_lastLogicGameTick = m_layerManager.WorldLayer.World.GameTicker;
            return true;
        }

        return false;
    }

    private void PerformRender()
    {
        m_layerManager.Render(m_window.Renderer);
        m_window.Renderer.PerformThrowableErrorChecks();
    }

    private void HandleScreenshot()
    {
        if (!m_takeScreenshot)
            return;

        string filename = $"helion_{DateTime.Now:yyyyMMdd_HH.mm.ss.FFFF}.png";
        string dir = Path.Combine(m_pathsManager.UserDataFolder, "Screenshots");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, filename);
        HelionLog.Info($"Saving screenshot to {filename}");

        m_takeScreenshot = false;
        var image = m_window.Renderer.GetMainFramebufferData();
        Task.Run(() => image.SavePng(path));
    }

    private void Render()
    {
        CheckStateChanges();

        m_profiler.Render.Total.Start();

        m_window.PreparePresentFrame();

        long tDraw0 = Stopwatch.GetTimestamp();
        PerformRender();
        HandleScreenshot();
        long tDraw1 = Stopwatch.GetTimestamp();

        m_profiler.Render.SwapBuffers.Start();
        m_window.PresentFrame(m_lastFrameDrawMs + m_lastFrameSwapMs);
        m_profiler.Render.SwapBuffers.Stop();
        long tSwap1 = Stopwatch.GetTimestamp();

        m_profiler.Render.FlushPipeline.Start();
        if (m_config.Render.ForcePipelineFlush)
            Helion.Render.Renderer.FlushPipeline();
        m_profiler.Render.FlushPipeline.Stop();

        m_fpsTracker.FinishFrame();

        m_profiler.Render.Total.Stop();

        long tLimit0 = Stopwatch.GetTimestamp();
        m_frameLimiter.Limit(m_window.MaxFps);
        long tLimit1 = Stopwatch.GetTimestamp();

        double invFreqMs = 1000.0 / Stopwatch.Frequency;
        m_lastFrameDrawMs = (tDraw1 - tDraw0) * invFreqMs;
        m_lastFrameSwapMs = (tSwap1 - tDraw1) * invFreqMs;
        m_lastFrameLimitMs = (tLimit1 - tLimit0) * invFreqMs;
    }

    private void CheckStateChanges()
    {
        if (m_recreateRenderer && !m_renderStateDelay)
        {
            if (m_config.Window.ColorMode.Value == RenderColorMode.Palette)
                m_archiveCollection.ImageRetriever.UpdateToPaletteColor();
            m_archiveCollection.TextureManager.ClearRenderStore();
            m_window.RecreateRenderer(m_layerManager.WorldLayer?.World);
            LoadRendererFiles();
            m_layerManager.Remove(m_layerManager.LoadingLayer);
            m_recreateRenderer = false;
        }

        if (m_updateEmulateInvul && !m_renderStateDelay)
        {
            m_window.Renderer.UploadColorMap();
            m_window.Renderer.RecreateRenderPrograms();
            m_layerManager.Remove(m_layerManager.LoadingLayer);
            m_updateEmulateInvul = false;
        }

        m_renderStateDelay = false;
    }

    private void Window_MainLoop(FrameEventArgs frameEventArgs)
    {
        long tStart = Stopwatch.GetTimestamp();
        double invFreqMs = 1000.0 / Stopwatch.Frequency;
        double betweenMs = m_lastFrameEndTicks != 0 ? (tStart - m_lastFrameEndTicks) * invFreqMs : 0;

        m_window.JoystickAdapter.Poll();
        long tJoy = Stopwatch.GetTimestamp();

        m_profiler.ResetTimers();
        m_profiler.Global.Start();

        CheckLoadFilesComplete();
        CheckMapLoad();
        CheckLoadMapComplete();
        CheckForErrorsIfDebug();

        long tLogic0 = Stopwatch.GetTimestamp();
        RunLogic();
        long tLogic1 = Stopwatch.GetTimestamp();

        Render();

        long tSound0 = Stopwatch.GetTimestamp();
        m_soundManager.Update();
        long tEnd = Stopwatch.GetTimestamp();

        m_profiler.Global.Stop(m_updateDisplayTimer);
        m_profiler.MarkFrameFinished();

        double thresholdMs = m_config.Developer.ProfilerTimeTrigger.Value;
        if (thresholdMs > 0)
        {
            double totalFrameMs = m_lastFrameEndTicks != 0 ? (tEnd - m_lastFrameEndTicks) * invFreqMs : (tEnd - tStart) * invFreqMs;
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long alloc = GC.GetTotalAllocatedBytes(precise: false);
            if (totalFrameMs >= thresholdMs && m_layerManager.WorldLayer != null && m_lastFrameEndTicks != 0)
            {
                double joyMs = (tJoy - tStart) * invFreqMs;
                double logicMs = (tLogic1 - tLogic0) * invFreqMs;
                double soundMs = (tEnd - tSound0) * invFreqMs;
                Log.Info(
                    FormattableString.Invariant(
                        $"Frame Spike dt={totalFrameMs:F1}ms | between={betweenMs:F1} joy={joyMs:F1} logic={logicMs:F1} draw={m_lastFrameDrawMs:F1} swap={m_lastFrameSwapMs:F1} limit={m_lastFrameLimitMs:F1} sound={soundMs:F1} | GC=(+{g0 - m_lastGc0}/+{g1 - m_lastGc1}/+{g2 - m_lastGc2}) alloc={(alloc - m_lastTotalAllocatedBytes) / 1024.0:F0}KB | vsync={m_config.Render.VSync.Value}(iv={m_window.EffectiveSwapInterval}) maxfps={m_window.MaxFps}"));
            }
            m_lastGc0 = g0;
            m_lastGc1 = g1;
            m_lastGc2 = g2;
            m_lastTotalAllocatedBytes = alloc;
        }

        m_lastFrameEndTicks = tEnd;
    }

    private void CheckLoadFilesComplete()
    {
        if (!m_filesLoaded)
            return;

        m_filesLoaded = false;
        m_archiveCollection.Definitions.KeyConf.ApplyDefaultBinds(m_config.Keys, IsKeyConfCommandActive);
        m_saveGameManager.LoadCurrentSaveFiles();
        LoadRendererFiles();
    }

    private void LoadRendererFiles()
    {
        m_window.Renderer.UploadColorMap();
        // preload menu background to prevent hitch when opening options for first time
        m_window.Renderer.Textures.TryGet(Constants.DefaultBackgroundImage, out _);
        m_window.Renderer.StatusBarRenderer.Init();
    }

    private void CheckMapLoad()
    {
        if (m_queueMapLoad == null)
            return;

        ClearPendingCommandSequences();
        m_ticker.TimeScale = 1.0;
        GCUtil.SetDefaultLatencyMode();

        var load = m_queueMapLoad;
        m_queueMapLoad = null;
        m_layerManager.LockInput = true;
        m_layerManager.RemoveWithoutAnimation(m_layerManager.ConsoleLayer);
        m_layerManager.RemoveWithoutAnimation(m_layerManager.MenuLayer);
        m_layerManager.RemoveWithoutAnimation(m_layerManager.LoadingLayer);

        UnRegisterWorldEvents();

        if (load.Transition)
        {
            PerformRender();
            PrepareTransition();
        }

        var loadingLayer = AddLoadingLayer($"Loading {load.MapInfoDef.GetDisplayNameWithPrefix(m_archiveCollection.Language)}...",
            m_layerManager.WorldLayer == null ? m_archiveCollection.GameInfo.TitlePage : string.Empty);
        if (m_layerManager.WorldLayer == null && m_archiveCollection.StartupScreen?.StartupImage != null)
        {
            loadingLayer.StartupScreen = m_archiveCollection.StartupScreen;
            loadingLayer.AutoAnimateProgress = true;
        }

        var worldLayer = m_layerManager.WorldLayer;
        if (worldLayer != null)
        {
            worldLayer.Stop();
            m_layerManager.Remove(worldLayer);
            m_archiveCollection.DataCache.FlushReferences();
        }

        _ = LoadMapAsync(load.MapInfoDef, load.WorldModel, load.PreviousWorld, load.EventContext);
    }

    private LoadingLayer AddLoadingLayer(string text, string? image = null)
    {
        var loadingLayer = m_layerManager.LoadingLayer;
        if (loadingLayer == null)
        {
            loadingLayer = new(m_archiveCollection, m_config, string.Empty);
            m_layerManager.Add(loadingLayer);
        }

        loadingLayer.LoadingText = text;

        if (image != null)
            loadingLayer.LoadingImage = image;

        return loadingLayer;
    }

    private void CheckLoadMapComplete()
    {
        if (!m_loadComplete)
            return;

        m_loadComplete = false;
        if (m_loadMapResult == null)
        {
            SetMapLoadFailure();
            return;
        }

        var worldLayer = m_loadMapResult.WorldLayer;
        if (worldLayer == null)
        {
            SetMapLoadFailure();
            return;
        }

        m_console.ForceExpireMessages(true);
        FinalizeWorldLayerLoad(m_loadMapResult);

        // Note: StaticDataApplier happens through this start and needs to happen before UpdateToNewWorld
        worldLayer.World.Start(m_loadMapResult.WorldModel);
        if (!m_globalData.VisitedMaps.Contains(worldLayer.CurrentMap))
            m_globalData.VisitedMaps.Add(worldLayer.CurrentMap);

        m_window.Renderer.UpdateToNewWorld(worldLayer.World);
        m_layerManager.LockInput = false;

        CheckLoadMapDemo(worldLayer, m_loadMapResult.WorldModel);

        // Flag the WorldLayer that it is safe to render now that everything has been loaded
        worldLayer.ShouldRender = true;
        m_layerManager.Remove(m_layerManager.LoadingLayer);

        string displayName = worldLayer.World.MapInfo.GetMapNameWithPrefix(m_archiveCollection.Language);
        if (!worldLayer.SameAsPreviousMap)
            HelionLog.Info(displayName);

        m_console.ForceExpireMessages(false);

        Render();

        var changeEvent = m_loadMapResult.EventContext;
        if (changeEvent != null && (changeEvent.ChangeType == LevelChangeType.Next || changeEvent.ChangeType == LevelChangeType.SecretNext))
        {
            Render();
            _ = WriteAutoSave(m_loadMapResult);
        }

        var fromWorldModel = m_loadMapResult.WorldModel != null;
        m_loadMapResult = null;
        m_levelChangeEvent = LevelChangeEvent.Default;
        PlayTransition();
        UpdateVolume();

        m_onLoadMapComplete?.OnComplete(m_onLoadMapComplete.CompleteParam);
        m_onLoadMapComplete = null;

        m_discord.UpdateRichPresence(GetCurrentGameName(), GetCurrentMapName());

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false);
        GCUtil.SetGameplayLatencyMode();

        worldLayer.World.Finalize(fromWorldModel);
    }

    private async Task WriteAutoSave(LoadMapResult result)
    {
        if (result.WorldLayer == null || result.Players.Count == 0 || !m_config.Game.AutoSave)
            return;

        var worldLayer = result.WorldLayer;
        var mapInfoDef = worldLayer.CurrentMap;

        var title = $"{mapInfoDef.GetMapNameWithPrefix(worldLayer.World.ArchiveCollection.Language)}";
        var saveGameEvent = await m_saveGameManager.WriteNewSaveGameAsync(worldLayer.World, title, m_screenshotGenerator, SaveGameType.Auto);
        if (saveGameEvent.Success)
        {
            m_console.AddMessage($"Saved {saveGameEvent.FileName}");
            worldLayer.World.PlaytestBot?.NotifySaveCompleted(saveGameEvent.FileName, worldLayer.World.MapName);
        }

        if (!saveGameEvent.Success)
        {
            string message = string.IsNullOrWhiteSpace(saveGameEvent.ErrorMessage)
                ? $"Failed to save {saveGameEvent.FileName}"
                : $"Failed to save {saveGameEvent.FileName} {saveGameEvent.ErrorMessage}";
            m_console.AddMessage(message);
            if (saveGameEvent.Exception != null)
                Log.Error(saveGameEvent.Exception, "Failed to write autosave {FileName}", saveGameEvent.FileName);
        }
    }

    private void SetMapLoadFailure()
    {
        Log.Error("Failed to load map");
        if (m_loadMapResult?.Exception != null)
            Log.Error(m_loadMapResult.Exception);
        m_layerManager.ClearAllExcept();
        ShowConsole();
        m_layerManager.LockInput = false;
    }

    /// <summary>
    /// Runs the client until the client requests the game exit.
    /// </summary>
    public void Run()
    {
        _ = Initialize();
        m_window.Run();
        m_profiler.LogStats();
    }

    private void HandleWinMouseMove(int deltaX, int deltaY)
    {
        if (m_disposed || !ShouldHandleMouseMovement())
            return;

        m_window.HandleRawMouseMovement(-deltaX, -deltaY);
    }

    public bool ShouldHandleMouseMovement()
    {
        bool focus = m_window.IsFocused && m_layerManager.ShouldFocus();
        m_window.SetGrabCursor(focus);
        return focus;
    }

    private void PerformDispose()
    {
        if (m_disposed)
            return;

        m_frameLimiter.Dispose();
        if (OperatingSystem.IsWindows())
        {
            WinNative.DisableGamesMultimediaClass(m_mmcssHandle);
            m_mmcssHandle = 0;
            WinNative.TimeEndPeriod(m_minTimerResolution);
        }

        PackageDemo();

        m_demoPlayer?.Dispose();
        m_discord.Dispose();

        m_window.SetGrabCursor(false);
        m_window.WindowState = WindowState.Minimized;
        m_console.OnConsoleCommandEvent -= Console_OnCommand;
        m_window.RenderFrame -= Window_MainLoop;
        UnregisterConfigChanges();

        m_soundManager.Dispose();
        m_layerManager.Dispose();
        m_window.Dispose();
        m_globalData.Dispose();

        m_disposed = true;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        PerformDispose();
    }

    [Conditional("DEBUG")]
    private static void ForceFinalizersIfDebugMode()
    {
        // Apparently garbage collection only happens if we call it twice,
        // since they are not truly garbage collected until the second pass
        // over the objects.
        //
        // We also do this because we want to have assertion failures occur
        // if we accidentally forget to dispose of anything. At termination
        // of the program, the finalizers might not be called and we'd not
        // know if we failed to Dispose() something. At least in the debug
        // mode we will get assertions that trigger if we force all of the
        // finalizers to run.
        //
        // This should mean that in debug mode, the following invocations
        // of the GC will cause us to be alerted if we ever fail to dispose
        // of anything.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static void LogClientInfo()
    {
        Log.Info("{0} v{1}, Git SHA {2}", AppInfo.ApplicationName, AppInfo.ApplicationVersion, AppInfo.GitSHA);
        Log.Info("Processor: {0} {1}", Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), RuntimeInformation.OSArchitecture);
        Log.Info("Processors: {0}", Environment.ProcessorCount);
        Log.Info("OS: {0} {1} (running {2})", Environment.OSVersion, Environment.Is64BitOperatingSystem ? "x64" : "x86", Environment.Is64BitProcess ? "x64" : "x86");
    }

    private static void LogAnyCommandLineErrors(CommandLineArgs commandLineArgs)
    {
        if (commandLineArgs.Errors.Empty())
            return;

        Log.Error("Bad command line arguments detected:");
        commandLineArgs.Errors.ForEach(Log.Error);
    }

    public static void Main(string[] args)
    {
        var workingDirectory = Directory.GetCurrentDirectory();
        SetToExecutingDirectory();
        CommandLineArgs commandLineArgs = CommandLineArgs.Parse(args);
        PathsManager pathsManager = new(workingDirectory, commandLineArgs.ForcePortableMode);
        HelionLoggers.Initialize(commandLineArgs, pathsManager.UserDataFolder);
        LogAnyCommandLineErrors(commandLineArgs);

#if DEBUG
        Run(commandLineArgs, pathsManager);
#else
        RunRelease(commandLineArgs, pathsManager);
#endif

        ForceFinalizersIfDebugMode();
        LogManager.Shutdown();
    }

    private static void SetToExecutingDirectory()
    {
        var assembly = Assembly.GetEntryAssembly();
        if (assembly == null)
            return;

        string? dir = AppContext.BaseDirectory;
        if (dir == null)
            return;

        Directory.SetCurrentDirectory(dir);
    }

    private static void RunRelease(CommandLineArgs commandLineArgs, PathsManager pathsManager)
    {
        try
        {
            Run(commandLineArgs, pathsManager);
        }
        catch (Exception e)
        {
            HandleFatalException(e);
        }
    }

    private static void HandleFatalException(Exception e)
    {
        Logger errorLogger = LogManager.GetLogger(HelionLoggers.ErrorLoggerName);
        errorLogger.Error(e, "Fatal error occurred");
        var showError = e.ToString();
        if (e.GetType() == typeof(GLFWException))
        {
            var minVersion = Versions[^1];
            showError = $"Helion requires a minimum of OpenGL {minVersion.Major}.{minVersion.Minor}\n\n" + showError;
        }

        ShowFatalError(showError);
    }

    private static void ShowFatalError(string msg)
    {
        Log.Error(msg);
        Environment.Exit(-1);
        // TODO would be nice to have UI component here...
    }

    private static FileConfig ReadConfigFileOrTerminate(string path)
    {
        try
        {
            return new FileConfig(path, true);
        }
        catch (Exception ex)
        {
            ShowFatalError($"Critical error parsing config file.{Environment.NewLine}{ex.Message}");
            Environment.Exit(1);
            throw;
        }
    }

    private static AppState<TAppState> ReadAppState<TAppState, TFactory>(PathsManager pathsManager, TFactory factory)
        where TAppState : IAppState where TFactory : IAppStateFactory
    {
        var appStatePath = factory.Global ? pathsManager.GlobalDataFolder : pathsManager.UserDataFolder;
        return new AppState<TAppState>(factory, Path.Combine(appStatePath, factory.FileName));
    }

    private static void WriteAppState<TAppState>(AppState<TAppState> appState)
        where TAppState : IAppState
    {
        if (!appState.Write(appState.FilePath))
            Log.Error($"Unable to write appstate to {appState.FilePath}");
    }

    private static void Run(CommandLineArgs commandLineArgs, PathsManager pathsManager)
    {
        var configPath = !string.IsNullOrWhiteSpace(commandLineArgs.ConfigFileName)
            ? commandLineArgs.ConfigFileName.Trim()
            : FileConfig.GetDefaultConfigPath(pathsManager.UserDataFolder);
        var appStatePath = Path.Combine(pathsManager.UserDataFolder, "appstate.json");
        var config = ReadConfigFileOrTerminate(configPath);
        var envAppState = ReadAppState<EnvironmentAppState, EnvironmentAppStateFactory>(pathsManager, new EnvironmentAppStateFactory());
        var installAppState = ReadAppState<InstallAppState, InstallAppStateFactory>(pathsManager, new InstallAppStateFactory());

        ArchiveCollection? archiveCollection = null;
        try
        {
            archiveCollection = new(new FilesystemArchiveLocator(pathsManager, config, []), config, ArchiveCollection.StaticDataCache);
            using HelionConsole console = new(archiveCollection.DataCache, config, commandLineArgs);
            LogClientInfo();
            InitOpenAL();

            using IMusicPlayer musicPlayer = commandLineArgs.NoMusic ?
                new MockMusicPlayer() :
                new MusicPlayer(pathsManager, config.Audio, archiveCollection);
            using IAudioSystem audioPlayer = new OpenALAudioSystem(config, archiveCollection, musicPlayer, Log);

            Log.Info($"Read config {configPath}");
            Log.Info($"Read appstate {appStatePath} ShouldSetGpuPreference:{envAppState.Data.ShouldSetGpuPreference}");

            using Client client = new(commandLineArgs, pathsManager, config, console, audioPlayer, archiveCollection, envAppState, installAppState);
            client.Run();
        }
        catch (Exception e)
        {
            HandleFatalException(e);
        }
        finally
        {
            if (!config.Write(configPath))
                Log.Error($"Unable to write config to {configPath}");

            installAppState.Data.LastRunVersion = AppVersion.Current.VersionString;
            WriteAppState(envAppState);
            WriteAppState(installAppState);

            archiveCollection?.DisposeArchives();
            TempFileManager.DeleteAllFiles();
        }
    }

    private void SaveGameManager_GameSaved(object? sender, SaveGameEvent e)
    {
        if (e.Success)
            m_lastWorldModel = e.WorldModel;
    }

    private string? GetCurrentGameName()
    {
        // try gameconf (rare)
        string? title = m_archiveCollection.Definitions.GameConfDefinition.Data?.Title;
        // then gameinfo (uncommon)
        if (string.IsNullOrWhiteSpace(title))
            title = m_archiveCollection.Definitions.GameInfoDefinition.StartupTitle;
        // fall back to WAD title
        if (string.IsNullOrWhiteSpace(title) && m_lastLoadedMap != null)
            title = GetMapWad(m_lastLoadedMap.Name);

        return title;
    }

    private string? GetMapWad(string mapName)
    {
        return m_archiveCollection.FindEntry(mapName)?.Parent.Path.NameWithExtension;
    }

    private string? GetCurrentMapName()
    {
        var map = m_layerManager.WorldLayer?.CurrentMap;
        if (map != null)
            return map.GetDisplayNameWithPrefix(m_archiveCollection.Language);
        return null;
    }

    private static void InitOpenAL()
    {
        // Force OpenTK to load OpenAL-Soft instead of the Apple implementation of OpenAL on MacOS
        if (OperatingSystem.IsMacOS())
        {
            #if !AOT
            // In "published" builds or other contexts where a Runtime ID (RID) was specified, the .dylib will be
            // in the same directory as the executable.  In "any platform" builds, it'll be in runtimes/osx-arm64/native.
            string runtimePath = Path.Combine(AppContext.BaseDirectory, "runtimes/osx-arm64/native/libopenal.dylib");
            string noRuntimePath = Path.Combine(AppContext.BaseDirectory, "libopenal.dylib");

            OpenALLibraryNameContainer.OverridePath = Path.Exists(runtimePath)
                ? runtimePath
                : noRuntimePath;
            #endif
        }
    }
}
