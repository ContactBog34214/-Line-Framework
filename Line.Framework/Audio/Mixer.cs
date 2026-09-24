using Line.Framework.Types;
using ManagedBass;

namespace Line.Framework.Audio;

public sealed class Mixer : IDisposable
{
    public Mixer()
    {
        Device = -1;
        SwitchDevice(-1);
    }
    public DynamicValue<double> Volume { get; set; } = 1;
    public DynamicValue<int> Device
    {
        get; set
        {
            field?.OnChange -= SwitchDevice;
            field = value;
            field?.OnChange += SwitchDevice;
            SwitchDevice(field?.Value ?? -1);
        }
    }
    public List<Audio> Audios { get; } = [];
    private readonly AudioBackend backend = new();
    private void SwitchDevice(int DeviceId)
    {
        if(!AudioBackend.bassInit.Contains(DeviceId))Bass.Init(DeviceId);
        foreach (var i in Audios)
        {
            try
            {
                Bass.ChannelSetDevice(i.StreamId, DeviceId);
            }
            catch (Exception ex)
            {
                Log.Error($"{ex}");
            }
        }
    }
    public List<DeviceInfo> GetDeviceInfos() => backend.GetDevices();
    public void Dispose()
    {
        backend.Dispose();
    }
    public Audio CreateAudio(Stream stream)
    {
        Audio audio = new()
        {
            StreamId = backend.CreateStream(stream, 0, stream.Length),
        };
        Audios.Add(audio);
        return audio;
    }
    public Audio CreateAudio(byte[] bytes)
    {
        Audio audio = new()
        {
            StreamId = backend.CreateStream(bytes, 0, bytes.Length),
        };
        Audios.Add(audio);
        return audio;
    }
}