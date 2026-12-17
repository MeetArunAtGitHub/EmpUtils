using System;
using System.IO;
using System.Threading;
using System.Globalization;
using System.Text;

namespace EmpUtils
{

// Adapted from Official/VideoRecorderPlayback/VncPlaybackReader.cs. This is the
// CustomRecorder container, not a VNC connection configuration or a live RFB session.
internal sealed class VncStreamReader : IDisposable
{
    private readonly BinaryReader reader;
    private readonly int pixelBytes;
    private DateTime? firstTime, lastTime;
    private bool sizeKnown;
    private CancellationToken cancellation;
    private const int MaxPixels = 16_777_216;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int[] Pixels { get; private set; } = new int[0];
    public double NextMilliseconds { get; private set; }
    public double CurrentMilliseconds { get; private set; }
    public bool HasNext { get; private set; }
    public int FrameCount { get; private set; }
    public string FormatVersion { get; }

    internal VncStreamReader(Stream stream, int bytesPerPixel)
    {
        if (bytesPerPixel != 1 && bytesPerPixel != 2) throw new ArgumentException("Select 8-bit or 16-bit recorder colour.");
        pixelBytes = bytesPerPixel;
        reader = new BinaryReader(stream, Encoding.ASCII, false);
        try
        {
            var header = Encoding.ASCII.GetString(Block(16));
            if (header != "CALLBARVIDEO 1.1" && header != "CALLBARVIDEO 1.2")
                throw new InvalidDataException("Unsupported VNC recording. Expected CALLBARVIDEO 1.1 or 1.2. Encrypted recordings must be decrypted through your approved process before playback.");
            FormatVersion = header.Substring(13);
            if (FormatVersion == "1.2") { Resize(reader.ReadInt32(), reader.ReadInt32(), true); sizeKnown = true; }
            ReadTime();
            if (!HasNext) throw new InvalidDataException("The recording contains no frames.");
        }
        catch { reader.Dispose(); throw; }
    }

    private byte[] Block(int expected)
    {
        cancellation.ThrowIfCancellationRequested();
        if (reader.ReadInt32() != expected) throw new InvalidDataException("Unexpected block length. Check the recorder colour setting or file format.");
        if (expected < 0 || expected > MaxPixels * 4 || expected > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid length or incomplete recording.");
        var bytes = reader.ReadBytes(expected);
        if (bytes.Length != expected) throw new EndOfStreamException("Incomplete recording.");
        return bytes;
    }

    private void ReadTime()
    {
        HasNext = reader.BaseStream.Position < reader.BaseStream.Length;
        if (!HasNext) return;
        var text = Encoding.ASCII.GetString(Block(23));
        if (!DateTime.TryParseExact(text, "dd/MM/yyyy HH:mm:ss:fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            throw new InvalidDataException("Invalid frame timestamp.");
        if (lastTime.HasValue && value < lastTime.Value) throw new InvalidDataException("Frame timestamps are out of order.");
        if (!firstTime.HasValue) firstTime = value; lastTime = value;
        NextMilliseconds = (value - firstTime.Value).TotalMilliseconds;
    }

    private void Resize(int width, int height, bool exact)
    {
        if (!exact) { width = Math.Max(width, Width); height = Math.Max(height, Height); }
        if (width < 1 || height < 1 || (long)width * height > MaxPixels) throw new InvalidDataException("Invalid or excessive screen dimensions.");
        if (width == Width && height == Height) return;
        var next = new int[width * height]; FillArray(next, unchecked((int)0xff000000));
        for (var row = 0; row < Math.Min(height, Height); row++)
        {
            cancellation.ThrowIfCancellationRequested();
            Array.Copy(Pixels, row * Width, next, row * width, Math.Min(width, Width));
        }
        Pixels = next; Width = width; Height = height;
    }

    private struct Rect
    {
        internal int X, Y, W, H;
        internal Rect(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
        public int Right => X + W;
        public int Bottom => Y + H;
        public bool Contains(Rect other) => other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;
    }
    private static int Big16(byte[] data, int at) => (data[at] << 8) | data[at + 1];
    private static int Big32(byte[] data, int at) => (data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];
    private int Pixel(byte[] data, int at)
    {
        var value = (int)data[at];
        int r, g, b;
        if (pixelBytes == 1) { r = (value & 7) * 255 / 7; g = ((value >> 3) & 7) * 255 / 7; b = ((value >> 6) & 3) * 255 / 3; }
        else { value |= data[at + 1] << 8; r = (value & 63) * 255 / 63; g = ((value >> 6) & 31) * 255 / 31; b = ((value >> 11) & 31) * 255 / 31; }
        return unchecked((int)0xff000000) | (r << 16) | (g << 8) | b;
    }
    private void Fill(Rect rect, int colour)
    {
        for (var row = rect.Y; row < rect.Bottom; row++) { cancellation.ThrowIfCancellationRequested(); FillArray(Pixels, colour, row * Width + rect.X, rect.W); }
    }
    private void Raw(Rect rect)
    {
        var bytes = Block(checked(rect.W * rect.H * pixelBytes));
        for (var y = 0; y < rect.H; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = 0; x < rect.W; x++) Pixels[(rect.Y + y) * Width + rect.X + x] = Pixel(bytes, (y * rect.W + x) * pixelBytes);
        }
    }
    private void Hextile(Rect rect)
    {
        if (reader.ReadInt32() != rect.Bottom || reader.ReadInt32() != rect.Right) throw new InvalidDataException("Invalid Hextile bounds.");
        var background = unchecked((int)0xff000000); var foreground = background;
        for (var y = rect.Y; y < rect.Bottom; y += 16)
        for (var x = rect.X; x < rect.Right; x += 16)
        {
            cancellation.ThrowIfCancellationRequested();
            var tile = new Rect(x, y, Math.Min(16, rect.Right - x), Math.Min(16, rect.Bottom - y));
            var flags = reader.ReadInt32();
            if (flags < 0 || flags > 31) throw new InvalidDataException("Invalid Hextile flags.");
            if ((flags & 1) != 0) { Raw(tile); continue; }
            if ((flags & 2) != 0) background = Pixel(Block(pixelBytes), 0);
            if ((flags & 4) != 0) foreground = Pixel(Block(pixelBytes), 0);
            Fill(tile, background);
            var count = reader.ReadInt32();
            if (count < 0 || count > 255 || ((flags & 8) == 0 && count != 0)) throw new InvalidDataException("Invalid Hextile rectangle count.");
            if (count == 0) continue;
            var coloured = (flags & 16) != 0;
            var size = 2 + (coloured ? pixelBytes : 0);
            var bytes = Block(count * size);
            for (var i = 0; i < count; i++)
            {
                var at = i * size; var colour = foreground;
                if (coloured) { colour = Pixel(bytes, at); at += pixelBytes; }
                var xy = bytes[at]; var wh = bytes[at + 1];
                var sub = new Rect(tile.X + (xy >> 4), tile.Y + (xy & 15), (wh >> 4) + 1, (wh & 15) + 1);
                if (!tile.Contains(sub)) throw new InvalidDataException("Hextile subrectangle exceeds tile bounds.");
                Fill(sub, colour);
            }
        }
    }

    public void ReadFrame(CancellationToken token = default)
    {
        CurrentMilliseconds = NextMilliseconds;
        cancellation = token; token.ThrowIfCancellationRequested();
        if (!HasNext) throw new InvalidOperationException("No frame is available.");
        if (reader.ReadInt32() != 0) throw new InvalidDataException("Unsupported recorded message type.");
        var count = reader.ReadInt32();
        if (count < 0 || count > 65535) throw new InvalidDataException("Invalid frame rectangle count.");
        long decodedPixels = 0;
        for (var i = 0; i < count; i++)
        {
            var data = Block(12); var rect = new Rect(Big16(data, 0), Big16(data, 2), Big16(data, 4), Big16(data, 6));
            var encoding = Big32(data, 8);
            if (encoding == -223) { Resize(rect.W, rect.H, true); sizeKnown = true; break; }
            if (encoding != 0 && encoding != 1 && encoding != 5) throw new InvalidDataException($"Unsupported recorded encoding {encoding}. This recorder does not store RRE/CoRRE pixel payloads.");
            if (rect.W == 0 || rect.H == 0) throw new InvalidDataException("Empty rectangle.");
            if (sizeKnown && !new Rect(0, 0, Width, Height).Contains(rect)) throw new InvalidDataException("Rectangle exceeds the recorded screen dimensions.");
            if (!sizeKnown) Resize(rect.Right, rect.Bottom, false);
            decodedPixels += (long)rect.W * rect.H;
            if (decodedPixels > MaxPixels * 8L) throw new InvalidDataException("Excessive frame data.");
            if (encoding == 0) Raw(rect);
            else if (encoding == 5) Hextile(rect);
            else
            {
                var source = Block(4); var from = new Rect(Big16(source, 0), Big16(source, 2), rect.W, rect.H);
                if (!new Rect(0, 0, Width, Height).Contains(from)) throw new InvalidDataException("CopyRect source exceeds screen bounds.");
                var copy = new int[rect.W * rect.H];
                for (var row = 0; row < rect.H; row++) { token.ThrowIfCancellationRequested(); Array.Copy(Pixels, (from.Y + row) * Width + from.X, copy, row * rect.W, rect.W); }
                for (var row = 0; row < rect.H; row++) { token.ThrowIfCancellationRequested(); Array.Copy(copy, row * rect.W, Pixels, (rect.Y + row) * Width + rect.X, rect.W); }
            }
        }
        FrameCount++; ReadTime();
    }
    private static void FillArray(int[] pixels, int colour, int start = 0, int count = -1)
    {
        int end = count < 0 ? pixels.Length : start + count;
        for (int index = start; index < end; index++) pixels[index] = colour;
    }
    public void Dispose() { reader.Dispose(); Pixels = new int[0]; }
}


}
