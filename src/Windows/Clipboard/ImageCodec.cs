using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CurrenteCalamo;

internal sealed class ClipboardSizeException : Exception;

internal sealed class ImageCodec() : ClipboardCodec<NativeData>(ClipboardFormats.Png)
{
    internal const uint Dib = 8, DibV5 = 17;
    internal static readonly uint Png = NativeClipboard.RegisterClipboardFormat("PNG");
    private const int V5Size = 124, MaxPixels = 32 * 1024 * 1024;
    private const int MaxDib = MaxPixels * 4 + V5Size;

    protected override NativeData? Read(Func<uint, int, byte[]?> read, int limit)
    {
        if (Png != 0 && read(Png, limit) is { } png) return new(Png, png);
        // Windows can synthesize a DIB for CF_BITMAP. Never copy an HBITMAP handle.
        if (read(DibV5, MaxDib) is { } v5) return new(DibV5, v5);
        if (read(Dib, MaxDib) is { } dib) return new(Dib, dib);
        return null;
    }

    private static void CheckDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new InvalidDataException();
        if ((long)width * height > MaxPixels) throw new ClipboardSizeException();
    }

    private static int PngLength(ReadOnlySpan<byte> bytes)
    {
        // Check IHDR before asking WIC to allocate the decoded bitmap.
        if (bytes.Length < 33 || bytes[0] != 0x89 || !bytes[1..8].SequenceEqual("PNG\r\n\u001a\n"u8)
            || BinaryPrimitives.ReadInt32BigEndian(bytes[8..]) != 13
            || !bytes[12..16].SequenceEqual("IHDR"u8)) throw new InvalidDataException();
        CheckDimensions(BinaryPrimitives.ReadInt32BigEndian(bytes[16..]),
            BinaryPrimitives.ReadInt32BigEndian(bytes[20..]));
        // GlobalSize may include allocator padding. Only transfer the actual PNG.
        for (int pos = 33; pos <= bytes.Length - 12;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes[pos..]);
            if (length < 0 || length > bytes.Length - pos - 12) throw new InvalidDataException();
            if (length == 0 && bytes.Slice(pos + 4, 4).SequenceEqual("IEND"u8)) return pos + 12;
            pos += length + 12;
        }
        throw new InvalidDataException();
    }

    internal override ReadOnlyMemory<byte> Encode(NativeData value, int limit)
    {
        if (value.Format == Png)
        {
            int length = PngLength(value.Bytes);
            if (length > limit) throw new ClipboardSizeException();
            return value.Bytes.AsMemory(0, length);
        }

        var source = FromDib(value.Bytes);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        if (stream.Length > limit) throw new ClipboardSizeException();
        return stream.GetBuffer().AsMemory(0, (int)stream.Length);
    }

    private static BitmapSource FromDib(byte[] bytes)
    {
        int Field(int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
        if (bytes.Length < 40) throw new InvalidDataException();
        int header = Field(0), width = Field(4), signedHeight = Field(8);
        int depth = Field(12) >> 16, compression = Field(16);
        if (header is not (40 or 108 or V5Size) || bytes.Length < header
            || signedHeight == int.MinValue || (Field(12) & 65535) != 1
            || depth is not (24 or 32) || compression is not (0 or 3)
            || Field(32) != 0 || (header == V5Size && Field(116) != 0))
            throw new InvalidDataException();
        int height = Math.Abs(signedHeight);
        CheckDimensions(width, height);
        int offset = header;
        if (compression == 3) // BI_BITFIELDS, masks follow a BITMAPINFOHEADER or live in V4/V5.
        {
            if (header == 40) offset += 12;
            if (depth != 32 || bytes.Length < offset || Field(40) != 0xff0000
                || Field(44) != 0xff00 || Field(48) != 0xff) throw new InvalidDataException();
        }
        int stride = (width * (depth / 8) + 3) & ~3;
        int length = checked(stride * height);
        if (bytes.Length - offset < length) throw new InvalidDataException();
        bool alpha = depth == 32 && header >= 108 && Field(52) == unchecked((int)0xff000000);
        var format = depth == 24 ? PixelFormats.Bgr24 : alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32;
        var pixels = GC.AllocateUninitializedArray<byte>(length);
        for (int row = 0; row < height; row++)
        {
            int src = signedHeight > 0 ? height - 1 - row : row;
            Buffer.BlockCopy(bytes, offset + src * stride, pixels, row * stride, stride);
        }
        return BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);
    }

    public override NativeData[] Decode(ReadOnlyMemory<byte> data)
    {
        if (PngLength(data.Span) != data.Length) throw new InvalidDataException();
        byte[] png = MemoryMarshal.TryGetArray(data, out var segment) && segment.Array!.Length == data.Length
            ? segment.Array : data.ToArray();
        using var stream = new MemoryStream(png, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        BitmapSource image = decoder.Frames[0];
        int width = image.PixelWidth, height = image.PixelHeight;
        CheckDimensions(width, height);
        if (image.Format != PixelFormats.Bgra32)
            image = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

        int size = width * height * 4;
        byte[] dib = new byte[V5Size + size];
        void Set(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(offset), value);
        Set(0, V5Size);
        Set(4, width);
        Set(8, -height); // top-down
        Set(12, (32 << 16) | 1);
        Set(16, 3); // BI_BITFIELDS
        Set(20, size);
        Set(40, 0xff0000);
        Set(44, 0xff00);
        Set(48, 0xff);
        Set(52, unchecked((int)0xff000000));
        Set(56, 0x73524742); // LCS_sRGB
        Set(108, 4); // LCS_GM_IMAGES
        image.CopyPixels(System.Windows.Int32Rect.Empty, dib, width * 4, V5Size);
        return Png == 0 ? [new(DibV5, dib)] : [new(Png, png), new(DibV5, dib)];
    }
}
