using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace LocalLens;

internal static class ProbeTests
{
    internal static void Run(Action<bool, string> require)
    {
        const int W = 420, H = 360;
        int contentHeight = H + 4 * ScrollProbe.MaxShift;
        int[] content = new int[W * contentHeight];
        for (int y = 0; y < contentHeight; y++)
            for (int x = 0; x < W; x++)
            {
                uint v = unchecked((uint)(x * 374761393 + y * 668265263));
                v = unchecked((v ^ (v >> 13)) * 1274126177u);
                int g = 18 + (int)((v ^ (v >> 16)) % 220u);
                content[y * W + x] = unchecked((int)0xFF000000) | (g << 16) | (g << 8) | g;
            }

        Frame Shot(int top)
        {
            using var bmp = new Bitmap(W, H, PixelFormat.Format32bppRgb);
            var bits = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                int[] row = new int[W];
                for (int y = 0; y < H; y++)
                {
                    Array.Copy(content, (top + y) * W, row, 0, W);
                    Marshal.Copy(row, 0, IntPtr.Add(bits.Scan0, y * bits.Stride), W);
                }
            }
            finally { bmp.UnlockBits(bits); }
            return new Frame(bmp);
        }

        var probe = new ScrollProbe();
        require(probe.Measure(Shot(100), out double confidence) == 0 && confidence == 0, "scroll probe baseline");
        require(probe.Measure(Shot(137), out confidence) == -37 && confidence > 0, "scroll probe verified motion");
        require(probe.Measure(Shot(174), out confidence) == -37 && confidence > 0, "scroll probe repeats verified displacement");
        require(probe.Measure(Shot(174), out confidence) == 0 && confidence == 0 && probe.LastConfidence == 0, "scroll probe static after motion");
        require(probe.Measure(Shot(138), out confidence) == 36 && confidence > 0, "scroll probe fallback on new displacement");
        require(probe.Measure(Shot(174), out confidence) == -36 && confidence > 0, "scroll probe verifies reversal");
        require(probe.Measure(Shot(157), out confidence) == 17 && confidence > 0, "scroll probe falls back after reversal");
        require(probe.Measure(Shot(157), out confidence) == 0 && confidence == 0, "scroll probe static after fallback");
        probe.Reset();
        require(probe.Measure(Shot(157), out confidence) == 0 && confidence == 0, "scroll probe reset baseline");
        require(probe.Measure(Shot(194), out confidence) == -37 && confidence > 0, "scroll probe works after reset");

        var edge = new ScrollProbe();
        require(edge.Measure(Shot(160), out confidence) == 0 && confidence == 0, "scroll probe edge baseline");
        require(edge.Measure(Shot(96), out confidence) == 64 && confidence > 0, "scroll probe accepts exact +64");
        require(edge.Measure(Shot(96), out confidence) == 0 && confidence == 0, "scroll probe static after +64");
        require(edge.Measure(Shot(160), out confidence) == -64 && confidence > 0, "scroll probe reversal accepts exact -64");
        require(edge.Measure(Shot(95), out confidence) == 0 && confidence == 0 && edge.LastConfidence == 0,
            "scroll probe still rejects +65");
        require(edge.Measure(Shot(95), out confidence) == 0 && confidence == 0, "scroll probe static after rejected +65");
        require(edge.Measure(Shot(159), out confidence) == -64 && confidence > 0, "scroll probe accepts -64 after rejection");

        var negative = new ScrollProbe();
        require(negative.Measure(Shot(160), out confidence) == 0 && confidence == 0, "scroll probe negative edge baseline");
        require(negative.Measure(Shot(224), out confidence) == -64 && confidence > 0, "scroll probe finds exact -64 from profile");
        var positive = new ScrollProbe();
        require(positive.Measure(Shot(100), out confidence) == 0 && confidence == 0, "scroll probe positive edge baseline");
        require(positive.Measure(Shot(36), out confidence) == 64 && confidence > 0, "scroll probe finds exact +64 from profile");
    }
}
