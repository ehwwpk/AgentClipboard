using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgentClip;

internal static class ImageCodec
{
    // Serializing WIC work bounds the number of large decoded surfaces in this process.
    private static readonly object DecodeGate = new();
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();

    internal static ClipError Invalid(string subject) =>
        new("invalid_format", $"The {subject} representation is malformed or unsupported.", "Copy the source again or export a standard PNG, Unicode text or local file.");
    internal static ClipError TooLarge() =>
        new("payload_too_large", "The data exceeds an effective size or dimension limit.", "Reduce the source size or configure a suitable local policy.");

    internal static long WorkingLimit(Policy p)
    {
        long runtime = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return runtime > 0 ? Math.Min(p.MaxNativeWorkingBytes, runtime / 4) : p.MaxNativeWorkingBytes;
    }

    internal static void CheckWorking(long bytes, Policy p)
    {
        if (bytes > WorkingLimit(p)) throw new ClipError("payload_too_large",
            "The complete operation would exceed the native working-memory budget.",
            "Use a smaller image or stage a narrower representation.");
    }

    // Read IHDR before allocating a decoder, sanitized PNG or native buffer.
    // WIC may decode a 16-bit-per-channel PNG into a wider native surface.
    internal static (long BgraBytes, long SourceBytes) PngFootprint(byte[] bytes, Policy p)
    {
        if (bytes.Length > p.MaxNativeBytes) throw TooLarge();
        var input = bytes.AsSpan();
        if (bytes.Length < 33 || !input[..8].SequenceEqual(Signature) ||
            BinaryPrimitives.ReadUInt32BigEndian(input[8..]) != 13 || !input[12..16].SequenceEqual("IHDR"u8))
            throw Invalid("PNG header");
        int width = BinaryPrimitives.ReadInt32BigEndian(input[16..]), height = BinaryPrimitives.ReadInt32BigEndian(input[20..]);
        CheckDimensions(width, height, p);
        int channels = input[25] switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0 || input[24] is not (1 or 2 or 4 or 8 or 16)) throw Invalid("PNG encoding");
        long bgra = (long)width * height * 4;
        long source = Math.Max(bgra, ((long)width * channels * input[24] + 7) / 8 * height);
        if (source > p.MaxDecodedBytes) throw TooLarge();
        return (bgra, source);
    }

    internal static (int Width, int Height) ValidatePng(byte[] bytes, Policy p)
    {
        lock (DecodeGate)
        {
            var frame = Decode(bytes, p);
            // WIC can defer decompression. Force it now, in bounded strips.
            var stride = checked(frame.PixelWidth * 4);
            var lines = Math.Clamp(1024 * 1024 / stride, 1, frame.PixelHeight);
            byte[] rows = new byte[stride * lines];
            CodecCall(() =>
            {
                for (int y = 0; y < frame.PixelHeight; y += lines)
                    frame.CopyPixels(new Int32Rect(0, y, frame.PixelWidth, Math.Min(lines, frame.PixelHeight - y)), rows, stride, 0);
                return 0;
            });
            return (frame.PixelWidth, frame.PixelHeight);
        }
    }

    // A movable HGLOBAL's capacity can exceed the PNG stream by a few padding bytes.
    internal static byte[] ExtractClipboardPng(byte[] bytes, Policy p)
    {
        int end = ScanPng(bytes, p, null, allowPadding: true);
        return end == bytes.Length ? bytes : bytes[..end];
    }

    internal static byte[] Thumbnail(byte[] png, Policy p)
    {
        lock (DecodeGate)
        {
            var frame = Decode(png, p);
            var side = Math.Min(p.MaxThumbnailSide, Math.Max(frame.PixelWidth, frame.PixelHeight));
            while (side >= 1)
            {
                double scale = Math.Min(1, side / (double)Math.Max(frame.PixelWidth, frame.PixelHeight));
                BitmapSource thumbnail = scale == 1 ? frame : new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                var maxEncoded = checked(thumbnail.PixelWidth * thumbnail.PixelHeight * 8 + 65536);
                var bytes = Encode(thumbnail, maxEncoded);
                if (bytes.Length <= p.MaxThumbnailBytes) return bytes;
                side /= 2;
            }
            throw TooLarge();
        }
    }

    internal static byte[] ToDibV5(byte[] png, Policy p)
    {
        lock (DecodeGate)
        {
            var frame = Decode(png, p);
            int stride = checked(frame.PixelWidth * 4);
            int pixels = checked(stride * frame.PixelHeight);
            var result = new byte[checked(124 + pixels)];
            void U32(int offset, uint n) => BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(offset), n);
            U32(0, 124);
            U32(4, (uint)frame.PixelWidth);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), -frame.PixelHeight);
            result[12] = 1;
            result[14] = 32;
            U32(16, 3); // BI_BITFIELDS
            U32(20, (uint)pixels);
            U32(40, 0x00ff0000);
            U32(44, 0x0000ff00);
            U32(48, 0x000000ff);
            U32(52, 0xff000000);
            U32(56, 0x73524742); // LCS_sRGB
            U32(108, 4); // LCS_GM_IMAGES
            CodecCall(() => { frame.CopyPixels(Int32Rect.Empty, result, stride, 124); return 0; });
            return result;
        }
    }

    internal static (byte[] Png, int Width, int Height) FromDib(byte[] dib, Policy p)
    {
        lock (DecodeGate)
        {
            if (dib.Length < 40) throw Invalid("DIB");
            uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(offset, 4));
            int I32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(offset, 4));
            int header = I32(0), width = I32(4), signedHeight = I32(8);
            if (header is not (40 or 52 or 56 or 108 or 124) || dib.Length < header || signedHeight == int.MinValue) throw Invalid("DIB");
            int height = Math.Abs(signedHeight);
            CheckDimensions(width, height, p);
            long surfaceBytes = (long)width * height * 4;
            long encodedBound = Math.Min(p.MaxNativeBytes, surfaceBytes * 2 + 65536);
            CheckWorking(dib.LongLength + surfaceBytes * 2 + encodedBound * 3, p);
            int bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
            uint compression = U32(16);
            if (BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(12)) != 1 ||
                (bpp, compression) is not ((24, 0) or (32, 0) or (32, 3) or (32, 6))) throw Invalid("DIB");

            int masks = header == 40 ? compression switch { 3 => 12, 6 => 16, _ => 0 } : 0;
            if (dib.Length < header + masks) throw Invalid("DIB");
            bool alpha = false;
            if (compression is 3 or 6)
            {
                if (U32(40) != 0x00ff0000 || U32(44) != 0x0000ff00 || U32(48) != 0xff) throw Invalid("DIB channel masks");
                if (header >= 56 || masks == 16)
                {
                    if (U32(52) is not (0 or 0xff000000)) throw Invalid("DIB alpha mask");
                    alpha = U32(52) != 0;
                }
            }
            // Packed V5 profiles can precede or follow the bits. Do not follow
            // linked color profiles or guess where a producer placed them.
            if (header == 124 && (U32(112) != 0 || U32(116) != 0)) throw Invalid("profile-bearing DIB");
            long offset = header + masks + (long)U32(32) * 4;
            int stride = checked((int)(((long)width * bpp + 31) / 32 * 4));
            long bitLength = (long)stride * height;
            if (offset + bitLength > dib.Length || (U32(20) != 0 && (U32(20) < bitLength || U32(20) > dib.Length - offset))) throw Invalid("DIB rows");
            var pixels = new byte[checked(width * 4 * height)];
            for (int y = 0; y < height; y++)
            {
                int source = (int)offset + (signedHeight < 0 ? y : height - 1 - y) * stride;
                int end = (y + 1) * width * 4;
                for (int target = y * width * 4; target < end; target += 4, source += bpp / 8)
                {
                    pixels[target] = dib[source];
                    pixels[target + 1] = dib[source + 1];
                    pixels[target + 2] = dib[source + 2];
                    pixels[target + 3] = alpha ? dib[source + 3] : (byte)255;
                }
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            var encoded = Encode(bitmap, (int)encodedBound);
            if (encoded.Length > p.MaxNativeBytes) throw TooLarge();
            return (encoded, width, height);
        }
    }

    private static BitmapSource Decode(byte[] bytes, Policy p) => CodecCall(() =>
    {
        // Strip ancillary metadata for the decoder. In particular compressed
        // profiles/text are never inflated. The stored original is untouched.
        var footprint = PngFootprint(bytes, p);
        CheckWorking(bytes.LongLength * 2 + footprint.SourceBytes * 2 + Math.Min(footprint.BgraBytes, 1 << 20), p);
        using var safe = new MemoryStream(bytes.Length);
        ScanPng(bytes, p, safe, allowPadding: false);
        safe.Position = 0;
        var decoder = new PngBitmapDecoder(safe, BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        CheckDimensions(frame.PixelWidth, frame.PixelHeight, p);
        BitmapSource image = frame.Format == PixelFormats.Bgra32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        image.Freeze();
        return image;
    });

    private static int ScanPng(byte[] bytes, Policy p, Stream? safe, bool allowPadding)
    {
        if (bytes.Length > p.MaxNativeBytes) throw TooLarge();
        var input = bytes.AsSpan();
        if (bytes.Length < 33 || !input[..8].SequenceEqual(Signature)) throw Invalid("PNG signature");
        int offset = 8;
        bool hasData = false;
        safe?.Write(Signature);
        for (int chunk = 0; offset <= bytes.Length - 12 && chunk < 16384; chunk++)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(input[offset..]);
            if (length > bytes.Length - offset - 12) throw Invalid("PNG chunk length");
            int end = offset + 12 + (int)length;
            var type = input.Slice(offset + 4, 4);
            var body = input.Slice(offset + 8, (int)length);
            var checksum = BinaryPrimitives.ReadUInt32BigEndian(input[(end - 4)..]);
            uint crc = uint.MaxValue;
            foreach (byte value in input.Slice(offset + 4, 4 + (int)length)) crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
            if (~crc != checksum) throw Invalid("PNG checksum");
            if (chunk == 0)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13) throw Invalid("PNG header");
                int width = BinaryPrimitives.ReadInt32BigEndian(body), height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                CheckDimensions(width, height, p);
                int channels = body[9] switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
                if (channels == 0 || body[10] != 0 || body[11] != 0 || body[12] > 1 ||
                    body[8] is not (1 or 2 or 4 or 8 or 16) || ((body[9] is 2 or 4 or 6) && body[8] < 8) ||
                    (body[9] == 3 && body[8] == 16)) throw Invalid("PNG encoding");
                if ((long)width * height * channels * body[8] > (long)p.MaxDecodedBytes * 8) throw TooLarge();
            }
            else if (type.SequenceEqual("IHDR"u8)) throw Invalid("PNG header");
            bool critical = (type[0] & 32) == 0;
            if (critical && !type.SequenceEqual("IHDR"u8) && !type.SequenceEqual("PLTE"u8) &&
                !type.SequenceEqual("IDAT"u8) && !type.SequenceEqual("IEND"u8)) throw Invalid("PNG critical chunk");
            if (critical || type.SequenceEqual("tRNS"u8)) safe?.Write(input.Slice(offset, end - offset));
            if (type.SequenceEqual("IDAT"u8)) hasData = true;
            if (type.SequenceEqual("IEND"u8))
            {
                if (!hasData || length != 0 || (end != bytes.Length && (!allowPadding || input[end..].IndexOfAnyExcept((byte)0) >= 0))) throw Invalid("PNG ending");
                return end;
            }
            offset = end;
        }
        throw Invalid("PNG chunks");
    }

    private static void CheckDimensions(int width, int height, Policy p)
    {
        if (width <= 0 || height <= 0) throw Invalid("image dimensions");
        long pixels = (long)width * height;
        if (pixels > p.MaxPixels || pixels > p.MaxDecodedBytes / 4 || pixels > (int.MaxValue - 124) / 4) throw TooLarge();
    }

    private static byte[] Encode(BitmapSource source, int limit) => CodecCall(() =>
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new LimitedStream(limit);
        try { encoder.Save(stream); }
        catch (Exception) when (stream.Exceeded) { throw TooLarge(); }
        return stream.ToArray();
    });

    private sealed class LimitedStream(int limit) : MemoryStream
    {
        internal bool Exceeded { get; private set; }
        private void Reserve(long end)
        {
            if (end > limit) { Exceeded = true; throw TooLarge(); }
            if (end > Capacity) Capacity = (int)Math.Min(limit, Math.Max(end, Math.Max(256, Capacity * 2L)));
        }
        public override void Write(byte[] buffer, int offset, int count) { Reserve(Position + count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Reserve(Position + buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Reserve(Position + 1); base.WriteByte(value); }
        public override void SetLength(long value) { Reserve(value); base.SetLength(value); }
    }

    private static T CodecCall<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (Exception ex) when (ex is FileFormatException or ArgumentException or NotSupportedException or COMException or InvalidOperationException or IOException)
        { throw Invalid("image"); }
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < table.Length; n++)
        {
            uint v = n;
            for (int i = 0; i < 8; i++) v = (v & 1) != 0 ? (v >> 1) ^ 0xedb88320 : v >> 1;
            table[n] = v;
        }
        return table;
    }
}
