using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Audio;
using Line.Framework.Virtual.Audio;

namespace Line.Framework.Default.Audio;

/// <summary>
/// miniaudio 可选的输出后端（数值与 miniaudio 的 ma_backend 枚举一致）。
/// <para>
/// 各平台可用的后端不同：Windows 用 WASAPI/DirectSound/WinMM，macOS/iOS 用 CoreAudio，
/// Android 用 AAudio/OpenSL ES，Linux 用 PulseAudio/ALSA/JACK。
/// 默认顺序由平台决定（见 <see cref="DefaultBackends"/>）。
/// </para>
/// </summary>
public enum MiniaudioBackend
{
    /// <summary>WASAPI（Windows Vista+）。</summary>
    WASAPI = 0,

    /// <summary>DirectSound（Windows XP+）。</summary>
    DirectSound = 1,

    /// <summary>WinMM（Windows 95+）。</summary>
    WinMM = 2,

    /// <summary>Core Audio（macOS / iOS）。</summary>
    CoreAudio = 3,

    /// <summary>sndio（OpenBSD）。</summary>
    Sndio = 4,

    /// <summary>audio(4)（NetBSD / OpenBSD）。</summary>
    Audio4 = 5,

    /// <summary>OSS（FreeBSD）。</summary>
    Oss = 6,

    /// <summary>PulseAudio（兼容 pipewire-pulse）。</summary>
    PulseAudio = 7,

    /// <summary>ALSA。</summary>
    Alsa = 8,

    /// <summary>JACK。</summary>
    Jack = 9,

    /// <summary>AAudio（Android 8+）。</summary>
    AAudio = 10,

    /// <summary>OpenSL ES（Android，API 16+）。</summary>
    OpenSl = 11,

    /// <summary>Web Audio（Emscripten）。</summary>
    WebAudio = 12,

    /// <summary>自定义后端。</summary>
    Custom = 13,

    /// <summary>空后端（无音频 I/O，调试/测试用）。</summary>
    Null = 14,
}

/// <summary>
/// miniaudio 音频系统（Default 自带后端）。
/// <para>
/// 薄后端：设备 I/O 与解码走 miniaudio，混音树 / 相对增益 / dB / 插件复用核心的
/// <see cref="SoftwareAudioSystem"/>（由设备回调驱动渲染，无静音混音线程）。
/// </para>
/// <para>
/// <b>多后端</b>：每个后端一个 <c>ma_context</c>，按构造时给定的顺序探测可用后端
///（默认按平台：Windows → WASAPI → DirectSound → WinMM；macOS/iOS → CoreAudio；
/// Android → AAudio → OpenSL ES；Linux → PulseAudio → ALSA → JACK；
/// 可用环境变量 <c>LF_AUDIO_BACKEND</c> 或构造参数改）。
/// 设备标识是 <c>后端:设备名</c>（如 <c>PulseAudio:Default</c>、<c>ALSA:Default</c>、<c>WASAPI:Default</c>）。
/// </para>
/// <para>
/// <b>进程级引擎共享</b>：每个后端的 context 用静态引用计数管理——第一个用到它的系统
/// 创建时初始化，最后一个释放时销毁。
/// </para>
/// <para>能力：<see cref="AudioCapabilities.DspPlugins"/>；不支持多输出与 tempo。</para>
/// </summary>
public sealed class MiniaudioAudioSystem : SoftwareAudioSystem
{
    private static readonly object engineGate = new();
    private static readonly Dictionary<int, (IntPtr Context, int RefCount)> sharedContexts = new();

    private readonly List<IntPtr> contexts = new();
    private readonly List<MiniaudioBackend> backends = new();
    private readonly HashSet<MiniaudioAudioDevice> lostDevices = new();
    private Thread lostClockThread;
    private bool disposed;

    /// <summary>本系统可用的后端名（按优先级，如 "PulseAudio" / "PulseAudio+ALSA"）。</summary>
    public string BackendName => string.Join("+", backends.Select(DisplayName));

    private bool loopbackAvailable;

    public override AudioCapabilities Capabilities =>
        AudioCapabilities.DspPlugins
        | AudioCapabilities.Capture
        | AudioCapabilities.MultiOutput
        | (loopbackAvailable ? AudioCapabilities.Loopback : AudioCapabilities.None);

    /// <summary>
    /// 检测是否有系统回环（monitor）输入源：只有 PulseAudio 后端提供（名称含 monitor）。
    /// ALSA / JACK 只当 capture 设备用，没有系统声音回环，因此不声明 Loopback 能力。
    /// </summary>
    private bool DetectLoopbackSource()
    {
        byte[] nameBuf = new byte[256];
        for (int c = 0; c < contexts.Count; c++)
        {
            if (backends[c] != MiniaudioBackend.PulseAudio)
                continue;
            IntPtr ctx = contexts[c];
            int count = MiniaudioNative.lf_ma_device_count(ctx, 1);
            for (int i = 0; i < count; i++)
            {
                if (MiniaudioNative.lf_ma_device_info(ctx, 1, i, nameBuf, nameBuf.Length, out _) == 0)
                    continue;
                string n = ReadName(nameBuf);
                if (n.Contains("monitor", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    public MiniaudioAudioSystem()
        : this(null) { }

    /// <summary>
    /// 用指定的后端列表创建系统（按顺序探测，不可用的跳过）。
    /// <paramref name="backends"/> 为 null 时读环境变量 <c>LF_AUDIO_BACKEND</c>
    ///（逗号分隔，如 <c>alsa</c> 或 <c>alsa,pulseaudio</c>），再否则默认
    /// PulseAudio → ALSA → JACK。
    /// </summary>
    public MiniaudioAudioSystem(IEnumerable<MiniaudioBackend> backends)
        : base(autoClock: false)
    {
        List<MiniaudioBackend> wanted = backends?.Distinct().ToList() ?? ResolveDefaultBackends();
        if (wanted.Count == 0)
            wanted = DefaultBackends();

        lock (engineGate)
        {
            foreach (var b in wanted)
            {
                int key = (int)b;
                if (sharedContexts.TryGetValue(key, out var entry))
                {
                    sharedContexts[key] = (entry.Context, entry.RefCount + 1);
                    contexts.Add(entry.Context);
                    this.backends.Add(b);
                    continue;
                }

                IntPtr ctx = MiniaudioNative.lf_ma_context_create_backend(key);
                if (ctx == IntPtr.Zero)
                    continue;

                sharedContexts[key] = (ctx, 1);
                contexts.Add(ctx);
                this.backends.Add(b);
            }
        }

        if (contexts.Count == 0)
        {
            base.Dispose();
            throw new InvalidOperationException("没有可用的 miniaudio 后端。");
        }

        loopbackAvailable = DetectLoopbackSource();
    }

    private static List<MiniaudioBackend> ResolveDefaultBackends()
    {
        string env = Environment.GetEnvironmentVariable("LF_AUDIO_BACKEND");
        if (!string.IsNullOrWhiteSpace(env))
        {
            List<MiniaudioBackend> list = [];
            foreach (var part in env.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryParseBackend(part, out var b))
                    list.Add(b);
                else
                    throw new ArgumentException($"LF_AUDIO_BACKEND 里有不认识的后端：{part}");
            }
            if (list.Count > 0)
                return list;
        }
        return DefaultBackends();
    }

    /// <summary>
    /// 按当前平台选默认后端优先级（miniaudio 各平台可用的后端不同）：
    /// Windows → WASAPI → DirectSound → WinMM；macOS/iOS → CoreAudio；
    /// Android → AAudio → OpenSL ES；其余（Linux 等）→ PulseAudio → ALSA → JACK。
    /// </summary>
    private static List<MiniaudioBackend> DefaultBackends()
    {
        if (OperatingSystem.IsWindows())
            return [MiniaudioBackend.WASAPI, MiniaudioBackend.DirectSound, MiniaudioBackend.WinMM];
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsTvOS())
            return [MiniaudioBackend.CoreAudio];
        if (OperatingSystem.IsAndroid())
            return [MiniaudioBackend.AAudio, MiniaudioBackend.OpenSl];
        return [MiniaudioBackend.PulseAudio, MiniaudioBackend.Alsa, MiniaudioBackend.Jack];
    }

    private static bool TryParseBackend(string text, out MiniaudioBackend backend)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "pulse":
            case "pulseaudio":
                backend = MiniaudioBackend.PulseAudio;
                return true;
            case "alsa":
                backend = MiniaudioBackend.Alsa;
                return true;
            case "jack":
                backend = MiniaudioBackend.Jack;
                return true;
            case "wasapi":
                backend = MiniaudioBackend.WASAPI;
                return true;
            case "directsound":
            case "dsound":
                backend = MiniaudioBackend.DirectSound;
                return true;
            case "winmm":
                backend = MiniaudioBackend.WinMM;
                return true;
            case "coreaudio":
            case "core":
                backend = MiniaudioBackend.CoreAudio;
                return true;
            case "aaudio":
                backend = MiniaudioBackend.AAudio;
                return true;
            case "opensl":
            case "opensles":
            case "opensl_es":
                backend = MiniaudioBackend.OpenSl;
                return true;
            case "sndio":
                backend = MiniaudioBackend.Sndio;
                return true;
            case "audio4":
                backend = MiniaudioBackend.Audio4;
                return true;
            case "oss":
                backend = MiniaudioBackend.Oss;
                return true;
            case "webaudio":
                backend = MiniaudioBackend.WebAudio;
                return true;
            case "null":
                backend = MiniaudioBackend.Null;
                return true;
            default:
                backend = default;
                return false;
        }
    }

    private static string DisplayName(MiniaudioBackend backend) =>
        backend switch
        {
            MiniaudioBackend.WASAPI => "WASAPI",
            MiniaudioBackend.DirectSound => "DirectSound",
            MiniaudioBackend.WinMM => "WinMM",
            MiniaudioBackend.CoreAudio => "CoreAudio",
            MiniaudioBackend.PulseAudio => "PulseAudio",
            MiniaudioBackend.Alsa => "ALSA",
            MiniaudioBackend.Jack => "JACK",
            MiniaudioBackend.AAudio => "AAudio",
            MiniaudioBackend.OpenSl => "OpenSL ES",
            _ => backend.ToString(),
        };

    private static bool TryParseDisplayName(string text, out MiniaudioBackend backend)
    {
        foreach (MiniaudioBackend b in Enum.GetValues<MiniaudioBackend>())
        {
            if (string.Equals(DisplayName(b), text, StringComparison.OrdinalIgnoreCase))
            {
                backend = b;
                return true;
            }
        }
        return TryParseBackend(text, out backend);
    }

    public override IReadOnlyList<AudioDeviceInfo> GetDevices() => EnumerateDevices(capture: false);

    public override IReadOnlyList<AudioDeviceInfo> GetInputDevices() => EnumerateDevices(capture: true);

    private List<AudioDeviceInfo> EnumerateDevices(bool capture)
    {
        List<AudioDeviceInfo> result = [];
        byte[] nameBuf = new byte[256];
        int dir = capture ? 1 : 0;

        for (int c = 0; c < contexts.Count; c++)
        {
            IntPtr ctx = contexts[c];
            string backendName = DisplayName(backends[c]);

            // 每个后端首先提供一个「默认设备」入口。
            result.Add(
                new AudioDeviceInfo
                {
                    Id = $"{backendName}:Default",
                    Name = "Default",
                    IsDefault = true,
                    IsEnabled = true,
                }
            );

            int count = MiniaudioNative.lf_ma_device_count(ctx, dir);
            var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                if (MiniaudioNative.lf_ma_device_info(ctx, dir, i, nameBuf, nameBuf.Length, out int isDefault) == 0)
                    continue;
                string name = ReadName(nameBuf);
                if (string.IsNullOrEmpty(name) || name == "Default")
                    continue;

                // 同名设备用 #2、#3… 后缀区分（否则两台同名设备 ID 相同、只能选到第一台）。
                occurrences.TryGetValue(name, out int occ);
                occ++;
                occurrences[name] = occ;

                result.Add(
                    new AudioDeviceInfo
                    {
                        Id = FormatDeviceId(backendName, name, occ),
                        Name = name,
                        IsDefault = isDefault != 0,
                        IsEnabled = true,
                    }
                );
            }
        }
        return result;
    }

    /// <summary>设备标识：<c>后端:设备名</c>；同一后端内同名设备第 n（n≥2）台追加 <c>#n</c>。</summary>
    private static string FormatDeviceId(string backendName, string name, int occurrence1Based) =>
        occurrence1Based <= 1 ? $"{backendName}:{name}" : $"{backendName}:{name}#{occurrence1Based}";

    private static string ReadName(byte[] buf)
    {
        int len = Array.IndexOf(buf, (byte)0);
        if (len < 0)
            len = buf.Length;
        return Encoding.UTF8.GetString(buf, 0, len);
    }

    public override IAudioDevice CreateDevice(AudioDeviceCreateInfo info = null)
    {
        // 未指定设备（默认设备）：按后端优先级依次尝试 —— 某个后端 context 建得起来、
        // 但默认设备打不开时（被独占等），继续试后面的后端，而不是直接失败。
        // 指定了 DeviceId 则只试它指定的那一个后端。
        if (string.IsNullOrWhiteSpace(info?.DeviceId) && backends.Count > 1)
        {
            Exception first = null;
            for (int i = 0; i < backends.Count; i++)
            {
                try
                {
                    return CreateDeviceOnBackend(
                        contexts[i],
                        -1,
                        $"{DisplayName(backends[i])}:Default",
                        "Default",
                        info
                    );
                }
                catch (Exception ex)
                {
                    first ??= ex;
                }
            }

            throw first ?? new InvalidOperationException("miniaudio 打开默认设备失败：所有后端都不可用。");
        }

        ResolveDevice(info?.DeviceId, false, out IntPtr context, out _, out int deviceIndex, out string id, out string name);
        return CreateDeviceOnBackend(context, deviceIndex, id, name, info);
    }

    private MiniaudioAudioDevice CreateDeviceOnBackend(
        IntPtr context,
        int deviceIndex,
        string id,
        string name,
        AudioDeviceCreateInfo info
    )
    {
        MiniaudioAudioDevice device;
        lock (Sync)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(MiniaudioAudioSystem));

            device = new MiniaudioAudioDevice(this, context, deviceIndex, id, name, info);
            devices.Add(device);
        }

        // 启动放在锁外：miniaudio 启动时可能立刻触发数据回调，而回调要拿系统锁。
        try
        {
            device.Start();
        }
        catch
        {
            device.Dispose();
            throw;
        }
        return device;
    }

    public override IAudioInput CreateInput(AudioDeviceCreateInfo info = null)
    {
        ResolveDevice(info?.DeviceId, true, out IntPtr context, out _, out int deviceIndex, out string id, out string name);

        MiniaudioAudioInput input;
        lock (Sync)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(MiniaudioAudioSystem));

            input = new MiniaudioAudioInput(this, context, deviceIndex, id, name, info);
            inputs.Add(input);
        }
        return input;
    }

    /// <summary>把 "Backend:设备名" 解析成 context 与后端内下标（-1 = 默认设备）。</summary>
    private void ResolveDevice(
        string deviceId,
        bool capture,
        out IntPtr context,
        out int backendIndex,
        out int deviceIndex,
        out string resolvedId,
        out string name
    )
    {
        string backendPart = null;
        string devicePart = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            int colon = deviceId.IndexOf(':');
            if (colon <= 0)
                throw new ArgumentException($"设备标识格式应为 后端:设备名，如 PulseAudio:Default（收到 {deviceId}）。", nameof(deviceId));
            backendPart = deviceId[..colon].Trim();
            devicePart = deviceId[(colon + 1)..].Trim();
        }

        if (backendPart == null)
        {
            backendIndex = 0;
        }
        else
        {
            if (!TryParseDisplayName(backendPart, out var backend) || !backends.Contains(backend))
                throw new ArgumentException($"本系统未启用后端 {backendPart}（可用：{BackendName}）。", nameof(deviceId));
            backendIndex = backends.IndexOf(backend);
        }

        context = contexts[backendIndex];
        string backendName = DisplayName(backends[backendIndex]);

        if (string.IsNullOrEmpty(devicePart) || string.Equals(devicePart, "Default", StringComparison.OrdinalIgnoreCase))
        {
            deviceIndex = -1;
            resolvedId = $"{backendName}:Default";
            name = "Default";
            return;
        }

        // 在该后端枚举出的设备里按标识找下标（同名设备用 #2/#3 区分，与枚举时的算法一致）。
        byte[] nameBuf = new byte[256];
        int dir = capture ? 1 : 0;
        int count = MiniaudioNative.lf_ma_device_count(context, dir);
        string wanted = $"{backendName}:{devicePart}";
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            if (MiniaudioNative.lf_ma_device_info(context, dir, i, nameBuf, nameBuf.Length, out _) == 0)
                continue;
            string candidate = ReadName(nameBuf);
            if (string.IsNullOrEmpty(candidate))
                continue;
            occurrences.TryGetValue(candidate, out int occ);
            occ++;
            occurrences[candidate] = occ;

            string candidateId = FormatDeviceId(backendName, candidate, occ);
            if (string.Equals(candidateId, wanted, StringComparison.Ordinal))
            {
                deviceIndex = i;
                resolvedId = candidateId;
                name = candidate;
                return;
            }
        }
        throw new ArgumentException($"后端 {backendName} 下找不到设备 {devicePart}。", nameof(deviceId));
    }

    /// <summary>
    /// 设备丢失：加入静音时钟集合。时钟线程按真实时间推进丢失设备所属 Output 的
    /// 混音（丢弃输出），让播放位置/结束事件照常推进，恢复时无需额外对齐。
    /// </summary>
    internal void BeginLostClock(MiniaudioAudioDevice device)
    {
        lock (Sync)
        {
            if (disposed)
                return;
            lostDevices.Add(device);
            if (lostClockThread == null || !lostClockThread.IsAlive)
            {
                lostClockThread = new Thread(LostClockLoop)
                {
                    IsBackground = true,
                    Name = "MiniaudioAudio.LostClock",
                };
                lostClockThread.Start();
            }
        }
    }

    /// <summary>设备恢复或释放：移出静音时钟集合（集合空时线程自行退出）。</summary>
    internal void EndLostClock(MiniaudioAudioDevice device)
    {
        lock (Sync)
            lostDevices.Remove(device);
    }

    private void LostClockLoop()
    {
        Stopwatch sw = Stopwatch.StartNew();
        double last = sw.Elapsed.TotalSeconds;
        while (!disposed)
        {
            Thread.Sleep(10);
            double now = sw.Elapsed.TotalSeconds;
            double dt = now - last;
            last = now;
            if (dt <= 0)
                continue;

            lock (Sync)
            {
                if (disposed || lostDevices.Count == 0)
                    return;

                // 同一个 Output 下可能有多台丢失设备：按 Output 去重，只推进一次。
                // SilentClock 内部会判断该 Output 是否还有活跃设备驱动 —— 有的话不推进
                // （避免同一棵混音树既被活跃设备回调推进、又被静音时钟推进）。
                HashSet<VirtualAudioOutput> outputs = null;
                foreach (var device in lostDevices.ToArray())
                {
                    var output = FindOutputForDevice(device);
                    if (output == null)
                        continue;
                    outputs ??= [];
                    outputs.Add(output);
                }

                if (outputs != null)
                    foreach (var output in outputs)
                        output.SilentClock(dt);
            }
        }
    }

    /// <summary>
    /// 从文件路径创建文件 Channel（miniaudio 后端自己的便捷方法，不在 <see cref="IAudioSystem"/> 契约里；
    /// 契约只按 Stream / byte[] 创建）。按需渐进解码文件内容。
    /// </summary>
    public IAudioChannel CreateChannel(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到音频文件。", path);
        return CreateFileChannel(MiniaudioDecodeStream.OpenFile(path));
    }

    public override IAudioChannel CreateChannel(Stream stream)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return CreateChannel(ms.ToArray());
    }

    public override IAudioChannel CreateChannel(byte[] data)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));

        return CreateFileChannel(MiniaudioDecodeStream.OpenMemory(data));
    }

    public override IAudioChannel CreateChannel(Stream pcm, AudioFormat format, int channels, int sampleRate)
    {
        if (pcm == null)
            throw new ArgumentNullException(nameof(pcm));
        _ = format.BytesPerSample(); // 校验格式有效

        lock (Sync)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(MiniaudioAudioSystem));
            MiniaudioChannel channel = new(this, pcm, format, channels, sampleRate);
            this.channels.Add(channel);
            return channel;
        }
    }

    public override IAudioChannel CreateChannel(byte[] pcm, AudioFormat format, int channels, int sampleRate)
    {
        if (pcm == null)
            throw new ArgumentNullException(nameof(pcm));
        return CreateChannel(new MemoryStream(pcm, writable: false), format, channels, sampleRate);
    }

    private IAudioChannel CreateFileChannel(MiniaudioDecodeStream decodeStream)
    {
        lock (Sync)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(MiniaudioAudioSystem));
            MiniaudioFileChannel channel = new(
                this,
                decodeStream,
                decodeStream.Channels,
                decodeStream.SampleRate,
                decodeStream.TotalFrames
            );
            channels.Add(channel);
            return channel;
        }
    }

    public override void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        base.Dispose();

        lock (engineGate)
        {
            foreach (var ctx in contexts)
            {
                foreach (var key in sharedContexts.Keys.ToList())
                {
                    var entry = sharedContexts[key];
                    if (entry.Context != ctx)
                        continue;
                    if (entry.RefCount > 1)
                        sharedContexts[key] = (entry.Context, entry.RefCount - 1);
                    else
                    {
                        sharedContexts.Remove(key);
                        MiniaudioNative.lf_ma_context_destroy(entry.Context);
                    }
                }
            }
            contexts.Clear();
            backends.Clear();
        }
    }
}
