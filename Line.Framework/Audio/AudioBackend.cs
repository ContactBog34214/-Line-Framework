using Line.Framework;
using ManagedBass;

namespace Line.Framework.Audio;

public sealed class AudioBackend : IDisposable
{
    private readonly static List<AudioBackend> ActiveAudioBackends = [];
    public readonly static List<int> bassInit = [];
    private void AudioLoop()
    {
        while (ActiveAudioBackends.Count != 0)
        {
            Thread.Sleep(500);
        }
        Bass.Free();
        bassInit.Clear();
    }
    private static Thread AudioThread = null;
    public AudioBackend()
    {
        AudioThread ??= new(AudioLoop);
        ActiveAudioBackends.Add(this);

        if (!AudioThread.IsAlive)
            AudioThread.Start();
    }
    public List<DeviceInfo> GetDevices()
    {
        List<DeviceInfo> res = [];
        int num = Bass.DeviceCount;
        for (int i = 0; i < num; i++) res.Add(Bass.GetDeviceInfo(i));
        return res;
    }
    public void Dispose()
    {
        foreach (var i in (int[])[.. Channels])
        {
            ReleaseStream(i);
        }
        ActiveAudioBackends.Remove(this);
    }
    public int CreateStream(Stream stream, long Offset = 0, long Length = 0, BassFlags bassFlags = BassFlags.Default)
    {
        stream.Position = 0;
        using var MemStr = new MemoryStream();
        stream.CopyTo(MemStr);
        byte[] bytes = MemStr.ToArray();
        int channel = Bass.CreateStream(
        bytes,
        Offset,
        Length,
        bassFlags);

        if (channel == 0)
            throw new InvalidOperationException(
                $"BASS CreateStream failed: {Bass.LastError}");
        Channels.Add(channel);

        return channel;
    }
    public int CreateStream(byte[] bytes, long Offset = 0, long Length = 0, BassFlags bassFlags = BassFlags.Default)
    {
        int channel = Bass.CreateStream(
        bytes,
        Offset,
        Length,
        bassFlags);

        if (channel == 0)
            throw new InvalidOperationException(
                $"BASS CreateStream failed: {Bass.LastError}");
        Channels.Add(channel);

        return channel;
    }
    public void ReleaseStream(int StreamId)
    {
        if (Bass.StreamFree(StreamId))
            Channels.Remove(StreamId);
        else
        {
            throw new BassException(Bass.LastError);
        }
    }
    public List<int> Channels { get; } = [];
}