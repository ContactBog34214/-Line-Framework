using Line.Framework.IO.Events;
using TedToolkit.Annotations.Const;

namespace Line.Framework.IO;

/// <summary>一条解析后的 MIDI 消息（不含窗口/时间，供任意后端复用）。</summary>
[Const(ConstDepth.DEPTH0_OR_GREATER)]
public readonly struct MidiMessage
{
    public MidiMessage(
        MidiMessageType type, int channel, int data1, int data2, ReadOnlyMemory<byte> raw
    )
    {
        Type = type;
        Channel = channel;
        Data1 = data1;
        Data2 = data2;
        Raw = raw;
    }

    public MidiMessageType Type { get; }

    /// <summary>通道 0~15；系统消息为 -1。</summary>
    public int Channel { get; }

    public int Data1 { get; }

    public int Data2 { get; }

    /// <summary>PitchBend 合并 14 位值（0~16383，中心 8192）。</summary>
    public int PitchBendValue => Type == MidiMessageType.PitchBend ? (Data2 << 7) | Data1 : 0;

    /// <summary>原始消息字节。</summary>
    public ReadOnlyMemory<byte> Raw { get; }
}

/// <summary>
/// MIDI 字节流解析器：把任意切分的原始字节解析成消息（支持 running status、
/// SysEx 分段与实时字节）。无状态、无分配（除每条消息的小数组）。
/// <para>
/// 用法：同一个实例持续喂入字节（<see cref="Feed"/>），跨回调被切断的消息会留在内部缓冲里。
/// </para>
/// </summary>
public sealed class MidiStreamParser
{
    /// <summary>SysEx 消息最大字节数：超限视为畸形流，丢弃当前 SysEx 并退出 SysEx 状态。</summary>
    public const int MaxSysExBytes = 64 * 1024;

    private readonly List<byte> pending = new(64);
    private byte runningStatus;
    private bool inSysEx;

    /// <summary>喂入一段原始字节，返回本次解析出的完整消息。</summary>
    public List<MidiMessage> Feed(ReadOnlySpan<byte> bytes)
    {
        List<MidiMessage> result = [];
        foreach (byte b in bytes)
            FeedByte(b, result);
        return result;
    }

    /// <summary>清空解析状态。</summary>
    public void Reset()
    {
        pending.Clear();
        runningStatus = 0;
        inSysEx = false;
    }

    private void FeedByte(byte b, List<MidiMessage> result)
    {
        // 0xFF 是 System Reset：清除 running status、终止进行中的 SysEx 并丢弃未完成消息
        if (b == 0xFF)
        {
            runningStatus = 0;
            pending.Clear();
            inSysEx = false;
            result.Add(new MidiMessage(MidiMessageType.Raw, -1, b, 0, new[] { b }));
            return;
        }

        // 实时消息（0xF8~0xFE）可以插在任意字节之间，单字节、不影响 running status / 当前消息
        if (b >= 0xF8)
        {
            result.Add(new MidiMessage(MidiMessageType.Raw, -1, b, 0, new[] { b }));
            return;
        }

        if (inSysEx)
        {
            if (b >= 0x80 && b != 0xF7)
            {
                // SysEx 内出现新的状态字节（实时字节已在上面提前返回）：终止当前 SysEx
                // （不完整的也按已收到的内容报出），该状态字节按正常消息继续解析，
                // 避免后续整条消息被吞进 SysEx / pending 无限增长。
                if (pending.Count > 0)
                    result.Add(
                        new MidiMessage(MidiMessageType.SysEx, -1, 0, 0, pending.ToArray())
                    );
                pending.Clear();
                inSysEx = false;
            }
            else
            {
                pending.Add(b);
                if (b == 0xF7)
                {
                    result.Add(
                        new MidiMessage(MidiMessageType.SysEx, -1, 0, 0, pending.ToArray())
                    );
                    pending.Clear();
                    inSysEx = false;
                }
                else if (pending.Count > MaxSysExBytes)
                {
                    // 畸形/恶意的未终止 SysEx：丢弃并退出，避免缓冲无限增长耗尽内存
                    pending.Clear();
                    inSysEx = false;
                }
                return;
            }
        }

        if (b >= 0x80)
        {
            // 新的状态字节：丢弃上一条不完整的消息
            pending.Clear();
            // 系统公共/专有消息会取消 running status（实时字节在更上面已提前返回）
            if (b >= 0xF0)
                runningStatus = 0;

            if (b == 0xF0)
            {
                inSysEx = true;
                pending.Add(b);
                return;
            }

            if (b >= 0xF0)
            {
                // 系统公共消息（MTC/Song Position/Song Select/Tune Request 等）
                int len = b switch
                {
                    0xF1 => 1,
                    0xF2 => 2,
                    0xF3 => 1,
                    _ => 0,
                };
                if (len == 0)
                {
                    result.Add(new MidiMessage(MidiMessageType.Raw, -1, b, 0, new[] { b }));
                }
                else
                {
                    pending.Add(b);
                    expectedLength = len;
                    systemStatus = b;
                }
                return;
            }

            runningStatus = b;
            pending.Add(b);
            expectedLength = ChannelMessageDataLength(b);
            systemStatus = 0;
            return;
        }

        // 数据字节
        if (pending.Count == 0)
        {
            if (runningStatus == 0)
            {
                // 无状态的数据字节：无法解析，按 Raw 报告
                result.Add(new MidiMessage(MidiMessageType.Raw, -1, b, 0, new[] { b }));
                return;
            }
            pending.Add(runningStatus);
            expectedLength = ChannelMessageDataLength(runningStatus);
        }

        pending.Add(b);
        if (pending.Count >= 1 + expectedLength)
        {
            result.Add(Complete());
        }
    }

    private int expectedLength;
    private byte systemStatus;

    private static int ChannelMessageDataLength(byte status) =>
        (status & 0xF0) is 0xC0 or 0xD0 ? 1 : 2;

    private MidiMessage Complete()
    {
        byte status = pending[0];
        byte[] raw = pending.ToArray();
        pending.Clear();

        if (status < 0xF0)
        {
            int type = status & 0xF0;
            int channel = status & 0x0F;
            int d1 = raw.Length > 1 ? raw[1] : 0;
            int d2 = raw.Length > 2 ? raw[2] : 0;
            // running status 保留：下一个数据字节继续沿用同一 status
            return new MidiMessage(
                type switch
                {
                    0x80 => MidiMessageType.NoteOff,
                    0x90 => MidiMessageType.NoteOn,
                    0xA0 => MidiMessageType.PolyPressure,
                    0xB0 => MidiMessageType.ControlChange,
                    0xC0 => MidiMessageType.ProgramChange,
                    0xD0 => MidiMessageType.ChannelPressure,
                    0xE0 => MidiMessageType.PitchBend,
                    _ => MidiMessageType.Unknown,
                },
                channel,
                d1,
                d2,
                raw
            );
        }

        // 系统公共消息
        int s1 = raw.Length > 1 ? raw[1] : 0;
        int s2 = raw.Length > 2 ? raw[2] : 0;
        return new MidiMessage(MidiMessageType.Raw, -1, s1, s2, raw);
    }

    /// <summary>根据原始字节缓冲创建 <see cref="MidiEvent"/> 的辅助方法（后端用）。</summary>
    public static MidiEvent ToEvent(
        IWindow window, TimeSpan time, int deviceId, string deviceName, in MidiMessage message
    ) => new(
        window,
        time,
        deviceId,
        deviceName,
        message.Type,
        message.Channel,
        message.Data1,
        message.Data2,
        message.Raw
    );
}
