using ManagedBass;

namespace Line.Framework.Audio;

public sealed class Audio
{
    internal int StreamId { get; init; } = 0;
    public PlayState State
    {
        get
        {
            return Bass.ChannelIsActive(StreamId) switch
            {
                PlaybackState.Playing => PlayState.Playing,
                PlaybackState.Paused => PlayState.Paused,
                _ => PlayState.Stopped
            };
        }
    }
    public void Play(bool Restart = false)
    {
        if (State == PlayState.Playing) return;
        if (!Bass.ChannelPlay(StreamId, Restart)) throw new BassException(Bass.LastError);
    }
    public void Pause()
    {
        if (!Bass.ChannelPause(StreamId)) throw new BassException(Bass.LastError);
    }
    public void Stop()
    {
        if (!Bass.ChannelStop(StreamId)) throw new BassException(Bass.LastError);
    }
    public TimeSpan Position
    {
        get
        {
            long position = Bass.ChannelGetPosition(StreamId);

            if (position < 0)
                return TimeSpan.Zero;

            return TimeSpan.FromSeconds(
                Bass.ChannelBytes2Seconds(StreamId, position));
        }

        set
        {
            long position = Bass.ChannelSeconds2Bytes(
                StreamId,
                value.TotalSeconds);

            if (position < 0 || !Bass.ChannelSetPosition(StreamId, position))
                throw new InvalidOperationException(
                    $"BASS seek failed: {Bass.LastError}");
        }
    }
    public TimeSpan Length
    {
        get
        {
            long length = Bass.ChannelGetLength(StreamId);

            if (length < 0)
                return TimeSpan.Zero;

            return TimeSpan.FromSeconds(
                Bass.ChannelBytes2Seconds(StreamId, length));
        }
    }
}