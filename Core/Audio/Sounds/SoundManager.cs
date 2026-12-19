using Helion.Geometry.Vectors;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.SoundInfo;
using Helion.Util;
using Helion.Util.Container;
using Helion.Util.Loggers;
using Helion.Util.RandomGenerators;
using Helion.World.Sound;
using System;
using System.Collections.Generic;
using static Helion.Util.Assertion.Assert;

namespace Helion.Audio.Sounds;

public class SoundManager : IDisposable
{
    public event EventHandler<SoundCreatedEventArgs>? SoundCreated;

    public readonly IAudioSourceManager AudioManager;
    private readonly IRandom m_random = new TrueRandom();
    private readonly IAudioSystem m_audioSystem;
    private readonly DynamicArray<WaitingSound> m_sortSounds = new(128);
    private readonly Comparison<WaitingSound> m_waitingSoundDistanceSort = new(WaitingSoundDistanceSort);
    protected int m_maxConcurrentSounds = 32;
    protected int m_sameSoundLimit;
    protected int m_sameSoundWindow;

    protected ArchiveCollection ArchiveCollection;

    // The sounds that are currently playing
    protected readonly SoundList PlayingSounds = new();

    protected bool m_setVelocity;

    // The sounds that are generated in the same gametic that are waiting to be played as a group
    private readonly SoundList m_soundsToPlay = new();

    // Looping sounds that are saved but not currently playing.
    // It's either too far away to hear yet or was bumped by a higher priority sound.
    // These sounds are continually checked if they can be added in to play.
    private readonly WaitingSoundList m_waitingLoopSounds = new();

    public LinkedList<IAudioSource> GetPlayingSounds() => PlayingSounds.ToLinkedList();
    public LinkedList<IAudioSource> GetSoundsToPlay() => m_soundsToPlay.ToLinkedList();
    public LinkedList<WaitingSound> GetWaitingSounds() => m_waitingLoopSounds;
    public bool PlaySound { get; set; } = true;

    public bool HasAudioSystem(IAudioSystem audioSystem) => ReferenceEquals(m_audioSystem, audioSystem);

    public SoundManager(IAudioSystem audioSystem, ArchiveCollection archiveCollection)
    {
        AudioManager = audioSystem.CreateContext();
        ArchiveCollection = archiveCollection;
        m_audioSystem = audioSystem;

        audioSystem.DeviceChanging += AudioSystem_DeviceChanging;
    }

    public IAudioSource? FindBySource(object source)
    {
        IAudioSource? audioSource = FindBySource(source, m_soundsToPlay);
        if (audioSource != null)
            return audioSource;

        return FindBySource(source, PlayingSounds);
    }

    private static IAudioSource? FindBySource(object source, SoundList audioSources)
    {
        if (!audioSources.ContainsSource(source))
            return null;

        var node = audioSources.Head;
        while (node != null)
        {
            if (ReferenceEquals(source, node.AudioDataRef().SoundSource))
                return node;
            node = node.Next;
        }

        return null;
    }

    private void AudioSystem_DeviceChanging(object? sender, EventArgs e)
    {
        ClearSounds();
        AudioManager.DeviceChanging();
    }

    public IEnumerable<EventHandler<SoundCreatedEventArgs>> GetSoundCreatedEventListeners()
    {
        foreach (Delegate del in SoundCreated?.GetInvocationList() ?? [])
        {
            yield return (EventHandler<SoundCreatedEventArgs>)del;
        }
    }

    ~SoundManager()
    {
        ReleaseUnmanagedResources();
        FailedToDispose(this);
    }

    protected virtual void HandleDispose()
    {

    }

    public void Dispose()
    {
        ClearSounds();
        ReleaseUnmanagedResources();
        HandleDispose();

        foreach (Delegate del in SoundCreated?.GetInvocationList() ?? [])
        {
            SoundCreated -= (EventHandler<SoundCreatedEventArgs>)del;
        }

        m_audioSystem.DeviceChanging -= AudioSystem_DeviceChanging;

        GC.SuppressFinalize(this);
    }

    private void ReleaseUnmanagedResources()
    {
        AudioManager.Dispose();
    }

    public void CacheSound(string name)
    {
        SoundInfo? soundInfo = ArchiveCollection.Definitions.SoundInfo.Lookup(name, m_random);
        if (soundInfo != null)
            AudioManager.CacheSound(soundInfo.EntryName);
    }

    public void Pause()
    {
        var node = PlayingSounds.Head;
        while (node != null)
        {
            node.Pause();
            node = node.Next;
        }
    }

    public bool HasPendingSounds => m_soundsToPlay.Head != null;

    public void PlayPendingSounds()
    {
        PlaySounds();
    }

    public void Resume()
    {
        var node = PlayingSounds.Head;
        while (node != null)
        {
            if (!node.IsPlaying() && !node.IsFinished())
                node.Play();
            node = node.Next;
        }
    }

    public void StopSoundBySource(ISoundSource source, SoundChannel channel, string sound) =>
        StopSoundBySource(source, (int)channel, sound);

    public void StopSoundBySource(ISoundSource source, int channelId, string sound)
    {
        bool cleared = false;
        if ((uint)channelId < Constants.MaxSoundChannels)
        {
            cleared = source.TryClearSound(sound, (SoundChannel)channelId, out IAudioSource? clearedSound);
            if (cleared && clearedSound != null)
            {
                StopSound(clearedSound, m_soundsToPlay);
                StopSound(clearedSound, PlayingSounds);
            }
        }

        if (cleared || string.IsNullOrEmpty(sound) || (uint)channelId >= Constants.MaxSoundChannels)
        {
            StopSoundsBySourceAndChannel(source, channelId, sound, m_soundsToPlay);
            StopSoundsBySourceAndChannel(source, channelId, sound, PlayingSounds);
            StopWaitingSoundsBySourceAndChannel(source, channelId, sound, m_waitingLoopSounds);
        }
    }

    private void StopSoundsBySourceAndChannel(ISoundSource source, int channelId, string sound, SoundList audioSources)
    {
        if (!audioSources.ContainsSource(source))
            return;

        var node = audioSources.Head;
        while (node != null)
        {
            var next = node.Next;
            ref var data = ref node.AudioDataRef();
            if (ReferenceEquals(data.SoundSource, source) &&
                data.ChannelId == channelId &&
                (string.IsNullOrEmpty(sound) || data.SoundInfo.Name.Equals(sound, StringComparison.OrdinalIgnoreCase)))
            {
                node.Stop();
                audioSources.RemoveAndFree(node, ArchiveCollection.DataCache);
            }
            node = next;
        }
    }

    private void StopWaitingSoundsBySourceAndChannel(ISoundSource source, int channelId, string sound, WaitingSoundList waitingSounds)
    {
        if (!waitingSounds.TryGetNodes(source, out var single, out var list))
            return;

        if (single != null)
        {
            ref readonly var waiting = ref single.ValueRef;
            if (waiting.SoundParams.EffectiveChannelId == channelId &&
                (string.IsNullOrEmpty(sound) || waiting.SoundInfo.Name.Equals(sound, StringComparison.OrdinalIgnoreCase)))
            {
                waitingSounds.Free(single, ArchiveCollection.DataCache);
            }
            return;
        }

        if (list != null)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var node = list[i];
                ref readonly var waiting = ref node.ValueRef;
                if (waiting.SoundParams.EffectiveChannelId == channelId &&
                    (string.IsNullOrEmpty(sound) || waiting.SoundInfo.Name.Equals(sound, StringComparison.OrdinalIgnoreCase)))
                {
                    waitingSounds.Free(node, ArchiveCollection.DataCache);
                }
            }
        }
    }

    public void StopAllSoundsBySource(ISoundSource source)
    {
        for (int ch = 0; ch < Constants.MaxSoundChannels; ch++)
            StopSoundBySource(source, (SoundChannel)ch, string.Empty);

        StopSoundsBySourceList(source, m_soundsToPlay);
        StopSoundsBySourceList(source, PlayingSounds);
        StopSound(source, m_waitingLoopSounds);
    }

    /// <summary>
    /// Returns true if <paramref name="source"/> already has a sound playing, queued to play,
    /// or waiting to resume in range on <paramref name="channel"/> (optionally matching <paramref name="sound"/>).
    /// </summary>
    public bool IsSourcePlayingSound(ISoundSource source, SoundChannel channel, string? sound = null) =>
        IsSourcePlayingSound(source, (int)channel, sound);

    public bool IsSourcePlayingSound(ISoundSource source, int channelId, string? sound = null)
    {
        if (HasMatchingSound(source, channelId, sound, m_soundsToPlay, checkFinished: false))
            return true;
        if (HasMatchingSound(source, channelId, sound, PlayingSounds, checkFinished: true))
            return true;
        return HasMatchingWaitingSound(source, channelId, sound, m_waitingLoopSounds);
    }

    private bool HasMatchingSound(ISoundSource source, int channelId, string? sound, SoundList audioSources, bool checkFinished)
    {
        if (audioSources.Head == null || !audioSources.ContainsSource(source))
            return false;

        var soundDef = ArchiveCollection.Definitions.SoundInfo;
        var node = audioSources.Head;
        while (node != null)
        {
            if (!checkFinished || !node.IsFinished())
            {
                ref var data = ref node.AudioDataRef();
                if (ReferenceEquals(data.SoundSource, source) &&
                    data.ChannelId == channelId &&
                    (string.IsNullOrEmpty(sound) || soundDef.MatchesSound(sound, data.SoundInfo.Name)))
                {
                    return true;
                }
            }
            node = node.Next;
        }
        return false;
    }

    private bool HasMatchingWaitingSound(ISoundSource source, int channelId, string? sound, WaitingSoundList waitingSounds)
    {
        if (!waitingSounds.TryGetNodes(source, out var single, out var list))
            return false;

        var soundDef = ArchiveCollection.Definitions.SoundInfo;
        if (single != null)
        {
            ref readonly var waiting = ref single.ValueRef;
            return waiting.SoundParams.EffectiveChannelId == channelId &&
                   (string.IsNullOrEmpty(sound) || soundDef.MatchesSound(sound, waiting.SoundInfo.Name));
        }

        if (list != null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                ref readonly var waiting = ref list[i].ValueRef;
                if (waiting.SoundParams.EffectiveChannelId == channelId &&
                    (string.IsNullOrEmpty(sound) || soundDef.MatchesSound(sound, waiting.SoundInfo.Name)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Stops all looping sounds (playing, queued, or waiting out-of-range) owned by <paramref name="source"/>
    /// while leaving any non-looping one-shot sounds untouched.
    /// </summary>
    public void StopLoopingSoundsBySource(ISoundSource source)
    {
        StopLoopingSoundsInList(source, m_soundsToPlay);
        StopLoopingSoundsInList(source, PlayingSounds);
        StopSound(source, m_waitingLoopSounds);
    }

    private void StopLoopingSoundsInList(ISoundSource source, SoundList audioSources)
    {
        if (!audioSources.ContainsSource(source))
            return;

        var node = audioSources.Head;
        while (node != null)
        {
            var next = node.Next;
            ref var data = ref node.AudioDataRef();
            if (data.Loop && ReferenceEquals(data.SoundSource, source))
            {
                source.ClearSound(node, data.SoundChannelType);
                node.Stop();
                audioSources.RemoveAndFree(node, ArchiveCollection.DataCache);
            }
            node = next;
        }
    }

    private void StopSoundsBySourceList(ISoundSource source, SoundList audioSources)
    {
        if (!audioSources.ContainsSource(source))
            return;

        var node = audioSources.Head;
        while (node != null)
        {
            var next = node.Next;
            if (ReferenceEquals(node.AudioDataRef().SoundSource, source))
            {
                node.Stop();
                audioSources.RemoveAndFree(node, ArchiveCollection.DataCache);
            }
            node = next;
        }
    }

    public void SetSoundVolumeBySource(ISoundSource source, SoundChannel channel, float volume, bool allChannels = false) =>
        SetSoundVolumeBySource(source, (int)channel, volume, allChannels);

    public void SetSoundVolumeBySource(ISoundSource source, int channelId, float volume, bool allChannels = false)
    {
        float clamped = Math.Clamp(volume, 0f, 1f);
        SetSoundVolumeInList(source, channelId, clamped, allChannels, m_soundsToPlay);
        SetSoundVolumeInList(source, channelId, clamped, allChannels, PlayingSounds);
    }

    private static void SetSoundVolumeInList(ISoundSource source, int channelId, float volume, bool allChannels, SoundList list)
    {
        var node = list.Head;
        while (node != null)
        {
            ref var data = ref node.AudioDataRef();
            if (ReferenceEquals(data.SoundSource, source) && (allChannels || data.ChannelId == channelId))
            {
                data.Volume = volume;
                node.SetGain(1f);
            }
            node = node.Next;
        }
    }

    public void SetSoundPitchBySource(ISoundSource source, SoundChannel channel, float pitch, bool allChannels = false) =>
        SetSoundPitchBySource(source, (int)channel, pitch, allChannels);

    public void SetSoundPitchBySource(ISoundSource source, int channelId, float pitch, bool allChannels = false)
    {
        float clamped = Math.Clamp(pitch, 0.05f, 8.0f);
        SetSoundPitchInList(source, channelId, clamped, allChannels, m_soundsToPlay);
        SetSoundPitchInList(source, channelId, clamped, allChannels, PlayingSounds);
    }

    private static void SetSoundPitchInList(ISoundSource source, int channelId, float pitch, bool allChannels, SoundList list)
    {
        var node = list.Head;
        while (node != null)
        {
            ref var data = ref node.AudioDataRef();
            if (ReferenceEquals(data.SoundSource, source) && (allChannels || data.ChannelId == channelId))
            {
                node.Pitch = pitch;
                node.SetPitch(pitch);
            }
            node = node.Next;
        }
    }

    protected void StopSound(IAudioSource audioSource, SoundList audioSources)
    {
        var node = audioSources.Head;
        while (node != null)
        {
            if (ReferenceEquals(audioSource, node))
            {
                node.Stop();
                audioSources.RemoveAndFree(node, ArchiveCollection.DataCache);
                return;
            }
            node = node.Next;
        }
    }

    protected void StopSound(ISoundSource soundSource, WaitingSoundList waitingSounds)
    {
        if (!waitingSounds.TryGetNodes(soundSource, out var single, out var list))
            return;

        if (single != null)
        {
            waitingSounds.Free(single, ArchiveCollection.DataCache);
            return;
        }

        if (list != null)
        {
            for (int i = list.Count - 1; i >= 0; i--)
                waitingSounds.Free(list[i], ArchiveCollection.DataCache);
        }
    }

    protected virtual double GetDistanceSquared(ISoundSource soundSource) => 0;

    protected virtual IRandom GetRandom() => m_random;

    protected virtual int GetGameTick() => 0;

    protected void UpdateWaitingSounds()
    {
        if (m_waitingLoopSounds.Count == 0)
            return;

        CollectInRangeWaitingSounds(m_waitingLoopSounds, m_sortSounds);
        if (m_sortSounds.Length == 0)
            return;

        if (m_sortSounds.Length > 1)
            m_sortSounds.Sort(m_waitingSoundDistanceSort);

        var gametick = GetGameTick();
        for (int i = 0; i < m_sortSounds.Count; i++)
        {
            ref var sound = ref m_sortSounds.Data[i];
            var distanceSquared = sound.DistanceSquared;

            if ((IsMaxSoundCount || HitSoundLimit(sound.SoundInfo, gametick)) && !BumpSoundByPriority(sound.Priority, distanceSquared, sound.SoundParams.Attenuation))
                continue;

            var elaspedSeconds = (GetGameTick() - sound.GameTick) / 35f;
            CreateSound(sound.SoundSource, sound.Position, sound.Velocity, sound.OffsetSeconds + elaspedSeconds, sound.SoundInfo.Name, sound.SoundParams, out _);
        }
    }

    private void CollectInRangeWaitingSounds(WaitingSoundList sounds, DynamicArray<WaitingSound> sortSounds)
    {
        sortSounds.Clear();
        var node = sounds.First;
        while (node != null)
        {
            ref readonly var waiting = ref node.ValueRef;
            var distanceSquared = GetDistanceSquared(waiting.SoundSource);
            if (CheckDistance(distanceSquared, waiting.SoundParams.Attenuation, waiting.SoundInfo))
            {
                var copy = waiting;
                copy.DistanceSquared = distanceSquared;
                sortSounds.Add(copy);
            }
            node = node.Next;
        }
    }

    private static int WaitingSoundDistanceSort(WaitingSound x, WaitingSound y)
    {
        return x.DistanceSquared.CompareTo(y.DistanceSquared);
    }

    public void ClearSounds()
    {
        ClearSounds(m_soundsToPlay);
        ClearSounds(PlayingSounds);
        
        LinkedListNode<WaitingSound>? node = m_waitingLoopSounds.First;
        LinkedListNode<WaitingSound> freeNode;
        while (node != null)
        {
            freeNode = node;
            node = node.Next;
            m_waitingLoopSounds.Free(freeNode, ArchiveCollection.DataCache);
        }
        m_waitingLoopSounds.ClearSourceIndex();
        m_sortSounds.ClearReferences();
    }

    private void ClearSounds(SoundList audioSources)
    {
        var node = audioSources.Head;
        while (node != null)
        {
            var nextNode = node.Next;
            node.Stop();
            audioSources.RemoveAndFree(node, ArchiveCollection.DataCache);
            node = nextNode;
        }
    }

    protected void PlaySounds()
    {
        if (m_soundsToPlay.Head == null)
            return;

        if (!PlaySound)
        {
            var clearNode = m_soundsToPlay.Head;
            while (clearNode != null)
            {
                clearNode.Stop();
                m_soundsToPlay.RemoveAndFree(clearNode, ArchiveCollection.DataCache);
                clearNode = clearNode.Next;
            }
            return;
        }

        AudioManager.PlayGroup(m_soundsToPlay);

        var node = m_soundsToPlay.Head;
        while (node != null)
        {
            var nextNode = node.Next;            
            m_soundsToPlay.Remove(node);
            PlayingSounds.Add(node);
            node = nextNode;
        }
    }

    private bool StopSounds(ISoundSource source, SoundInfo soundInfo, in SoundParams soundParams, double distanceSquared, StopSoundOption option)
    {
        var sound = option == StopSoundOption.BySource ? null : soundInfo.Name;
        // Always try to stop looping sounds that are waiting to be in range (this is always checked by source)
        // This does not free up a sound if the limit has been hit
        StopSound(source, soundInfo, soundParams, m_waitingLoopSounds, sound: sound);

        if (StopSound(source, soundInfo, soundParams, option, distanceSquared, m_soundsToPlay, sound: sound))
            return true;
        if (StopSound(source, soundInfo, soundParams, option, distanceSquared, PlayingSounds, sound: sound))
            return true;

        return false;
    }

    private bool StopSound(ISoundSource source, SoundInfo soundInfo, in SoundParams soundParams, StopSoundOption option, double sourceDistanceSquared,
        SoundList audioSources, string? sound = null)
    {
        var furthestDistanceSquared = double.MinValue;
        var priority = GetPriority(source, soundInfo, soundParams);
        var node = audioSources.Head;
        var gametick = GetGameTick();
        IAudioSource? nextNode;
        IAudioSource? furthestNode = null;

        var channelId = soundParams.EffectiveChannelId;
        while (node != null)
        {
            nextNode = node.Next;
            ref var audioData = ref node.AudioDataRef();
            if (!ShouldStopSound(source, priority, channelId, sound,
                audioData.SoundSource, audioData.ChannelId, audioData.SoundInfo.Name, audioData.Priority, option))
            {
                node = nextNode;
                continue;
            }

            if (option == StopSoundOption.ByFurthestSound)
            {
                var currentDistanceSquared = GetDistanceSquared(node.AudioDataRef().SoundSource);
                if (sourceDistanceSquared < currentDistanceSquared && currentDistanceSquared > furthestDistanceSquared)
                {
                    furthestNode = node;
                    furthestDistanceSquared = currentDistanceSquared;
                }
            }
            else
            {
                furthestNode = node;
                break;
            }

            node = nextNode;
        }

        if (furthestNode == null)
            return false;

        ref var furthestAudioData = ref furthestNode.AudioDataRef();
        if (option == StopSoundOption.ByFurthestSound && furthestAudioData.Loop)
        {
            var stopSoundSource = furthestAudioData.SoundSource;
            var stopSoundParams = new SoundParams(stopSoundSource, furthestAudioData.Loop, furthestAudioData.Attenuation, furthestAudioData.Volume,
                channel: furthestAudioData.SoundChannelType, attenuationFactor: furthestAudioData.AttenuationFactor, channelId: furthestAudioData.ChannelId);
            CreateWaitingLoopSound(stopSoundSource, furthestNode.GetPosition().Double, furthestNode.GetVelocity().Double,
                furthestAudioData.SoundInfo, furthestAudioData.Priority, furthestNode.GetOffsetSeconds(), gametick, stopSoundParams);
        }

        furthestNode.Stop();
        audioSources.RemoveAndFree(furthestNode, ArchiveCollection.DataCache);
        return true;
    }

    private bool StopSound(ISoundSource source, SoundInfo soundInfo, in SoundParams soundParams, WaitingSoundList waitingSounds, string? sound = null)
    {
        if (!waitingSounds.TryGetNodes(source, out var single, out var list))
            return false;

        int priority = GetPriority(source, soundInfo, soundParams);
        int channelId = soundParams.EffectiveChannelId;
        if (single != null)
        {
            ref readonly var waiting = ref single.ValueRef;
            int otherPriority = GetPriority(waiting.SoundSource, waiting.SoundInfo, waiting.SoundParams);
            if (!ShouldStopSound(source, priority, channelId, sound,
                waiting.SoundSource, waiting.SoundParams.EffectiveChannelId, waiting.SoundInfo.Name, otherPriority, StopSoundOption.BySource))
                return false;

            waitingSounds.Free(single, ArchiveCollection.DataCache);
            return true;
        }

        if (list != null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var node = list[i];
                ref readonly var waiting = ref node.ValueRef;
                int otherPriority = GetPriority(waiting.SoundSource, waiting.SoundInfo, waiting.SoundParams);
                if (!ShouldStopSound(source, priority, channelId, sound,
                    waiting.SoundSource, waiting.SoundParams.EffectiveChannelId, waiting.SoundInfo.Name, otherPriority, StopSoundOption.BySource))
                    continue;

                waitingSounds.Free(node, ArchiveCollection.DataCache);
                return true;
            }
        }

        return false;
    }

    private static bool ShouldStopSound(ISoundSource source, int priority, int channelId, string? sound, 
        ISoundSource other, int otherChannelId, string otherSound, int otherPriority, StopSoundOption option)
    {
        if (option == StopSoundOption.BySource && !ReferenceEquals(source, other))
            return false;

        if (channelId != otherChannelId || otherPriority < priority)
            return false;

        if (sound == null)
            return true;

        if (sound != otherSound)
            return false;

        return true;
    }

    public virtual IAudioSource? PlayStaticSound(ReadOnlySpan<char> sound, float volume = 1f)
    {
        ISoundSource soundSource = DefaultSoundSource.Default;
        return CreateSound(soundSource, Vec3D.Zero, Vec3D.Zero, 0, sound,
            new SoundParams(soundSource, attenuation: Attenuation.None), out _);
    }

    protected IAudioSource? CreateSound(ISoundSource source, in Vec3D? pos, in Vec3D? velocity, float offset, ReadOnlySpan<char> sound,
        SoundParams soundParams, out SoundInfo? soundInfo)
    {
        Precondition((int)soundParams.Channel < Constants.MaxSoundChannels, "ZDoom extra channel flags unsupported currently");
        soundInfo = GetSoundInfo(source, sound);
        if (soundInfo == null)
            return null;

        SetSoundParams(source, soundInfo, ref soundParams);
        if (soundInfo.Volume != 1f)
            soundParams.Volume = Math.Clamp(soundParams.Volume * soundInfo.Volume, 0f, 1f);

        var gametick = GetGameTick();
        var priority = GetPriority(source, soundInfo, soundParams);
        var distanceSquared = GetDistanceSquared(source);
        if (!CheckDistanceAndPriority(source, pos, velocity, soundInfo, soundParams, priority, 0, gametick, distanceSquared))
            return null;

        int channelId = soundParams.EffectiveChannelId;
        bool allowOverlap = channelId == 0 || soundParams.Overlap;
        var hitSoundLimit = IsMaxSoundCount || HitSoundLimit(soundInfo, gametick);
        if (hitSoundLimit && (allowOverlap || !StopSounds(source, soundInfo, soundParams, distanceSquared, StopSoundOption.BySource)))
        {
            if (!StopSounds(source, soundInfo, soundParams, distanceSquared, StopSoundOption.ByFurthestSound))
            {
                if (soundParams.Loop)
                    CreateWaitingLoopSound(source, pos, velocity, soundInfo, priority, 0, gametick, soundParams);
                return null;
            }
        }

        var audioData = new AudioData(source, soundInfo, soundParams.Channel, soundParams.Attenuation, priority, soundParams.Loop, soundParams.Relative, soundParams.Volume, soundParams.AttenuationFactor, offset, gametick, channelId);
        var audioSource = AudioManager.Create(soundInfo.EntryName, audioData);
        if (audioSource == null)
            return null;

        if (soundParams.Attenuation != Attenuation.None)
        {
            if (pos != null)
                audioSource.SetPosition((float)pos.Value.X, (float)pos.Value.Y, (float)pos.Value.Z);
            if (m_setVelocity && velocity != null)
                audioSource.SetVelocity((float)velocity.Value.X, (float)velocity.Value.Y, (float)velocity.Value.Z);
        }

        if (!allowOverlap)
            StopSounds(source, soundInfo, soundParams, distanceSquared, StopSoundOption.BySource);
        m_soundsToPlay.Add(audioSource);

        source?.SoundCreated(soundInfo, audioSource, soundParams.Channel);
        SoundCreated?.Invoke(this, new SoundCreatedEventArgs() { SoundInfo = soundInfo, SoundParams = soundParams, SoundSource = source});
        return audioSource;
    }

    private bool CheckDistanceAndPriority(ISoundSource source, in Vec3D? pos, in Vec3D? velocity, SoundInfo soundInfo, 
        in SoundParams soundParams, int priority, float offset, int gametick, double distanceSquared)
    {
        var soundTooFar = !CheckDistance(distanceSquared, soundParams.Attenuation, soundInfo);
        if (soundTooFar || SoundPriorityTooLow(source, soundInfo, soundParams, distanceSquared, priority, gametick))
        {
            if (soundTooFar)
                StopSounds(source, soundInfo, soundParams, distanceSquared, StopSoundOption.BySource);

            if (soundParams.Loop)
                CreateWaitingLoopSound(source, pos, velocity, soundInfo, priority, offset, 0, soundParams);

            return false;
        }

        return true;
    }

    private void CreateWaitingLoopSound(ISoundSource source, in Vec3D? pos, in Vec3D? velocity, SoundInfo soundInfo,
        int priority, float offset, int gameTick, in SoundParams soundParams)
    {
        int channelId = soundParams.EffectiveChannelId;
        if (channelId != 0 && !soundParams.Overlap)
            StopWaitingSoundsBySourceAndChannel(source, channelId, string.Empty, m_waitingLoopSounds);

        var loopSound = new WaitingSound(source, pos, velocity, soundInfo, priority, offset, gameTick, soundParams);
        m_waitingLoopSounds.AddTracked(ArchiveCollection.DataCache.GetWaitingSoundNode(loopSound));
        if ((uint)channelId < Constants.MaxSoundChannels)
            source.SoundCreated(soundInfo, null, soundParams.Channel);
    }

    protected virtual void SetSoundParams(ISoundSource source, SoundInfo info, ref SoundParams soundParams)
    {
        // To be overridden if needed.
    }

    private bool SoundPriorityTooLow(ISoundSource source, SoundInfo soundInfo, in SoundParams soundParams, double distanceSquared, int priority, int gametick)
    {
        if (!IsMaxSoundCount)
            return false;

        // Check if this sound will remove a sound by its source first, then check bumping by priority
        bool allowOverlap = soundParams.EffectiveChannelId == 0 || soundParams.Overlap;
        return HitSoundLimit(soundInfo, gametick) || ((allowOverlap || !StopSounds(source, soundInfo, soundParams, distanceSquared, StopSoundOption.BySource)) && 
            !BumpSoundByPriority(priority, distanceSquared, soundParams.Attenuation));
    }

    private bool HitSoundLimit(SoundInfo soundInfo, int gametick)
    {
        if (soundInfo.Limit <= 0 && m_sameSoundLimit <= 0)
            return false;

        var soundCount = GetSoundCount(soundInfo, gametick);
        if (soundInfo.Limit > 0 && soundCount >= soundInfo.Limit)
            return true;

        if (m_sameSoundLimit > 0 && soundCount >= m_sameSoundLimit)
            return true;

        return false;
    }

    private bool IsMaxSoundCount => m_soundsToPlay.Count + PlayingSounds.Count >= m_maxConcurrentSounds;

    private bool BumpSoundByPriority(int priority, double distanceSquared, Attenuation attenuation)
    {
        if (BumpSoundByPriority(priority, distanceSquared, attenuation, m_soundsToPlay))
            return true;
        if (BumpSoundByPriority(priority, distanceSquared, attenuation, PlayingSounds))
            return true;

        return false;
    }

    private bool BumpSoundByPriority(int priority, double distanceSquared, Attenuation attenuation, SoundList audioSources)
    {
        int lowestPriority = 0;
        double farthestDistanceSquared = 0;
        IAudioSource? lowestPriorityNode = null;
        IAudioSource? node = audioSources.Head;
        IAudioSource? nextNode;
        while (node != null)
        {
            nextNode = node.Next;
            ref var audioData = ref node.AudioDataRef();
            if (audioData.Attenuation != Attenuation.None && audioData.Priority > lowestPriority)
            {
                var checkDistanceSquared = GetDistanceSquared(audioData.SoundSource);
                if (checkDistanceSquared > farthestDistanceSquared)
                {
                    lowestPriorityNode = node;
                    lowestPriority = audioData.Priority;
                    farthestDistanceSquared = checkDistanceSquared;
                }
            }

            node = nextNode;
        }

        if (lowestPriorityNode != null && priority <= lowestPriority && (distanceSquared < farthestDistanceSquared || attenuation == Attenuation.None))
        {
            AddWaitingSoundFromBumpedSound(lowestPriorityNode);
            lowestPriorityNode.Stop();
            audioSources.RemoveAndFree(lowestPriorityNode, ArchiveCollection.DataCache);
            return true;
        }

        return false;
    }

    protected void AddWaitingSoundFromBumpedSound(IAudioSource audioSource)
    {
        ref var audioData = ref audioSource.AudioDataRef();
        if (!audioData.Loop)
            return;

        var soundParams = new SoundParams(audioData.SoundSource, true, audioData.Attenuation, audioData.Volume,
            channel: audioData.SoundChannelType, attenuationFactor: audioData.AttenuationFactor, channelId: audioData.ChannelId);
        CreateWaitingLoopSound(audioData.SoundSource, audioSource.GetPosition().Double, audioSource.GetVelocity().Double, audioData.SoundInfo,
            audioData.Priority, audioSource.GetOffsetSeconds(), GetGameTick(), soundParams);
    }

    protected virtual int GetPriority(ISoundSource soundSource, SoundInfo soundInfo, SoundParams soundParams)
    {
        return 1;
    }

    protected static bool CheckDistance(double distanceSquared, Attenuation attenuation, SoundInfo? soundInfo = null)
    {
        if (attenuation == Attenuation.None)
            return true;

        double maxDistance = soundInfo != null && soundInfo.RolloffMaxDistance > Constants.MaxSoundDistance
            ? soundInfo.RolloffMaxDistance
            : Constants.MaxSoundDistance;
        return distanceSquared <= maxDistance * maxDistance;
    }

    protected virtual SoundInfo? GetSoundInfo(ISoundSource? source, ReadOnlySpan<char> sound)
    {
        return ArchiveCollection.Definitions.SoundInfo.Lookup(sound, GetRandom());
    }

    public int GetSoundCount(SoundInfo? soundInfo, int gametick)
    {
        if (soundInfo == null)
            return 0;

        int count = 0;
        var node = PlayingSounds.Head;

        while (node != null)
        {
            if (soundInfo == node.AudioDataRef().SoundInfo && CheckSoundWindow(node, gametick))
                count++;

            node = node.Next;
        }

        node = m_soundsToPlay.Head;
        while (node != null)
        {
            if (soundInfo == node.AudioDataRef().SoundInfo && CheckSoundWindow(node, gametick))
                count++;

            node = node.Next;
        }

        return count;
    }

    private bool CheckSoundWindow(IAudioSource audio, int gametick)
    {
        if (m_sameSoundWindow == 0)
            return true;

        if (gametick - audio.AudioDataRef().GameTick <= m_sameSoundWindow)
            return true;

        return false;
    }

    public virtual void Update()
    {
        AudioManager.Tick();

        UpdateWaitingSounds();
        PlaySounds();

        if (PlayingSounds.Count == 0)
            return;

        IAudioSource? node = PlayingSounds.Head;
        IAudioSource? nextNode;
        while (node != null)
        {
            nextNode = node.Next;
            if (node.IsFinished())
                PlayingSounds.RemoveAndFree(node, ArchiveCollection.DataCache);
            node = nextNode;
        }
    }
}
