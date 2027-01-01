using Line.Framework.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// <see cref="IAudioPlaybackContext"/> 的默认实现：拿一个 <see cref="IAudioSystem"/>，
/// <b>懒创建</b>「默认设备 → 输出端 → 一个总线 Group」。
/// <para>
/// <b>懒创建 + 失败不外抛</b>：很多环境（无音频设备的服务器、CI）建不出设备；
/// 这里只记一次警告并把 <see cref="Available"/> 置 false，调用方（视频控件）就不放声音，
/// 画面照常。也不会因为构造上下文就把整个应用搞挂。
/// </para>
/// </summary>
public sealed class AudioPlaybackContext : IAudioPlaybackContext
{
    private readonly object gate = new();
    private readonly IAudioSystem system;
    private readonly string deviceId;
    private readonly List<IAudioDevice> devices = new();
    private IAudioOutput output;
    private IAudioGroup group;
    private bool tried;
    private bool available;
    private bool disposed;

    /// <param name="system">音频系统。</param>
    /// <param name="deviceId">
    /// 设备 ID；null/空 = 默认设备；多个设备用逗号分隔（多输出，要求同声道数/同采样率）。
    /// </param>
    public AudioPlaybackContext(IAudioSystem system, string deviceId = null)
    {
        this.system = system ?? throw new ArgumentNullException(nameof(system));
        this.deviceId = deviceId;
    }

    public IAudioSystem System => system;

    /// <summary>不可用时的原因（可用时为 null）。</summary>
    public string UnavailableReason { get; private set; }

    /// <summary>实际打开的设备 ID 串（未创建时为传入的 deviceId）。</summary>
    public string DeviceKey =>
        devices.Count > 0 ? string.Join(",", devices.Select(d => d.Info.Id)) : deviceId ?? string.Empty;

    /// <summary>只读当前状态（不触发建设备、不阻塞）。</summary>
    public bool Available
    {
        get
        {
            lock (gate)
                return available;
        }
    }

    public IAudioOutput Output
    {
        get
        {
            lock (gate)
                return output;
        }
    }

    public IAudioGroup Group
    {
        get
        {
            lock (gate)
                return group;
        }
    }

    private Task starting;

    /// <summary>
    /// 在<b>后台线程</b>上打开设备 → 输出端 → 总线 Group（幂等；同一时刻只跑一次）。
    /// <para>
    /// 打开音频设备是阻塞操作（几十到几百毫秒），不能在渲染 / 更新线程上做 ——
    /// 所以这里一律丢到线程池；调用方按帧轮询 <see cref="Available"/>。
    /// </para>
    /// </summary>
    public Task EnsureStartedAsync()
    {
        lock (gate)
        {
            if (disposed)
                return Task.CompletedTask;
            if (available)
                return Task.CompletedTask;
            if (starting != null)
                return starting;
            // 之前失败过：允许重试（例如设备后来插上了）
            tried = false;
            starting = Task.Run(StartCore);
            return starting;
        }
    }

    private void StartCore()
    {
        try
        {
            lock (gate)
            {
                if (disposed || tried)
                    return;
                tried = true;
            }

            // 设备 ID 可逗号分隔多个（多输出）；空 = 默认设备
            var ids = (deviceId ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ids.Length == 0)
                ids = [null];

            // 固定 48kHz 立体声：避免默认 192kHz 的高混音开销；多输出要求各设备格式一致
            var opened = new List<IAudioDevice>(ids.Length);
            foreach (var id in ids)
            {
                opened.Add(
                    system.CreateDevice(
                        new AudioDeviceCreateInfo
                        {
                            DeviceId = id,
                            Channels = 2,
                            SampleRate = 48000,
                        }
                    )
                );
            }
            var newOutput = system.CreateOutput(opened.ToArray());
            var newGroup = newOutput.CreateGroup();

            var stale = false;
            lock (gate)
            {
                if (disposed)
                {
                    stale = true;
                }
                else
                {
                    devices.Clear();
                    devices.AddRange(opened);
                    output = newOutput;
                    group = newGroup;
                    available = true;
                    UnavailableReason = null;
                }
            }

            if (stale)
            {
                // 建的过程中被 Dispose 了：刚建的立刻还回去
                try { newGroup.Dispose(); } catch { }
                try { newOutput.Dispose(); } catch { }
                foreach (var d in opened)
                {
                    try { d.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                available = false;
                UnavailableReason = ex.Message;
                Cleanup();
            }
            Log.Warning(
                $"[AudioPlaybackContext] audio unavailable, sound disabled: {ex.Message}",
                foldKey: "AudioPlaybackContext.Unavailable"
            );
        }
        finally
        {
            lock (gate)
                starting = null;
        }
    }

    /// <summary>释放全部（幂等）。Group / Output 由自己创建，所以自己释放；设备也是。</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            available = false;
        }
        // 关设备也可能阻塞（ma_device_uninit）：丢到线程池，别卡调用方（渲染 / 更新线程）
        Task.Run(() =>
        {
            lock (gate)
                Cleanup();
        });
    }

    private void Cleanup()
    {
        try { group?.Dispose(); } catch { }
        try { output?.Dispose(); } catch { }
        foreach (var d in devices)
        {
            try { d?.Dispose(); } catch { }
        }
        devices.Clear();
        group = null;
        output = null;
    }
}
