using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using FluentAssertions;
using Helion.Geometry;
using Helion.Geometry.Boxes;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Graphics;
using Helion.Graphics.Fonts;
using Helion.Graphics.Geometry;
using Helion.Layer.Worlds.StatusBar;
using Helion.Render.Common;
using Helion.Render.Common.Enums;
using Helion.Render.Common.Renderers;
using Helion.Render.Common.Textures;
using Helion.Render.OpenGL.Texture;
using Helion.Render.OpenGL.Texture.Fonts;
using Helion.Resources;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.StatusBar;
using Helion.Resources.Definitions.StatusBar.Enums;
using Helion.Resources.Definitions.Zdoom;
using Helion.Resources.Definitions.ZDoom;
using Helion.Resources.IWad;
using Helion.Tests.Unit.GameAction;
using Helion.World.Entities.Inventories;
using Helion.World.StatusBar;
using Helion.ZScript.Runtime;
using Helion.ZScript.UI;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

[Collection("GameActions")]
public class ZDoomHudSystemTests
{
    private sealed class MockTextureHandle(Dimension dim, Vec2I offset) : IRenderableTextureHandle
    {
        public int Index => 0;
        public Box2I Area => ((0, 0), (dim.Width, dim.Height));
        public Box2F UV => ((0, 0), (1, 1));
        public Dimension Dimension => dim;
        public Dimension LogicalDimension => dim;
        public Vec2I Offset => offset;
    }

    private sealed class ArchiveTextureManagerProxy(ArchiveCollection archives, bool synthesizeMissing = false) : IRendererTextureManager
    {
        public Dictionary<string, (Dimension Dim, Vec2I Offset)> Overrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool TryGetImage(string name, [NotNullWhen(true)] out Image? image, ResourceNamespace? specificNamespace = null, int upscalingFactor = 1, BrightmapDefinition? brightmap = null)
        {
            if (specificNamespace is { } ns && ns != ResourceNamespace.Undefined)
            {
                image = archives.ImageRetriever.GetOnly(name, ns);
                if (image != null)
                    return true;
            }

            // Match real GLTextureManager.TryGetImage(name, ResourceNamespace.Undefined) which resolves
            // the most recently loaded archive entry across namespaces (e.g. PWAD Graphics/ over IWAD Global/).
            image = archives.ImageRetriever.Get(name, ResourceNamespace.Undefined);
            return image != null;
        }

        public bool TryGet(string name, [NotNullWhen(true)] out IRenderableTextureHandle? handle, ResourceNamespace? specificNamespace = null, int upscalingFactor = 1, BrightmapDefinition? brightmap = null)
        {
            if (!string.IsNullOrEmpty(name) && Overrides.TryGetValue(name, out var ov))
            {
                handle = new MockTextureHandle(ov.Dim, ov.Offset);
                return true;
            }
            if (TryGetImage(name, out var img, specificNamespace, upscalingFactor, brightmap))
            {
                handle = new MockTextureHandle(img.Dimension, img.Offset);
                return true;
            }
            if (synthesizeMissing && !string.IsNullOrEmpty(name))
            {
                handle = new MockTextureHandle((32, 32), Vec2I.Zero);
                return true;
            }
            handle = null;
            return false;
        }

        public IEnumerable<string> GetNames(ResourceNamespace specificNamespace) => [];
        public IRenderableTextureHandle CreateOrReplaceTexture(string name, ResourceNamespace resourceNamespace, Image image, bool repeatY = true) => new MockTextureHandle(image.Dimension, image.Offset);
        public void RemoveTexture(string name, ResourceNamespace resourceNamespace) { }
        public void RegisterTexture(string name, IRenderableTextureHandle handle, ResourceNamespace resourceNamespace) { }
        public bool CreateTextureArray(Span<Texture> textures, TextureContext textureContext, TextureFlags textureFlags, Dimension dimension, bool addToTextureTracker) => false;
        public void Dispose() { }
    }

    internal sealed class CapturingHudContextProxy(ArchiveCollection archives, int width = 1920, int height = 1080, bool synthesizeMissingTextures = false) : IHudRenderContext
    {
        private readonly ArchiveTextureManagerProxy m_textures = new(archives, synthesizeMissingTextures);
        private Helion.Util.Profiling.Timers.DrawCounts m_drawCounts;
        private readonly Helion.Util.Profiling.Profiler m_profiler = new();

        public List<(string Texture, Vec2F[] Positions, Vec2F[] Uvs, int[] Indices, Color? Color, float Alpha)> TriangleDraws { get; } = [];
        public List<(string Image, HudBox Box, Color? Color, float Alpha)> ImageDraws { get; } = [];
        public List<(string Text, string Font, int FontSize, Vec2I Origin, Color? Color, float Alpha)> TextDraws { get; } = [];
        public List<(Dimension Dim, ResolutionScale? Scale, float? AspectRatio)> VirtualDimensionsPushed { get; } = [];
        public int VirtualPopCount { get; private set; }

        public Dimension Dimension => (width, height);
        public Dimension WindowDimension => (width, height);
        public IRendererTextureManager Textures => m_textures;
        public void SetTextureOverride(string name, Dimension dim, Vec2I offset) => m_textures.Overrides[name] = (dim, offset);
        public ArchiveCollection ArchiveCollection => archives;
        public StatusBarRenderer StatusBarRenderer { get; } = new(archives);
        public ref Helion.Util.Profiling.Timers.DrawCounts GetRenderDrawCounts() => ref m_drawCounts;
        public ref Helion.Util.Profiling.Timers.DrawCounts GetRenderVertexCounts() => ref m_drawCounts;
        public Helion.Util.Profiling.Profiler Profiler => m_profiler;

        public void Clear(Color color, float alpha = 1.0f) { }
        public void Clear(Box2I box, Color color, float alpha = 1.0f) { }
        public void Point(Vec2I point, Color color, Align window = Align.TopLeft, float alpha = 1.0f) { }
        public void Points(Vec2I[] points, Color color, Align window = Align.TopLeft, float alpha = 1.0f) { }
        public void Line(Seg2D seg, Color color, Align window = Align.TopLeft) { }
        public void Lines(Seg2D[] segs, Color color, Align window = Align.TopLeft) { }
        public void DrawBox(HudBox box, Color color, Align window = Align.TopLeft, Align anchor = Align.TopLeft, float alpha = 1.0f) { }
        public void DrawBoxes(HudBox[] boxes, Color color, Align window = Align.TopLeft, Align anchor = Align.TopLeft, float alpha = 1.0f) { }
        public void FillBox(HudBox box, Color color, Align window = Align.TopLeft, Align anchor = Align.TopLeft, float alpha = 1.0f) { }
        public void FillBoxes(HudBox[] boxes, Color color, Align window = Align.TopLeft, Align anchor = Align.TopLeft, float alpha = 1.0f) { }
        public void BorderBox(HudBox box, Color color, int size) { }

        public void Image(string texture, HudBox area, out HudBox drawArea, Align window = Align.TopLeft, Align anchor = Align.TopLeft, Align? both = null, ResourceNamespace resourceNamespace = ResourceNamespace.Undefined, Color? color = null, float scale = 1.0f, float alpha = 1.0f, int colorMapIndex = 0, int upscalingFactor = 1, BrightmapDefinition? brightmap = null, ImageBox2I? crop = null, bool flipX = false)
        {
            drawArea = area;
            ImageDraws.Add((texture, area, color, alpha));
        }

        public void Image(string texture, Vec2I origin, out HudBox drawArea, Align window = Align.TopLeft, Align anchor = Align.TopLeft, Align? both = null, ResourceNamespace resourceNamespace = ResourceNamespace.Undefined, Color? color = null, float scale = 1.0f, float alpha = 1.0f, int colorMapIndex = 0, int upscalingFactor = 1, BrightmapDefinition? brightmap = null, ImageBox2I? crop = null, bool flipX = false)
        {
            drawArea = new HudBox(origin, origin + (16, 16));
            ImageDraws.Add((texture, drawArea, color, alpha));
        }

        public void TexturedTriangles(string texture, Vec2F[] positions, Vec2F[] uvs, int[] indices, ResourceNamespace resourceNamespace = ResourceNamespace.Global, Color? color = null, float alpha = 1.0f)
        {
            TriangleDraws.Add((texture, positions, uvs, indices, color, alpha));
        }

        public void Text(RenderableString str, Vec2I origin, Align window = Align.TopLeft, Align anchor = Align.TopLeft, Align? both = null, float alpha = 1) { }

        public void Text(ReadOnlySpan<char> text, string font, int fontSize, Vec2I origin, out Dimension drawArea, TextAlign textAlign = TextAlign.Left, Align window = Align.TopLeft, Align anchor = Align.TopLeft, Align? both = null, int maxWidth = int.MaxValue, int maxHeight = int.MaxValue, Color? color = null, float scale = 1.0f, float alpha = 1.0f)
        {
            string s = text.ToString();
            drawArea = MeasureText(s, font, fontSize, maxWidth, maxHeight, scale);
            TextDraws.Add((s, font, fontSize, origin, color, alpha));
        }

        public Dimension MeasureText(ReadOnlySpan<char> text, string font, int fontSize, int maxWidth = int.MaxValue, int maxHeight = int.MaxValue, float scale = 1.0f) =>
            new(Math.Max(1, text.Length * Math.Max(4, fontSize / 2)), Math.Max(1, fontSize));

        public int GetFontMaxHeight(string font, int defaultFontSize = 8) => archives.GetFont(font)?.MaxHeight ?? defaultFontSize;
        public void PushVirtualDimension(Dimension dimension, ResolutionScale? scale = null, float? aspectRatio = null)
        {
            VirtualDimensionsPushed.Add((dimension, scale, aspectRatio));
        }
        public void PopVirtualDimension()
        {
            VirtualPopCount++;
        }
        public void PushAlpha(float alpha) { }
        public void PopAlpha() { }
        public void Offset(Vec2I offset, Action action) => action();
        public void AddOffset(Vec2I offset, Action action) => action();
        public void PushOffset(Vec2I offset) { }
        public void AddOffset(Vec2I offset) { }
        public void PopOffset() { }
        public Vec2I GetOffset() => Vec2I.Zero;
        public void DrawPalette(bool set) { }
        public void DrawColorMap(bool set) { }
        public void DrawHud() { }
        public void Dispose() { }
    }

    private static byte[] BuildSyntheticFon2(int charHeight, int charWidth, bool constantWidth, byte shadingType, byte firstChar, byte lastChar)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write((byte)'F'); bw.Write((byte)'O'); bw.Write((byte)'N'); bw.Write((byte)'2');
        bw.Write((ushort)charHeight);
        bw.Write(firstChar);
        bw.Write(lastChar);
        bw.Write((byte)(constantWidth ? 1 : 0));
        bw.Write(shadingType);
        bw.Write((byte)2); // 3 palette entries (0=transparent, 1=black outline, 2=bright red)
        bw.Write((byte)0); // flags

        int numChars = lastChar - firstChar + 1;
        if (constantWidth)
            bw.Write((ushort)charWidth);
        else
            for (int i = 0; i < numChars; i++) bw.Write((ushort)charWidth);

        // Palette: 0=(0,255,255) transparent, 1=(0,0,0) outline, 2=(200,0,0) pure red
        bw.Write((byte)0); bw.Write((byte)255); bw.Write((byte)255);
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        bw.Write((byte)200); bw.Write((byte)0); bw.Write((byte)0);

        // RLE pixels per glyph: 1st pixel outline (1), remaining pixels red (2)
        int totalPx = charWidth * charHeight;
        for (int i = 0; i < numChars; i++)
        {
            bw.Write((sbyte)0); // literal 1 pixel
            bw.Write((byte)1);  // outline
            int rem = totalPx - 1;
            while (rem > 0)
            {
                int run = Math.Min(rem, 127);
                bw.Write((sbyte)(-(run - 1)));
                bw.Write((byte)2);
                rem -= run;
            }
        }
        return ms.ToArray();
    }

    [Fact(DisplayName = "FON2 loader normalizes translatable luminance, preserves FixedWidth, mirrors case, and uses zero Glyph.Offset")]
    public void Fon2LoaderNormalizesLuminanceMirrorsCaseAndPreservesFixedWidth()
    {
        byte[] data = BuildSyntheticFon2(charHeight: 9, charWidth: 7, constantWidth: true, shadingType: 0, firstChar: (byte)' ', lastChar: (byte)'Z');
        var font = ZDoomFontLoader.TryLoadBinaryFont("TESTMONO", data);

        font.Should().NotBeNull();
        font!.MaxHeight.Should().Be(9);
        font.FixedWidth.Should().Be(7);

        // Uppercase exists and has zero screen rendering offset (not atlas coordinates!)
        font.TryGet('A', out var upperA).Should().BeTrue();
        upperA.Offset.Should().Be(Vec2I.Zero);
        upperA.Area.Width.Should().Be(7);
        upperA.Area.Height.Should().Be(9);

        // Lowercase is mirrored cleanly from uppercase for uppercase-only FON2 fonts
        font.TryGet('a', out var lowerA).Should().BeTrue();
        lowerA.UV.Should().Be(upperA.UV);
        lowerA.Offset.Should().Be(Vec2I.Zero);

        // Luminance normalization: palette[1] outline stays black (0,0,0), palette[2] red becomes white-tintable (255,255,255)
        Color outlinePx = font.Image.GetPixel(upperA.Area.Min.X, upperA.Area.Min.Y);
        Color bodyPx = font.Image.GetPixel(upperA.Area.Min.X + 1, upperA.Area.Min.Y);
        outlinePx.Should().Be(Color.Black);
        bodyPx.Should().Be(Color.White);
    }

    [Fact(DisplayName = "ALTHUDCF parses item/health/armor icons and integrates with SBARINFO ammo icon resolution")]
    public void AltHudCfParsesIconsAndIntegratesWithSBarInfo()
    {
        const string altHudCf = """
            Health MYMEDA0
            Armor MYARMA0
            CustomFuel FUELA0
            %CustomCore BCAMA0
            Clip CLIPA0
            Clip 0
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(AltHudCfParsesIconsAndIntegratesWithSBarInfo),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false);

        try
        {
            var def = world.ArchiveCollection.Definitions.AltHudCf;
            def.Parse(altHudCf);
            def.HealthIcon.Should().Be("MYMEDA0");
            def.ArmorIcon.Should().Be("MYARMA0");
            def.TryGetIcon("CustomFuel", out string fuelIcon).Should().BeTrue();
            fuelIcon.Should().Be("FUELA0");
            def.TryGetIcon("CustomCore", out string coreIcon).Should().BeTrue();
            coreIcon.Should().Be("BCAMA0");
            def.TryGetIcon("Clip", out _).Should().BeFalse("`Clip 0` must remove the mapping");

            SBarInfoDefinition.ResolveAmmoIcon(world, "CustomFuel").Should().Be("FUELA0");
            SBarInfoDefinition.ResolveAmmoIcon(world, "CustomCore").Should().Be("BCAMA0");
            SBarInfoDefinition.ResolveAmmoIcon(world, "Shell").Should().Be("SHELA0");
        }
        finally
        {
            world.ArchiveCollection.Definitions.AltHudCf.ItemIcons.Clear();
        }
    }

    [Fact(DisplayName = "SBARINFO parses normal+fullscreen bars and evaluates runtime conditions (usesammo, ininventory, ifhealth, else)")]
    public void SBarInfoParsesNormalAndFullscreenWithRuntimeConditions()
    {
        const string sbarText = """
            height 32;
            resolution 640, 360;
            monospacefonts true, "0";

            statusbar fullscreen, fullscreenoffsets
            {
                ifCVarInt test_visor, 1
                {
                    drawimage "STBAR", 0, 0, none, 640, 360, forcescale;
                }
                usesammo
                {
                    drawnumber 4, BIGFONT, White, ammo1, drawshadow, -25, -20;
                }
                else
                {
                    drawstring SMALLFONT, Gold, "MELEE", -25, -20;
                }
                ifhealth 50%
                {
                    drawbar "STBAR", "STBAR", health, horizontal, 10, -10;
                }
                ininventory BlueCard
                {
                    drawimage "STKEYS0", -10, 10;
                }
            }

            statusbar normal
            {
                drawimage "STBAR", 0, 168;
                drawnumber 3, HUDFONT_DOOM, Untranslated, health, 90, 171;
                drawnumber 3, INDEXFONT, gold, ammo Clip, 288, 173;
                drawnumber 3, INDEXFONT, gold, ammocapacity Clip, 314, 173;
                drawswitchableimage keyslot 2 && 5, "nullimage", "STKEYS0", "STKEYS3", "STKEYS6", 239, 171;
                drawswitchableimage weaponslot 2, "STGNUM2", "STYSNUM2", 111, 172;
                drawselectedinventory alternateonempty, INDEXFONT, 143, 168
                {
                    drawmugshot 5, 143, 168;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(SBarInfoParsesNormalAndFullscreenWithRuntimeConditions),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false);

        var sbar = new SBarInfoDefinition();
        sbar.Parse(sbarText);
        sbar.Height.Should().Be(32);
        sbar.ResolutionWidth.Should().Be(640);
        sbar.ResolutionHeight.Should().Be(360);
        sbar.MonospaceFonts.Should().BeTrue();
        sbar.MonospaceChar.Should().Be('0');
        sbar.HasFullscreen.Should().BeTrue();
        sbar.HasNormal.Should().BeTrue();

        var ammoNumCmd = sbar.FullscreenCommands.Find(c => c.Kind == SBarDrawKind.Number && c.ImageOrValue == "ammo1")!;
        var meleeStrCmd = sbar.FullscreenCommands.Find(c => c.Kind == SBarDrawKind.String && c.ImageOrValue == "MELEE")!;
        var healthBarCmd = sbar.FullscreenCommands.Find(c => c.Kind == SBarDrawKind.Bar)!;
        var blueKeyImgCmd = sbar.FullscreenCommands.Find(c => c.Kind == SBarDrawKind.Image && c.ImageOrValue == "STKEYS0")!;

        // Player starts holding Pistol (uses ammo), full health (100 >= 50%), no BlueCard
        SBarInfoDefinition.EvaluateConditions(ammoNumCmd, world, world.Player).Should().BeTrue();
        SBarInfoDefinition.EvaluateConditions(meleeStrCmd, world, world.Player).Should().BeFalse("else branch of usesammo must be false when weapon uses ammo");
        SBarInfoDefinition.EvaluateConditions(healthBarCmd, world, world.Player).Should().BeTrue();
        SBarInfoDefinition.EvaluateConditions(blueKeyImgCmd, world, world.Player).Should().BeFalse();

        // Lower health below 50% and give BlueCard
        world.Player.Health = 30;
        var blueKeyDef = world.EntityManager.DefinitionComposer.GetByName("BlueCard")!;
        world.Player.GiveItem(blueKeyDef, null, pickupFlash: false);
        SBarInfoDefinition.EvaluateConditions(healthBarCmd, world, world.Player).Should().BeFalse();
        SBarInfoDefinition.EvaluateConditions(blueKeyImgCmd, world, world.Player).Should().BeTrue();

        // Verify normal status bar commands parsed cleanly including alternateonempty mugshot and switchable images
        sbar.NormalCommands.Should().Contain(c => c.Kind == SBarDrawKind.Number && c.ImageOrValue == "ammo" && c.SecondaryImageOrValue == "Clip");
        sbar.NormalCommands.Should().Contain(c => c.Kind == SBarDrawKind.Number && c.ImageOrValue == "ammocapacity" && c.SecondaryImageOrValue == "Clip");
        sbar.NormalCommands.Should().Contain(c => c.Kind == SBarDrawKind.SwitchableImage && c.SwitchMode == "keyslot" && c.SwitchSlot1 == 2 && c.SwitchSlot2 == 5);
        sbar.NormalCommands.Should().Contain(c => c.Kind == SBarDrawKind.SwitchableImage && c.SwitchMode == "weaponslot" && c.SwitchSlot1 == 2);
        var selInv = sbar.NormalCommands.Find(c => c.Kind == SBarDrawKind.SelectedInventory)!;
        selInv.AlternateOnEmpty.Should().BeTrue();
        selInv.AlternateCommands.Should().Contain(c => c.Kind == SBarDrawKind.MugShot && c.X == 143 && c.Y == 168);

        // Exercise RenderNormal and RenderFullscreen end-to-end against a capturing HUD context
        var hud = new CapturingHudContextProxy(world.ArchiveCollection, synthesizeMissingTextures: true);
        sbar.RenderNormal(hud, world, world.Player);
        hud.VirtualDimensionsPushed.Should().ContainSingle(v =>
            v.Dim.Width == 640 && v.Dim.Height == 360 &&
            v.Scale == ResolutionScale.Center &&
            v.AspectRatio.HasValue && Math.Abs(v.AspectRatio.Value - Helion.Util.Constants.DoomVirtualAspectRatio) < 0.001f,
            "normal status bar must render graphics and text inside the same 4:3 Doom virtual coordinate space");
        hud.VirtualPopCount.Should().Be(1);
        hud.ImageDraws.Should().Contain(d => d.Image.Equals("STBAR", StringComparison.OrdinalIgnoreCase));
        hud.ImageDraws.Should().Contain(d => d.Image.Equals("STKEYS0", StringComparison.OrdinalIgnoreCase));
        hud.ImageDraws.Should().Contain(d => d.Image.Equals("STYSNUM2", StringComparison.OrdinalIgnoreCase));
        hud.TextDraws.Should().NotBeEmpty();
        // Text inside virtual space uses native font height (not raw screen-pixel height) so horizontal aspect scaling matches STBAR
        hud.TextDraws.Should().OnlyContain(t => t.FontSize <= 24);
    }

    [Fact(DisplayName = "Weapon.Crosshair property works in ZScript and A_SetCrosshair resets on weapon switch")]
    public void CustomWeaponCrosshairWorksAndResetsOnSwitch()
    {
        const string zscript = """
            version "4.14"

            class CrosshairTestRifle : Weapon
            {
                Default
                {
                    Weapon.SlotNumber 4;
                    Weapon.Crosshair 77;
                }
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady;
                    Loop;
                Deselect:
                    PISG A 1 A_Lower;
                    Loop;
                Select:
                    PISG A 1 A_Raise;
                    Loop;
                Fire:
                    PISG A 1 A_SetCrosshair(19);
                    Goto Ready;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(CustomWeaponCrosshairWorksAndResetsOnSwitch),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "crosshair_weapon.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        var rifleDef = world.EntityManager.DefinitionComposer.GetByName("CrosshairTestRifle")!;
        rifleDef.Properties.Weapons.Crosshair.Should().Be(77);

        world.Player.ScriptCrosshair = 19;
        world.Player.GiveWeapon(rifleDef, giveDefaultAmmo: false, autoSwitch: false);
        var rifle = world.Player.Inventory.Weapons.GetWeapon("CrosshairTestRifle")!;
        world.Player.PendingWeapon = rifle;
        world.Player.BringupWeapon();

        // Switching weapons resets script crosshair override so the new weapon's Weapon.Crosshair (77) applies cleanly
        world.Player.ScriptCrosshair.Should().Be(0);
        world.Player.Weapon!.Definition.Properties.Weapons.Crosshair.Should().Be(77);

        // Verify crosshair color gradient scale across player health, enemy target health, and ZDoom crosshairhealth CVar
        var hudCfg = world.Config.Hud;
        hudCfg.CrosshairHealthIndicator.Set(true);
        hudCfg.CrosshairTargetHealthIndicator.Set(false);
        hudCfg.CrosshairColor.Set(Helion.Util.Configs.Components.CrossColor.Green);
        hudCfg.CrosshairTargetColor.Set(Helion.Util.Configs.Components.CrossColor.Green);

        world.Player.Health = 200;
        var blue = Helion.Layer.Worlds.WorldLayer.ComputeCrosshairColor(hudCfg, world.Player, null);
        blue.B.Should().BeGreaterThan(200);
        blue.R.Should().BeLessThan(30);

        world.Player.Health = 100;
        var green = Helion.Layer.Worlds.WorldLayer.ComputeCrosshairColor(hudCfg, world.Player, null);
        green.G.Should().BeGreaterThan(200);
        green.R.Should().BeLessThan(30);

        world.Player.Health = 50;
        var yellow = Helion.Layer.Worlds.WorldLayer.ComputeCrosshairColor(hudCfg, world.Player, null);
        yellow.R.Should().BeGreaterThan(200);
        yellow.G.Should().BeGreaterThan(200);

        world.Player.Health = 5;
        var red = Helion.Layer.Worlds.WorldLayer.ComputeCrosshairColor(hudCfg, world.Player, null);
        red.R.Should().BeGreaterThan(200);
        red.G.Should().BeLessThan(60);

        // Enemy target health gradient respects ScriptSpawnHealthOverride
        hudCfg.CrosshairTargetHealthIndicator.Set(true);
        var impDef = world.EntityManager.DefinitionComposer.GetByName("DoomImp")!;
        var imp = world.EntityManager.Create(impDef, world.Player.Position + new Vec3D(64, 0, 0), 0, 0, 0, default);
        imp.ScriptSpawnHealthOverride = 200;
        imp.Health = 200;
        var fullTarget = Helion.Layer.Worlds.WorldLayer.ComputeCrosshairColor(hudCfg, world.Player, imp);
        fullTarget.G.Should().BeGreaterThan(200);
        imp.Health = 10;
        var lowTarget = Helion.Layer.Worlds.WorldLayer.ComputeCrosshairColor(hudCfg, world.Player, imp);
        lowTarget.R.Should().BeGreaterThan(200);
        lowTarget.G.Should().BeLessThan(60);

        // ZDoom crosshairhealth CVar activates player health gradient even when Helion's toggle is off
        hudCfg.CrosshairHealthIndicator.Set(false);
        hudCfg.CrosshairTargetHealthIndicator.Set(false);
        world.Player.Health = 50;
        var scriptGrad = Helion.Layer.Worlds.WorldLayer.ComputeCrosshairColor(hudCfg, world.Player, null, scriptHealthGradient: true);
        scriptGrad.Should().Be(yellow);
    }

    [Fact(DisplayName = "ZScript Screen.DrawShape keeps Shape2D vertices in physical screen space even when DTA_VirtualWidth is passed")]
    public void ZScriptDrawShapeKeepsPhysicalScreenCoordinates()
    {
        const string zscript = """
            version "4.14"

            class ShapeOverlayHandler : EventHandler
            {
                override void RenderOverlay(RenderEvent e)
                {
                    let sh = new("Shape2D");
                    sh.PushCoord((0, 0));
                    sh.PushCoord((1, 0));
                    sh.PushCoord((0, 1));
                    sh.PushCoord((1, 1));
                    sh.PushTriangle(0, 3, 1);
                    sh.PushTriangle(0, 2, 3);
                    // Physical screen coordinates around center of 1920x1080 (like DmgDirHandler!)
                    sh.PushVertex((920, 500));
                    sh.PushVertex((1000, 500));
                    sh.PushVertex((920, 580));
                    sh.PushVertex((1000, 580));
                    Screen.DrawShape(TexMan.CheckForTexture("STBAR", 0), true, sh,
                        DTA_Alpha, 0.75,
                        DTA_VirtualWidth, 960, DTA_VirtualHeight, 540, DTA_KeepRatio, true);
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(ZScriptDrawShapeKeepsPhysicalScreenCoordinates),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.EventHandlers.Add("ShapeOverlayHandler");
                archives.Definitions.AddZScriptSource(zscript, "shape_overlay.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
            });

        try
        {
            var hud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080);
            var drawer = new ZScriptHudScreenDrawer(hud, 1080, world.ZScriptRuntime!);
            world.ZScriptRuntime!.RenderOverlay(drawer, new ZScriptVec3(0, 0, 0), 0, 0, 0, 0, world.Player);

            hud.TriangleDraws.Should().ContainSingle();
            var draw = hud.TriangleDraws[0];
            draw.Alpha.Should().BeApproximately(0.75f, 0.01f);
            draw.Positions.Should().HaveCount(4);
            // Vertices must stay at physical (920..1000, 500..580), NOT doubled to (1840..2000, 1000..1160)
            draw.Positions[0].X.Should().BeApproximately(920f, 0.5f);
            draw.Positions[0].Y.Should().BeApproximately(500f, 0.5f);
            draw.Positions[3].X.Should().BeApproximately(1000f, 0.5f);
            draw.Positions[3].Y.Should().BeApproximately(580f, 0.5f);
        }
        finally
        {
            world.GameInfo.EventHandlers.Remove("ShapeOverlayHandler");
        }
    }

    [Fact(DisplayName = "GLTexture finalizer and DeferDispose queue GL deletions safely without invoking OpenGL off-thread")]
    public void GlTextureFinalizerAndDeferDisposeNeverInvokeOpenGlOffThread()
    {
        Helion.Render.OpenGL.Texture.GLTexture.DrainDeferredDeletes();
        try
        {
            // 1. Explicit DeferDispose suppresses finalizer and enqueues owned texture ID (including heightmap child)
            var heightmap = new Helion.Render.OpenGL.Texture.Legacy.GLLegacyTexture(
                textureId: 9001, name: "TestHeightmap", dimension: (16, 16), offset: default,
                ns: ResourceNamespace.Textures, target: OpenTK.Graphics.OpenGL.TextureTarget.Texture2DArray,
                transparentPixelCount: 0, ownsTexture: true);
            var owned = new Helion.Render.OpenGL.Texture.Legacy.GLLegacyTexture(
                textureId: 9002, name: "TestOwned", dimension: (32, 32), offset: default,
                ns: ResourceNamespace.Undefined, target: OpenTK.Graphics.OpenGL.TextureTarget.Texture2DArray,
                transparentPixelCount: 0, ownsTexture: true)
            {
                HeightmapArrayTexture = heightmap
            };
            var nonOwned = new Helion.Render.OpenGL.Texture.Legacy.GLLegacyTexture(
                textureId: 9003, name: "TestSubImage", dimension: (32, 32), offset: default,
                ns: ResourceNamespace.Undefined, target: OpenTK.Graphics.OpenGL.TextureTarget.Texture2DArray,
                transparentPixelCount: 0, ownsTexture: false);

            owned.DeferDispose();
            nonOwned.DeferDispose();
            Helion.Render.OpenGL.Texture.GLTexture.PendingDeferredDeleteCount.Should().Be(2,
                "owned texture and owned heightmap must enqueue deferred deletion while non-owning sub-images must not");

            // 2. Letting an undisposed GLTexture finalize on the GC finalizer thread must NOT crash with 0xC0000005
            AllocateOrphanedTexture();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var drained = new List<int>();
            Helion.Render.OpenGL.Texture.GLTexture.DrainDeferredDeletes(id => drained.Add(id));
            drained.Should().BeEquivalentTo([9001, 9002, 9004],
                "DeferDispose and GC finalization must enqueue owned texture IDs safely instead of calling GL.DeleteTexture on the GC thread");
        }
        finally
        {
            Helion.Render.OpenGL.Texture.GLTexture.DrainDeferredDeletes();
        }

        static void AllocateOrphanedTexture()
        {
            _ = new Helion.Render.OpenGL.Texture.Legacy.GLLegacyTexture(
                textureId: 9004, name: "Orphaned", dimension: (16, 16), offset: default,
                ns: ResourceNamespace.Undefined, target: OpenTK.Graphics.OpenGL.TextureTarget.Texture2DArray,
                transparentPixelCount: 0, ownsTexture: true);
        }
    }

    [Fact(DisplayName = "StatusBarRenderer Detailed layout keeps all 4 ammo rows inside viewport across scale changes on interpolated !HasTicks frames")]
    public void StatusBarRendererRecomputesNativeBoundsAfterScaleChangeOnInterpolatedFrame()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(StatusBarRendererRecomputesNativeBoundsAfterScaleChangeOnInterpolatedFrame),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false);

        var sbarDef = world.ArchiveCollection.Definitions.StatusBarDefinition;
        sbarDef.TryGetLayoutByProtectedName(StatusBarDefinition.DetailedLayoutName, out var detailed).Should().BeTrue(
            "built-in assets.pk3 must provide Detailed SBARDEF layout");
        var minimal = sbarDef.StatusBars.Find(s => s.Name.StartsWith(StatusBarDefinition.MinimalLayoutName, StringComparison.OrdinalIgnoreCase));
        minimal.Should().NotBeNull("built-in assets.pk3 must provide Minimal SBARDEF layout");

        var renderer = new StatusBarRenderer(world.ArchiveCollection);

        // 1. First-frame interpolated (!HasTicks) render at 2560x1440 scale=4.0 must not use zero/empty bounds
        //    or hide unconditional elements.
        world.Config.Hud.Scale.Set(4.0);
        var hud1440 = new CapturingHudContextProxy(world.ArchiveCollection, 2560, 1440);
        var ctxNoTicks = new StatusBarContext(world, world.Player, world.MapInfo, detailed, false, true, false, 60, null, false, false);
        renderer.Draw(hud1440, detailed!, ctxNoTicks, 0);

        hud1440.VirtualDimensionsPushed.Count.Should().Be(hud1440.VirtualPopCount);
        var firstFrameBars = hud1440.ImageDraws.FindAll(d =>
            d.Image.Equals("AMMO_OV3", StringComparison.OrdinalIgnoreCase) ||
            d.Image.Equals("PROGBAR7", StringComparison.OrdinalIgnoreCase));
        firstFrameBars.Count.Should().Be(9, "Detailed layout draws AMMO_OV3 plus 8 PROGBAR7 bar segments across 4 ammo rows");
        foreach (var bar in firstFrameBars)
        {
            bar.Box.Min.Y.Should().BeGreaterThanOrEqualTo(0, $"{bar.Image} must stay below top edge on first !HasTicks frame");
            bar.Box.Max.Y.Should().BeLessThanOrEqualTo(1440, $"{bar.Image} must stay above bottom edge on first !HasTicks frame");
        }

        // 2. Simulate minimize/Alt-Tab resize clobbering scale to 1.0 on a tick frame, then restoring to scale=4.0
        //    on an interpolated (!HasTicks) frame — previously, stale scale=1.0 bounds pushed the bottom 3 ammo rows
        //    completely below Y=1440 and cleared m_invalidateBounds permanently!
        world.Config.Hud.Scale.Set(1.0);
        var hudScale1 = new CapturingHudContextProxy(world.ArchiveCollection, 2560, 1440);
        var ctxWithTicks = new StatusBarContext(world, world.Player, world.MapInfo, detailed, false, true, false, 60, null, false, true);
        renderer.Draw(hudScale1, detailed!, ctxWithTicks, 0);

        // Minimized 0x0 frame must safely no-op without throwing or leaking virtual dimensions.
        var hudZero = new CapturingHudContextProxy(world.ArchiveCollection, 0, 0);
        renderer.Draw(hudZero, detailed!, ctxNoTicks, 0);
        hudZero.VirtualDimensionsPushed.Count.Should().Be(hudZero.VirtualPopCount);
        hudZero.ImageDraws.Should().BeEmpty();

        // Restore to scale=4.0 on consecutive !HasTicks interpolated frames, then a HasTicks frame.
        world.Config.Hud.Scale.Set(4.0);
        for (int pass = 0; pass < 3; pass++)
        {
            bool hasTicks = pass == 2;
            var hudRestored = new CapturingHudContextProxy(world.ArchiveCollection, 2560, 1440);
            var ctx = new StatusBarContext(world, world.Player, world.MapInfo, detailed, false, true, false, 60, null, false, hasTicks);
            renderer.Draw(hudRestored, detailed!, ctx, 0);

            hudRestored.VirtualDimensionsPushed.Count.Should().Be(hudRestored.VirtualPopCount);
            var restoredBars = hudRestored.ImageDraws.FindAll(d =>
                d.Image.Equals("AMMO_OV3", StringComparison.OrdinalIgnoreCase) ||
                d.Image.Equals("PROGBAR7", StringComparison.OrdinalIgnoreCase));
            restoredBars.Count.Should().Be(9);
            foreach (var bar in restoredBars)
            {
                bar.Box.Min.Y.Should().BeGreaterThanOrEqualTo(0, $"pass {pass}: {bar.Image} must remain on screen");
                bar.Box.Max.Y.Should().BeLessThanOrEqualTo(1440,
                    $"pass {pass}: {bar.Image} (maxY={bar.Box.Max.Y}) must not be pushed below bottom of 1440p screen");
            }
        }

        // 3. Switch layout while scale changes from 1.0 -> 3.0 at 1920x1080, then switch back to Detailed on !HasTicks.
        world.Config.Hud.Scale.Set(1.0);
        var hud1080Scale1 = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080);
        renderer.Draw(hud1080Scale1, detailed!, ctxWithTicks, 0);

        world.Config.Hud.Scale.Set(3.0);
        var hudMinimal = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080);
        renderer.Draw(hudMinimal, minimal!, new StatusBarContext(world, world.Player, world.MapInfo, minimal, false, true, false, 60, null, false, true), 0);

        var hudBackToDetailed = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080);
        renderer.Draw(hudBackToDetailed, detailed!, ctxNoTicks, 0);
        var switchedBars = hudBackToDetailed.ImageDraws.FindAll(d =>
            d.Image.Equals("AMMO_OV3", StringComparison.OrdinalIgnoreCase) ||
            d.Image.Equals("PROGBAR7", StringComparison.OrdinalIgnoreCase));
        switchedBars.Count.Should().Be(9);
        foreach (var bar in switchedBars)
        {
            bar.Box.Min.Y.Should().BeGreaterThanOrEqualTo(0);
            bar.Box.Max.Y.Should().BeLessThanOrEqualTo(1080,
                $"{bar.Image} (maxY={bar.Box.Max.Y}) must recompute bounds at scale=3.0 after layout switch");
        }
    }

    [Fact(DisplayName = "StatusBarRenderer conditional lists and aligned canvases ignore hidden children when measuring bounds")]
    public void StatusBarRendererConditionalListAndCanvasIgnoreHiddenChildren()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(StatusBarRendererConditionalListAndCanvasIgnoreHiddenChildren),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false);

        // Build a layout with a right-aligned horizontal list containing 3 items:
        // two hidden conditional items (ItemOwned BlueCard / YellowCard) and one always-visible item.
        var hiddenBlue = new StatusBarElementWrapper
        {
            Graphic = new StatusBarGraphicDef
            {
                Patch = "STKEYS0",
                Conditions = [new StatusBarConditionDef { Condition = StatusBarConditionType.ItemOwned, Param = 1 }]
            }
        };
        var hiddenYellow = new StatusBarElementWrapper
        {
            Graphic = new StatusBarGraphicDef
            {
                Patch = "STKEYS1",
                Conditions = [new StatusBarConditionDef { Condition = StatusBarConditionType.ItemOwned, Param = 2 }]
            }
        };
        var visibleKey = new StatusBarElementWrapper
        {
            Graphic = new StatusBarGraphicDef
            {
                Patch = "STKEYS2"
            }
        };

        var layout = new StatusBarLayoutDef
        {
            Name = "ConditionalListTest",
            Height = 200,
            FullscreenRender = true,
            Children =
            [
                new StatusBarElementWrapper
                {
                    Native = new StatusBarNativeDef
                    {
                        X = 320,
                        Y = 100,
                        Alignment = StatusBarAlignment.Right | StatusBarAlignment.Bottom,
                        Children =
                        [
                            new StatusBarElementWrapper
                            {
                                List = new StatusBarListDef
                                {
                                    X = 0,
                                    Y = 0,
                                    Alignment = StatusBarAlignment.Right,
                                    Horizontal = true,
                                    Spacing = 10,
                                    Children = [hiddenBlue, hiddenYellow, visibleKey]
                                }
                            }
                        ]
                    }
                }
            ]
        };

        world.Config.Hud.Scale.Set(2.0);
        var renderer = new StatusBarRenderer(world.ArchiveCollection);
        var hud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        var ctx = new StatusBarContext(world, world.Player, world.MapInfo, layout, false, true, false, 60, null, false, true);
        renderer.Draw(hud, layout, ctx, 0);

        hud.VirtualDimensionsPushed.Count.Should().Be(hud.VirtualPopCount);
        var drawn = hud.ImageDraws.FindAll(d => d.Image.Equals("STKEYS2", StringComparison.OrdinalIgnoreCase));
        drawn.Should().ContainSingle("only the visible unconditional graphic should be drawn");

        // Compare against an identical layout that only contains visibleKey (no hidden siblings):
        // its exact drawn screen position MUST match (no phantom width/spacing from hidden siblings!).
        var baselineLayout = new StatusBarLayoutDef
        {
            Name = "BaselineListTest",
            Height = 200,
            FullscreenRender = true,
            Children =
            [
                new StatusBarElementWrapper
                {
                    Native = new StatusBarNativeDef
                    {
                        X = 320,
                        Y = 100,
                        Alignment = StatusBarAlignment.Right | StatusBarAlignment.Bottom,
                        Children =
                        [
                            new StatusBarElementWrapper
                            {
                                List = new StatusBarListDef
                                {
                                    X = 0,
                                    Y = 0,
                                    Alignment = StatusBarAlignment.Right,
                                    Horizontal = true,
                                    Spacing = 10,
                                    Children = [new StatusBarElementWrapper { Graphic = new StatusBarGraphicDef { Patch = "STKEYS2" } }]
                                }
                            }
                        ]
                    }
                }
            ]
        };

        var baselineHud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        renderer.Draw(baselineHud, baselineLayout, ctx, 0);
        var baselineDrawn = baselineHud.ImageDraws.FindAll(d => d.Image.Equals("STKEYS2", StringComparison.OrdinalIgnoreCase));
        baselineDrawn.Should().ContainSingle();
        drawn[0].Box.Should().Be(baselineDrawn[0].Box,
            "hidden conditional children must not contribute width or spacing to list/native alignment");
    }

    [Fact(DisplayName = "HudView aspect-aware auto-scale, ACS overlay scaling, ZDoomHudScaleController, and StatusBarRenderer AspectScale work across all aspect ratios")]
    public void HudViewAutoScaleAndZDoomHudScaleControllerHandleMultiAspectAndModAliases()
    {
        // 1. Aspect-aware auto HUD scale preserves exact 16:9 integer scales while preventing 4:3 / narrow windows from over-scaling
        (int W, int H, double ExpectedHud, double MinOverlayVirtualW, double MinOverlayVirtualH)[] cases =
        [
            (640, 480, 1.00, 799, 449),
            (800, 600, 1.25, 799, 449),
            (1024, 768, 1.50, 799, 449),
            (1280, 720, 2.00, 799, 449),
            (1280, 800, 2.00, 799, 449),
            (1280, 960, 2.00, 799, 449),
            (1366, 768, 2.00, 799, 449),
            (1600, 900, 2.50, 799, 449),
            (1920, 1080, 3.00, 799, 449),
            (2560, 1440, 4.00, 799, 449),
            (3440, 1440, 4.00, 799, 449),
            (3840, 2160, 6.00, 799, 449),
        ];

        foreach (var (w, h, expectedHud, minVirtW, minVirtH) in cases)
        {
            double hudScale = Helion.Util.Configs.Components.HudView.CalculateAutoScale(w, h);
            hudScale.Should().BeApproximately(expectedHud, 0.001, $"{w}x{h} auto HUD scale");

            double overlayScale = Helion.ACS.AcsHudState.ResolveUnscaledOverlayScale(w, h, hudScale);
            (w / overlayScale).Should().BeGreaterThanOrEqualTo(minVirtW, $"{w}x{h} ACS virtual width must be >= 800");
            (h / overlayScale).Should().BeGreaterThanOrEqualTo(minVirtH, $"{w}x{h} ACS virtual height must be >= 450");
        }

        // Manual scale down shrinks unscaled ACS overlays proportionally
        double halfOverlay = Helion.ACS.AcsHudState.ResolveUnscaledOverlayScale(1920, 1080, 1.5);
        double normalOverlay = Helion.ACS.AcsHudState.ResolveUnscaledOverlayScale(1920, 1080, 3.0);
        halfOverlay.Should().BeApproximately(normalOverlay * 0.5, 0.01);

        // 2. General-purpose ZDoomHudScaleController handles arbitrary mod CVar sequences regardless of command ordering
        var config = WorldAllocator.CreateConfig();
        var controller = new Helion.Util.Configs.Components.ZDoomHudScaleController();
        config.Hud.AutoScale.OnChanged += (_, enabled) =>
        {
            if (!enabled)
                controller.ResetReference(config.Hud);
        };
        config.Hud.Width.Set(1.0);
        config.Hud.AspectScale.Set(true);
        config.Hud.CrosshairScale.Set(1.0);

        // Sequence with uiscale BEFORE vid_scalemode 5 (verifies re-entrancy guard in ResetReference)
        controller.TryHandleCommand("uiscale", ["2"], config.Hud, 1024, 768).Should().BeTrue();
        controller.TryHandleCommand("crosshairscale", ["0"], config.Hud, 1024, 768).Should().BeTrue();
        controller.TryHandleCommand("hud_aspectscale", ["false"], config.Hud, 1024, 768).Should().BeTrue();
        controller.TryHandleCommand("vid_scale_customwidth", ["1600"], config.Hud, 1024, 768).Should().BeTrue();
        controller.TryHandleCommand("vid_scale_customheight", ["900"], config.Hud, 1024, 768).Should().BeTrue();
        controller.TryHandleCommand("vid_scalemode", ["5"], config.Hud, 1024, 768).Should().BeTrue();

        config.Hud.AutoScale.Value.Should().BeTrue("vid_scalemode 5 custom reference enables proportional auto-scaling");
        config.Hud.AspectScale.Value.Should().BeFalse("hud_aspectscale false disables 1.2x vertical stretch");
        config.Hud.Width.Value.Should().Be(0.0, "hud_aspectscale false switches HUD to full widescreen width");
        config.Hud.CrosshairScale.Value.Should().Be(1.0, "crosshairscale 0 must not hide the crosshair");
        // Custom reference 1600/2 x 900/2 = 800x450 -> at 1024x768, min(1024/800, 768/450)=1.28 -> quantized 1.25
        config.Hud.Scale.Value.Should().BeApproximately(1.25, 0.001);

        // Re-enabling hud_aspectscale restores AspectScale and previous Width
        controller.TryHandleCommand("hud_aspectscale", ["true"], config.Hud, 1920, 1080).Should().BeTrue();
        config.Hud.AspectScale.Value.Should().BeTrue();
        config.Hud.Width.Value.Should().Be(1.0);

        // Exiting vid_scalemode 5 and setting manual hud_scale 2 disables AutoScale cleanly
        controller.TryHandleCommand("vid_scalemode", ["0"], config.Hud, 1920, 1080).Should().BeTrue();
        controller.TryHandleCommand("hud_scale", ["2"], config.Hud, 1920, 1080).Should().BeTrue();
        config.Hud.AutoScale.Value.Should().BeFalse();
        config.Hud.Scale.Value.Should().Be(2.0);

        // uiscale 0 restores default auto-scaling
        controller.TryHandleCommand("uiscale", ["0"], config.Hud, 1920, 1080).Should().BeTrue();
        config.Hud.AutoScale.Value.Should().BeTrue();
        config.Hud.Scale.Value.Should().Be(3.0);

        // 3. StatusBarRenderer honors ConfigHud.AspectScale (1.2x vs 1.0x square pixels) and immediately re-measures bounds
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(HudViewAutoScaleAndZDoomHudScaleControllerHandleMultiAspectAndModAliases),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false);
        var sbarDef = world.ArchiveCollection.Definitions.StatusBarDefinition;
        sbarDef.TryGetLayoutByProtectedName(StatusBarDefinition.DetailedLayoutName, out var detailed).Should().BeTrue();

        var renderer = new StatusBarRenderer(world.ArchiveCollection);
        world.Config.Hud.Scale.Set(3.0);
        world.Config.Hud.AspectScale.Set(true);
        var hudStretched = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080);
        var ctx = new StatusBarContext(world, world.Player, world.MapInfo, detailed, false, true, false, 60, null, false, false);
        renderer.Draw(hudStretched, detailed!, ctx, 0);
        var stretchedAmmo = hudStretched.ImageDraws.Find(d => d.Image.Equals("AMMO_OV3", StringComparison.OrdinalIgnoreCase));

        world.Config.Hud.AspectScale.Set(false);
        var hudSquare = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080);
        renderer.Draw(hudSquare, detailed!, ctx, 0);
        var squareAmmo = hudSquare.ImageDraws.Find(d => d.Image.Equals("AMMO_OV3", StringComparison.OrdinalIgnoreCase));

        int stretchedH = stretchedAmmo.Box.Max.Y - stretchedAmmo.Box.Min.Y;
        int squareH = squareAmmo.Box.Max.Y - squareAmmo.Box.Min.Y;
        squareH.Should().BeLessThan(stretchedH, "AspectScale=false must draw square 1:1 pixels instead of 1.2x vertically stretched pixels");
        squareAmmo.Box.Max.Y.Should().BeLessThanOrEqualTo(1080);
        squareAmmo.Box.Min.Y.Should().BeGreaterThan(stretchedAmmo.Box.Min.Y,
            "re-measuring Detailed* at square pixel height must pull the bottom-aligned ammo block closer to the bottom edge");
    }

    [Fact(DisplayName = "AcsHudState keeps unscaled HudMessages and SetHudSize(statusbar=false) above classic statusBarTop while SetHudSize(statusbar=true) covers full height")]
    public void AcsHudStateRespectsClassicStatusBarTopForUnscaledAndSetHudSizeMessages()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(AcsHudStateRespectsClassicStatusBarTopForUnscaledAndSetHudSizeMessages),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false);

        foreach (var (w, h) in new[] { (1024, 768), (1920, 1080), (2560, 1440) })
        {
            int statusBarTop = (int)Math.Floor((200 - 32) * (h / 200.0));
            double hudScale = Helion.Util.Configs.Components.HudView.CalculateAutoScale(w, h);

            var acsHud = new Helion.ACS.AcsHudState();
            // 1. Unscaled icon at bottom-right (Y=0.90) and unscaled text at bottom (Y=1.0)
            acsHud.AddOrUpdateMessage(10, Helion.ACS.AcsHudState.HudMsgPlain, 11, "A", "STKEYS0", 0.95, 0.90, 0, 0, 35, 0, 0, 1.0f);
            acsHud.AddOrUpdateMessage(11, Helion.ACS.AcsHudState.HudMsgPlain, 11, "0/5", "SMALLFONT", 0.95, 1.0, 0, 0, 35, 0, 0, 1.0f);
            // 2. SetHudSize(1280, 720, statusbar: false) bottom-aligned (Y=720.2) -> must stay above statusBarTop
            acsHud.AddOrUpdateMessage(12, Helion.ACS.AcsHudState.HudMsgPlain, 11, "A", "STKEYS1", 640.0, 720.2, 1280, 720, 35, 0, 0, 1.0f, statusBar: false);
            // 3. SetHudSize(1280, 720, statusbar: true) bottom-aligned (Y=720.2) -> covers entire screen height down to h
            acsHud.AddOrUpdateMessage(13, Helion.ACS.AcsHudState.HudMsgPlain, 11, "A", "STKEYS2", 640.0, 720.2, 1280, 720, 35, 0, 0, 1.0f, statusBar: true);

            var hud = new CapturingHudContextProxy(world.ArchiveCollection, w, h, synthesizeMissingTextures: true);
            acsHud.Render(hud, hudScale, statusBarTop: statusBarTop);

            var unscaledIcon = hud.ImageDraws.Find(d => d.Image == "STKEYS0");
            var unscaledText = hud.TextDraws.Find(t => t.Text == "0/5" && !t.Color.Equals(Color.Black));
            var aboveBarIcon = hud.ImageDraws.Find(d => d.Image == "STKEYS1");
            var fullHeightIcon = hud.ImageDraws.Find(d => d.Image == "STKEYS2");

            unscaledIcon.Image.Should().NotBeNull();
            unscaledText.Text.Should().NotBeNull();
            aboveBarIcon.Image.Should().NotBeNull();
            fullHeightIcon.Image.Should().NotBeNull();

            unscaledIcon.Box.Max.Y.Should().BeLessThanOrEqualTo(statusBarTop,
                $"unscaled icon at Y=0.90 must stay strictly above classic status bar ({statusBarTop}) at {w}x{h}");
            (unscaledText.Origin.Y + unscaledText.FontSize).Should().BeLessThanOrEqualTo(statusBarTop,
                $"unscaled text at Y=1.0 must stay strictly above classic status bar ({statusBarTop}) at {w}x{h}");
            aboveBarIcon.Box.Max.Y.Should().BeLessThanOrEqualTo(statusBarTop,
                $"SetHudSize(..., statusbar: false) must fit above classic status bar ({statusBarTop}) at {w}x{h}");
            fullHeightIcon.Box.Max.Y.Should().BeGreaterThan(statusBarTop,
                $"SetHudSize(..., statusbar: true) must span full screen height including status bar area at {w}x{h}");
            fullHeightIcon.Box.Max.Y.Should().BeLessThanOrEqualTo(h);
        }
    }

    [Fact(DisplayName = "HudOccupiedRegions, StatusBarRenderer.GetBottomBarHeight, SBARINFO bounds, and group-coherent ACS corner lifts prevent overlaps across all layouts")]
    public void HudOccupiedRegionsAndCornerCoordinationWorkAcrossStatusBarLayouts()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(HudOccupiedRegionsAndCornerCoordinationWorkAcrossStatusBarLayouts),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false);

        var sbarDef = world.ArchiveCollection.Definitions.StatusBarDefinition;
        var fullLayout = sbarDef.StatusBars.Find(s => s.Name.Equals("Full", StringComparison.OrdinalIgnoreCase));
        var fullNoBgLayout = sbarDef.StatusBars.Find(s => s.Name.Equals("FullNoBackground", StringComparison.OrdinalIgnoreCase));
        var minimalLayout = sbarDef.StatusBars.Find(s => s.Name.StartsWith(StatusBarDefinition.MinimalLayoutName, StringComparison.OrdinalIgnoreCase));
        sbarDef.TryGetLayoutByProtectedName(StatusBarDefinition.DetailedLayoutName, out var detailedLayout).Should().BeTrue();
        var hiddenLayout = sbarDef.StatusBars.Find(s => s.Name.Equals(StatusBarDefinition.HiddenLayoutName, StringComparison.OrdinalIgnoreCase));

        // 1. General-purpose bottom bar height detection handles classic bars, transparent fullscreen bottom bars, and custom SBARDEF
        StatusBarRenderer.GetBottomBarHeight(fullLayout).Should().Be(32);
        StatusBarRenderer.GetBottomBarHeight(fullNoBgLayout).Should().Be(32,
            "transparent bottom-bar layouts anchored at y=168 must reserve their 32-unit bottom band");
        StatusBarRenderer.GetBottomBarHeight(minimalLayout).Should().Be(0);
        StatusBarRenderer.GetBottomBarHeight(detailedLayout).Should().Be(0);
        StatusBarRenderer.GetBottomBarHeight(hiddenLayout).Should().Be(0);

        var customTransparentBar = new StatusBarLayoutDef
        {
            Name = "CustomBar",
            Height = 200,
            FullscreenRender = true,
            Children = [new StatusBarElementWrapper { Canvas = new StatusBarCanvasDef { X = 0, Y = 164 } }]
        };
        StatusBarRenderer.GetBottomBarHeight(customTransparentBar).Should().Be(36);

        var customClassicBar = new StatusBarLayoutDef { Name = "TallClassic", Height = 40, FullscreenRender = false };
        StatusBarRenderer.GetBottomBarHeight(customClassicBar).Should().Be(40);

        // 2. StatusBarRenderer populates BottomBarTop for FullNoBackground and BottomLeft/BottomRight for Detailed*
        var renderer = new StatusBarRenderer(world.ArchiveCollection);
        world.Config.Hud.Scale.Set(3.0);
        world.Config.Hud.AspectScale.Set(false);
        var hud1080 = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080);

        renderer.Draw(hud1080, fullNoBgLayout!, new StatusBarContext(world, world.Player, world.MapInfo, fullNoBgLayout, false, true, false, 60, null, false, true), 0);
        renderer.LastOccupiedRegions.BottomBarTop.Should().Be((int)Math.Floor(168 * (1080 / 200.0)));

        renderer.Draw(hud1080, detailedLayout!, new StatusBarContext(world, world.Player, world.MapInfo, detailedLayout, false, true, false, 60, null, false, true), 0);
        var detailedRegions = renderer.LastOccupiedRegions;
        detailedRegions.BottomBarTop.Should().Be(1080);
        HudOccupiedRegions.HasBounds(detailedRegions.BottomLeft).Should().BeTrue("Detailed* must report BottomLeft bounds");
        HudOccupiedRegions.HasBounds(detailedRegions.BottomRight).Should().BeTrue("Detailed* must report BottomRight bounds");
        detailedRegions.BottomLeft.Top.Should().BeGreaterThan(540);
        detailedRegions.BottomRight.Top.Should().BeGreaterThan(540);

        // 3. SBARINFO RenderFullscreen populates TopRight (keybar), BottomLeft (health), BottomRight (ammo) and ignores fullscreen visor
        const string sbarText = """
            height 32;
            statusbar fullscreen, fullscreenoffsets
            {
                drawimage "STBAR", 0, 0, none, 640, 360, forcescale;
                drawnumber 3, BIGFONT, White, health, 80, -20;
                drawnumber 3, BIGFONT, White, ammo1, -25, -20;
                drawkeybar 6, vertical, reverserows, auto, -10, 2, 0, 3, auto;
            }
            """;
        var sbarInfo = new SBarInfoDefinition();
        sbarInfo.Parse(sbarText);
        var blueKeyDef = world.EntityManager.DefinitionComposer.GetByName("BlueCard")!;
        world.Player.GiveItem(blueKeyDef, null, pickupFlash: false);
        var sbarHud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        sbarInfo.RenderFullscreen(sbarHud, world, world.Player, 3.0);
        var sbarRegions = sbarInfo.LastOccupiedRegions;
        HudOccupiedRegions.HasBounds(sbarRegions.TopRight).Should().BeTrue("keybar at (-10, 2) must occupy TopRight");
        HudOccupiedRegions.HasBounds(sbarRegions.BottomLeft).Should().BeTrue("health at (80, -20) must occupy BottomLeft");
        HudOccupiedRegions.HasBounds(sbarRegions.BottomRight).Should().BeTrue("ammo1 at (-25, -20) must occupy BottomRight");
        sbarRegions.TopRight.Left.Should().BeGreaterThan(960);
        sbarRegions.TopRight.Bottom.Should().BeLessThan(540);

        // 4. AcsHudState.HasUpperRightContent only triggers for visible upper-right mod overlays
        var acsHud = new Helion.ACS.AcsHudState();
        acsHud.HasUpperRightContent().Should().BeFalse();
        acsHud.ShowCenterPrint("Centered Banner");
        acsHud.HasUpperRightContent().Should().BeFalse("CenterPrint at (0.5, 0.375) must not trigger upper-right compact stats");
        acsHud.AddOrUpdateMessage(1, Helion.ACS.AcsHudState.HudMsgPlain, 11, "R16", "SMALLFONT", 0.05, 0.08, 0, 0, 35, 0, 0, 1.0f);
        acsHud.HasUpperRightContent().Should().BeFalse("top-left HUD must not trigger upper-right compact stats");
        acsHud.AddOrUpdateMessage(2, Helion.ACS.AcsHudState.HudMsgPlain | unchecked((int)Helion.ACS.AcsHudState.HudMsgNotWithFullMapFlag),
            11, "XP: 62500", "BIGFONT", 0.95, 0.12, 0, 0, 35, 0, 0, 1.0f);
        acsHud.HasUpperRightContent(fullAutomap: false).Should().BeTrue();
        acsHud.HasUpperRightContent(fullAutomap: true).Should().BeFalse("messages hidden on full automap must not trigger on full automap");

        // 5. Group-coherent corner lift lifts a horizontal row of 4 icons + 4 labels uniformly above BottomRight.Top
        var rowHud = new Helion.ACS.AcsHudState();
        double[] iconXs = [0.85, 0.90, 0.95, 1.00];
        double[] textXs = [0.84, 0.89, 0.94, 0.99];
        for (int i = 0; i < 4; i++)
        {
            rowHud.AddOrUpdateMessage(100 + i, Helion.ACS.AcsHudState.HudMsgPlain, 11, "A", "STKEYS0", iconXs[i], 0.90, 0, 0, 35, 0, 0, 1.0f);
            rowHud.AddOrUpdateMessage(200 + i, Helion.ACS.AcsHudState.HudMsgPlain, 11, $"{i}/5", "SMALLFONT", textXs[i], 0.91, 0, 0, 35, 0, 0, 1.0f);
        }

        var obstacleRegions = HudOccupiedRegions.Empty(1080);
        obstacleRegions.BottomRight = new HudBox((1700, 950), (1910, 1070));
        var liftedHud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        rowHud.Render(liftedHud, 3.0, occupiedRegions: obstacleRegions);

        var liftedIcons = liftedHud.ImageDraws.FindAll(d => d.Image == "STKEYS0");
        var liftedTexts = liftedHud.TextDraws.FindAll(t => t.Text.EndsWith("/5", StringComparison.Ordinal) && !t.Color.Equals(Color.Black));
        liftedIcons.Should().HaveCount(4);
        liftedTexts.Should().HaveCount(4);

        // Every icon in the row must share the exact same Y (uniform corner lift, no staircase!)
        for (int i = 1; i < 4; i++)
        {
            liftedIcons[i].Box.Min.Y.Should().Be(liftedIcons[0].Box.Min.Y, "all 4 bottom-right icons must lift uniformly as one row");
            liftedTexts[i].Origin.Y.Should().Be(liftedTexts[0].Origin.Y, "all 4 bottom-right labels must lift uniformly as one row");
        }
        liftedIcons[0].Box.Max.Y.Should().BeLessThanOrEqualTo(obstacleRegions.BottomRight.Top);
        (liftedTexts[0].Origin.Y + liftedTexts[0].FontSize).Should().BeLessThanOrEqualTo(obstacleRegions.BottomRight.Top);

        // When no overlap exists, elements remain at their exact unlifted baseline coordinates
        var clearRegions = HudOccupiedRegions.Empty(1080);
        clearRegions.BottomRight = new HudBox((1700, 1060), (1910, 1078));
        var baselineHud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        var clearHud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        rowHud.Render(baselineHud, 3.0);
        rowHud.Render(clearHud, 3.0, occupiedRegions: clearRegions);
        clearHud.ImageDraws[0].Box.Should().Be(baselineHud.ImageDraws[0].Box,
            "non-overlapping corner widgets must produce zero vertical lift");

        // Verify steady-state HasUpperRightContent() allocates 0 bytes
        rowHud.HasUpperRightContent();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            rowHud.HasUpperRightContent();
        (GC.GetAllocatedBytesForCurrentThread() - allocBefore).Should().Be(0,
            "HasUpperRightContent must be allocation-free on the hot render path");

        // 6. SBARINFO normal status bar INDEXFONT stays at 6px row height even on minimal test IWADs
        //    (and resolves to 4x6 STYSNUM* HudYellowNumbers / STGNUM* HudGrayNumbers when Doom IWAD patches are present)
        const string normalBarSbar = """
            height 32;
            statusbar normal
            {
                drawimage "STBAR", 0, 168;
                drawnumber 3, INDEXFONT, gold, ammo Clip, 288, 173;
                drawnumber 3, INDEXFONT, gold, ammocapacity Clip, 314, 173;
                drawnumber 3, INDEXFONT, red, ammo Shell, 288, 179;
            }
            """;
        var normalSbar = new SBarInfoDefinition();
        normalSbar.Parse(normalBarSbar);
        var normalHud = new CapturingHudContextProxy(world.ArchiveCollection, 1024, 768, synthesizeMissingTextures: true);
        normalSbar.RenderNormal(normalHud, world, world.Player);

        var clipDraw = normalHud.TextDraws.Find(t => t.Origin.Y == 173 && t.Origin.X < 290);
        var maxClipDraw = normalHud.TextDraws.Find(t => t.Origin.Y == 173 && t.Origin.X > 290);
        var shellDraw = normalHud.TextDraws.Find(t => t.Origin.Y == 179);

        clipDraw.FontSize.Should().Be(6, "INDEXFONT must always fit STBAR's 6px ammo row grid");
        clipDraw.Origin.X.Should().BeGreaterThanOrEqualTo(276, "3-digit ammo must stay cleanly right of STBAR's BULL label");
        maxClipDraw.FontSize.Should().Be(6);
        maxClipDraw.Origin.X.Should().BeGreaterThanOrEqualTo(302, "max ammo column must stay cleanly right of STBAR's '/' separator");
        shellDraw.FontSize.Should().Be(6);
        shellDraw.Color.Should().Be(Color.Red);

        // 7. CompactTopEdge docks upper-left, upper-center, and upper-right unscaled ACS HUD clusters cleanly
        //    to the top edge while preserving internal spacing and ignoring CenterPrint / TypeOn / mid-screen items.
        var topHud = new Helion.ACS.AcsHudState();
        topHud.AddOrUpdateMessage(1, Helion.ACS.AcsHudState.HudMsgFadeOut, 11, "A", "STKEYS0", 0.005, 0.105, 0, 0, 35, 0, 0, 1.0f);
        topHud.AddOrUpdateMessage(2, Helion.ACS.AcsHudState.HudMsgFadeOut, 11, "R16", "BIGFONT", 0.05, 0.12, 0, 0, 35, 0, 0, 1.0f);
        topHud.AddOrUpdateMessage(3, Helion.ACS.AcsHudState.HudMsgPlain, 11, "A", "STKEYS1", 0.50, 0.06, 0, 0, 35, 0, 0, 1.0f);
        topHud.AddOrUpdateMessage(4, Helion.ACS.AcsHudState.HudMsgFadeOut, 11, "XP: 62500", "BIGFONT", 0.95, 0.119, 0, 0, 35, 0, 0, 1.0f);
        topHud.AddOrUpdateMessage(5, Helion.ACS.AcsHudState.HudMsgPlain, 11, "074/100", "BIGFONT", 0.85, 0.235, 0, 0, 35, 0, 0, 1.0f);
        topHud.AddOrUpdateMessage(6, Helion.ACS.AcsHudState.HudMsgTypeOn, 11, "Hint", "SMALLFONT", 0.50, 0.08, 0, 0, 35, 0, 0, 1.0f, typeTimePerCharSec: 0.05);
        topHud.AddOrUpdateMessage(7, Helion.ACS.AcsHudState.HudMsgPlain, 11, "MID", "SMALLFONT", 0.05, 0.50, 0, 0, 35, 0, 0, 1.0f);
        topHud.ShowCenterPrint("LEVEL UP");

        var baselineTopHud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        topHud.Render(baselineTopHud, 3.0);
        topHud.LastDockedTopLeftBottomY.Should().Be(0);

        var compactRegions = HudOccupiedRegions.Empty(1080);
        compactRegions.CompactTopEdge = true;
        var dockedTopHud = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        topHud.Render(dockedTopHud, 3.0, occupiedRegions: compactRegions);

        topHud.LastDockedTopLeftBottomY.Should().BeGreaterThan(0, "docked top-left HUD must report its bottom edge for console message clearance");

        var baseBadge = baselineTopHud.ImageDraws.Find(d => d.Image == "STKEYS0");
        var dockBadge = dockedTopHud.ImageDraws.Find(d => d.Image == "STKEYS0");
        var baseR16 = baselineTopHud.TextDraws.Find(t => t.Text == "R16" && !t.Color.Equals(Color.Black));
        var dockR16 = dockedTopHud.TextDraws.Find(t => t.Text == "R16" && !t.Color.Equals(Color.Black));
        var baseXp = baselineTopHud.TextDraws.Find(t => t.Text == "XP: 62500" && !t.Color.Equals(Color.Black));
        var dockXp = dockedTopHud.TextDraws.Find(t => t.Text == "XP: 62500" && !t.Color.Equals(Color.Black));
        var baseLives = baselineTopHud.TextDraws.Find(t => t.Text == "074/100" && !t.Color.Equals(Color.Black));
        var dockLives = dockedTopHud.TextDraws.Find(t => t.Text == "074/100" && !t.Color.Equals(Color.Black));
        var baseMid = baselineTopHud.TextDraws.Find(t => t.Text == "MID" && !t.Color.Equals(Color.Black));
        var dockMid = dockedTopHud.TextDraws.Find(t => t.Text == "MID" && !t.Color.Equals(Color.Black));
        var baseCenterPrint = baselineTopHud.TextDraws.Find(t => t.Text == "LEVEL UP" && !t.Color.Equals(Color.Black));
        var dockCenterPrint = dockedTopHud.TextDraws.Find(t => t.Text == "LEVEL UP" && !t.Color.Equals(Color.Black));

        dockBadge.Box.Min.Y.Should().BeLessThan(25, "top-left rank badge must dock near top edge");
        dockXp.Origin.Y.Should().BeLessThan(25, "top-right XP must dock near top edge");
        (dockR16.Origin.Y - dockBadge.Box.Min.Y).Should().Be(baseR16.Origin.Y - baseBadge.Box.Min.Y,
            "top-left cluster must preserve exact internal vertical spacing");
        (dockLives.Origin.Y - dockXp.Origin.Y).Should().Be(baseLives.Origin.Y - baseXp.Origin.Y,
            "top-right XP and Extra Lives must preserve exact internal vertical spacing");
        dockMid.Origin.Y.Should().Be(baseMid.Origin.Y, "mid-screen HUD items must not shift");
        dockCenterPrint.Origin.Y.Should().Be(baseCenterPrint.Origin.Y, "CenterPrint must not shift");
    }

    [Fact(DisplayName = "StringBuffer stacked colored pickup messages stop at null terminator without bleeding prior text")]
    public void StackedColoredPickupMessagesDoNotBleedStaleStringBufferText()
    {
        string buf = Helion.Strings.StringBuffer.GetString();
        try
        {
            // Simulate a longer prior stacked message (e.g., config path) growing the pooled StringBuffer.
            buf = Helion.Strings.StringBuffer.Append(buf, @"Wrote config file to C:\Users\Player\Saved Games\Helion\config.ini (x2)".AsSpan());
            int longLen = Helion.Strings.StringBuffer.StringLength(buf);
            longLen.Should().BeGreaterThan(64);

            // Reuse the same StringBuffer for a shorter stacked ZDoom-colored XP pickup message.
            Helion.Strings.StringBuffer.Clear(buf);
            buf = Helion.Strings.StringBuffer.Append(buf, @"Picked up some \c[Yellow]Xp (x2)".AsSpan());
            int xpLen = Helion.Strings.StringBuffer.StringLength(buf);

            Helion.ACS.AcsHudState.HasZDoomFormatting(buf.AsSpan(0, xpLen)).Should().BeTrue();
            Helion.ACS.AcsHudState.HasZDoomFormatting(buf).Should().BeTrue();

            var parsedSpan = Helion.ACS.AcsHudState.ParseColoredLines(buf.AsSpan(0, xpLen), Color.Red);
            var parsedRaw = Helion.ACS.AcsHudState.ParseColoredLines(buf, Color.Red);
            foreach (var lines in new[] { parsedSpan, parsedRaw })
            {
                lines.Should().ContainSingle();
                lines[0].Should().HaveCount(2);
                lines[0][0].Text.Should().Be("Picked up some ");
                lines[0][0].Color.Should().Be(Color.Red);
                lines[0][1].Text.Should().Be("Xp (x2)");
                lines[0][1].Color.Should().Be(Color.Yellow);
            }

            // Overwrite with a shorter plain stacked message and confirm stale \c[Yellow] behind \0 is never detected.
            Helion.Strings.StringBuffer.Clear(buf);
            buf = Helion.Strings.StringBuffer.Append(buf, "Picked up a medikit. (x2)".AsSpan());
            int plainLen = Helion.Strings.StringBuffer.StringLength(buf);

            Helion.ACS.AcsHudState.HasZDoomFormatting(buf.AsSpan(0, plainLen)).Should().BeFalse();
            Helion.ACS.AcsHudState.HasZDoomFormatting(buf).Should().BeFalse();
        }
        finally
        {
            Helion.Strings.StringBuffer.FreeString(buf);
        }
    }

    [Fact(DisplayName = "SBARINFO normal and fullscreen status bars apply Doom/grAb patch offsets for mugshots and uncentered images")]
    public void SBarInfoAppliesDoomPatchOffsetsForMugshotAndUncenteredImages()
    {
        var world = WorldAllocator.LoadMap(
            "Resources/box.zip", "box.WAD", "MAP01",
            nameof(SBarInfoAppliesDoomPatchOffsetsForMugshotAndUncenteredImages),
            _ => { }, IWadType.Doom2, cacheWorld: false);

        const string sbarText = """
            height 32;
            statusbar normal
            {
                drawimage "STBAR", 0, 168;
                drawimage "CENIMG", 50, 180, centerbottom;
                drawswitchableimage keyslot 2 && 5, "nullimage", "STKEYS0", "STKEYS3", "STKEYS6", 239, 171;
                drawselectedinventory alternateonempty, INDEXFONT, 143, 168
                {
                    drawmugshot 5, 143, 168;
                }
            }
            statusbar fullscreen, fullscreenoffsets
            {
                drawimage "HEICA0", 17, -2, centerbottom, 18, 18, forcescale;
                drawmugshot 5, 143, -34;
            }
            """;

        var sbar = new SBarInfoDefinition();
        sbar.Parse(sbarText);

        var blueCard = world.EntityManager.DefinitionComposer.GetByName("BlueCard")!;
        world.Player.Inventory.Add(blueCard, 1);

        string activeFace = world.Player.StatusBar.GetFacePatch();
        if (string.IsNullOrEmpty(activeFace))
            activeFace = "STFST01";

        // 1. Vanilla Doom 2 mugshot (24x29, offset (-5,-2)) and keycard (7x5, offset (0,-1))
        var hudVanilla = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        hudVanilla.SetTextureOverride("STBAR", (320, 32), (0, 0));
        hudVanilla.SetTextureOverride("STFST01", (24, 29), (-5, -2));
        hudVanilla.SetTextureOverride(activeFace, (24, 29), (-5, -2));
        hudVanilla.SetTextureOverride("STKEYS0", (7, 5), (0, -1));
        hudVanilla.SetTextureOverride("CENIMG", (16, 16), (32, 120));
        sbar.RenderNormal(hudVanilla, world, world.Player);

        var vanillaFace = hudVanilla.ImageDraws.Find(d => d.Image.StartsWith("STF", StringComparison.OrdinalIgnoreCase));
        vanillaFace.Box.Min.Should().Be(new Vec2I(148, 170), "vanilla 24x29 mugshot with offset (-5,-2) at (143,168) must center at X=148..172 (center 160)");
        vanillaFace.Box.Max.Should().Be(new Vec2I(172, 199));

        var keyDraw = hudVanilla.ImageDraws.Find(d => d.Image.Equals("STKEYS0", StringComparison.OrdinalIgnoreCase));
        keyDraw.Box.Min.Should().Be(new Vec2I(239, 172), "7x5 keycard with offset (0,-1) at (239,171) must center vertically in its 7px slot");

        var centeredImg = hudVanilla.ImageDraws.Find(d => d.Image.Equals("CENIMG", StringComparison.OrdinalIgnoreCase));
        centeredImg.Box.Min.Should().Be(new Vec2I(42, 164), "centerbottom images must ignore sprite grAb offsets");

        // 2. High-res/custom mugshot (28x32, PNG grAb (-3,-2)) centers identically at X=146..174 (center 160)
        //    and widescreen STBAR (426x32) with explicit offset (53,0) must not be double-shifted
        var hudCustom = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        hudCustom.SetTextureOverride("STBAR", (426, 32), (53, 0));
        hudCustom.SetTextureOverride("STFST01", (28, 32), (-3, -2));
        hudCustom.SetTextureOverride(activeFace, (28, 32), (-3, -2));
        hudCustom.SetTextureOverride("STKEYS0", (7, 5), (0, -1));
        sbar.RenderNormal(hudCustom, world, world.Player);

        var wideBar = hudCustom.ImageDraws.Find(d => d.Image.Equals("STBAR", StringComparison.OrdinalIgnoreCase));
        wideBar.Box.Min.Should().Be(new Vec2I(-53, 168), "widescreen STBAR with explicit LeftOffset=53 must not double-center");
        wideBar.Box.Max.Should().Be(new Vec2I(373, 200));

        var customFace = hudCustom.ImageDraws.Find(d => d.Image.StartsWith("STF", StringComparison.OrdinalIgnoreCase));
        customFace.Box.Min.Should().Be(new Vec2I(146, 170), "28x32 mugshot with grAb (-3,-2) at (143,168) must center at X=146..174 (center 160)");
        customFace.Box.Max.Should().Be(new Vec2I(174, 202));

        // 3. Fullscreen SBARINFO applies scaled mugshot offset while centerbottom sprite ignores sprite grAb
        var hudFull = new CapturingHudContextProxy(world.ArchiveCollection, 1920, 1080, synthesizeMissingTextures: true);
        hudFull.SetTextureOverride("HEICA0", (64, 64), (32, 120));
        hudFull.SetTextureOverride("STFST01", (24, 29), (-5, -2));
        hudFull.SetTextureOverride(activeFace, (24, 29), (-5, -2));
        sbar.RenderFullscreen(hudFull, world, world.Player, 3.0);

        var fullHealthIcon = hudFull.ImageDraws.Find(d => d.Image.Equals("HEICA0", StringComparison.OrdinalIgnoreCase));
        fullHealthIcon.Box.Min.Should().Be(new Vec2I(24, 1020), "fullscreen centerbottom image must ignore sprite grAb offset");

        var fullFace = hudFull.ImageDraws.Find(d => d.Image.StartsWith("STF", StringComparison.OrdinalIgnoreCase));
        fullFace.Box.Min.X.Should().Be((143 + 5) * 3, "fullscreen mugshot must apply scaled Doom X offset");
        fullFace.Box.Min.Y.Should().Be(1080 - 34 * 3 + 2 * 3, "fullscreen mugshot must apply scaled Doom Y offset");
    }

    [Fact(DisplayName = "All SBARDEF and SBARINFO HUD layouts render 4- and 5-digit health, armor, and ammo without truncation or overlap")]
    public void AllHudLayoutsRenderFourAndFiveDigitAmountsWithoutTruncationOrOverlap()
    {
        var config = WorldAllocator.CreateConfig();
        config.Hud.Scale.Set(3.0);
        config.Hud.AspectScale.Set(false);
        config.Hud.Width.Set(0.0);
        var world = WorldAllocator.LoadMap(
            "Resources/box.zip", "box.WAD", "MAP01",
            nameof(AllHudLayoutsRenderFourAndFiveDigitAmountsWithoutTruncationOrOverlap),
            _ => { }, IWadType.Doom2, config: config, cacheWorld: false);

        var player = world.Player;
        var composer = world.EntityManager.DefinitionComposer;
        var clipDef = composer.GetByName("Clip")!;
        var armorDef = composer.GetByName("GreenArmor")!;

        static CapturingHudContextProxy CreateHud(ArchiveCollection archives, Helion.World.Entities.Players.Player p)
        {
            var hud = new CapturingHudContextProxy(archives, 1920, 1080, synthesizeMissingTextures: true);
            for (int d = 0; d <= 9; d++)
            {
                hud.SetTextureOverride($"STTNUM{d}", (14, 16), (0, 0));
                hud.SetTextureOverride($"STT{d}", (14, 16), (0, 0));
                hud.SetTextureOverride($"STYSNUM{d}", (4, 6), (0, 0));
                hud.SetTextureOverride($"STYS{d}", (4, 6), (0, 0));
                hud.SetTextureOverride($"STGNUM{d}", (4, 6), (0, 0));
                hud.SetTextureOverride($"STG{d}", (4, 6), (0, 0));
            }
            hud.SetTextureOverride("STTMINUS", (14, 16), (0, 0));
            hud.SetTextureOverride("STTPRCNT", (14, 16), (0, 0));
            hud.SetTextureOverride("STBAR", (320, 32), (0, 0));
            hud.SetTextureOverride("STARMS", (40, 32), (0, 0));
            hud.SetTextureOverride("STFST01", (24, 29), (-5, -2));
            string activeFace = p.StatusBar.GetFacePatch();
            if (!string.IsNullOrEmpty(activeFace))
                hud.SetTextureOverride(activeFace, (24, 29), (-5, -2));
            hud.SetTextureOverride("CLIPA0", (10, 11), (0, 0));
            hud.SetTextureOverride("MEDIA0", (28, 19), (0, 0));
            hud.SetTextureOverride("ARM1A0", (28, 17), (0, 0));
            hud.SetTextureOverride("HEICA0", (18, 18), (0, 0));
            return hud;
        }

        static bool IsDigitPatch(string image, string stemPrefix)
        {
            if (!image.StartsWith(stemPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            // Distinguish "STT" (Classic Status Bar) from "STYS"/"STG" and exclude "STKEYS*"
            if (image.StartsWith("STKEYS", StringComparison.OrdinalIgnoreCase))
                return false;
            string suffix = image[stemPrefix.Length..];
            if (suffix.StartsWith("NUM", StringComparison.OrdinalIgnoreCase))
                suffix = suffix[3..];
            return suffix.Length == 1 && suffix[0] is >= '0' and <= '9';
        }

        static string ExtractDigits(List<(string Image, HudBox Box, Color? Color, float Alpha)> draws, string stemPrefix)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var d in draws)
            {
                if (IsDigitPatch(d.Image, stemPrefix))
                    sb.Append(d.Image[^1]);
            }
            return sb.ToString();
        }

        var sbarDef = world.ArchiveCollection.Definitions.StatusBarDefinition;
        var renderer = new Helion.Layer.Worlds.StatusBar.StatusBarRenderer(world.ArchiveCollection);

        var fullLayout = sbarDef.StatusBars.Find(s => s.Name.Equals("Full", StringComparison.OrdinalIgnoreCase))!;
        var fullNoBgLayout = sbarDef.StatusBars.Find(s => s.Name.Equals("FullNoBackground", StringComparison.OrdinalIgnoreCase))!;
        var minimalLayout = sbarDef.StatusBars.Find(s => s.Name.Equals("Minimal", StringComparison.OrdinalIgnoreCase))!;
        sbarDef.TryGetLayoutByProtectedName(
            Helion.Resources.Definitions.StatusBar.StatusBarDefinition.DetailedLayoutName, out var detailedLayout).Should().BeTrue();
        fullLayout.Should().NotBeNull();
        fullNoBgLayout.Should().NotBeNull();
        minimalLayout.Should().NotBeNull();
        detailedLayout.Should().NotBeNull();

        foreach (var (health, armor, clip, maxClip) in new[]
        {
            (1575, 1234, 4321, 5432),
            (12575, 10234, 14321, 25432),
        })
        {
            string hStr = health.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string aStr = armor.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string cStr = clip.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string mStr = maxClip.ToString(System.Globalization.CultureInfo.InvariantCulture);

            player.ScriptSpawnHealthOverride = health;
            player.Health = health;
            player.ArmorDefinition = armorDef;
            player.Armor = armor;
            player.ScriptAmmoCapacities ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            player.ScriptAmmoCapacities["Clip"] = maxClip;
            player.Inventory.SetOrAddExact(clipDef, clip);

            // 1. Full & FullNoBackground layouts: all 4/5 digits rendered and auto-fitted inside classic 320px boxes
            foreach (var layout in new[] { fullLayout, fullNoBgLayout })
            {
                var hud = CreateHud(world.ArchiveCollection, player);
                var ctx = new Helion.World.StatusBar.StatusBarContext(
                    world, player, world.MapInfo, layout, false, true, false, 60, null, false, true);
                renderer.Draw(hud, layout, ctx, hudNativePaddingX: 0);

                string bigDigits = ExtractDigits(hud.ImageDraws, "STT");
                string smallDigits = ExtractDigits(hud.ImageDraws, "STYS");
                bigDigits.Should().Contain(hStr, $"{layout.Name} must render full {hStr.Length}-digit health");
                bigDigits.Should().Contain(aStr, $"{layout.Name} must render full {aStr.Length}-digit armor");
                bigDigits.Should().Contain(cStr, $"{layout.Name} must render full {cStr.Length}-digit selected ammo");
                smallDigits.Should().Contain(cStr, $"{layout.Name} must render full {cStr.Length}-digit small ammo");
                smallDigits.Should().Contain(mStr, $"{layout.Name} must render full {mStr.Length}-digit small max ammo");

                // Big numbers must fit inside their respective STBAR boxes without overlapping STTPRCNT or clipping left
                var percents = hud.ImageDraws.FindAll(d => d.Image.Equals("STTPRCNT", StringComparison.OrdinalIgnoreCase));
                percents.Should().HaveCount(2);
                int healthPctLeft = percents[0].Box.Min.X;
                int armorPctLeft = percents[1].Box.Min.X;

                var bigNumDraws = hud.ImageDraws.FindAll(d => IsDigitPatch(d.Image, "STT"));
                int healthStartIdx = bigDigits.IndexOf(hStr, StringComparison.Ordinal);
                int ammoStartIdx = bigDigits.IndexOf(cStr, StringComparison.Ordinal);
                int armorStartIdx = bigDigits.IndexOf(aStr, StringComparison.Ordinal);

                var ammoDraws = bigNumDraws.GetRange(ammoStartIdx, cStr.Length);
                var healthDraws = bigNumDraws.GetRange(healthStartIdx, hStr.Length);
                var armorDraws = bigNumDraws.GetRange(armorStartIdx, aStr.Length);

                ammoDraws[0].Box.Min.X.Should().BeGreaterThanOrEqualTo(0, $"{layout.Name} ammo must not clip off left edge");
                ammoDraws[^1].Box.Max.X.Should().BeLessThanOrEqualTo(healthDraws[0].Box.Min.X + 1, $"{layout.Name} ammo must not overlap health");
                healthDraws[^1].Box.Max.X.Should().BeLessThanOrEqualTo(healthPctLeft + 1, $"{layout.Name} health must not overlap '%'");
                armorDraws[^1].Box.Max.X.Should().BeLessThanOrEqualTo(armorPctLeft + 1, $"{layout.Name} armor must not overlap '%'");
            }

            // 2. Minimal SBARDEF layout: full-size health/armor growing rightward + auto-fitted ammo clear of CLIPA0 icon
            {
                var hud = CreateHud(world.ArchiveCollection, player);
                var ctx = new Helion.World.StatusBar.StatusBarContext(
                    world, player, world.MapInfo, minimalLayout, false, true, false, 60, null, false, true);
                renderer.Draw(hud, minimalLayout, ctx, hudNativePaddingX: 0);

                string bigDigits = ExtractDigits(hud.ImageDraws, "STT");
                bigDigits.Should().Contain(hStr, $"Minimal must render full {hStr.Length}-digit health");
                bigDigits.Should().Contain(aStr, $"Minimal must render full {aStr.Length}-digit armor");
                bigDigits.Should().Contain(cStr, $"Minimal must render full {cStr.Length}-digit ammo");

                var clipIcon = hud.ImageDraws.Find(d => d.Image.Equals("CLIPA0", StringComparison.OrdinalIgnoreCase));
                var bigNumDraws = hud.ImageDraws.FindAll(d => IsDigitPatch(d.Image, "STT"));
                int ammoIdx = bigDigits.IndexOf(cStr, StringComparison.Ordinal);
                int healthIdx = bigDigits.IndexOf(hStr, StringComparison.Ordinal);
                var ammoDraws = bigNumDraws.GetRange(ammoIdx, cStr.Length);
                var healthDraws = bigNumDraws.GetRange(healthIdx, hStr.Length);

                healthDraws[0].Box.Width.Should().Be(42, "Minimal health has maxlength 0 and keeps full unscaled digit width (14 * 3)");
                ammoDraws[0].Box.Min.X.Should().BeGreaterThanOrEqualTo(clipIcon.Box.Max.X,
                    "Minimal right-aligned multi-digit ammo must auto-fit cleanly to the right of the ammo icon");
            }

            // 3. Detailed SBARDEF layout: all vitals, active weapon ammo/max, and bottom-right ammo table fit with zero overlap
            {
                var hud = CreateHud(world.ArchiveCollection, player);
                var ctx = new Helion.World.StatusBar.StatusBarContext(
                    world, player, world.MapInfo, detailedLayout, false, true, false, 60, null, false, true);
                renderer.Draw(hud, detailedLayout, ctx, hudNativePaddingX: 0);

                string vitalDigits = string.Concat(hud.ImageDraws.FindAll(d => d.Image.StartsWith("ETL", StringComparison.OrdinalIgnoreCase) && char.IsDigit(d.Image[^1])).ConvertAll(d => d.Image[^1]));
                string activeAmmoDigits = ExtractDigits(hud.ImageDraws, "ETM6");
                string tableDigits = string.Concat(hud.ImageDraws.FindAll(d => d.Image.StartsWith("DGT", StringComparison.OrdinalIgnoreCase) && char.IsDigit(d.Image[^1])).ConvertAll(d => d.Image[^1]));

                vitalDigits.Should().Contain(hStr, $"Detailed must render full {hStr.Length}-digit health");
                vitalDigits.Should().Contain(aStr, $"Detailed must render full {aStr.Length}-digit armor");
                activeAmmoDigits.Should().Contain(cStr, $"Detailed active ammo must render full {cStr.Length}-digit ammo");
                activeAmmoDigits.Should().Contain(mStr, $"Detailed active max ammo must render full {mStr.Length}-digit max ammo");
                tableDigits.Should().Contain(cStr, $"Detailed ammo table must render full {cStr.Length}-digit Clip count");
                tableDigits.Should().Contain(mStr, $"Detailed ammo table must render full {mStr.Length}-digit Clip max");

                // Health/armor digits must stay strictly right of the Detailed mugshot
                var face = hud.ImageDraws.Find(d => d.Image.StartsWith("STF", StringComparison.OrdinalIgnoreCase));
                var vitalDraws = hud.ImageDraws.FindAll(d => d.Image.StartsWith("ETL", StringComparison.OrdinalIgnoreCase));
                foreach (var vd in vitalDraws)
                    vd.Box.Min.X.Should().BeGreaterThanOrEqualTo(face.Box.Max.X, "Detailed vitals must not overlap mugshot");

                // Active ammo slash (ETM6PRCN) must stay strictly left of active max ammo digits
                var slash = hud.ImageDraws.Find(d => d.Image.Equals("ETM6PRCN", StringComparison.OrdinalIgnoreCase));
                var activeDraws = hud.ImageDraws.FindAll(d => IsDigitPatch(d.Image, "ETM6"));
                int maxStartIdx = activeAmmoDigits.IndexOf(mStr, cStr.Length, StringComparison.Ordinal);
                var maxActiveDraws = activeDraws.GetRange(maxStartIdx, mStr.Length);
                slash.Box.Max.X.Should().BeLessThanOrEqualTo(maxActiveDraws[0].Box.Min.X + 1,
                    "Detailed active ammo + '/' must not overlap active max ammo");
            }

            // 4. SBARINFO normal (classic STBAR) & fullscreen layouts (matching Doom EXP SBARINFO)
            const string doomExpStyleSbar = """
                height 32;
                statusbar fullscreen, fullscreenoffsets
                {
                    drawimage "HEICA0", 17, -2, centerbottom, 18, 18, forcescale;
                    drawnumber 4, CBIGFONT, White, health, drawshadow, 82, -20;
                    drawimage armoricon, 17, -24, centerbottom;
                    drawnumber 3, CBIGFONT, White, armor, drawshadow, whennotzero, 82, -39;
                    drawimage ammoicon1, -14, -4, centerbottom;
                    drawnumber 4, CBIGFONT, White, ammo1, drawshadow, -25, -20;
                }
                statusbar normal
                {
                    drawimage "STBAR", 0, 168;
                    drawnumber 3, HUDFONT_DOOM, Untranslated, ammo1, 44, 171;
                    drawnumber 3, HUDFONT_DOOM, Untranslated, health, 90, 171;
                    drawnumber 3, HUDFONT_DOOM, Untranslated, armor, 221, 171;
                    drawnumber 3, INDEXFONT, gold, ammo Clip, 288, 173;
                    drawnumber 3, INDEXFONT, gold, ammocapacity Clip, 314, 173;
                }
                """;
            var sbarInfo = new SBarInfoDefinition();
            sbarInfo.Parse(doomExpStyleSbar);

            var normalHud = CreateHud(world.ArchiveCollection, player);
            sbarInfo.RenderNormal(normalHud, world, player);
            var nAmmo = normalHud.TextDraws.Find(t => t.Text == cStr && t.Origin.X < 60);
            var nHealth = normalHud.TextDraws.Find(t => t.Text == hStr);
            var nArmor = normalHud.TextDraws.Find(t => t.Text == aStr);
            var nSmallClip = normalHud.TextDraws.Find(t => t.Text == cStr && t.Origin.X > 200);
            var nSmallMax = normalHud.TextDraws.Find(t => t.Text == mStr && t.Origin.X > 280);

            nAmmo.Text.Should().Be(cStr);
            nAmmo.Origin.X.Should().BeGreaterThanOrEqualTo(0, "SBARINFO normal big ammo must auto-fit inside X=0..44");
            nHealth.Text.Should().Be(hStr);
            nHealth.Origin.X.Should().BeGreaterThanOrEqualTo(44, "SBARINFO normal health must stay right of ammo at X=44");
            nArmor.Text.Should().Be(aStr);
            nArmor.Origin.X.Should().BeGreaterThanOrEqualTo(175, "SBARINFO normal armor must stay right of mugshot at X=175");
            nSmallClip.Text.Should().Be(cStr);
            nSmallMax.Text.Should().Be(mStr);

            var fsHud = CreateHud(world.ArchiveCollection, player);
            sbarInfo.RenderFullscreen(fsHud, world, player, 3.0);
            var fsHealthIcon = fsHud.ImageDraws.Find(d => d.Image.Equals("HEICA0", StringComparison.OrdinalIgnoreCase));
            var fsHealth = fsHud.TextDraws.Find(t => t.Text == hStr && !t.Color.Equals(Color.Black));
            var fsArmor = fsHud.TextDraws.Find(t => t.Text == aStr && !t.Color.Equals(Color.Black));
            var fsAmmo = fsHud.TextDraws.Find(t => t.Text == cStr && !t.Color.Equals(Color.Black));

            fsHealth.Text.Should().Be(hStr);
            fsArmor.Text.Should().Be(aStr);
            fsAmmo.Text.Should().Be(cStr);
            fsHealth.Origin.X.Should().BeGreaterThanOrEqualTo(fsHealthIcon.Box.Max.X,
                "SBARINFO fullscreen 5-digit health must auto-fit cleanly to the right of HEICA0 icon");
        }
    }

    [Fact(DisplayName = "DECORATE-to-ZScript calls coerce omitted default StateLabel, Double, and ClassRef parameters")]
    public void DecorateToZScriptDefaultParams_CoerceStateLabelDoubleAndClassRef()
    {
        const string zscript = """
            version "4.14"

            class CoerceTestWeaponBase : Weapon
            {
                int shotsFired;
                int reloadJumps;
                double lastScale;
                int lastAmmoSeen;

                action state JumpIfOutOfMag(statelabel reloadState = "Reload", double scale = 1, class<Inventory> magType = "Clip")
                {
                    invoker.lastScale = scale;
                    int cnt = magType ? CountInv(magType) : -1;
                    invoker.lastAmmoSeen = cnt;
                    if (cnt < 1)
                        return ResolveState(reloadState);
                    return ResolveState(null);
                }

                action void RecordShot(class<Inventory> magType = "Clip")
                {
                    invoker.shotsFired++;
                    A_TakeInventory(magType, 1, TIF_NOTAKEINFINITE);
                }

                action void RecordReloadJump()
                {
                    invoker.reloadJumps++;
                }
            }
            """;

        const string decorate = """
            ACTOR CoerceTestRifle : CoerceTestWeaponBase
            {
                Weapon.SlotNumber 4
                Weapon.AmmoType1 "Clip"
                Weapon.AmmoUse1 0
                +WEAPON.AMMO_OPTIONAL
                States
                {
                Ready:
                    PISG A 1 A_WeaponReady
                    Loop
                Deselect:
                    PISG A 1 A_Lower
                    Loop
                Select:
                    PISG A 1 A_Raise
                    Loop
                Fire:
                    TNT1 A 0 JumpIfOutOfMag
                    PISG B 1 RecordShot
                    PISG C 1
                    TNT1 A 0 A_ReFire
                    Goto Ready
                Reload:
                    PISG A 2 RecordReloadJump
                    Goto Ready
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(DecorateToZScriptDefaultParams_CoerceStateLabelDoubleAndClassRef),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.Definitions.AddZScriptSource(zscript, "coerce_defaults.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.Definitions.Decorate.AddDecorateDefinitions(new InMemoryTextEntry("DECORATE", decorate));
            });

        var p = world.Player;
        var rt = world.ZScriptRuntime!;
        var def = world.EntityManager.DefinitionComposer.GetByName("CoerceTestRifle")!;
        p.GiveWeapon(def, giveDefaultAmmo: false, autoSwitch: true);
        var wep = p.Inventory.Weapons.GetWeapon("CoerceTestRifle")!;
        p.Weapon = wep;
        p.AnimationWeapon = wep;
        p.PendingWeapon = null;
        wep.FrameState.SetState(p, def, "Ready", warn: false);

        // Give exactly 3 Clip rounds, hold Attack for 40 ticks -> must fire exactly 3 shots and jump to Reload instead of firing infinitely.
        p.Inventory.Remove("Clip", int.MaxValue);
        p.GiveItem(world.EntityManager.DefinitionComposer.GetByName("Clip")!, null, amount: 3, pickupFlash: false);
        for (int t = 0; t < 3; t++)
            world.Tick();

        for (int t = 0; t < 40; t++)
        {
            p.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Attack);
            world.Tick();
        }
        p.TickCommand.Clear();

        var wepObj = rt.WrapWeapon(wep)!;
        wepObj.GetScriptField(wepObj.Class.FindField("shotsFired")!).AsInt().Should().Be(3,
            "DECORATE call to JumpIfOutOfMag with omitted default statelabel=\"Reload\" must jump to Reload when empty");
        wepObj.GetScriptField(wepObj.Class.FindField("reloadJumps")!).AsInt().Should().BeGreaterThan(0,
            "omitted default statelabel=\"Reload\" must resolve to the Reload state");
        wepObj.GetScriptField(wepObj.Class.FindField("lastScale")!).AsDouble().Should().BeApproximately(1.0, 1e-6,
            "omitted default double parameter written as int literal 1 must coerce to 1.0");
        wepObj.GetScriptField(wepObj.Class.FindField("lastAmmoSeen")!).AsInt().Should().Be(0,
            "omitted default class<Inventory>=\"Clip\" must resolve to Clip and observe 0 after emptying");
        p.Inventory.Amount("Clip").Should().Be(0);
    }

    [Fact(DisplayName = "Solo-Net player respawn rebinds GetCurrentAmmo proxies and StatusBar player references")]
    public void SoloNetRespawn_RebindsGetCurrentAmmoAndStatusBarPlayerReferences()
    {
        const string zscript = """
            version "4.14"

            class RespawnAmmoHud : BaseStatusBar
            {
                PlayerPawn plr;
                Ammo Primary;
                Ammo Secondary;
                int lastPrimaryAmt;
                int lastPlrClipAmt;

                override void Tick()
                {
                    if (!plr && CPlayer)
                        plr = PlayerPawn(CPlayer.mo);
                    Super.Tick();
                    [Primary, Secondary] = GetCurrentAmmo();
                    lastPrimaryAmt = Primary ? Primary.Amount : -1;
                    lastPlrClipAmt = plr ? plr.CountInv("Clip") : -1;
                }
            }
            """;

        var world = WorldAllocator.LoadMap(
            "Resources/acs-scripts.zip",
            "acs-scripts.wad",
            "MAP01",
            nameof(SoloNetRespawn_RebindsGetCurrentAmmoAndStatusBarPlayerReferences),
            _ => { },
            IWadType.Doom2,
            cacheWorld: false,
            onBeforeInit: archives =>
            {
                archives.GameInfo.StatusBarClass = "RespawnAmmoHud";
                archives.Definitions.AddZScriptSource(zscript, "respawn_ammo_hud.zs");
                archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                archives.Definitions.FinalizeZScriptAfterDecorate(archives.EntityDefinitionComposer);
            });

        var rt = world.ZScriptRuntime!;
        var sb = rt.StatusBarObject!;
        var fPrimaryAmt = sb.Class.FindField("lastPrimaryAmt")!;
        var fPlrClipAmt = sb.Class.FindField("lastPlrClipAmt")!;
        var fPlr = sb.Class.FindField("plr")!;
        var clipDef = world.EntityManager.DefinitionComposer.GetByName("Clip")!;

        var oldPlayer = world.Player;
        oldPlayer.Inventory.SetOrAddExact(clipDef, 42);
        world.Tick();

        sb.GetScriptField(fPrimaryAmt).AsInt().Should().Be(42);
        sb.GetScriptField(fPlrClipAmt).AsInt().Should().Be(42);

        // Respawn while keeping oldPlayer corpse alive on the map.
        var newPlayer = world.RespawnPlayer(oldPlayer)!;
        newPlayer.Should().NotBeSameAs(oldPlayer);
        newPlayer.Inventory.SetOrAddExact(clipDef, 17);
        oldPlayer.Inventory.SetOrAddExact(clipDef, 99);
        world.Tick();

        (sb.GetScriptField(fPlr).RefVal as ZScriptObject)?.NativeHost.Should().BeSameAs(newPlayer,
            "StatusBar cached PlayerPawn field must rebind to the respawned player while old corpse still exists");
        sb.GetScriptField(fPrimaryAmt).AsInt().Should().Be(17,
            "GetCurrentAmmo() must read live respawned player ammo instead of dead corpse ammo");
        sb.GetScriptField(fPlrClipAmt).AsInt().Should().Be(17);

        // Dispose the old corpse (simulating corpse-queue eviction) and verify HUD ammo does NOT drop to 0!
        world.EntityManager.Destroy(oldPlayer);
        world.Tick();

        sb.GetScriptField(fPrimaryAmt).AsInt().Should().Be(17,
            "GetCurrentAmmo() must not drop to 0 when the pre-respawn corpse is disposed");
        sb.GetScriptField(fPlrClipAmt).AsInt().Should().Be(17);
    }

    [Fact(DisplayName = "Solo-Net Use-respawn does not tick replaced corpse weapon overlays or abort ZScript VM")]
    public void SoloNetUseRespawn_DoesNotTickReplacedCorpseWeaponOverlaysOrAbort()
    {
        const string zscript = """
            version "4.14"

            class OverlayRespawnWeapon : Weapon
            {
                bool activeFlag;
                int overlayTicks;

                Default
                {
                    Weapon.SlotNumber 4;
                    Inventory.MaxAmount 2;
                    +WEAPON.AMMO_OPTIONAL;
                }

                action bool IsFlagSet()
                {
                    return invoker.activeFlag;
                }

                States
                {
                Select:
                    PISG A 0 { A_Overlay(-1000, "LegOverlay"); }
                    PISG A 1 A_Raise;
                    Wait;
                Deselect:
                    PISG A 1 A_Lower;
                    Loop;
                Ready:
                    PISG A 1 A_WeaponReady;
                    Loop;
                Fire:
                    PISG B 2;
                    Goto Ready;
                LegOverlay:
                    TNT1 A 1
                    {
                        if (!IsFlagSet())
                            invoker.overlayTicks++;
                    }
                    Loop;
                }
            }
            """;

        var soloCfg = WorldAllocator.CreateConfig();
        soloCfg.Game.SoloNet.Set(true);

        var memTarget = new NLog.Targets.MemoryTarget("solonet_overlay_respawn") { Layout = "${level}|${message}" };
        var rule = new NLog.Config.LoggingRule("*", NLog.LogLevel.Error, memTarget);
        NLog.LogManager.Configuration ??= new NLog.Config.LoggingConfiguration();
        NLog.LogManager.Configuration.AddTarget(memTarget);
        NLog.LogManager.Configuration.LoggingRules.Add(rule);
        NLog.LogManager.ReconfigExistingLoggers();

        try
        {
            var world = WorldAllocator.LoadMap(
                "Resources/acs-scripts.zip",
                "acs-scripts.wad",
                "MAP01",
                nameof(SoloNetUseRespawn_DoesNotTickReplacedCorpseWeaponOverlaysOrAbort),
                _ => { },
                IWadType.Doom2,
                cacheWorld: false,
                config: soloCfg,
                onBeforeInit: archives =>
                {
                    archives.Definitions.AddZScriptSource(zscript, "overlay_respawn_weapon.zs");
                    archives.Definitions.CompileZScript(archives.EntityDefinitionComposer);
                    archives.Definitions.FinalizeZScriptAfterDecorate(archives.EntityDefinitionComposer);
                });

            var rt = world.ZScriptRuntime!;
            var oldPlayer = world.Player;
            var wepDef = world.EntityManager.DefinitionComposer.GetByName("OverlayRespawnWeapon")!;
            rt.GiveScriptInventory(oldPlayer, "OverlayRespawnWeapon", 2);
            oldPlayer.GiveWeapon(wepDef, giveDefaultAmmo: false, autoSwitch: true, amount: 2);
            var oldWep = oldPlayer.Inventory.Weapons.GetWeapon("OverlayRespawnWeapon")!;
            oldPlayer.Weapon = oldWep;
            oldPlayer.AnimationWeapon = oldWep;
            oldPlayer.PendingWeapon = null;
            oldWep.FrameState.SetState(oldPlayer, wepDef, "Select", warn: false);

            for (int t = 0; t < 15; t++)
                world.Tick();

            var oldWepObj = rt.WrapWeapon(oldWep)!;
            var fTicks = oldWepObj.Class.FindField("overlayTicks")!;
            oldWep.Overlays.Should().ContainKey(-1000);
            oldWepObj.GetScriptField(fTicks).AsInt().Should().BeGreaterThan(0);

            // Verify taking 1 of 2 stacked copies keeps ScriptInstance alive and overlay ticking cleanly.
            oldWep.Amount = 2;
            rt.TakeScriptInventory(oldPlayer, "OverlayRespawnWeapon", 1);
            oldWep.Amount.Should().Be(1);
            oldWepObj.IsDestroyed.Should().BeFalse("taking 1 of 2 stacked weapons must not destroy the live weapon ScriptInstance");
            for (int t = 0; t < 3; t++)
                world.Tick();
            memTarget.Logs.Should().BeEmpty();

            // Kill player, tick while dead, then press Use inside world.Tick() to trigger Solo-Net respawn.
            world.DamageEntity(oldPlayer, null, 500, Helion.World.DamageType.AlwaysApply);
            oldPlayer.IsDead().Should().BeTrue();
            for (int t = 0; t < 5; t++)
                world.Tick();

            oldPlayer.TickCommand.Add(Helion.World.Entities.Players.TickCommands.Use);
            world.Tick();

            var newPlayer = world.Player;
            newPlayer.Should().NotBeSameAs(oldPlayer, "pressing Use while dead in Solo-Net must respawn the player");
            oldPlayer.PlayerState.Should().Be(Helion.World.Entities.Players.PlayerState.Ignore);
            oldPlayer.Weapon.Should().BeNull("replaced corpse must detach its weapon after respawn");
            oldPlayer.AnimationWeapon.Should().BeNull("replaced corpse must detach its AnimationWeapon after respawn");
            oldWep.Overlays.Should().BeEmpty("replaced corpse weapon overlays must be cleared on respawn");

            for (int t = 0; t < 15; t++)
                world.Tick();

            memTarget.Logs.Should().BeEmpty("Solo-Net Use-respawn must not tick replaced corpse overlays on a destroyed weapon ScriptInstance");

            // Taking the last copy of the active weapon cleanly clears overlays and switches away without VM abort.
            var newWep = newPlayer.Inventory.Weapons.GetWeapon("OverlayRespawnWeapon")!;
            var newWepObj = rt.WrapWeapon(newWep)!;
            newWepObj.GetScriptField(fTicks).AsInt().Should().BeGreaterThan(0);
            rt.TakeScriptInventory(newPlayer, "OverlayRespawnWeapon", 1);
            for (int t = 0; t < 5; t++)
                world.Tick();
            memTarget.Logs.Should().BeEmpty("taking the last copy of an active ZScript weapon with overlays must not abort");
        }
        finally
        {
            NLog.LogManager.Configuration?.LoggingRules.Remove(rule);
            NLog.LogManager.Configuration?.RemoveTarget("solonet_overlay_respawn");
            NLog.LogManager.ReconfigExistingLoggers();
        }
    }

    private sealed class InMemoryTextEntry(string path, string content)
        : Helion.Resources.Archives.Entries.Entry(new Helion.Resources.Archives.Entries.EntryPath(path), Helion.Resources.ResourceNamespace.Global, 0)
    {
        private readonly byte[] m_bytes = System.Text.Encoding.UTF8.GetBytes(content);
        public override Helion.Resources.Archives.Archive Parent => null!;
        public override byte[] ReadData() => m_bytes;
        public override byte[] ReadDataAsync() => m_bytes;
        public override Stream GetStream() => new MemoryStream(m_bytes, writable: false);
        public override void ExtractToFile(string path) => File.WriteAllBytes(path, m_bytes);
    }
}
