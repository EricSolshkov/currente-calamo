using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace CurrenteCalamo;

internal enum Op : byte { Hello, Heartbeat, Request, Focus, Key, Move, Button, Wheel, Text }

internal readonly record struct Packet(Op Kind, int A = 0, int B = 0, int C = 0, int D = 0, string? Text = null)
{
    public const int MaxText = 256 * 1024;
    private const int Header = 21;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public void Validate()
    {
        var valid = Kind switch
        {
            Op.Hello => Text is { Length: > 0 and <= 2048 },
            Op.Heartbeat => true,
            Op.Request => Enum.IsDefined((Trigger)A) && A != (int)Trigger.Shortcut
                       && B >= 0 && C is >= -1 and <= 65535,
            Op.Focus => Enum.IsDefined((Route)A) && B > 0 && C is >= -1 and <= 65535,
            Op.Key => A is >= 1 and <= 254 && B is >= 0 and <= 65535 && C is >= 0 and <= 3,
            Op.Move => A is >= -100000 and <= 100000 && B is >= -100000 and <= 100000,
            Op.Button => A is >= 1 and <= 5 && B is 0 or 1,
            Op.Wheel => A is >= short.MinValue and <= short.MaxValue && B is 0 or 1,
            Op.Text => Text is { Length: > 0 and <= MaxText } && !Text.Contains('\0'),
            _ => false
        };
        if (!valid || ((Kind is Op.Hello or Op.Text) != (Text != null)))
            throw new InvalidDataException("消息格式不正确");
    }

    public ValueTask WriteAsync(Stream stream, CancellationToken token)
    {
        Validate();
        int length = Text == null ? 0 : Utf8.GetByteCount(Text);
        if (length > MaxText) throw new InvalidDataException("文本过长");
        byte[] bytes = new byte[Header + length];
        bytes[0] = (byte)Kind;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), A);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), B);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), C);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(13), D);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(17), length);
        if (Text != null) Utf8.GetBytes(Text, bytes.AsSpan(Header));
        return stream.WriteAsync(bytes, token);
    }

    public static async ValueTask<Packet> ReadAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[Header];
        await stream.ReadExactlyAsync(header, token);
        int Field(int pos) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(pos));
        var kind = (Op)header[0];
        int size = Field(17);
        int limit = kind switch { Op.Hello => 2048, Op.Text => MaxText, _ => 0 };
        if (size < 0 || size > limit) throw new InvalidDataException("消息长度不正确");
        string? text = null;
        if (size > 0)
        {
            byte[] payload = new byte[size];
            await stream.ReadExactlyAsync(payload, token);
            text = Utf8.GetString(payload);
        }
        var packet = new Packet(kind, Field(1), Field(5), Field(9), Field(13), text);
        packet.Validate();
        return packet;
    }
}

internal sealed record Hello(string Name, Device Device, bool Clipboard, Rules? Rules)
{
    // An absent offer identifies a v1 text-only peer. The old flag still means plain text.
    public Dictionary<string, int>? ClipboardFormats { get; init; }
    public string? ClipboardTicket { get; init; }

    public Dictionary<string, int> CommonFormats(Hello peer)
    {
        var common = new Dictionary<string, int>(StringComparer.Ordinal);
        if (ClipboardFormats == null || peer.ClipboardFormats == null) return common;
        foreach (var (type, limit) in ClipboardFormats)
            if (peer.ClipboardFormats.TryGetValue(type, out int remote) && remote > 0)
                common[type] = Math.Min(limit, remote);
        return common;
    }

    public static async Task<Hello> ExchangeAsync(Stream stream, Hello me, CancellationToken ct)
    {
        await new Packet(Op.Hello, Text: JsonSerializer.Serialize(me)).WriteAsync(stream, ct);
        var message = await Packet.ReadAsync(stream, ct);
        if (message.Kind != Op.Hello) throw new InvalidDataException();
        var other = JsonSerializer.Deserialize<Hello>(message.Text!);
        if (other == null || other.Device == me.Device || !Enum.IsDefined(other.Device)
            || other.Name is not { Length: > 0 and <= 63 }
            || other.Name.Any(ch => !char.IsLetterOrDigit(ch) && ch is not ('-' or '_' or '.'))
            || (other.Device == Device.Source && other.Rules is not { IsValid: true }))
            throw new InvalidDataException("对端设置无效");
        return other;
    }
}
