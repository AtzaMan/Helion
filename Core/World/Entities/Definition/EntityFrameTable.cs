using Helion.Util;
using Helion.World.Entities.Definition.States;
using System;
using System.Collections.Generic;
using static Helion.Dehacked.DehackedDefinition;

namespace Helion.World.Entities.Definition;

public class EntityFrameTable
{
    private readonly Dictionary<string, FrameSet> m_frameSets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> m_spriteNameToIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> m_indexToSpriteName = [];
    private int m_spriteIndex;
    private bool m_vileHealFrameSet;
    private EntityFrame? m_vileHealFrame;
    private int m_bloodIndex = -1;

    // Lookup for dehacked
    // e.g. key = "zombieman::spawn", "shotgunguy:missile"
    public Dictionary<string, FrameSet> FrameSets => m_frameSets;
    // Master frame table
    public List<EntityFrame> Frames = [];
    // Lookup by vanilla frame index
    public Dictionary<int, EntityFrame> VanillaFrameMap = [];

    public int ClosetLookFrameIndex;
    public int ClosetChaseFrameIndex;

    public EntityFrame? GetVileHealFrame()
    {
        if (m_vileHealFrameSet)
            return m_vileHealFrame;

        m_vileHealFrameSet = true;
        VanillaFrameMap.TryGetValue((int)ThingState.VILE_HEAL1, out m_vileHealFrame);
        return m_vileHealFrame;
    }

    public int GetBloodFrameIndex()
    {
        if (m_bloodIndex != -1)
            return m_bloodIndex;

        m_bloodIndex = Constants.NullFrameIndex;
        if (VanillaFrameMap.TryGetValue((int)ThingState.BLOOD1, out var frame))
            m_bloodIndex = frame.MasterFrameIndex;
        return m_bloodIndex;
    }

    public int GetSpriteIndex(string spriteName)
    {
        if (!m_spriteNameToIndex.TryGetValue(spriteName, out int spriteIndex))
        {
            spriteIndex = m_spriteIndex;
            m_spriteNameToIndex[spriteName] = spriteIndex;
            m_indexToSpriteName.Add(spriteName);
            m_spriteIndex++;
        }

        return spriteIndex;
    }

    public bool TryGetSpriteIndex(string spriteName, out int spriteIndex) =>
        m_spriteNameToIndex.TryGetValue(spriteName, out spriteIndex);

    public string? GetSpriteName(int spriteIndex) =>
        (uint)spriteIndex < (uint)m_indexToSpriteName.Count ? m_indexToSpriteName[spriteIndex] : null;

    public int SpriteIndexCount => m_spriteNameToIndex.Count;

    public int InvisibleSpriteIndex => m_spriteNameToIndex.TryGetValue(Constants.InvisibleSprite, out int index) ? index : -1;

    public void AddFrame(EntityFrame entityFrame, bool mapVanillaFrame = true)
    {
        entityFrame.MasterFrameIndex = Frames.Count;
        Frames.Add(entityFrame);
        if (mapVanillaFrame)
            VanillaFrameMap[entityFrame.VanillaIndex] = entityFrame;
        entityFrame.SpriteIndex = GetSpriteIndex(entityFrame.Sprite);
    }

    public void AddCustomFrames()
    {
        EntityFrame entityFrame = new(this, Constants.InvisibleSprite, 0, 16, EntityFrameProperties.Default, EntityActionFunctions.A_ClosetLook, 0, string.Empty);
        AddFrame(entityFrame, false);
        entityFrame.NextFrameIndex = entityFrame.MasterFrameIndex;
        ClosetLookFrameIndex = entityFrame.MasterFrameIndex;

        entityFrame = new(this, Constants.InvisibleSprite, 0, 16, EntityFrameProperties.Default, EntityActionFunctions.A_ClosetChase, 0, string.Empty);
        AddFrame(entityFrame, false);
        entityFrame.NextFrameIndex = entityFrame.MasterFrameIndex;
        ClosetChaseFrameIndex = entityFrame.MasterFrameIndex;
    }
}
