using System.Buffers.Binary;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CurrenteCalamo;

internal static partial class Program
{
    private static void TestClipboardFormats()
    {
        var settings = new Settings { ClipboardImages = true, Clipboard = true };
        var both = new Hello("A", Device.Source, true, new()) { ClipboardFormats = ClipboardFormats.Offer(settings) };
        var images = new Hello("B", Device.Receiver, false, null)
        {
            ClipboardFormats = ClipboardFormats.Offer(settings with { Clipboard = false, ImageLimitMiB = 48 })
        };
        images.ClipboardFormats.Add("application/unknown", 999);
        var limits = both.CommonFormats(images);
        Check(limits.Count == 1 && limits[ClipboardFormats.Png] == 32 * 1024 * 1024
            && images.CommonFormats(both).Single().Equals(limits.Single()), "only shared types and smaller byte limits");
        Check(ClipboardFormats.Offer(new Settings()).Count == 0
            && both.CommonFormats(new Hello("B", Device.Receiver, true, null)).Count == 0,
            "new formats are opt-in and never sent to legacy peers");
        var text = new TextCodec();
        var data = text.Decode(text.Encode("测试🖊", Packet.MaxText));
        var encode = text.Capture((format, _) => data.Single(d => d.Format == format).Bytes, Packet.MaxText);
        Check(Encoding.UTF8.GetString(encode!().Data.Span) == "测试🖊", "clipboard text codec preserves Unicode");

        var image = new ImageCodec();
        byte[] pixels = [3, 2, 1, 255, 0, 0, 0, 0, 6, 5, 4, 128, 250, 245, 240, 255];
        var bitmap = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        byte[] png = stream.ToArray();
        var formats = image.Decode(png);
        Check(formats.Length == 2 && formats[0].Format == ImageCodec.Png && formats[1].Format == ImageCodec.DibV5
            && formats[1].Bytes.AsSpan(124).SequenceEqual(pixels), "PNG and top-down DIBV5 preserve transparent pixels");
        // Exercise the actual Win32 buffers without opening or replacing the user's clipboard.
        using (var handles = new NativeClipboard.Prepared())
        {
            foreach (var format in formats.Concat(data))
            {
                var handle = handles.Add(format);
                Check(NativeClipboard.ReadBuffer(handle, 1024)!.AsSpan().StartsWith(format.Bytes),
                    $"HGLOBAL round trip for clipboard format {format.Format}");
            }
        }
        var capture = image.Capture((type, _) => formats.FirstOrDefault(d => d.Format == type)?.Bytes, png.Length);
        Check(capture!().Data.Span.SequenceEqual(png), "prefer original PNG at exact size limit");
        Check(image.Encode(new(ImageCodec.Png, [.. png, 0, 1, 2]), png.Length).Span.SequenceEqual(png),
            "trim clipboard allocation padding at IEND");
        var converted = image.Encode(formats[1], 1024);
        Check(image.Decode(converted)[1].Bytes.AsSpan(124).SequenceEqual(pixels), "DIBV5 to PNG round-trip");

        byte[] dib = new byte[48];
        void Set(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(offset), value);
        Set(0, 40);
        Set(4, 1);
        Set(8, 2);
        Set(12, 1 | (24 << 16));
        new byte[] { 1, 2, 3, 0, 4, 5, 6, 0 }.CopyTo(dib, 40);
        var legacy = image.Encode(new(ImageCodec.Dib, dib), 1024);
        Check(image.Decode(legacy)[1].Bytes.AsSpan(124).SequenceEqual(new byte[] { 4, 5, 6, 255, 1, 2, 3, 255 }),
            "bottom-up DIB rows, padding and opaque alpha");

        void Reject(Action test, string reason)
        {
            try { test(); }
            catch (Exception ex) when (ex is InvalidDataException or ClipboardSizeException) { Check(true, reason); return; }
            throw new Exception(reason);
        }
        Reject(() => image.Encode(new(ImageCodec.Dib, dib), 20), "enforce limit after PNG compression");
        Reject(() => image.Encode(new(ImageCodec.Dib, dib[..44]), 1024), "truncated DIB rejected");
        Reject(() => image.Decode(new byte[33]), "bad PNG signature rejected");
        Reject(() => image.Decode(png[..^1]), "truncated PNG rejected");
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), int.MaxValue);
        Reject(() => image.Decode(png), "excessive dimensions rejected before image decoding");
        Reject(() => text.Decode(Encoding.UTF8.GetBytes(Pairing.Display(Pairing.Generate()))),
            "pairing code never accepted as a clipboard part");
    }
}
