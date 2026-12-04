using System.Buffers.Binary;
using System.Text;

namespace EasyDevice.Connection.Pokeldn;

/// <summary>pokeldn-pad 1.3.0 的 UART 帧和共享 HID 报文（不是 pokeldn-radio 协议）。</summary>
internal static class PokeldnProtocol
{
    internal const int BaudRate = 921600;
    internal const int MaxBodyLength = 600;
    internal const byte Report = 0x01;
    internal const byte StatusRequest = 0x02;
    internal const byte Command = 0x03;
    internal const byte Result = 0x81;
    internal const byte StatusReply = 0x82;
    internal const byte Stop = 0x13;

    internal static byte[] EncodeReport(SwitchReport report) =>
    [
        (byte)report.Button, (byte)(report.Button >> 8), report.HAT,
        report.LX, report.LY, report.RX, report.RY, 0
    ];

    internal static byte[] GuardReport(byte[] report, PokeldnBlueRetroStatus status)
    {
        byte[] guarded = new byte[14];
        report.CopyTo(guarded, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(guarded.AsSpan(8), status.Session);
        BinaryPrimitives.WriteUInt32LittleEndian(guarded.AsSpan(10), status.FaultGeneration);
        return guarded;
    }

    internal static byte[] Frame(byte kind, ReadOnlySpan<byte> payload)
    {
        if (payload.Length >= MaxBodyLength)
            throw new ArgumentOutOfRangeException(nameof(payload));
        byte[] frame = new byte[payload.Length + 6];
        frame[0] = 0xA5;
        frame[1] = 0x5A;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)(payload.Length + 1));
        frame[4] = kind;
        payload.CopyTo(frame.AsSpan(5));
        int checksum = kind;
        foreach (byte value in payload)
            checksum += value;
        frame[^1] = (byte)checksum;
        return frame;
    }

    internal static PokeldnStatus ParseStatus(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 5 || payload[0] > 1 || (payload.Length > 5 && payload.Length < 14))
            throw new PokeldnProtocolException("pokeldn-pad 返回了无效的状态报文。");
        bool playing = payload.Length >= 14 && payload[5] != 0;
        string version = "";
        PokeldnBlueRetroStatus? blueRetro = null;
        ushort? boots = null;
        PokeldnHidCounters? counters = null;
        PokeldnAKeyCounters? aKeyCounters = null;
        if (payload.Length > 14)
        {
            ReadOnlySpan<byte> text = payload[14..];
            int end = text.IndexOf((byte)0);
            version = Encoding.UTF8.GetString(end < 0 ? text : text[..end]);
            if (end >= 0 && text.Length >= end + 5)
                boots = BinaryPrimitives.ReadUInt16LittleEndian(text[(end + 3)..]);
            if (end >= 0 && text.Length >= end + 17)
            {
                ReadOnlySpan<byte> extension = text[(end + 5)..];
                if (extension[..3].SequenceEqual("BR\u0001"u8))
                    blueRetro = new(extension[3], extension[4], (extension[5] & 1) != 0, (extension[5] & 2) != 0,
                        BinaryPrimitives.ReadUInt16LittleEndian(extension[6..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(extension[8..]));
                if (blueRetro != null && extension.Length >= 36 && extension[12..16].SequenceEqual("HD\u0001\u0000"u8))
                    counters = new(BinaryPrimitives.ReadUInt32LittleEndian(extension[16..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(extension[20..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(extension[24..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(extension[28..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(extension[32..]));
                if (counters != null && extension.Length >= 48 && extension[36..40].SequenceEqual("AK\u0001\u0000"u8))
                    aKeyCounters = new(BinaryPrimitives.ReadUInt32LittleEndian(extension[40..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(extension[44..]));
            }
        }
        return new PokeldnStatus(payload[0] != 0, playing, version, blueRetro, boots, counters, aKeyCounters);
    }
}

internal sealed record PokeldnStatus(bool Mounted, bool Playing, string Version, PokeldnBlueRetroStatus? BlueRetro = null, ushort? Boots = null, PokeldnHidCounters? Counters = null, PokeldnAKeyCounters? AKeyCounters = null)
{
    internal bool InputReady => Mounted && (BlueRetro?.Ready ?? true);
}

internal sealed record PokeldnBlueRetroStatus(byte Phase, byte Fault, bool Ready, bool Drained, ushort Session, uint FaultGeneration);
internal sealed record PokeldnHidCounters(uint RightDown, uint RightUp, uint LeftDown, uint LeftUp, uint Failed);
internal sealed record PokeldnAKeyCounters(uint Down, uint Up);
internal sealed record PokeldnFrame(byte Kind, byte[] Payload);

/// <summary>允许串口分片、粘包和开机日志；校验失败后重新查找帧头。</summary>
internal sealed class PokeldnFrameReader
{
    private readonly List<byte> _buffer = [];

    internal void Reset() => _buffer.Clear();

    internal IEnumerable<PokeldnFrame> Feed(byte[] bytes, int count)
    {
        _buffer.AddRange(bytes.AsSpan(0, count).ToArray());
        List<PokeldnFrame> frames = [];
        while (_buffer.Count >= 2)
        {
            if (_buffer[0] != 0xA5 || _buffer[1] != 0x5A)
            {
                _buffer.RemoveAt(0);
                continue;
            }
            if (_buffer.Count < 4)
                break;
            int length = _buffer[2] | (_buffer[3] << 8);
            if (length is < 1 or > PokeldnProtocol.MaxBodyLength)
            {
                _buffer.RemoveAt(0);
                continue;
            }
            if (_buffer.Count < length + 5)
                break;
            int checksum = 0;
            for (int i = 4; i < length + 4; i++)
                checksum += _buffer[i];
            if ((byte)checksum != _buffer[length + 4])
            {
                _buffer.RemoveAt(0);
                continue;
            }
            frames.Add(new PokeldnFrame(_buffer[4], _buffer.GetRange(5, length - 1).ToArray()));
            _buffer.RemoveRange(0, length + 5);
        }
        return frames;
    }
}