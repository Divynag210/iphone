using System.Buffers.Binary;

namespace Ferry.Probe;

/// <summary>Draws small landscapes, so the demo phone has something nicer than grey boxes.</summary>
static class DemoPicture
{
    readonly record struct Rgb(double R, double G, double B)
    {
        public static Rgb Mix(Rgb a, Rgb b, double t) => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
    }

    // Sky top, sky at the horizon, nearest hill.
    static readonly (Rgb Top, Rgb Low, Rgb Land)[] Palettes =
    [
        (new(38, 84, 124), new(255, 196, 140), new(24, 44, 62)),
        (new(92, 160, 214), new(214, 236, 246), new(46, 98, 70)),
        (new(48, 38, 92), new(238, 118, 108), new(30, 22, 52)),
        (new(120, 190, 196), new(250, 236, 206), new(150, 116, 78)),
        (new(24, 40, 70), new(96, 134, 170), new(12, 22, 36)),
        (new(236, 150, 120), new(252, 226, 190), new(110, 62, 70)),
    ];

    public static byte[] Bitmap(int seed, int size)
    {
        var random = new Random(seed * 31 + 5);
        var (top, low, land) = Palettes[random.Next(Palettes.Length)];
        double sunX = 0.2 + random.NextDouble() * 0.6, sunY = 0.2 + random.NextDouble() * 0.25, sunR = 0.05 + random.NextDouble() * 0.06;
        var hills = Enumerable.Range(0, 3).Select(i => (Base: 0.52 + i * 0.15, Amp: 0.05 + random.NextDouble() * 0.07, Freq: 3 + random.NextDouble() * 5, Phase: random.NextDouble() * 6)).ToArray();

        int stride = (size * 3 + 3) & ~3;
        var file = new byte[54 + stride * size];
        file[0] = (byte)'B'; file[1] = (byte)'M';
        void Int(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(at), value);
        Int(2, file.Length); Int(10, 54); Int(14, 40); Int(18, size); Int(22, size); Int(26, 1 | 24 << 16);

        for (int row = 0; row < size; row++)
        for (int col = 0; col < size; col++)
        {
            double x = (double)col / size, y = (double)row / size;
            var color = Rgb.Mix(top, low, Math.Min(1, y / 0.6));
            double d = Math.Sqrt((x - sunX) * (x - sunX) + (y - sunY) * (y - sunY));
            color = Rgb.Mix(color, new Rgb(255, 244, 220), Math.Clamp((sunR - d) * size / 2 + 0.5, 0, 1) + 0.25 * Math.Max(0, 1 - d * 3) * (d > sunR ? 1 : 0));
            for (int i = 0; i < 3; i++)
            {
                var h = hills[i];
                double ridge = h.Base + h.Amp * Math.Sin(h.Freq * x + h.Phase) + h.Amp * 0.4 * Math.Sin(h.Freq * 2.7 * x);
                color = Rgb.Mix(color, Rgb.Mix(low, land, 0.4 + i * 0.3), Math.Clamp((y - ridge) * size, 0, 1));
            }
            int p = 54 + (size - 1 - row) * stride + col * 3;
            file[p] = (byte)color.B; file[p + 1] = (byte)color.G; file[p + 2] = (byte)color.R;
        }
        return file;
    }
}
