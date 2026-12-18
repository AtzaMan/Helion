using System;
using System.Collections.Generic;

namespace Helion.Resources.Definitions.MapInfo;

public class GameInfoDef
{
    public IList<string> CreditPages { get; set; } = Array.Empty<string>();
    public IList<string> QuitMessages { get; set; } = Array.Empty<string>();
    public IList<string> FinalePages { get; set; } = Array.Empty<string>();
    public IList<string> InfoPages { get; set; } = Array.Empty<string>();
    public Dictionary<int, List<string>> WeaponSlots { get; set; } = new Dictionary<int, List<string>>();
    public string TitleMusic { get; set; } = string.Empty;
    public string FinaleMusic { get; set; } = string.Empty;
    public string FinaleFlat { get; set; } = string.Empty;
    public string QuitSound { get; set; } = string.Empty;
    public string BorderFlat { get; set; } = string.Empty;
    public string IntermissionMusic { get; set; } = string.Empty;
    public int TitleTime { get; set; } = 5;
    public int PageTime { get; set; } = 5;
    public bool DrawReadThis { get; set; }
    public int DefKickBack { get; set; } = 100;
    public string SkyFlatName { get; set; } = "F_SKY1";
    public string TitlePage { get; set; } = "TITLEPIC";
    public string ChatSound { get; set; } = "misc/chat";
    public bool IntermissionCounter { get; set; } = true;
    public int AdvisoryTime { get; set; }
    public int TelefogHeight { get; set; }
    public List<string> EventHandlers { get; set; } = [];
    public string StatusBarClass { get; set; } = string.Empty;
    public List<string> PlayerClasses { get; set; } = [];
    public string MenuFontColorTitle { get; set; } = string.Empty;
    public string MenuFontColorLabel { get; set; } = string.Empty;
    public string MenuFontColorValue { get; set; } = string.Empty;
    public string MenuFontColorAction { get; set; } = string.Empty;
    public string MenuFontColorHeader { get; set; } = string.Empty;
    public string MenuFontColorHighlight { get; set; } = string.Empty;
    public string MenuFontColorSelection { get; set; } = string.Empty;
    public string DimColor { get; set; } = string.Empty;
    public double? DimAmount { get; set; }
    public bool ForceKillScripts { get; set; }
    public List<string> PrecacheClasses { get; set; } = [];
    public string StatScreenSingle { get; set; } = string.Empty;
    public bool NoRandomPlayerClass { get; set; }
    public string MessageBoxClass { get; set; } = string.Empty;
    public string MenuDelegateClass { get; set; } = string.Empty;
    public double NormForwardMoveWalk { get; set; } = 0x19;
    public double NormForwardMoveRun { get; set; } = 0x32;
    public double NormSideMoveWalk { get; set; } = 0x18;
    public double NormSideMoveRun { get; set; } = 0x28;
    public string DefaultBloodColor { get; set; } = string.Empty;
    public string DefaultBloodParticleColor { get; set; } = string.Empty;
}
