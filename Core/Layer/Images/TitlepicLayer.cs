using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Helion.Audio;
using Helion.Graphics;
using Helion.Render.Common.Renderers;
using Helion.Resources;
using Helion.Resources.Archives;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Archives.Entries;
using Helion.Util.Extensions;
using Helion.Util.Timing;
using Helion.Window;

namespace Helion.Layer.Images;

public partial class TitlepicLayer : IGameLayer
{
    private static readonly Regex UdmfTextureRegex = new(@"texture(?:middle|top|bottom)\s*=\s*""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly GameLayerManager m_parent;
    private readonly ArchiveCollection m_archiveCollection;
    private readonly IAudioSystem m_audioSystem;
    private readonly Stopwatch m_stopwatch = new();
    private readonly bool m_usingTitleMapBackdrop;
    private IList<string> m_pages;
    private TimeSpan m_pageDuration;
    private int m_pageIndex;
    private bool m_initRenderPages;

    private bool ShouldDarken => m_parent.MenuLayer != null;

    public TitlepicLayer(GameLayerManager parent, ArchiveCollection archiveCollection, IAudioSystem audioSystem)
    {
        m_parent = parent;
        m_archiveCollection = archiveCollection;
        m_audioSystem = audioSystem;
        m_pageDuration = TimeSpan.FromSeconds(archiveCollection.Definitions.MapInfoDefinition.GameDefinition.TitleTime);

        m_stopwatch.Start();
        string backdrop = ResolveTitleBackdrop(archiveCollection, out m_usingTitleMapBackdrop);
        List<string> pages = [backdrop];
        if (!m_usingTitleMapBackdrop)
            pages.AddRange(archiveCollection.Definitions.MapInfoDefinition.GameDefinition.InfoPages);
        m_pages = pages;

        PlayMusic(m_audioSystem);
    }

    public static string ResolveTitleBackdrop(ArchiveCollection archiveCollection) =>
        ResolveTitleBackdrop(archiveCollection, out _);

    public static string ResolveTitleBackdrop(ArchiveCollection archiveCollection, out bool fromTitleMap)
    {
        fromTitleMap = false;
        string defaultTitlePage = archiveCollection.GameInfo.TitlePage;
        Entry? titleEntry = archiveCollection.Entries.FindByName(defaultTitlePage);
        if (titleEntry != null && titleEntry.Parent.ArchiveType == ArchiveType.None)
            return defaultTitlePage;

        var titleMap = archiveCollection.GetMapEntryCollection("TITLEMAP");
        if (titleMap?.Textmap == null)
            return defaultTitlePage;

        string textmap = titleMap.Textmap.ReadDataAsString();
        if (string.IsNullOrEmpty(textmap))
            return defaultTitlePage;

        HashSet<string> candidates = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in UdmfTextureRegex.Matches(textmap))
        {
            string tex = match.Groups[1].Value.Trim();
            if (tex.Length == 0 || tex == "-" ||
                tex.StartsWith("STARTAN", StringComparison.OrdinalIgnoreCase) ||
                tex.Equals("TM_BLACK", StringComparison.OrdinalIgnoreCase) ||
                tex.Equals("BLACK", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            candidates.Add(tex);
        }

        string? bestTex = null;
        long bestScore = -1;
        foreach (string tex in candidates)
        {
            Entry? texEntry = archiveCollection.Entries.FindByName(tex);
            if (texEntry == null || texEntry.Parent.ArchiveType != ArchiveType.None)
                continue;

            var img = archiveCollection.ImageRetriever.Get(tex, ResourceNamespace.Undefined);
            if (img == null || img.Width < 160 || img.Height < 100)
                continue;

            // Prefer large opaque backdrop artwork (e.g. TM_BACK 1920x1080) over smoke/overlay textures.
            long area = (long)img.Width * img.Height;
            long score = area;
            if (tex.Contains("BACK", StringComparison.OrdinalIgnoreCase) ||
                tex.Contains("TITLE", StringComparison.OrdinalIgnoreCase))
            {
                score += area;
            }
            if (img.HasPartialAlpha())
                score /= 2;

            if (score > bestScore)
            {
                bestScore = score;
                bestTex = tex;
            }
        }

        if (bestTex != null)
        {
            fromTitleMap = true;
            return bestTex;
        }

        return defaultTitlePage;
    }

    public static string ResolveTitleMusic(ArchiveCollection archiveCollection)
    {
        string defaultTitlePage = archiveCollection.GameInfo.TitlePage;
        Entry? titleEntry = archiveCollection.Entries.FindByName(defaultTitlePage);
        bool hasPwadTitlePic = titleEntry != null && titleEntry.Parent.ArchiveType == ArchiveType.None;

        if (!hasPwadTitlePic)
        {
            var titleMapInfo = archiveCollection.Definitions.MapInfoDefinition.MapInfo.GetMap("TITLEMAP").MapInfo;
            if (!string.IsNullOrWhiteSpace(titleMapInfo?.Music))
                return archiveCollection.Definitions.Language.GetMessage(titleMapInfo.Music);
        }

        string entryName = archiveCollection.Definitions.MapInfoDefinition.GameDefinition.TitleMusic;
        return archiveCollection.Definitions.Language.GetMessage(entryName);
    }

    private void PlayMusic(IAudioSystem audioSystem)
    {
        string entryName = ResolveTitleMusic(m_archiveCollection);
        Entry? entry = FindNonEmptyMusicEntry(m_archiveCollection, entryName);
        if (entry == null)
            return;

        audioSystem.Music.Play(entry, MusicPlayerOptions.None);
    }

    private static Entry? FindNonEmptyMusicEntry(ArchiveCollection archiveCollection, string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
            return null;

        Entry? musicNs = archiveCollection.Entries.FindByNamespace(entryName, ResourceNamespace.Music, noFallback: true);
        if (musicNs != null && musicNs.ReadData().Length > 0)
            return musicNs;

        Entry? candidate = archiveCollection.Entries.FindByName(entryName);
        if (candidate != null && candidate.ReadData().Length > 0)
            return candidate;

        // Handle name collisions with 0-byte map marker lumps (e.g. root "TitleMap" MP3 vs titlemap.wad "TITLEMAP" marker)
        Entry? fallback = null;
        foreach (var archive in archiveCollection.AllArchives)
        {
            foreach (var e in archive.Entries)
            {
                if (!e.Path.Name.Equals(entryName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (e.ReadData().Length > 0)
                    fallback = e;
            }
        }

        return fallback;
    }

    public void HandleInput(IConsumableInput input)
    {
        // No input handled here.
    }

    public void RunLogic(TickerInfo tickerInfo)
    {
        // No logic to run.
    }

    public void Render(IHudRenderContext hud)
    {
        if (!m_initRenderPages)
        {
            m_initRenderPages = true;
            m_pages = LayerUtil.GetRenderPages(hud, m_pages, true);
        }

        string image = m_pages[m_pageIndex];
        float aspectDivisor = 1.2f;
        if (hud.Textures.TryGet(image, out var handle) &&
            (m_usingTitleMapBackdrop || (handle.Dimension.Width >= 640 && handle.Dimension.AspectRatio >= 1.5f)))
        {
            aspectDivisor = 1.0f;
        }

        // MenuLayer draws its own backdrop dim pass, so avoid stacking a second darken pass here.
        if (hud.RenderFullscreenImage(image, aspectRatioDivisor: aspectDivisor) && ShouldDarken && m_parent.MenuLayer == null)
        {
            (int width, int height) = hud.Dimension;
            hud.FillBox((0, 0, width, height), Color.Black, alpha: 0.5f);
        }

        if (m_pages.Count > 1)
            CheckCycle();
    }

    private void CheckCycle()
    {
        if (m_stopwatch.Elapsed < m_pageDuration)
            return;

        m_pageIndex++;
        m_pageIndex %= m_pages.Count;
        m_stopwatch.Restart();

        if (m_pageIndex == 0)
        {
            m_pageDuration = TimeSpan.FromSeconds(m_archiveCollection.Definitions.MapInfoDefinition.GameDefinition.TitleTime);
            PlayMusic(m_audioSystem);
        }
        else
        {
            m_pageDuration = TimeSpan.FromSeconds(m_archiveCollection.Definitions.MapInfoDefinition.GameDefinition.PageTime);
        }
    }

    public void Dispose()
    {
        // Nothing to dispose.
    }
}
