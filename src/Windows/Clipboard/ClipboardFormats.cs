using System.Text;

namespace CurrenteCalamo;

internal sealed record NativeData(uint Format, byte[] Bytes);

// The application allowlist. Only these codecs can be advertised, read or written.
internal static class ClipboardFormats
{
    public const string Text = "text/plain", Png = "image/png";
    private static readonly (IClipboardCodec Codec, Func<Settings, int> Limit)[] Allowed =
    [
        (new TextCodec(), s => s.Clipboard ? Packet.MaxText : 0),
        (new ImageCodec(), s => s.ClipboardImages ? s.ImageLimitMiB * 1024 * 1024 : 0)
    ];

    public static Dictionary<string, int> Offer(Settings settings) =>
        Allowed.Where(f => f.Limit(settings) > 0).ToDictionary(f => f.Codec.MimeType, f => f.Limit(settings));

    public static IEnumerable<IClipboardCodec> Select(IReadOnlyDictionary<string, int> negotiated) =>
        Allowed.Select(f => f.Codec).Where(c => negotiated.ContainsKey(c.MimeType));
}

internal interface IClipboardCodec
{
    string MimeType { get; }
    Func<ClipboardPart>? Capture(Func<uint, int, byte[]?> read, int limit);
    NativeData[] Decode(ReadOnlyMemory<byte> data);
}

internal abstract class ClipboardCodec<T>(string mimeType) : IClipboardCodec where T : class
{
    public string MimeType => mimeType;

    // The returned encoder owns its snapshot and runs after CloseClipboard.
    public Func<ClipboardPart>? Capture(Func<uint, int, byte[]?> read, int limit)
    {
        var snapshot = Read(read, limit);
        return snapshot == null ? null : () => new(MimeType, Encode(snapshot, limit));
    }

    protected abstract T? Read(Func<uint, int, byte[]?> read, int limit);
    internal abstract ReadOnlyMemory<byte> Encode(T value, int limit);
    public abstract NativeData[] Decode(ReadOnlyMemory<byte> data);
}

internal sealed class TextCodec() : ClipboardCodec<string>(ClipboardFormats.Text)
{
    private const uint UnicodeText = 13;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool Eligible(string? text) => !string.IsNullOrEmpty(text)
        && !text.Contains('\0') && Encoding.UTF8.GetByteCount(text) <= Packet.MaxText
        && !Pairing.Valid(Pairing.Normalize(text));

    protected override string? Read(Func<uint, int, byte[]?> read, int limit)
    {
        byte[]? bytes = read(UnicodeText, (limit + 1) * 2);
        if (bytes == null) return null;
        string text = Encoding.Unicode.GetString(bytes);
        int end = text.IndexOf('\0');
        return end switch { 0 => null, > 0 => text[..end], _ => throw new InvalidDataException() };
    }

    internal override ReadOnlyMemory<byte> Encode(string value, int limit)
    {
        if (!Eligible(value) || Utf8.GetByteCount(value) > limit) throw new InvalidDataException();
        return Utf8.GetBytes(value);
    }

    public override NativeData[] Decode(ReadOnlyMemory<byte> data)
    {
        string text = Utf8.GetString(data.Span);
        if (!Eligible(text)) throw new InvalidDataException();
        return [new(UnicodeText, Encoding.Unicode.GetBytes(text + "\0"))];
    }
}
