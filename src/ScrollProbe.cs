using System.Drawing;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace LocalLens;

// Lightweight global content-scroll estimator. It compares a coarse grid of
// luminance samples from the previous capture with the current one and returns
// the dominant vertical shift of the page content in pixels (newY - oldY).
// Row-profile correlation proposes candidate shifts, then a sampled 2D check
// disambiguates repeated line patterns. Cost is a fraction of a millisecond, so
// we can use the measured scroll every frame instead of running full per-label
// pixel tracking during wheel/scrollbar motion.
internal sealed class ScrollProbe
{
    public const int MaxShift = 64;
    const int Cols = 20;
    const int Margin = 2;

    int _w, _h;
    byte[] _prev = Array.Empty<byte>();
    float[] _prevProfile = Array.Empty<float>();
    byte[] _cur = Array.Empty<byte>();
    float[] _curProfile = Array.Empty<float>();
    int[] _candShift = new int[10];
    double[] _candErr = new double[10];
    int _lastShift;

    public int LastShift { get; private set; }
    public double LastConfidence { get; private set; }
    public double LastError { get; private set; }

    public void Reset()
    {
        _w = _h = 0;
        _prev = Array.Empty<byte>();
        _prevProfile = Array.Empty<float>();
        _cur = Array.Empty<byte>();
        _curProfile = Array.Empty<float>();
        _lastShift = 0;
        LastShift = 0;
        LastConfidence = 0;
        LastError = double.MaxValue;
    }

    void Allocate(int w, int h)
    {
        _w = w;
        _h = h;
        _prev = new byte[Cols * h];
        _prevProfile = new float[h];
        _cur = new byte[Cols * h];
        _curProfile = new float[h];
        _lastShift = 0;
    }

    void Sample(Frame f, byte[] target, float[] profile)
    {
        int w = f.W, h = f.H;
        int[] pixels = f.Pixels;
        Span<int> xs = stackalloc int[Cols];
        for (int c = 0; c < Cols; c++)
            xs[c] = Margin + (int)((long)c * (w - 1 - Margin * 2) / (Cols - 1));
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int off = y * Cols;
            int sum = 0;
            for (int c = 0; c < Cols; c++)
            {
                int px = pixels[row + xs[c]];
                int r = px & 255, g = (px >> 8) & 255, b = (px >> 16) & 255;
                byte lum = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                target[off + c] = lum;
                sum += lum;
            }
            profile[y] = sum / (float)Cols;
        }
    }

    void PushCurrentToPrevious()
    {
        (_cur,_prev)=(_prev,_cur);
        (_curProfile,_prevProfile)=(_prevProfile,_curProfile);
    }

    double Error2D(int s)
    {
        int rows = _h - Math.Abs(s);
        if (rows < 8) return double.MaxValue;
        int count = rows * Cols;
        int a = Math.Max(0, s) * Cols, b = Math.Max(0, -s) * Cols;
        return (double)Distance(_cur.AsSpan(a, count), _prev.AsSpan(b, count)) / count;
    }

    // Corresponding rows are contiguous. PSADBW sums unsigned absolute
    // differences in groups of eight. Keep the exact integer result, including
    // unaligned starts and the last partial vector at either edge.
    internal static long Distance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int i = 0;
        long total = 0;
        if (Avx2.IsSupported)
        {
            var sum = Vector256<ulong>.Zero;
            for (; i <= a.Length - 32; i += 32)
                sum = Avx2.Add(sum, Avx2.SumAbsoluteDifferences(
                    Vector256.Create(a.Slice(i, 32)), Vector256.Create(b.Slice(i, 32))).AsUInt64());
            total = (long)Vector256.Sum(sum);
        }
        else if (Sse2.IsSupported)
        {
            var sum = Vector128<ulong>.Zero;
            for (; i <= a.Length - 16; i += 16)
                sum = Sse2.Add(sum, Sse2.SumAbsoluteDifferences(
                    Vector128.Create(a.Slice(i, 16)), Vector128.Create(b.Slice(i, 16))).AsUInt64());
            total = (long)Vector128.Sum(sum);
        }
        for (; i < a.Length; i++) total += Math.Abs(a[i] - b[i]);
        return total;
    }

    bool Accept(int shift, double err, double zeroErr, int range) =>
        shift != 0 && Math.Abs(shift) < range && zeroErr < double.MaxValue / 2 &&
        err <= Math.Max(3.6, zeroErr * 0.72) && zeroErr - err >= 1.1;

    static double Score(double err, double zeroErr) =>
        Math.Clamp((zeroErr - err) / Math.Max(1.0, zeroErr), 0, 1);

    public int Measure(Frame f, out double confidence)
    {
        confidence = 0;
        LastShift = 0;
        LastConfidence = 0;
        LastError = double.MaxValue;
        if (f.W < 32 || f.H < 48)
        {
            Reset();
            return 0;
        }
        if (f.W != _w || f.H != _h)
        {
            Allocate(f.W, f.H);
            Sample(f, _prev, _prevProfile);
            Buffer.BlockCopy(_prev, 0, _cur, 0, _cur.Length);
            Array.Copy(_prevProfile, _curProfile, _prevProfile.Length);
            return 0;
        }

        Sample(f, _cur, _curProfile);

        // Ignore almost flat frames (solid background, blank page).
        float mean = 0f;
        for (int y = 0; y < _h; y++) mean += _curProfile[y];
        mean /= _h;
        float var = 0f;
        for (int y = 0; y < _h; y++) { float d = _curProfile[y] - mean; var += d * d; }
        double contrast = Math.Sqrt(var / _h);
        if (contrast < 1.1)
        {
            PushCurrentToPrevious();
            return 0;
        }

        // Keep the adaptive height bound, but search one extra pixel where the
        // height allows it: the exclusive acceptance guard then admits exactly
        // MaxShift while still rejecting MaxShift + 1.
        int range = Math.Min(MaxShift + 1, Math.Max(4, _h / 5));
        // Never let a remembered shift turn an unchanged frame into motion.
        double zeroErr = Error2D(0);
        if (zeroErr <= 0.01)
        {
            LastError = zeroErr;
            PushCurrentToPrevious();
            return 0;
        }
        // A verified displacement usually repeats or reverses while scrolling.
        // Try those two candidates first, but only accept them after the same
        // full 2D verification and improvement thresholds as the fallback.
        if (_lastShift != 0)
        {
            for (int pass = 0, s = _lastShift; pass < 2; pass++, s = -s)
            {
                if (Math.Abs(s) >= range) continue;
                double err = Error2D(s);
                if (!Accept(s, err, zeroErr, range)) continue;
                LastShift = s;
                LastError = err;
                LastConfidence = confidence = Score(err, zeroErr);
                _lastShift = s;
                PushCurrentToPrevious();
                return s;
            }
        }
        // Row-profile error for every candidate shift.
        double err0Profile = double.MaxValue;
        int candidateCount = 0;
        int worstIndex = -1;
        double worstErr = double.MinValue;
        for (int s = -range; s <= range; s++)
        {
            int y0 = Math.Max(0, s), y1 = Math.Min(_h, _h + s);
            if (y1 - y0 < _h * 55 / 100) continue;
            double sum = 0;
            int n = 0;
            for (int y = y0; y < y1; y += 2)
            {
                sum += Math.Abs(_curProfile[y] - _prevProfile[y - s]);
                n++;
            }
            double err = n > 0 ? sum / n : double.MaxValue;
            if (s == 0) err0Profile = err;
            // Keep the few lowest-profile-error candidates for 2D verification.
            // Do not discard a neighbour: it may be the exact displacement.
            if (candidateCount < _candShift.Length)
            {
                _candShift[candidateCount] = s;
                _candErr[candidateCount] = err;
                if (candidateCount == _candShift.Length - 1)
                {
                    worstIndex = 0;
                    worstErr = _candErr[0];
                    for (int i = 1; i < candidateCount; i++)
                        if (_candErr[i] > worstErr) { worstErr = _candErr[i]; worstIndex = i; }
                }
                candidateCount++;
            }
            else if (err < worstErr && worstIndex >= 0)
            {
                _candShift[worstIndex] = s;
                _candErr[worstIndex] = err;
                worstErr = double.MinValue;
                worstIndex = 0;
                for (int i = 0; i < candidateCount; i++)
                    if (_candErr[i] > worstErr) { worstErr = _candErr[i]; worstIndex = i; }
            }
        }

        // Always evaluate zero and neighbours even if the profile window missed them.
        int bestShift = 0;
        double bestErr = zeroErr;
        for (int i = 0; i < candidateCount; i++)
        {
            int s = _candShift[i];
            if (s == 0) continue;
            double e = Error2D(s);
            if (e < bestErr - 0.05 || (Math.Abs(e - bestErr) <= 0.05 && Math.Abs(s) < Math.Abs(bestShift)))
            {
                bestErr = e;
                bestShift = s;
            }
        }
        // Refine ±1 around the winner.
        for (int ds = -1; ds <= 1; ds += 2)
        {
            int s = bestShift + ds;
            if (s < -range || s > range || s == 0) continue;
            double e = Error2D(s);
            if (e < bestErr - 0.05)
            {
                bestErr = e;
                bestShift = s;
            }
        }

        LastShift = bestShift;
        LastError = bestErr;
        PushCurrentToPrevious();

        if (!Accept(bestShift, bestErr, zeroErr, range))
        {
            confidence = 0;
            return 0;
        }
        confidence = Score(bestErr, zeroErr);
        LastConfidence = confidence;
        _lastShift = bestShift;
        return bestShift;
    }
}
