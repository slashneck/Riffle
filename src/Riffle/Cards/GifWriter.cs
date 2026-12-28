using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Riffle.Cards;

// Turns PNG frames into a looping GIF. All frames share one palette and a fixed dither
// pattern, so still areas stay still and only what moved is stored.
public static class GifWriter
{
    const int Clear = 255;
    static readonly int[] Bayer = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];

    public static byte[] Write(IReadOnlyList<byte[]> frames, double fps)
    {
        var (first, width, height) = Decode(frames[0]);
        var samples = Enumerable.Range(0, 8).Select(i => i * (frames.Count - 1) / 7).Distinct().Select(i => i == 0 ? first : Decode(frames[i]).Pixels);
        var palette = Palette(samples);
        var nearest = new short[1 << 18];
        Array.Fill(nearest, (short)-1);

        using var file = new MemoryStream();
        file.Write("GIF89a"u8);
        Word(file, width);
        Word(file, height);
        file.Write([0xF7, 0, 0]);
        foreach (var (r, g, b) in palette)
            file.Write([r, g, b]);
        file.Write([0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, 0, 0, 0]);

        byte[]? before = null;
        double shown = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            var now = Index(i == 0 ? first : Decode(frames[i]).Pixels, width, palette, nearest);
            var (left, top, right, bottom) = Changed(before, now, width, height);
            // times are in hundredths of a second, rounded so the loop keeps its length
            int delay = (int)(Math.Round((i + 1) * 100 / fps) - Math.Round(shown));
            shown += delay;

            int w = right - left, h = bottom - top;
            var part = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int at = (y + top) * width + x + left;
                    part[y * w + x] = before is not null && before[at] == now[at] ? (byte)Clear : now[at];
                }
            }

            file.Write([0x21, 0xF9, 4, 0x05]);
            Word(file, delay);
            file.Write([Clear, 0, 0x2C]);
            Word(file, left);
            Word(file, top);
            Word(file, w);
            Word(file, h);
            file.WriteByte(0);
            Compress(file, part);
            before = now;
        }
        file.WriteByte(0x3B);
        return file.ToArray();
    }

    static void Word(Stream file, int value)
    {
        file.WriteByte((byte)value);
        file.WriteByte((byte)(value >> 8));
    }

    static (byte[] Pixels, int Width, int Height) Decode(byte[] png)
    {
        var frame = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        var plain = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
        var pixels = new byte[plain.PixelWidth * plain.PixelHeight * 4];
        plain.CopyPixels(pixels, plain.PixelWidth * 4, 0);
        return (pixels, plain.PixelWidth, plain.PixelHeight);
    }

    static (int Left, int Top, int Right, int Bottom) Changed(byte[]? before, byte[] now, int width, int height)
    {
        if (before is null)
            return (0, 0, width, height);
        int left = width, top = height, right = 0, bottom = 0;
        for (int i = 0; i < now.Length; i++)
        {
            if (before[i] == now[i])
                continue;
            int x = i % width, y = i / width;
            left = Math.Min(left, x);
            right = Math.Max(right, x + 1);
            top = Math.Min(top, y);
            bottom = y + 1;
        }
        return right == 0 ? (0, 0, 1, 1) : (left, top, right, bottom);
    }

    static byte[] Index(byte[] pixels, int width, (byte R, byte G, byte B)[] palette, short[] nearest)
    {
        var result = new byte[pixels.Length / 4];
        for (int i = 0; i < result.Length; i++)
        {
            int shift = Bayer[i / width % 4 * 4 + i % width % 4] * 9 / 16 - 4;
            int b = Math.Clamp(pixels[i * 4] + shift, 0, 255), g = Math.Clamp(pixels[i * 4 + 1] + shift, 0, 255), r = Math.Clamp(pixels[i * 4 + 2] + shift, 0, 255);
            int key = r >> 2 << 12 | g >> 2 << 6 | b >> 2;
            if (nearest[key] < 0)
                nearest[key] = Nearest(palette, r & 252 | 2, g & 252 | 2, b & 252 | 2);
            result[i] = (byte)nearest[key];
        }
        return result;
    }

    static short Nearest((byte R, byte G, byte B)[] palette, int r, int g, int b)
    {
        int best = 0, least = int.MaxValue;
        for (int i = 0; i < Clear; i++)
        {
            int dr = palette[i].R - r, dg = palette[i].G - g, db = palette[i].B - b, distance = 2 * dr * dr + 4 * dg * dg + 3 * db * db;
            if (distance < least)
                (best, least) = (i, distance);
        }
        return (short)best;
    }

    sealed record Shade(int R, int G, int B, double Count)
    {
        public int On(int axis) => axis == 0 ? R : axis == 1 ? G : B;
    }

    // Splits the colors where they differ most until there are 255 groups, the last slot stays see-through.
    static (byte, byte, byte)[] Palette(IEnumerable<byte[]> samples)
    {
        var seen = new Dictionary<int, int>();
        foreach (var pixels in samples)
        {
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int key = pixels[i + 2] >> 2 << 12 | pixels[i + 1] >> 2 << 6 | pixels[i] >> 2;
                seen[key] = seen.GetValueOrDefault(key) + 1;
            }
        }

        // weighed by the root of how often, so small bright details keep their color
        var all = seen.Select(s => new Shade((s.Key >> 12) * 4 + 2, (s.Key >> 6 & 63) * 4 + 2, (s.Key & 63) * 4 + 2, Math.Sqrt(s.Value))).ToList();
        var groups = new List<(List<Shade> Shades, int Axis, double Spread)> { Measure(all) };
        while (groups.Count < Clear)
        {
            int widest = 0;
            for (int i = 1; i < groups.Count; i++)
            {
                if (groups[i].Spread > groups[widest].Spread)
                    widest = i;
            }
            var (shades, axis, spread) = groups[widest];
            if (spread <= 0)
                break;
            double middle = shades.Sum(s => s.On(axis) * s.Count) / shades.Sum(s => s.Count);
            groups[widest] = Measure(shades.Where(s => s.On(axis) <= middle).ToList());
            groups.Add(Measure(shades.Where(s => s.On(axis) > middle).ToList()));
        }

        var palette = new (byte, byte, byte)[256];
        for (int i = 0; i < groups.Count; i++)
        {
            double total = groups[i].Shades.Sum(s => s.Count);
            byte Mean(int axis) => (byte)Math.Round(groups[i].Shades.Sum(s => s.On(axis) * s.Count) / total);
            palette[i] = (Mean(0), Mean(1), Mean(2));
        }
        return palette;
    }

    static (List<Shade>, int, double) Measure(List<Shade> shades)
    {
        int axis = 0;
        double spread = -1, total = shades.Sum(s => s.Count);
        for (int a = 0; a < 3; a++)
        {
            double mean = shades.Sum(s => s.On(a) * s.Count) / total, variance = shades.Sum(s => (s.On(a) - mean) * (s.On(a) - mean) * s.Count);
            if (variance > spread)
                (axis, spread) = (a, variance);
        }
        return (shades, axis, shades.Count > 1 ? spread : 0);
    }

    // GIF's own LZW: codes grow from 9 to 12 bits, then the table starts over.
    static void Compress(Stream file, byte[] pixels)
    {
        const int Reset = 256, End = 257;
        file.WriteByte(8);
        var block = new List<byte>(255);
        int bits = 0, held = 0;

        void Put(int code, int size)
        {
            bits |= code << held;
            held += size;
            while (held >= 8)
            {
                block.Add((byte)bits);
                bits >>= 8;
                held -= 8;
                if (block.Count == 255)
                    Flush();
            }
        }

        void Flush()
        {
            if (block.Count == 0)
                return;
            file.WriteByte((byte)block.Count);
            file.Write(block.ToArray());
            block.Clear();
        }

        var next = new ushort[4096 * 256];
        int width = 9, free = End + 1, current = pixels[0];
        Put(Reset, width);
        for (int i = 1; i < pixels.Length; i++)
        {
            int at = current << 8 | pixels[i];
            if (next[at] != 0)
            {
                current = next[at];
                continue;
            }
            Put(current, width);
            if (free < 4096)
            {
                next[at] = (ushort)free;
                if (free == 1 << width)
                    width++;
                free++;
            }
            else
            {
                Put(Reset, width);
                Array.Clear(next);
                width = 9;
                free = End + 1;
            }
            current = pixels[i];
        }
        Put(current, width);
        if (free == 1 << width && width < 12)
            width++;
        Put(End, width);
        if (held > 0)
            block.Add((byte)bits);
        Flush();
        file.WriteByte(0);
    }
}
