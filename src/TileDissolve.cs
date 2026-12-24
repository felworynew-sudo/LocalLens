using System.Drawing;
using System.Drawing.Imaging;

namespace LocalLens;

internal static class TileDissolve
{
    private const long MaxPixels = 1_000_000;

    internal static Bitmap? Mix(Bitmap oldImage, Point oldOrigin, Bitmap newImage, Point newOrigin, float progress, out Point origin)
    {
        origin = default;
        Bitmap? result = null;
        BitmapData? oldData = null, newData = null, outData = null;
        bool success = false;
        try
        {
            if (oldImage is null || newImage is null || float.IsNaN(progress)) return null;
            if (oldImage.PixelFormat != PixelFormat.Format32bppPArgb || newImage.PixelFormat != PixelFormat.Format32bppPArgb) return null;

            long ow = oldImage.Width, oh = oldImage.Height, nw = newImage.Width, nh = newImage.Height;
            if (ow <= 0 || oh <= 0 || nw <= 0 || nh <= 0) return null;

            long minX = Math.Min((long)oldOrigin.X, newOrigin.X);
            long minY = Math.Min((long)oldOrigin.Y, newOrigin.Y);
            long maxX = Math.Max((long)oldOrigin.X + ow, (long)newOrigin.X + nw);
            long maxY = Math.Max((long)oldOrigin.Y + oh, (long)newOrigin.Y + nh);
            long width = maxX - minX, height = maxY - minY;
            if (width <= 0 || height <= 0 || width > MaxPixels || height > MaxPixels || width * height > MaxPixels) return null;

            int w = (int)width, h = (int)height;
            int weight = (int)MathF.Round(Math.Clamp(progress, 0f, 1f) * 65536f);
            weight = Math.Clamp(weight, 0, 65536);
            int inverse = 65536 - weight;

            result = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            oldData = oldImage.LockBits(new Rectangle(0, 0, (int)ow, (int)oh), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            newData = newImage.LockBits(new Rectangle(0, 0, (int)nw, (int)nh), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            outData = result.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            if (Math.Abs((long)oldData.Stride) < ow * 4 || Math.Abs((long)newData.Stride) < nw * 4 || Math.Abs((long)outData.Stride) < w * 4) return null;

            unsafe
            {
                byte* os = (byte*)oldData.Scan0, ns = (byte*)newData.Scan0, ds = (byte*)outData.Scan0;
                int oStride = oldData.Stride, nStride = newData.Stride, dStride = outData.Stride;
                long oX = (long)oldOrigin.X - minX, oY = (long)oldOrigin.Y - minY;
                long nX = (long)newOrigin.X - minX, nY = (long)newOrigin.Y - minY;
                for (int y = 0; y < h; y++)
                {
                    long oy = y - oY, ny = y - nY;
                    bool oRowOk = oy >= 0 && oy < oh;
                    bool nRowOk = ny >= 0 && ny < nh;
                    byte* oRow = null;
                    byte* nRow = null;
                    if (oRowOk) oRow = os + oy * oStride;
                    if (nRowOk) nRow = ns + ny * nStride;
                    byte* dRow = ds + y * (long)dStride;
                    for (int x = 0; x < w; x++)
                    {
                        long ox = x - oX, nx = x - nX;
                        byte* op = null;
                        byte* np = null;
                        if (oRowOk && ox >= 0 && ox < ow) op = oRow + ox * 4;
                        if (nRowOk && nx >= 0 && nx < nw) np = nRow + nx * 4;
                        byte* dp = dRow + x * 4;
                        for (int c = 0; c < 4; c++)
                        {
                            int a = op != null ? op[c] : 0;
                            int b = np != null ? np[c] : 0;
                            dp[c] = (byte)((a * inverse + b * weight + 32768) >> 16);
                        }
                    }
                }
            }

            result.UnlockBits(outData);
            outData = null;
            success = true;
            origin = new Point((int)minX, (int)minY);
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (outData != null) { try { result?.UnlockBits(outData); } catch { } }
            if (newData != null) { try { newImage.UnlockBits(newData); } catch { } }
            if (oldData != null) { try { oldImage.UnlockBits(oldData); } catch { } }
            if (!success) result?.Dispose();
        }
    }

    internal static void Tests(Action<bool, string> require)
    {
        Bitmap One(byte b, byte g, byte r, byte a) => Make(1, 1, (0, 0, b, g, r, a));

        // Premultiplied midpoint: opaque red half-way to 50%-alpha blue.
        using (var oldBmp = One(0, 0, 255, 255))
        using (var newBmp = One(128, 0, 0, 128))
        using (var blended = Mix(oldBmp, default, newBmp, default, 0.5f, out var origin))
        {
            require(blended is not null, "premultiplied blend succeeds");
            require(origin == default, "unit origin is default");
            require(blended is not null && blended.PixelFormat == PixelFormat.Format32bppPArgb, "output is premultiplied BGRA");
            require(blended is not null && Px(Raw(blended), 1, 0, 0, 64, 0, 128, 192), "premultiplied midpoint BGRA");
        }

        // Opaque alpha stays 255 at the midpoint; half-up byte rounding.
        using (var oldBmp = One(0, 0, 25, 255))
        using (var newBmp = One(1, 0, 50, 255))
        using (var blended = Mix(oldBmp, default, newBmp, default, 0.5f, out _))
        {
            require(blended is not null && Px(Raw(blended), 1, 0, 0, 1, 0, 38, 255), "opaque midpoint keeps alpha 255 and rounds half up");
        }

        // Endpoints and progress clamping.
        using (var oldBmp = One(10, 20, 30, 200))
        using (var newBmp = One(110, 120, 130, 255))
        {
            foreach (float p in new[] { 0f, -3f })
                using (var r = Mix(oldBmp, default, newBmp, default, p, out _))
                    require(r is not null && Px(Raw(r), 1, 0, 0, 10, 20, 30, 200), "progress clamps to old");
            foreach (float p in new[] { 1f, 4f })
                using (var r = Mix(oldBmp, default, newBmp, default, p, out _))
                    require(r is not null && Px(Raw(r), 1, 0, 0, 110, 120, 130, 255), "progress clamps to new");
        }

        // Offsets, edges and input immutability.
        using (var oldBmp = Block(0, 0, 200, 200))
        using (var newBmp = Block(100, 0, 0, 100))
        {
            var oldBefore = Raw(oldBmp);
            var newBefore = Raw(newBmp);
            using (var blended = Mix(oldBmp, new Point(10, 20), newBmp, new Point(11, 20), 0.5f, out var origin))
            {
                require(blended is not null, "offset blend succeeds");
                if (blended is not null)
                {
                    var raw = Raw(blended);
                    require(origin == new Point(10, 20) && blended.Width == 3 && blended.Height == 2, "union origin and bounds");
                    require(Px(raw, 3, 0, 0, 0, 0, 100, 100) && Px(raw, 3, 0, 1, 0, 0, 100, 100), "old-only edge");
                    require(Px(raw, 3, 1, 0, 50, 0, 100, 150) && Px(raw, 3, 1, 1, 50, 0, 100, 150), "overlap center");
                    require(Px(raw, 3, 2, 0, 50, 0, 0, 50) && Px(raw, 3, 2, 1, 50, 0, 0, 50), "new-only edge");
                }
            }
            using (var atZero = Mix(oldBmp, new Point(10, 20), newBmp, new Point(11, 20), 0f, out _))
            {
                require(atZero is not null, "progress zero succeeds");
                if (atZero is not null)
                {
                    var raw = Raw(atZero);
                    require(Px(raw, 3, 0, 0, 0, 0, 200, 200) && Px(raw, 3, 2, 0, 0, 0, 0, 0), "progress zero keeps old and stays transparent outside it");
                }
            }
            using (var atOne = Mix(oldBmp, new Point(10, 20), newBmp, new Point(11, 20), 1f, out _))
            {
                require(atOne is not null, "progress one succeeds");
                if (atOne is not null)
                {
                    var raw = Raw(atOne);
                    require(Px(raw, 3, 2, 0, 100, 0, 0, 100) && Px(raw, 3, 0, 0, 0, 0, 0, 0), "progress one keeps new and stays transparent outside it");
                }
            }
            require(oldBefore.AsSpan().SequenceEqual(Raw(oldBmp)) && newBefore.AsSpan().SequenceEqual(Raw(newBmp)), "inputs unchanged");
        }

        // Negative coordinates.
        using (var oldBmp = Block(0, 0, 200, 200))
        using (var newBmp = Block(100, 0, 0, 100))
        using (var blended = Mix(oldBmp, new Point(-3, -2), newBmp, new Point(-2, -2), 0.5f, out var origin))
        {
            require(blended is not null, "negative coordinate blend succeeds");
            if (blended is not null)
            {
                var raw = Raw(blended);
                require(origin == new Point(-3, -2) && blended.Width == 3 && blended.Height == 2, "negative union origin and bounds");
                require(Px(raw, 3, 0, 0, 0, 0, 100, 100) && Px(raw, 3, 1, 1, 50, 0, 100, 150) && Px(raw, 3, 2, 1, 50, 0, 0, 50), "negative coordinate blend pixels");
            }
        }

        // Size limit, overflow-safe unions and extreme offsets.
        using (var oneOld = One(0, 0, 200, 200))
        using (var oneNew = One(100, 0, 0, 100))
        {
            using (var limit = Mix(oneOld, default, oneNew, new Point(999, 999), 0.5f, out var origin))
            {
                require(limit is not null, "exactly 1,000,000 pixels accepted");
                if (limit is not null)
                {
                    var raw = Raw(limit);
                    require(origin == default && limit.Width == 1000 && limit.Height == 1000, "limit union bounds");
                    require(Px(raw, 1000, 0, 0, 0, 0, 100, 100) && Px(raw, 1000, 500, 500, 0, 0, 0, 0) && Px(raw, 1000, 999, 999, 50, 0, 0, 50), "limit union corners and transparent gap");
                }
            }
            using (var over = Mix(oneOld, default, oneNew, new Point(1000, 999), 0.5f, out _))
                require(over is null, "over 1,000,000 pixels rejected");
            using (var farX = Mix(oneOld, new Point(int.MinValue, 0), oneNew, new Point(int.MaxValue, 0), 0.5f, out _))
                require(farX is null, "extreme horizontal union rejected without overflow");
            using (var farY = Mix(oneOld, new Point(0, int.MinValue), oneNew, new Point(0, int.MaxValue), 0.5f, out _))
                require(farY is null, "extreme vertical union rejected without overflow");
        }

        using (var oldBmp = Block(0, 0, 200, 200))
        using (var newBmp = Block(100, 0, 0, 100))
        {
            using (var high = Mix(oldBmp, new Point(int.MaxValue - 1, int.MaxValue - 1), newBmp, new Point(int.MaxValue, int.MaxValue), 0.5f, out var origin))
            {
                require(high is not null && origin == new Point(int.MaxValue - 1, int.MaxValue - 1) && high.Width == 3 && high.Height == 3, "max-int positions union without overflow");
                if (high is not null)
                {
                    var raw = Raw(high);
                    require(Px(raw, 3, 0, 0, 0, 0, 100, 100) && Px(raw, 3, 1, 1, 50, 0, 100, 150) && Px(raw, 3, 2, 2, 50, 0, 0, 50), "max-int position pixels");
                }
            }
            using (var low = Mix(oldBmp, new Point(int.MinValue, int.MinValue), newBmp, new Point(int.MinValue + 1, int.MinValue + 1), 0.5f, out var origin))
            {
                require(low is not null && origin == new Point(int.MinValue, int.MinValue) && low.Width == 3 && low.Height == 3, "min-int positions union without overflow");
                if (low is not null)
                {
                    var raw = Raw(low);
                    require(Px(raw, 3, 1, 1, 50, 0, 100, 150), "min-int position overlap");
                }
            }
        }

        // Invalid inputs.
        using (var ok = One(0, 0, 100, 100))
        using (var wrongFormat = new Bitmap(1, 1, PixelFormat.Format32bppArgb))
        {
            require(Mix(null!, default, ok, default, 0.5f, out var origin) is null && origin == default, "null old rejected");
            require(Mix(ok, default, null!, default, 0.5f, out origin) is null && origin == default, "null new rejected");
            require(Mix(wrongFormat, default, ok, default, 0.5f, out origin) is null && origin == default, "unsupported old format rejected");
            require(Mix(ok, default, wrongFormat, default, 0.5f, out origin) is null && origin == default, "unsupported new format rejected");
            require(Mix(ok, default, ok, default, float.NaN, out origin) is null && origin == default, "NaN progress rejected");
        }
    }

    private static Bitmap Block(byte b, byte g, byte r, byte a) =>
        Make(2, 2, (0, 0, b, g, r, a), (1, 0, b, g, r, a), (0, 1, b, g, r, a), (1, 1, b, g, r, a));

    private static unsafe Bitmap Make(int width, int height, params (int x, int y, byte b, byte g, byte r, byte a)[] pixels)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        BitmapData? data = null;
        try
        {
            data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            byte* basePtr = (byte*)data.Scan0;
            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + y * (long)data.Stride;
                for (int x = 0; x < width * 4; x++) row[x] = 0;
            }
            foreach (var p in pixels)
            {
                byte* row = basePtr + p.y * (long)data.Stride + p.x * 4;
                row[0] = p.b; row[1] = p.g; row[2] = p.r; row[3] = p.a;
            }
        }
        finally
        {
            if (data != null) bitmap.UnlockBits(data);
        }
        return bitmap;
    }

    private static unsafe byte[] Raw(Bitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height;
        var bytes = new byte[width * height * 4];
        BitmapData? data = null;
        try
        {
            data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            byte* basePtr = (byte*)data.Scan0;
            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + y * (long)data.Stride;
                for (int x = 0; x < width * 4; x++) bytes[y * width * 4 + x] = row[x];
            }
        }
        finally
        {
            if (data != null) bitmap.UnlockBits(data);
        }
        return bytes;
    }

    private static bool Px(byte[] raw, int width, int x, int y, byte b, byte g, byte r, byte a)
    {
        int i = (y * width + x) * 4;
        return raw[i] == b && raw[i + 1] == g && raw[i + 2] == r && raw[i + 3] == a;
    }
}
