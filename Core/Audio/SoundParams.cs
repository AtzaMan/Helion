using Helion.Resources.Definitions.SoundInfo;
using Helion.World.Sound;

namespace Helion.Audio;

// TODO these values are all test values that sound ok for now
public struct SoundParams
{
    public const float MaxVolume = 1.0f;
    public const float DefaultRolloff = 2.5f;
    public const float DefaultReference = 296.0f;
    public const float DefaultMaxDistance = 1752.0f;
    public const float DefaultRadius = 32.0f;

    private SoundChannel m_channel;
    private int m_channelIdPlusOne;

    public ISoundSource SoundSource { get; set; }
    public bool Loop { get; set; }
    public bool Relative { get; set; }
    public float Volume { get; set; }
    public float AttenuationFactor { get; set; }
    public Attenuation Attenuation { get; set; }
    public SoundType SoundType { get; set; }
    public SoundChannel Channel
    {
        get => m_channel;
        set
        {
            m_channel = value;
            m_channelIdPlusOne = 0;
        }
    }
    public int ChannelId
    {
        get => m_channelIdPlusOne > 0 ? m_channelIdPlusOne - 1 : (int)m_channel;
        set
        {
            if (value >= 0)
            {
                m_channel = ChannelForId(value);
                m_channelIdPlusOne = value + 1;
            }
            else
            {
                m_channelIdPlusOne = 0;
            }
        }
    }
    public SoundContext Context { get; set; }
    public bool Overlap { get; set; }

    public int EffectiveChannelId => m_channelIdPlusOne > 0 ? m_channelIdPlusOne - 1 : (int)m_channel;

    public static SoundChannel ChannelForId(int channelId) =>
        (uint)channelId < Util.Constants.MaxSoundChannels ? (SoundChannel)channelId : SoundChannel.Default;

    public SoundParams(ISoundSource soundSource, bool loop = false, Attenuation attenuation = Attenuation.Default, float volume = MaxVolume,
        SoundType type = SoundType.Default, SoundChannel channel = SoundChannel.Default, SoundContext context = default, float attenuationFactor = 1f,
        bool overlap = false, int channelId = -1)
    {
        SoundSource = soundSource;
        Attenuation = attenuation;
        Volume = volume;
        Loop = loop;
        SoundType = type;
        if (channelId >= 0)
        {
            m_channel = ChannelForId(channelId);
            m_channelIdPlusOne = channelId + 1;
        }
        else
        {
            m_channel = channel;
            m_channelIdPlusOne = 0;
        }
        Context = context;
        AttenuationFactor = attenuationFactor;
        Overlap = overlap;
    }
}
