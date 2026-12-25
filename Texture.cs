using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Ef2Viewer;

sealed record Texture(int Width, int Height, byte[] Bgra)
{
    public static Texture Read(Paks paks, string path)
    {
        var bytes = paks.Read(path);
        return Path.GetExtension(path) switch
        {
            ".dds" => Dds(new BinaryAsset(bytes)),
            ".tga" => Tga(new BinaryAsset(bytes)),
            _ => FromBitmap(bytes)
        };
    }

    private static byte[] Pixels(int w, int h)
    {
        if (w < 1 || h < 1 || w > 8192 || h > 8192 || (long)w * h > 32 * 1024 * 1024)
            throw new InvalidDataException("Unsupported texture dimensions.");
        return new byte[w * h * 4];
    }

    private static Texture Dds(BinaryAsset b)
    {
        b.Check("DDS ", 124);
        int h = b.I32(12), w = b.I32(16);
        var pixels = Pixels(w, h);
        string format = b.Str(84, 4);
        if (format is not ("DXT1" or "DXT3" or "DXT5"))
            throw new InvalidDataException($"Unsupported DDS format: {format}");
        int blockSize = format == "DXT1" ? 8 : 16;
        int pos = 128;
        Span<uint> colors = stackalloc uint[4];
        Span<byte> alpha = stackalloc byte[8];
        for (int y = 0; y < h; y += 4)
        for (int x = 0; x < w; x += 4, pos += blockSize)
        {
            var block = b.At(pos, blockSize);
            int at = blockSize - 8;
            int c0 = block[at] | block[at + 1] << 8, c1 = block[at + 2] | block[at + 3] << 8;
            colors[0] = Color565(c0); colors[1] = Color565(c1);
            bool threeColors = format == "DXT1" && c0 <= c1;
            colors[2] = Mix(colors[0], colors[1], threeColors ? 1u : 2u, 1);
            colors[3] = threeColors ? 0 : Mix(colors[0], colors[1], 1, 2);
            ulong alphaBits = 0;
            if (format == "DXT5")
            {
                alpha[0] = block[0]; alpha[1] = block[1];
                if (alpha[0] > alpha[1])
                    for (int i = 1; i <= 6; i++) alpha[i + 1] = (byte)(((7 - i) * alpha[0] + i * alpha[1]) / 7);
                else
                {
                    for (int i = 1; i <= 4; i++) alpha[i + 1] = (byte)(((5 - i) * alpha[0] + i * alpha[1]) / 5);
                    alpha[6] = 0; alpha[7] = 255;
                }
                for (int i = 0; i < 6; i++) alphaBits |= (ulong)block[2 + i] << (8 * i);
            }
            for (int row = 0; row < 4 && y + row < h; row++)
            for (int col = 0; col < 4 && x + col < w; col++)
            {
                int i = row * 4 + col, index = (block[at + 4 + row] >> (2 * col)) & 3;
                uint color = colors[index];
                int to = ((y + row) * w + x + col) * 4;
                pixels[to] = (byte)color;
                pixels[to + 1] = (byte)(color >> 8);
                pixels[to + 2] = (byte)(color >> 16);
                pixels[to + 3] = format switch
                {
                    "DXT5" => alpha[(int)(alphaBits >> (3 * i)) & 7],
                    "DXT3" => (byte)(((block[i / 2] >> (4 * (i % 2))) & 15) * 17),
                    _ => (byte)(threeColors && index == 3 ? 0 : 255)
                };
            }
        }
        return new Texture(w, h, pixels);
    }

    private static uint Color565(int value)
    {
        int r = (value >> 11) & 31, g = (value >> 5) & 63, b = value & 31;
        return (uint)((r << 3 | r >> 2) << 16 | (g << 2 | g >> 4) << 8 | (b << 3 | b >> 2));
    }

    private static uint Mix(uint a, uint b, uint wa, uint wb)
    {
        uint color = 0;
        for (int shift = 0; shift < 24; shift += 8)
            color |= (((a >> shift & 255) * wa + (b >> shift & 255) * wb) / (wa + wb)) << shift;
        return color;
    }

    private static Texture Tga(BinaryAsset b)
    {
        var header = b.At(0, 18);
        int type = header[2], w = b.U16(12), h = b.U16(14), channels = header[16] / 8;
        if (header[1] != 0 || type is not (2 or 3 or 10 or 11) || channels is not (1 or 3 or 4))
            throw new InvalidDataException("Unsupported TGA format.");
        var pixels = Pixels(w, h);
        int source = 18 + header[0], i = 0;
        while (i < w * h)
        {
            int packet = type >= 10 ? b.At(source++, 1)[0] : 0;
            int count = (packet & 127) + 1;
            bool repeat = (packet & 128) != 0;
            if (i + count > w * h) throw new InvalidDataException("TGA packet overruns image.");
            for (int k = 0; k < count; k++, i++)
            {
                var p = b.At(source, channels);
                int x = i % w, y = i / w;
                if ((header[17] & 16) != 0) x = w - 1 - x;
                if ((header[17] & 32) == 0) y = h - 1 - y;
                int dest = (y * w + x) * 4;
                pixels[dest] = p[0];
                pixels[dest + 1] = channels == 1 ? p[0] : p[1];
                pixels[dest + 2] = channels == 1 ? p[0] : p[2];
                pixels[dest + 3] = channels == 4 ? p[3] : (byte)255;
                if (!repeat || k == count - 1) source += channels;
            }
        }
        return new Texture(w, h, pixels);
    }

    private static Texture FromBitmap(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var image = Image.FromStream(stream);
        using var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.DrawImageUnscaled(image, 0, 0);
        var pixels = Pixels(bitmap.Width, bitmap.Height);
        var bits = bitmap.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < image.Height; y++) Marshal.Copy(bits.Scan0 + y * bits.Stride, pixels, y * image.Width * 4, image.Width * 4);
        }
        finally { bitmap.UnlockBits(bits); }
        return new Texture(image.Width, image.Height, pixels);
    }

    public Bitmap ToBitmap(string channel = "RGBA")
    {
        var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        var bits = bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var data = Bgra;
            if (channel != "RGBA")
            {
                data = (byte[])Bgra.Clone();
                for (int i = 0; i < data.Length; i += 4)
                {
                    if (channel == "Alpha") data[i] = data[i + 1] = data[i + 2] = data[i + 3];
                    data[i + 3] = 255;
                }
            }
            for (int y = 0; y < Height; y++) Marshal.Copy(data, y * Width * 4, bits.Scan0 + y * bits.Stride, Width * 4);
        }
        finally { bitmap.UnlockBits(bits); }
        return bitmap;
    }
}
