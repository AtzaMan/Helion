using Helion.Audio;
using Helion.Audio.Sounds;
using Helion.Layer.Intermission;
using Helion.Render.Common.Renderers;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Resources.Definitions.Intermission;
using Helion.Resources.Definitions.MapInfo;
using Helion.Util;
using Helion.Util.Configs;
using Helion.Util.Parser;
using Helion.World;
using Helion.World.Stats;
using Helion.ZScript.Runtime;
using Helion.ZScript.UI;
using NLog;
using System;
using System.Text.RegularExpressions;

namespace Helion.Layer.Worlds;

public partial class IntermissionLayer : IGameLayer
{
    private const int StatAddAmount = 2;
    private const int TimeAddAmount = 3;
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public readonly IWorld World;
    public readonly MapInfoDef CurrentMapInfo;
    public readonly MapInfoDef? NextMapInfo;
    public readonly Func<FindMapResult> GetNextMapInfo;
    public readonly Action? OnComplete;
    public int LevelTimeSeconds { get; private set; }
    public int ParTimeSeconds { get; private set; }
    public string IntermissionPic { get; private set; }
    public IntermissionDef? IntermissionDef { get; private set; }
    public IntermissionState IntermissionState { get; private set; } = IntermissionState.Started;
    private readonly GameLayerManager m_gameLayerManager;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly SoundManager m_soundManager;
    private readonly IMusicPlayer m_musicPlayer;
    private readonly LevelStats m_levelPercents = new();
    private readonly int m_totalLevelTime;
    private readonly Action<IHudRenderContext> m_renderVirtualIntermissionAction;
    private IntermissionState m_delayState;
    private int m_tics;
    private int m_delayStateTics;
    private readonly IConfigKeyMapping m_keys;
    private int m_textUpscalingFactor;
    private ZScriptObject? m_customStatusScreen;
    private ZScriptStatusScreenHost? m_customStatusScreenHost;
    private ZScriptMethodInfo? m_customTickerMethod;
    private ZScriptMethodInfo? m_customDrawerMethod;
    private ZScriptMethodInfo? m_customOnEventMethod;
    private ZScriptHudScreenDrawer? m_customScreenDrawer;

    public bool HasCustomStatusScreen => m_customStatusScreen != null;
    public int CustomStatusScreenState => m_customStatusScreen != null && m_customStatusScreen.Class.FindField("CurState") is { } f
        ? m_customStatusScreen.GetScriptField(f).AsInt()
        : -1;

    public event EventHandler? Exited;

    public double KillPercent => m_levelPercents.KillCount;
    public double ItemPercent => m_levelPercents.ItemCount;
    public double SecretPercent => m_levelPercents.SecretCount;
    private bool IsNextMap => IntermissionState == IntermissionState.NextMap;

    public IntermissionLayer(GameLayerManager parent, IWorld world, IConfigKeyMapping keys, SoundManager soundManager,
        IMusicPlayer musicPlayer, MapInfoDef currentMapInfo, Func<FindMapResult> getNextMapInfo, int textUpscalingFactor, Action? onComplete = null)
    {
        m_gameLayerManager = parent;
        World = world;
        CurrentMapInfo = currentMapInfo;
        GetNextMapInfo = getNextMapInfo;
        NextMapInfo = getNextMapInfo().MapInfo;
        OnComplete = onComplete;
        m_archiveCollection = world.ArchiveCollection;
        m_soundManager = soundManager;
        m_musicPlayer = musicPlayer;
        m_totalLevelTime = World.LevelTime / (int)Constants.TicksPerSecond;
        m_renderVirtualIntermissionAction = new(RenderVirtualIntermission);
        m_keys = keys;
        m_textUpscalingFactor = textUpscalingFactor;

        IntermissionPic = string.IsNullOrEmpty(currentMapInfo.ExitPic) ? "INTERPIC" : currentMapInfo.ExitPic;
        CalculatePercentages();
        CheckEpisodeIntermission();

        m_delayStateTics = (int)Constants.TicksPerSecond;
        m_delayState = IntermissionState.TallyingKills;

        TryInitCustomStatusScreen();
        if (m_customStatusScreen == null)
            PlayIntermissionMusic();
    }

    private void TryInitCustomStatusScreen()
    {
        string screenClassName = m_archiveCollection.Definitions.MapInfoDefinition.GameDefinition.StatScreenSingle;
        if (string.IsNullOrWhiteSpace(screenClassName))
            return;

        var rt = World.ZScriptRuntime;
        if (rt == null)
            return;

        var screenCls = rt.Program.FindClass(screenClassName);
        if (screenCls == null || !screenCls.IsDescendantOf("StatusScreen"))
            return;

        var wbStartCls = rt.Program.FindClass("wbstartstruct");
        var wbPlayerCls = rt.Program.FindClass("wbplayerstruct");
        if (wbStartCls == null || wbPlayerCls == null)
            return;

        try
        {
            var host = new ZScriptStatusScreenHost
            {
                PlaySound = snd => m_soundManager.PlayStaticSound(snd),
                StartMusic = PlayIntermissionMusic,
                ChangeMusic = PlayOrStopIntermissionMusic,
                HasNextMap = NextMapInfo != null
            };

            var screenObj = screenCls.CreateInstance(rt.Thinkers.AllocateObjectId(), host);

            var plrsArr = new ZScriptArray(ZScriptType.ForClass(wbPlayerCls));
            for (int i = 0; i < 8; i++)
            {
                var pObj = wbPlayerCls.CreateInstance(0);
                if (i == 0)
                {
                    SetStatusField(pObj, "in", ZScriptValue.FromBool(true));
                    SetStatusField(pObj, "skills", ZScriptValue.FromInt(World.LevelStats.KillCount));
                    SetStatusField(pObj, "sitems", ZScriptValue.FromInt(World.LevelStats.ItemCount));
                    SetStatusField(pObj, "ssecret", ZScriptValue.FromInt(World.LevelStats.SecretCount));
                    SetStatusField(pObj, "stime", ZScriptValue.FromInt(World.LevelTime));
                }
                plrsArr.Push(ZScriptValue.FromRef(pObj));
            }

            var wbsObj = wbStartCls.CreateInstance(0);
            SetStatusField(wbsObj, "pnum", ZScriptValue.Zero);
            SetStatusField(wbsObj, "maxkills", ZScriptValue.FromInt(World.LevelStats.TotalMonsters));
            SetStatusField(wbsObj, "maxitems", ZScriptValue.FromInt(World.LevelStats.TotalItems));
            SetStatusField(wbsObj, "maxsecret", ZScriptValue.FromInt(World.LevelStats.TotalSecrets));
            SetStatusField(wbsObj, "partime", ZScriptValue.FromInt(CurrentMapInfo.ParTime * (int)Constants.TicksPerSecond));
            SetStatusField(wbsObj, "totaltime", ZScriptValue.FromInt(Math.Max(World.GlobalData.TotalTime, World.LevelTime)));
            SetStatusField(wbsObj, "last", ZScriptValue.FromString(CurrentMapInfo.MapName));
            SetStatusField(wbsObj, "next", ZScriptValue.FromString(NextMapInfo?.MapName ?? string.Empty));
            SetStatusField(wbsObj, "plyr", ZScriptValue.FromRef(plrsArr));

            int lname0Idx = !string.IsNullOrEmpty(CurrentMapInfo.TitlePatch) ? rt.ResolveTextureHandle(CurrentMapInfo.TitlePatch) : 0;
            int lname1Idx = NextMapInfo != null && !string.IsNullOrEmpty(NextMapInfo.TitlePatch) ? rt.ResolveTextureHandle(NextMapInfo.TitlePatch) : 0;
            SetStatusField(wbsObj, "LName0", ZScriptValue.FromRef(rt.CreateTextureId(lname0Idx)));
            SetStatusField(wbsObj, "LName1", ZScriptValue.FromRef(rt.CreateTextureId(lname1Idx)));

            var lnameTexts = new ZScriptArray(ZScriptType.String);
            lnameTexts.Push(ZScriptValue.FromString(CurrentMapInfo.GetNiceNameOrLookup(m_archiveCollection.Language)));
            lnameTexts.Push(ZScriptValue.FromString(NextMapInfo?.GetNiceNameOrLookup(m_archiveCollection.Language) ?? string.Empty));
            SetStatusField(screenObj, "lnametexts", ZScriptValue.FromRef(lnameTexts));

            rt.ActiveStatusScreenHost = host;
            var startMethod = screenCls.FindMethod("Start");
            if (startMethod != null)
            {
                Span<ZScriptValue> startArgs = [ZScriptValue.FromRef(wbsObj)];
                rt.Vm.InvokeMethod(startMethod, screenObj, startArgs);
            }

            m_customStatusScreen = screenObj;
            m_customStatusScreenHost = host;
            m_customTickerMethod = screenCls.FindMethod("Ticker");
            m_customDrawerMethod = screenCls.FindMethod("Drawer");
            m_customOnEventMethod = screenCls.FindMethod("OnEvent");
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed initializing custom ZScript StatusScreen '{0}'; falling back to built-in intermission.", screenClassName);
            m_customStatusScreen = null;
            m_customStatusScreenHost = null;
            if (ReferenceEquals(rt.ActiveStatusScreenHost, m_customStatusScreenHost))
                rt.ActiveStatusScreenHost = null;
        }
    }

    private static void SetStatusField(ZScriptObject obj, string fieldName, ZScriptValue value)
    {
        if (obj.Class.FindField(fieldName) is { } f)
            obj.SetScriptField(f, value);
    }

    private void PlayOrStopIntermissionMusic(string musicName)
    {
        if (string.IsNullOrWhiteSpace(musicName))
        {
            m_musicPlayer.Stop();
            return;
        }

        string resolved = m_archiveCollection.Definitions.Language.GetMessage(musicName);
        if (string.IsNullOrEmpty(resolved))
            resolved = musicName;

        Entry? entry = m_archiveCollection.Entries.FindByName(resolved);
        if (entry != null)
            m_musicPlayer.Play(entry);
    }

    private void CalculatePercentages()
    {
        if (World.LevelStats.TotalMonsters != 0)
            m_levelPercents.TotalMonsters = (World.LevelStats.KillCount * 100) / World.LevelStats.TotalMonsters;
        if (World.LevelStats.TotalItems != 0)
            m_levelPercents.TotalItems = (World.LevelStats.ItemCount * 100) / World.LevelStats.TotalItems;
        if (World.LevelStats.TotalSecrets != 0)
            m_levelPercents.TotalSecrets = (World.LevelStats.SecretCount * 100) / World.LevelStats.TotalSecrets;
    }

    private void CheckEpisodeIntermission()
    {
        if (!Regex.IsMatch(CurrentMapInfo.MapName, @"E\dM\d"))
            return;

        string fileName = $"in_epi{CurrentMapInfo.MapName[1]}";
        var entry = m_archiveCollection.Entries.FindByName(fileName);
        if (entry == null)
            return;

        try
        {
            IntermissionDef = IntermissionParser.Parse(entry.ReadDataAsString());
            IntermissionPic = IntermissionDef.Background;

            foreach (var def in IntermissionDef.Animations)
                def.ShouldDraw = def.Type == IntermissionAnimationType.Normal;
        }
        catch (ParserException e)
        {
            Log.Error(e);
        }
    }

    private void PlayIntermissionMusic()
    {
        m_musicPlayer.Stop();

        string musicName = m_archiveCollection.Definitions.MapInfoDefinition.GameDefinition.IntermissionMusic;
        musicName = m_archiveCollection.Definitions.Language.GetMessage(musicName);

        Entry? entry = m_archiveCollection.Entries.FindByName(musicName);
        if (entry == null)
        {
            Log.Error($"Cannot find intermission music: {musicName}");
            return;
        }

        m_musicPlayer.Play(entry);
    }

    public void Dispose()
    {
        if (m_customStatusScreenHost != null && World.ZScriptRuntime != null &&
            ReferenceEquals(World.ZScriptRuntime.ActiveStatusScreenHost, m_customStatusScreenHost))
        {
            World.ZScriptRuntime.ActiveStatusScreenHost = null;
        }
    }
}
