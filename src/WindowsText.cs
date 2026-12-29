using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace LocalLens;

internal sealed class WindowsText
{
    private OcrEngine? cachedEngine;
    private OcrEngine? russianEngine;
    private readonly object engineGate = new();
    private readonly object russianGate = new();
    // Warm only the engine selected by ReadForSource. An immediate hotkey
    // must not queue behind repeated full-size scans of a synthetic image.
    int demand;
    internal static bool PreferBilingual(string source)
        => source=="auto" || SourceLanguage.ScriptOf(source) is "latin" or "cyrillic";
    public void Warm(string source,bool englishSheet=false)
    {
        if(Volatile.Read(ref demand)!=0)return;
        try
        {
            using var probe = new Bitmap(240, 72, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(probe))
            {
                g.Clear(Color.FromArgb(20, 26, 38));
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var font = new Font("Segoe UI", 28f, GraphicsUnit.Pixel);
                g.DrawString("Settings", font, Brushes.White, 16f, 12f);
            }
            if(Volatile.Read(ref demand)!=0)return;
            if(englishSheet){Read(probe);return;}
            if(PreferBilingual(source)&&ReadBilingual(probe)!=null)return;
            if(Volatile.Read(ref demand)==0)ReadForLanguage(probe,source=="auto"?"en":source);
        }
        catch { /* Optional warm-up; the real request retries initialization. */ }
    }
    internal void DemandScan()=>Volatile.Write(ref demand,1);
    // The WinRT OCR engine is a single native session; calls must be serialized.
    public List<(string Text, System.Drawing.Rectangle Box)>? Read(System.Drawing.Bitmap image)
    {
        lock (engineGate) return ReadCore(image, false);
    }
    // Russian OCR reads Latin/English glyphs correctly too (verified against
    // en-US on UI text), and returns real Cyrillic for Russian source. Using it
    // as the bilingual reader prevents Russian text from being turned into
    // Latin lookalike gibberish by an English-only recognizer. Returns null when
    // the Russian OCR language is not installed.
    public List<(string Text, System.Drawing.Rectangle Box)>? ReadBilingual(System.Drawing.Bitmap image)
    {
        lock (russianGate)
        {
            try
            {
                russianEngine ??= OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("ru"));
            }
            catch { russianEngine = null; }
            if (russianEngine == null) return null;
            return ReadCore(image, true);
        }
    }
    private List<(string Text, System.Drawing.Rectangle Box)>? ReadCore(System.Drawing.Bitmap image, bool russian)
    {
        if (image is null) return null;
        try
        {
            OcrEngine? engine;
            if (russian)
                engine = russianEngine ??= OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("ru"));
            else
                engine = cachedEngine ??= OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
            return ReadWithEngine(image, engine);
        }
        catch
        {
            if (russian) russianEngine = null; else cachedEngine = null;
            return null;
        }
    }

    private static List<(string Text, System.Drawing.Rectangle Box)>? ReadWithEngine(
        System.Drawing.Bitmap image, OcrEngine? engine)
    {
        if (image is null || engine is null) return null;
        int maxDim = checked((int)OcrEngine.MaxImageDimension);
        if (maxDim <= 0) return null;

        int fullW = image.Width;
        int fullH = image.Height;
        if (fullW <= 0 || fullH <= 0) return null;

        double scale = Math.Min(1.0, maxDim / (double)Math.Max(fullW, fullH));
        using Bitmap? resized = scale < 1.0
            ? Draw(image,
                   Math.Max(1, Math.Min(maxDim, (int)Math.Round(fullW * scale))),
                   Math.Max(1, Math.Min(maxDim, (int)Math.Round(fullH * scale))),
                   InterpolationMode.HighQualityBicubic)
            : null;

        Bitmap source = resized ?? image;
        if (source.PixelFormat == PixelFormat.Format32bppRgb)
            return Recognize(engine, source, fullW, fullH);

        using Bitmap normalized = Draw(source, source.Width, source.Height, InterpolationMode.NearestNeighbor);
        return Recognize(engine, normalized, fullW, fullH);
    }

    public List<(string Text, System.Drawing.Rectangle Box)>? ReadRussian(System.Drawing.Bitmap image)
    {
        lock (russianGate) return ReadCore(image, true);
    }

    public static IReadOnlyList<string> InstalledTags()
    {
        try { return OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    public static bool HasBilingualReader()
        => InstalledTags().Any(t => t.Equals("ru", StringComparison.OrdinalIgnoreCase) || t.StartsWith("ru-", StringComparison.OrdinalIgnoreCase));

    public static bool HasWindowsLanguage(string code)
    {
        string c = code.ToLowerInvariant();
        if (c == "en") return InstalledTags().Any(t => t.StartsWith("en", StringComparison.OrdinalIgnoreCase));
        if (c == "zh_hant") c = "zh-hant";
        return InstalledTags().Any(t =>
        {
            string l = t.ToLowerInvariant();
            return l == c || l.StartsWith(c + "-", StringComparison.OrdinalIgnoreCase);
        });
    }

    private static string? FindTag(string code)
    {
        string c = code.ToLowerInvariant();
        if (c == "zh_hant") c = "zh-hant";
        return InstalledTags().FirstOrDefault(t =>
        {
            string l = t.ToLowerInvariant();
            return l == c || l.StartsWith(c + "-", StringComparison.OrdinalIgnoreCase);
        });
    }

    private readonly Dictionary<string, OcrEngine> extraEngines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> extraGates = new(StringComparer.OrdinalIgnoreCase);

    // Windows OCR in any installed display language. For Latin/Cyrillic the
    // bilingual ru/en engines are preferred by callers; this covers CJK and
    // other installed language packs.
    public List<(string Text, System.Drawing.Rectangle Box)>? ReadForLanguage(System.Drawing.Bitmap image, string code)
    {
        string? tag = FindTag(code);
        if (tag == null) return null;
        if (tag.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return Read(image);
        if (tag.Equals("ru", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("ru-", StringComparison.OrdinalIgnoreCase)) return ReadRussian(image);
        OcrEngine? engine; object gate;
        lock (extraGates)
        {
            if (!extraEngines.TryGetValue(tag, out engine))
            {
                try { engine = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language(tag)); }
                catch { engine = null; }
                if (engine != null) extraEngines[tag] = engine;
            }
            if (!extraGates.TryGetValue(tag, out gate!)) extraGates[tag] = gate = new object();
        }
        if (engine == null) return null;
        lock (gate)
        {
            try { return ReadWithEngine(image, engine); } catch { return null; }
        }
    }

    private const int MaxPooledScratchBytes = 32 * 1024 * 1024;

    // Copies tightly packed BGRA rows from a (possibly padded or bottom-up)
    // locked bitmap into a caller-provided scratch buffer.
    internal static void CopyBgraRows(Bitmap bmp, int w, int h, byte[] destination)
    {
        int rowBytes = checked(w * 4);
        int byteCount = checked(rowBytes * h);
        if (destination.Length < byteCount) throw new ArgumentException("Scratch buffer is too small.", nameof(destination));
        BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int stride = data.Stride;
            if (stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, destination, 0, byteCount);
            }
            else
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), destination, y * rowBytes, rowBytes);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static List<(string Text, Rectangle Box)>? Recognize(OcrEngine engine, Bitmap bmp, int fullW, int fullH)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int byteCount = checked(w * h * 4);
        byte[]? bgra = null;
        try
        {
            bgra = byteCount<=MaxPooledScratchBytes ? ArrayPool<byte>.Shared.Rent(byteCount)
                : GC.AllocateUninitializedArray<byte>(byteCount);
            CopyBgraRows(bmp, w, h, bgra);

            OcrResult? result;
            using (SoftwareBitmap software = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(0, byteCount, byteCount), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore))
            {
                result = engine.RecognizeAsync(software).AsTask().GetAwaiter().GetResult();
            }
            if (result is null) return null;

            var lines = new List<(string Text, Rectangle Box)>();
            double sx = fullW / (double)w;
            double sy = fullH / (double)h;

            foreach (var line in result.Lines)
            {
                if (line is null) continue;

                var words = new List<(string Text, Rect Box)>();
                foreach (var word in line.Words)
                {
                    if (word is null) continue;
                    string text = word.Text?.Trim() ?? "";
                    Rect box = word.BoundingRect;
                    if (text.Length == 0 || !IsUsable(box)) continue;
                    words.Add((text, box));
                }
                if (words.Count == 0) continue;

                words.Sort((a, b) =>
                {
                    int c = a.Box.X.CompareTo(b.Box.X);
                    return c != 0 ? c : a.Box.Y.CompareTo(b.Box.Y);
                });

                // Repair clipped fragments before line splitting: a wide missing
                // glyph gap would otherwise split a single word into two lines.
                words = CorrectFragments(words, bgra, w, h, sx, sy, fullW, fullH);

                double[] heights = words.Select(x => x.Box.Height).OrderBy(x => x).ToArray();
                double splitGap = Math.Max(3.0, heights[(heights.Length - 1) / 2] * 1.5);

                int start = 0;
                double right = words[0].Box.X + words[0].Box.Width;
                for (int i = 1; i <= words.Count; i++)
                {
                    bool end = i == words.Count;
                    if (!end)
                    {
                        Rect r = words[i].Box;
                        end = r.X - right > splitGap;
                        if (!end) right = Math.Max(right, r.X + r.Width);
                    }
                    if (!end) continue;

                    double left = double.MaxValue, top = double.MaxValue;
                    double rightEdge = double.MinValue, bottom = double.MinValue;
                    var parts = new List<string>(i - start);
                    for (int k = start; k < i; k++)
                    {
                        Rect r = words[k].Box;
                        parts.Add(words[k].Text);
                        left = Math.Min(left, r.X);
                        top = Math.Min(top, r.Y);
                        rightEdge = Math.Max(rightEdge, r.X + r.Width);
                        bottom = Math.Max(bottom, r.Y + r.Height);
                    }

                    string joined = string.Join(" ", parts).Trim();
                    if (joined.Length > 0)
                    {
                        int x0 = Math.Clamp((int)Math.Floor(left / sx), 0, fullW);
                        int y0 = Math.Clamp((int)Math.Floor(top / sy), 0, fullH);
                        int x1 = Math.Clamp((int)Math.Ceiling(rightEdge / sx), 0, fullW);
                        int y1 = Math.Clamp((int)Math.Ceiling(bottom / sy), 0, fullH);
                        if (x1 > x0 && y1 > y0)
                        {
                            Rectangle box = Rectangle.FromLTRB(x0, y0, x1, y1);
                            lines.Add((joined, ExpandBox(bgra, w, h, sx, sy, box, fullW, fullH)));
                        }
                    }

                    start = i;
                    if (i < words.Count)
                        right = words[i].Box.X + words[i].Box.Width;
                }
            }

            return lines;
        }
        finally
        {
            if (bgra is not null)
            {
                // Never retain captured screen content in a pooled scratch buffer.
                Array.Clear(bgra, 0, byteCount);
                if (!MemoryPressure.Low && bgra.Length <= MaxPooledScratchBytes)
                    ArrayPool<byte>.Shared.Return(bgra);
            }
        }
    }

    // Fragment repair is deliberately conservative: only adjacent alphabetic
    // OCR words where one is a single lowercase letter, the gap is glyph-sized
    // and still contains ink, and the rebuilt word is the unique vocabulary
    // match. Vocabulary comes from the same three tables used by Offline.
    private const double EmHeightRatio = 0.76;
    private const double MinFragmentGapEm = 0.3;
    private const double MaxFragmentGapEm = 2.2;
    private const int MaxMissingLetters = 2;
    private const double MinGapInkPerEm = 0.12;
    private const double MinGapColumnsPerEm = 0.05;
    private static readonly string[] VocabularyFiles = { "game.tsv", "ui.tsv", "phrases.tsv", "game-ui.tsv" };
    private static readonly Lazy<HashSet<string>> KnownWords =
        new Lazy<HashSet<string>>(LoadKnownWords, LazyThreadSafetyMode.ExecutionAndPublication);

    private static List<(string Text, Rect Box)> CorrectFragments(
        List<(string Text, Rect Box)> words,
        byte[] bgra, int w, int h, double sx, double sy, int fullW, int fullH)
    {
        if (words.Count < 2) return words;

        var corrected = new List<(string Text, Rect Box)>(words.Count);
        for (int i = 0; i < words.Count; i++)
        {
            if (i + 1 < words.Count &&
                TryMergeFragments(words[i], words[i + 1], bgra, w, h, sx, sy, fullW, fullH, out var merged))
            {
                corrected.Add(merged);
                i++;
            }
            else
            {
                corrected.Add(words[i]);
            }
        }
        return corrected;
    }

    private static bool TryMergeFragments(
        (string Text, Rect Box) left, (string Text, Rect Box) right,
        byte[] bgra, int w, int h, double sx, double sy, int fullW, int fullH,
        out (string Text, Rect Box) merged)
    {
        merged = default;
        string leftText = left.Text;
        string rightText = right.Text;
        if (!IsAsciiWord(leftText) || !IsAsciiWord(rightText)) return false;

        bool leftIsLetter = leftText.Length == 1 && leftText[0] >= 'a' && leftText[0] <= 'z';
        bool rightIsLetter = rightText.Length == 1 && rightText[0] >= 'a' && rightText[0] <= 'z';
        if (leftIsLetter == rightIsLetter) return false;

        double gap = right.Box.X - (left.Box.X + left.Box.Width);
        double em = Math.Max(left.Box.Height, right.Box.Height) / EmHeightRatio;
        if (!double.IsFinite(em) || em < 4.0) return false;
        if (gap < em * MinFragmentGapEm - 0.5 || gap > em * MaxFragmentGapEm + 0.5) return false;

        HashSet<string> known = KnownWords.Value;
        if (known.Count == 0) return false;

        string? missing = null;
        int matches = 0;
        for (int length = 1; length <= MaxMissingLetters && matches <= 1; length++)
        {
            if (length == 1)
            {
                for (char c = 'a'; c <= 'z'; c++)
                {
                    if (!known.Contains(leftText + c + rightText)) continue;
                    matches++;
                    missing = c.ToString();
                    if (matches > 1) return false;
                }
            }
            else
            {
                for (char c1 = 'a'; c1 <= 'z' && matches <= 1; c1++)
                {
                    for (char c2 = 'a'; c2 <= 'z'; c2++)
                    {
                        if (!known.Contains(leftText + c1 + c2 + rightText)) continue;
                        matches++;
                        missing = new string(new[] { c1, c2 });
                        if (matches > 1) return false;
                    }
                }
            }
        }
        if (matches != 1 || missing is null) return false;

        double top = Math.Min(left.Box.Y, right.Box.Y);
        double bottom = Math.Max(left.Box.Y + left.Box.Height, right.Box.Y + right.Box.Height);
        Rectangle span = ToFrameBox(left.Box.X, top, right.Box.X + right.Box.Width, bottom,
            sx, sy, fullW, fullH);
        if (span.Width < 2 || span.Height < 4) return false;
        if (!TrySampleBackground(bgra, w, h, sx, sy, span, fullW, fullH, out int bg)) return false;
        if (!GapHasInk(bgra, w, h, sx, sy, left.Box, right.Box, top, bottom,
                fullW, fullH, bg, em)) return false;

        double x = Math.Min(left.Box.X, right.Box.X);
        double rightEdge = Math.Max(left.Box.X + left.Box.Width, right.Box.X + right.Box.Width);
        merged = (leftText + missing + rightText, new Rect(x, top, rightEdge - x, bottom - top));
        return true;
    }

    private static bool GapHasInk(byte[] bgra, int w, int h, double sx, double sy,
        Rect leftBox, Rect rightBox, double top, double bottom,
        int fullW, int fullH, int bg, double em)
    {
        int x0 = Math.Clamp((int)Math.Ceiling((leftBox.X + leftBox.Width) / sx), 0, fullW);
        int x1 = Math.Clamp((int)Math.Floor(rightBox.X / sx), 0, fullW);
        int y0 = Math.Clamp((int)Math.Ceiling(top / sy), 0, fullH);
        int y1 = Math.Clamp((int)Math.Floor(bottom / sy), 0, fullH);
        if (x1 <= x0 || y1 <= y0) return false;

        int ink = 0;
        int inkColumns = 0;
        for (int x = x0; x < x1; x++)
        {
            bool columnHasInk = false;
            for (int y = y0; y < y1; y++)
            {
                if (ColorDiff(Sample(bgra, w, h, sx, sy, x, y), bg) <= InkTolerance) continue;
                ink++;
                columnHasInk = true;
            }
            if (columnHasInk) inkColumns++;
        }

        int minInk = Math.Max(3, (int)Math.Round(em * MinGapInkPerEm));
        int minColumns = Math.Max(2, (int)Math.Round(em * MinGapColumnsPerEm));
        return ink >= minInk && inkColumns >= minColumns;
    }

    private static Rectangle ToFrameBox(double left, double top, double right, double bottom,
        double sx, double sy, int fullW, int fullH)
    {
        int x0 = Math.Clamp((int)Math.Floor(left / sx), 0, fullW);
        int y0 = Math.Clamp((int)Math.Floor(top / sy), 0, fullH);
        int x1 = Math.Clamp((int)Math.Ceiling(right / sx), 0, fullW);
        int y1 = Math.Clamp((int)Math.Ceiling(bottom / sy), 0, fullH);
        return Rectangle.FromLTRB(x0, y0, x1, y1);
    }

    private static bool IsAsciiWord(string text)
    {
        if (text.Length == 0) return false;
        foreach (char c in text)
            if (!IsAsciiLetter(c)) return false;
        return true;
    }

    private static bool IsAsciiLetter(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    // Only on a confirmed English OCR pass. Native controls and Russian
    // source text must retain the spelling provided by the application.
    // Interior capital I and lower-case l are indistinguishable in many
    // UI fonts. Only apply a repair backed by the local word list.
    // Bitmap game fonts frequently merge lower-case l and the digit 1.
    // Only repair a whole English command, never an arbitrary product code,
    // a trailing number, or a substring of a sentence.
    static readonly string[] GameCommands=[
        "Singleplayer","Multiplayer","Encyclopedia","Leaderboard","Leaderboards",
        "Controller","Controls","Resolution","Fullscreen","Windowed","Difficulty",
        "Tutorial","Tutorials","Inventory","Options","Achievements","Statistics",
        "Continue","Campaign","Campaigns","Skirmish","Loadout","Collection"];
    internal static string RepairGameCommand(string text){
        if(text.Length is <7 or >15||!char.IsAsciiLetter(text[0])||!char.IsAsciiLetter(text[^1])||
            text.AsSpan().IndexOfAny('1','0',' ')<0)return text;
        Span<char> letters=stackalloc char[15];
        int n=0,spaces=0,errors=0;
        foreach(char c in text){
            if(c==' '){
                if(++spaces>1)return text;
                continue;
            }
            if(c is '0' or '1'){
                if(++errors>2)return text;
                letters[n++]=c=='1'?'l':'o';
            }else if(char.IsAsciiLetter(c))letters[n++]=c;
            else return text;
        }
        foreach(string value in GameCommands)
            if(MemoryExtensions.Equals(letters[..n],value.AsSpan(),StringComparison.OrdinalIgnoreCase))return value;
        return text;
    }

    internal static string RepairStems(string text){
        if(!text.Contains('I')||text.Length<4||text.Length>160)return text;
        var tokens=text.Split(' ');bool changed=false;
        for(int i=0;i<tokens.Length;i++){
            string word=tokens[i];
            if(word.Length<4||!word.Contains('I')||!word.Any(char.IsAsciiLetterLower)||
               !IsAsciiWord(word)||KnownWords.Value.Contains(word))continue;
            string fixedWord=word.Replace('I','l');
            if(KnownWords.Value.Contains(fixedWord)){
                tokens[i]=fixedWord;changed=true;
            }
        }
        return changed?string.Join(" ",tokens):text;
    }

    static readonly string[] OptionValues=["afterDelay","onFocusChange","onWindowChange"];
    internal static string RepairEnglishLabel(string word,bool englishColumn){
        if(word.Length is <3 or >32)return word;
        // A thin stroke can vanish between two letters of a camelCase option.
        // Match a single missing character against known UI values only.
        if(word.Length>=7&&char.IsAsciiLetterLower(word[0])&&word.Any(char.IsAsciiLetterUpper)&&IsAsciiWord(word)){
            string? found=null;
            foreach(string value in OptionValues){
                if(word.Length+1!=value.Length)continue;
                int i=0;
                while(i<word.Length&&word[i]==value[i])i++;
                if(i==0||i==word.Length||!word.AsSpan(i).SequenceEqual(value.AsSpan(i+1)))continue;
                if(found!=null)return word;
                found=value;
            }
            if(found!=null)return found;
        }
        if(word[0]=='l'&&word.Length>=5&&IsAsciiWord(word)&&!KnownWords.Value.Contains(word)){
            string corrected="I"+word[1..];
            if(KnownWords.Value.Contains(corrected))return corrected;
        }
        if(!englishColumn||word.Length>12||!char.IsUpper(word[0])||!word.Any(c=>c>127))return word;
        const string cyr="АВЕКМНОРСТХаеорсух";
        const string lat="ABEKMHOPCTXaeopcyx";
        Span<char> ascii=stackalloc char[word.Length];
        for(int i=0;i<word.Length;i++){
            char c=word[i];
            int j=cyr.IndexOf(c);
            if(j<0&&!IsAsciiLetter(c))return word;
            ascii[i]=j<0?c:lat[j];
        }
        string candidate=new(ascii);
        return KnownWords.Value.Contains(candidate)?candidate:word;
    }

    internal static string RepairInitialZero(string word){
        if(word.Length<5||word[0]!='0'||!IsAsciiWord(word[1..]))return word;
        string candidate="O"+word[1..];
        return KnownWords.Value.Contains(candidate)?candidate:word;
    }

    internal static bool KnownUiWord(string token)=>token.Length>=3&&KnownWords.Value.Contains(token);
    private static HashSet<string> LoadKnownWords()
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in VocabularyFiles)
            LoadWordFile(Path.Combine(AppContext.BaseDirectory, file), words);
        return words;
    }

    private static void LoadWordFile(string path, HashSet<string> words)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;
                string start = line.TrimStart();
                if (start.Length == 0 || start[0] == '#') continue;
                int tab = line.IndexOf('\t');
                string source = tab >= 0 ? line[..tab] : line;
                int i = 0;
                while (i < source.Length)
                {
                    while (i < source.Length && !IsAsciiLetter(source[i])) i++;
                    int begin = i;
                    while (i < source.Length && IsAsciiLetter(source[i])) i++;
                    if (i > begin) words.Add(source[begin..i]);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
        catch (System.Security.SecurityException) { }
    }

    private const int BackgroundTolerance = 24;
    private const int InkTolerance = 40;

    // OCR word rects can clip glyph tops/descenders. Recover only rows/columns
    // that still carry ink, stopping at the first flat background gap. All
    // sampling uses the BGRA bytes already copied for OCR, mapped from frame
    // coordinates back to the (possibly downscaled) OCR bitmap.
    private static Rectangle ExpandBox(byte[] bgra, int w, int h, double sx, double sy,
        Rectangle box, int fullW, int fullH)
    {
        if (bgra is null || w <= 0 || h <= 0 || fullW <= 0 || fullH <= 0 ||
            sx <= 0 || sy <= 0 || !double.IsFinite(sx) || !double.IsFinite(sy))
            return box;

        box.Intersect(new Rectangle(0, 0, fullW, fullH));
        if (box.Width < 2 || box.Height < 4) return box;
        if (!TrySampleBackground(bgra, w, h, sx, sy, box, fullW, fullH, out int bg)) return box;

        // Descenders (g, j, p, q, y) can extend well past half the OCR box
        // height on large/bold UI text. Growth still stops at the first flat
        // row/column or border, so a generous limit only recovers real ink.
        int maxGrow = Math.Min(64, Math.Max(8, (int)Math.Round(box.Height * 0.8)));
        int left = box.Left, top = box.Top, right = box.Right, bottom = box.Bottom;

        MeasureRow(bgra, w, h, sx, sy, bg, top, left, right, out int nonBg, out int ink);
        if (HasGlyphInk(nonBg, ink, right - left))
        {
            for (int i = 0; i < maxGrow && top > 0; i++)
            {
                int y = top - 1;
                MeasureRow(bgra, w, h, sx, sy, bg, y, left, right, out nonBg, out ink);
                if (IsFlatOrBorder(nonBg, ink, right - left)) break;
                top = y;
            }
        }

        MeasureRow(bgra, w, h, sx, sy, bg, bottom - 1, left, right, out nonBg, out ink);
        if (HasGlyphInk(nonBg, ink, right - left))
        {
            for (int i = 0; i < maxGrow && bottom < fullH; i++)
            {
                int y = bottom;
                MeasureRow(bgra, w, h, sx, sy, bg, y, left, right, out nonBg, out ink);
                if (IsFlatOrBorder(nonBg, ink, right - left)) break;
                bottom = y + 1;
            }
        }

        MeasureColumn(bgra, w, h, sx, sy, bg, left, top, bottom, out nonBg, out ink);
        if (HasGlyphInk(nonBg, ink, bottom - top))
        {
            for (int i = 0; i < maxGrow && left > 0; i++)
            {
                int x = left - 1;
                MeasureColumn(bgra, w, h, sx, sy, bg, x, top, bottom, out nonBg, out ink);
                if (IsFlatOrBorder(nonBg, ink, bottom - top)) break;
                left = x;
            }
        }

        MeasureColumn(bgra, w, h, sx, sy, bg, right - 1, top, bottom, out nonBg, out ink);
        if (HasGlyphInk(nonBg, ink, bottom - top))
        {
            for (int i = 0; i < maxGrow && right < fullW; i++)
            {
                int x = right;
                MeasureColumn(bgra, w, h, sx, sy, bg, x, top, bottom, out nonBg, out ink);
                if (IsFlatOrBorder(nonBg, ink, bottom - top)) break;
                right = x + 1;
            }
        }

        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static bool TrySampleBackground(byte[] bgra, int w, int h, double sx, double sy,
        Rectangle box, int fullW, int fullH, out int bg)
    {
        // Probe the flat fill immediately outside the OCR rect first. If a
        // clipped descender, tight edge or border breaks that ring up, widen
        // the probe outward to find the same surrounding flat background.
        if (TrySampleRing(bgra, w, h, sx, sy, box, fullW, fullH, 4, out bg)) return true;
        int outer = Math.Clamp((int)Math.Ceiling(box.Height * 0.4), 6, 16);
        return TrySampleRing(bgra, w, h, sx, sy, box, fullW, fullH, outer, out bg);
    }

    private static bool TrySampleRing(byte[] bgra, int w, int h, double sx, double sy,
        Rectangle box, int fullW, int fullH, int band, out int bg)
    {
        bg = 0;
        if (band < 1) return false;
        var hist = new int[4096];
        var sums = new int[4096 * 3];
        int count = 0;

        void Add(int x, int y)
        {
            if (x < 0 || x >= fullW || y < 0 || y >= fullH) return;
            int c = Sample(bgra, w, h, sx, sy, x, y);
            int r = c & 255, g = (c >> 8) & 255, b = (c >> 16) & 255;
            int key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            hist[key]++;
            sums[key * 3] += r;
            sums[key * 3 + 1] += g;
            sums[key * 3 + 2] += b;
            count++;
        }

        for (int d = 1; d <= band; d++)
        {
            int yTop = box.Top - d;
            int yBottom = box.Bottom - 1 + d;
            for (int x = box.Left; x < box.Right; x++)
            {
                Add(x, yTop);
                Add(x, yBottom);
            }
            int xLeft = box.Left - d;
            int xRight = box.Right - 1 + d;
            for (int y = box.Top; y < box.Bottom; y++)
            {
                Add(xLeft, y);
                Add(xRight, y);
            }
        }

        if (count == 0) return false;
        int best = 0;
        for (int i = 1; i < hist.Length; i++)
            if (hist[i] > hist[best]) best = i;
        int n = hist[best];
        if (n == 0) return false;

        int rr = Math.Clamp(sums[best * 3] / n, 0, 255);
        int gg = Math.Clamp(sums[best * 3 + 1] / n, 0, 255);
        int bb = Math.Clamp(sums[best * 3 + 2] / n, 0, 255);
        bg = rr | (gg << 8) | (bb << 16);

        // Only expand on a reasonably flat background; gradients, photos or
        // busy surroundings keep the original OCR rectangle.
        int support = 0;
        for (int d = 1; d <= band; d++)
        {
            int yTop = box.Top - d;
            int yBottom = box.Bottom - 1 + d;
            for (int x = box.Left; x < box.Right; x++)
            {
                if (yTop >= 0 && yTop < fullH && ColorDiff(Sample(bgra, w, h, sx, sy, x, yTop), bg) <= BackgroundTolerance) support++;
                if (yBottom >= 0 && yBottom < fullH && ColorDiff(Sample(bgra, w, h, sx, sy, x, yBottom), bg) <= BackgroundTolerance) support++;
            }
            int xLeft = box.Left - d;
            int xRight = box.Right - 1 + d;
            for (int y = box.Top; y < box.Bottom; y++)
            {
                if (xLeft >= 0 && xLeft < fullW && ColorDiff(Sample(bgra, w, h, sx, sy, xLeft, y), bg) <= BackgroundTolerance) support++;
                if (xRight >= 0 && xRight < fullW && ColorDiff(Sample(bgra, w, h, sx, sy, xRight, y), bg) <= BackgroundTolerance) support++;
            }
        }
        return support * 100 >= count * 55;
    }

    private static bool HasGlyphInk(int nonBg, int ink, int span) =>
        span > 0 && ink > 0 && ink * 100 < span * 90 && nonBg * 100 < span * 95;

    private static bool IsFlatOrBorder(int nonBg, int ink, int span)
    {
        if (span <= 0) return true;
        if (nonBg == 0) return true;
        if (nonBg * 100 >= span * 95) return true;
        int allowedFringe = Math.Max(1, span / 100);
        return ink == 0 && nonBg <= allowedFringe;
    }

    private static void MeasureRow(byte[] bgra, int w, int h, double sx, double sy, int bg,
        int y, int x0, int x1, out int nonBg, out int ink)
    {
        nonBg = 0;
        ink = 0;
        for (int x = x0; x < x1; x++)
        {
            int d = ColorDiff(Sample(bgra, w, h, sx, sy, x, y), bg);
            if (d > BackgroundTolerance) nonBg++;
            if (d > InkTolerance) ink++;
        }
    }

    private static void MeasureColumn(byte[] bgra, int w, int h, double sx, double sy, int bg,
        int x, int y0, int y1, out int nonBg, out int ink)
    {
        nonBg = 0;
        ink = 0;
        for (int y = y0; y < y1; y++)
        {
            int d = ColorDiff(Sample(bgra, w, h, sx, sy, x, y), bg);
            if (d > BackgroundTolerance) nonBg++;
            if (d > InkTolerance) ink++;
        }
    }

    private static int Sample(byte[] bgra, int w, int h, double sx, double sy, int x, int y)
    {
        int px = (int)(x / sx);
        int py = (int)(y / sy);
        if (px < 0) px = 0; else if (px >= w) px = w - 1;
        if (py < 0) py = 0; else if (py >= h) py = h - 1;
        int i = (py * w + px) * 4;
        return bgra[i] | (bgra[i + 1] << 8) | (bgra[i + 2] << 16);
    }

    private static int ColorDiff(int a, int b) => Math.Max(
        Math.Abs((a & 255) - (b & 255)),
        Math.Max(Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)),
                 Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255))));

    private static bool IsUsable(Rect r) =>
        double.IsFinite(r.X) && double.IsFinite(r.Y) &&
        double.IsFinite(r.Width) && double.IsFinite(r.Height) &&
        r.Width >= 2 && r.Height >= 4 && r.Width * r.Height >= 12;

    private static Bitmap Draw(Bitmap src, int w, int h, InterpolationMode mode)
    {
        var dst = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        try
        {
            using var g = Graphics.FromImage(dst);
            g.Clear(Color.White);
            g.InterpolationMode = mode;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
            return dst;
        }
        catch
        {
            dst.Dispose();
            throw;
        }
    }
}

