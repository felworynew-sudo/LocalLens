using System.Drawing;
using System.Globalization;
using System.Text;

namespace LocalLens;

internal static class Paragraphs
{
    internal readonly record struct Row(int Id, string Text, Rectangle Box, int Ink);
    internal sealed record Block(int[] Ids, string Source);

    const int MaxRows = 160;
    const int MaxSourceChars = 300;
    const int MaxTranslatedChars = 1200;
    const int MaxWords = 160;
    const int MinLines = 2;
    const int MaxLines = 4;
    const double SpaceWidth = 0.32;
    const double CapacityPadding = 1.19;

    sealed class Line
    {
        public int Index;
        public int Id;
        public string Text = "";
        public long L, T, R, B, Ink;
        public TextInfo F;
    }

    struct TextInfo
    {
        public int Words;
        public int Letters;
        public int Len;
        public bool Terminal;
        public bool TitleLike;
    }

    sealed class LayoutBox
    {
        public int Original;
        public int Id;
        public long L, T, R, B;
        public int W, H;
        public string? Text;
    }

    static readonly HashSet<string> ContinuationWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a","an","the","this","these","those","my","your","his","her","its","our","their","some","any","each","every","another",
        "and","or","but","nor","so","yet","for","because","although","though","while","whereas","if","unless","until","when",
        "whenever","where","whether","that","which","who","whom","whose","as","than",
        "to","of","in","on","at","by","with","from","into","onto","about","above","across","after","against","along","among",
        "around","before","behind","below","beneath","beside","between","beyond","down","during","except","inside","near","off",
        "out","outside","over","past","since","through","throughout","toward","towards","under","underneath","up","upon","via",
        "within","without","per",
        "is","are","was","were","be","been","being","am","has","have","had","do","does","did","will","would","shall","should",
        "can","could","may","might","must","not","it","he","she","they","we","you","i","them","him","us","me"
    };

    static readonly HashSet<string> EnglishStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","a","an","and","or","but","if","then","than","so","because","while","when","where","which","who","whom","whose",
        "that","this","these","those","it","its","is","are","was","were","be","been","being","am","has","have","had","do",
        "does","did","will","would","shall","should","can","could","may","might","must","not","no","yes","to","of","in","on",
        "at","by","with","from","into","onto","about","above","across","after","against","along","among","around","before",
        "behind","below","beneath","beside","between","beyond","down","during","except","inside","near","off","out","outside",
        "over","past","since","through","throughout","toward","towards","under","underneath","up","upon","via","within",
        "without","per","for","as","also","only","some","any","each","every","another","other","such","more","most","less",
        "many","much","few","several","all","both","either","neither","one","two","he","she","they","we","you","i","them",
        "him","her","his","my","your","our","their","there","here","what","how","why","where","whether","though","although",
        "unless","until"
    };

    static readonly HashSet<string> MinorTitleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a","an","the","and","or","but","nor","for","so","yet","of","in","on","at","to","from","by","with","as","per","via",
        "into","onto","over","under","about","above","across","after","before","between","among","through","during","without",
        "within","against"
    };

    static readonly HashSet<string> RussianConjunctions = new(StringComparer.Ordinal)
    {
        "и","или","а","но","да","либо"
    };

    static readonly HashSet<string> RussianDangling = new(StringComparer.Ordinal)
    {
        "и","а","но","или","либо","да","что","чтобы","как","когда","если","хотя","пока","где","куда","откуда","зачем",
        "почему","потому","поэтому","также","тоже","же","ли","бы","ведь","вот","ни","не","ни","то","чем","тем","так",
        "в","во","на","с","со","к","ко","о","об","обо","от","ото","до","по","за","из","изо","у","для","при","про","над",
        "надо","под","подо","без","безо","через","между","перед","передо","около","вокруг","вдоль","кроме","после","против",
        "ради","сквозь","среди","возле","мимо","поверх","ниже","выше","внутри","вне","только","даже","именно","почти","уже",
        "ещё","еще","просто","очень","этот","эта","это","эти","тот","та","те","весь","вся","все","всё","каждый","любой",
        "свой","своя","своё","свои"
    };

    static readonly string AllowedTypographicSymbols = "–—‘’“”…«»„‚‹›•·°±×÷≤≥≠≈№₽$€£¥©®™";

    internal static List<Block> Group(IReadOnlyList<Row> rows)
    {
        var blocks = new List<Block>();
        if (rows is null || rows.Count == 0) return blocks;

        int n = Math.Min(rows.Count, MaxRows);
        var lines = new List<Line>(n);
        for (int i = 0; i < n; i++)
        {
            Row r = rows[i];
            string? raw = r.Text;
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxSourceChars * 4) continue;
            string? clean = CleanText(raw);
            if (clean is null || clean.Length > MaxSourceChars) continue;
            if (IsListMarker(clean)) continue;
            if (!TryAnalyzeEnglishLine(clean, out TextInfo info)) continue;
            if (info.Words < 3 || info.Letters < 6 || info.TitleLike) continue;
            Rectangle box = r.Box;
            if (box.Width <= 0 || box.Height <= 0) continue;
            long l = box.X;
            long t = box.Y;
            long rr = (long)box.X + box.Width;
            long bb = (long)box.Y + box.Height;
            lines.Add(new Line
            {
                Id = r.Id, Text = clean, L = l, T = t, R = rr, B = bb,
                Ink = (uint)r.Ink & 0xFFFFFFu, F = info
            });
        }
        if (lines.Count < MinLines) return blocks;

        lines.Sort(CompareLines);
        for (int i = 0; i < lines.Count; i++) lines[i].Index = i;
        bool[] used = new bool[lines.Count];

        for (int i = 0; i < lines.Count; i++)
        {
            if (used[i]) continue;
            if (!IsStrongFirst(lines[i].F)) continue;

            List<Line> chosen = TryBuildChain(lines, used, i, false);
            int take = 0;
            string source = "";
            for (int k = chosen.Count; k >= MinLines; k--)
            {
                if (ValidateBlock(chosen, k, false, out source)) { take = k; break; }
            }
            if (take == 0)
            {
                chosen = TryBuildChain(lines, used, i, true);
                for (int k = chosen.Count; k >= MinLines; k--)
                {
                    if (ValidateBlock(chosen, k, true, out source)) { take = k; break; }
                }
            }
            if (take < MinLines) continue;

            var ids = new int[take];
            for (int k = 0; k < take; k++)
            {
                ids[k] = chosen[k].Id;
                used[chosen[k].Index] = true;
            }
            blocks.Add(new Block(ids, source));
        }
        return blocks;
    }

    static int CompareLines(Line a, Line b)
    {
        int c = a.T.CompareTo(b.T); if (c != 0) return c;
        c = a.L.CompareTo(b.L); if (c != 0) return c;
        c = a.B.CompareTo(b.B); if (c != 0) return c;
        c = a.R.CompareTo(b.R); if (c != 0) return c;
        c = a.Id.CompareTo(b.Id); if (c != 0) return c;
        return string.CompareOrdinal(a.Text, b.Text);
    }

    static List<Line> TryBuildChain(List<Line> lines, bool[] used, int start, bool centered)
    {
        var chain = new List<Line>(MaxLines) { lines[start] };
        while (chain.Count < MaxLines)
        {
            Line prev = chain[chain.Count - 1];
            Line? best = null;
            double bestScore = double.MaxValue;
            for (int j = 0; j < lines.Count; j++)
            {
                if (used[j]) continue;
                Line cand = lines[j];
                if (chain.Contains(cand)) continue;
                if (cand.T <= prev.T) continue;
                if (!Compatible(prev, cand, centered)) continue;

                chain.Add(cand);
                string temp = JoinLines(chain, chain.Count);
                chain.RemoveAt(chain.Count - 1);
                if (temp.Length > MaxSourceChars) continue;

                double ha = prev.B - prev.T, hb = cand.B - cand.T;
                double avgH = Math.Max(1.0, (ha + hb) * 0.5);
                double pitch = cand.T - prev.T;
                double dx = centered ? Math.Abs(CenterX(prev) - CenterX(cand)) : Math.Abs((double)(prev.L - cand.L));
                double score = Math.Abs(pitch - 1.75 * avgH) + dx * 0.05;
                if (score < bestScore) { bestScore = score; best = cand; }
            }
            if (best is null) break;
            chain.Add(best);
        }
        return chain;
    }

    static bool Compatible(Line a, Line b, bool centered)
        => GeometryOk(a, b, centered) && CanContinueText(a, b);

    static bool GeometryOk(Line a, Line b, bool centered)
    {
        double ha = a.B - a.T, hb = b.B - b.T;
        if (ha <= 0 || hb <= 0) return false;
        double minH = Math.Min(ha, hb), avgH = (ha + hb) * 0.5;
        // Descenders and outline shadows inflate the first OCR rectangle.
        bool alignedContinuation = !centered && Math.Abs(a.L-b.L)<=3 && EndsWithContinuationWord(a.Text)
                                   && StartsLower(b.Text) && a.F.Len>=35;
        if (Math.Abs(ha - hb) > Math.Max(2.0, minH * (alignedContinuation ? 0.50 : 0.24))) return false;
        if (!SameInk(a.Ink, b.Ink)) return false;

        double pitch = (double)(b.T - a.T);
        if (pitch < avgH * 0.78 || pitch > avgH * 2.35) return false;

        if (centered)
        {
            if (Math.Abs(CenterX(a) - CenterX(b)) > Math.Max(3.0, minH * 0.40)) return false;
        }
        else
        {
            if (Math.Abs((double)(a.L - b.L)) > Math.Max(4.0, minH * 0.45)) return false;
        }

        double overlap = Math.Min(a.R, b.R) - Math.Max(a.L, b.L);
        double minW = Math.Min(a.R - a.L, b.R - b.L);
        if (overlap <= 0 || minW <= 0 || overlap < minW * 0.25) return false;
        return true;
    }

    static bool CanContinueText(Line a, Line b)
    {
        if (IsTerminalEnd(a.Text)) return StartsLower(b.Text);
        if (IsHyphenEnd(a.Text)) return true;
        if (IsStrongPunctuationEnd(a.Text)) return true;
        if (EndsWithContinuationWord(a.Text)) return true;
        return a.F.Words >= 5 && a.F.Letters >= 24;
    }

    static bool SameInk(long a, long b)
    {
        int r1 = (int)((a >> 16) & 255), g1 = (int)((a >> 8) & 255), b1 = (int)(a & 255);
        int r2 = (int)((b >> 16) & 255), g2 = (int)((b >> 8) & 255), b2 = (int)(b & 255);
        int dr = Math.Abs(r1 - r2), dg = Math.Abs(g1 - g2), db = Math.Abs(b1 - b2);
        int max = Math.Max(dr, Math.Max(dg, db));
        int l1 = (r1 * 299 + g1 * 587 + b1 * 114) / 1000;
        int l2 = (r2 * 299 + g2 * 587 + b2 * 114) / 1000;
        return max <= 42 && Math.Abs(l1 - l2) <= 32 && dr * dr + dg * dg + db * db <= 58 * 58;
    }

    static double CenterX(Line l) => (l.L + l.R) * 0.5;

    static string JoinLines(IReadOnlyList<Line> chain, int count)
    {
        if (count <= 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < count && i < chain.Count; i++)
        {
            string t = chain[i].Text;
            if (sb.Length == 0) { sb.Append(t); continue; }
            char last = sb[sb.Length - 1];
            if (IsHyphenChar(last) && t.Length > 0 && char.IsLetterOrDigit(t[0]))
            {
                bool prevLetter = sb.Length >= 2 && char.IsLetter(sb[sb.Length - 2]);
                if (prevLetter && char.IsLetter(t[0]) && char.IsLower(t[0]))
                {
                    sb.Length--;
                    sb.Append(t);
                }
                else
                {
                    sb.Append(t);
                }
            }
            else
            {
                sb.Append(' ').Append(t);
            }
        }
        return sb.ToString();
    }

    static bool IsHyphenChar(char c) => c == '-' || c == '\u2010';
    static bool IsHyphenEnd(string text) => text.Length > 0 && IsHyphenChar(text[text.Length - 1]);

    static char TrailingCoreChar(string text)
    {
        int i = text.Length - 1;
        while (i >= 0)
        {
            char c = text[i];
            if (c == '"' || c == '\'' || c == '\u201D' || c == '\u2019' || c == ')' || c == ']' || c == '}')
            {
                i--;
                continue;
            }
            return c;
        }
        return '\0';
    }

    static bool IsTerminalEnd(string text)
    {
        char c = TrailingCoreChar(text);
        return c == '.' || c == '!' || c == '?' || c == '\u2026';
    }

    static bool IsStrongPunctuationEnd(string text)
    {
        char c = TrailingCoreChar(text);
        return c == ',' || c == ';' || c == ':' || c == '-' || c == '\u2013' || c == '\u2014' || c == '\u2010' || c == '/' || c == '&';
    }

    static bool EndsWithContinuationWord(string text)
    {
        int end = text.Length - 1;
        while (end >= 0 && char.IsWhiteSpace(text[end])) end--;
        int start = end;
        while (start >= 0 && !char.IsWhiteSpace(text[start])) start--;
        string token = text.Substring(start + 1, end - start);
        string core = CoreWord(token);
        return core.Length > 0 && ContinuationWords.Contains(core);
    }

    static bool StartsLower(string text)
    {
        foreach (char c in text)
            if (char.IsLetter(c)) return char.IsLower(c);
        return false;
    }

    static bool IsStrongFirst(TextInfo f) => f.Words >= 5 && f.Letters >= 24 && f.Len >= 28;

    static bool ValidateBlock(List<Line> chain, int count, bool centered, out string source)
    {
        source = "";
        if (count < MinLines || count > MaxLines || count > chain.Count) return false;
        Line first = chain[0];
        if (!IsStrongFirst(first.F)) return false;

        int totalWords = 0, totalLetters = 0;
        double sumH = 0;
        for (int i = 0; i < count; i++)
        {
            Line l = chain[i];
            if (i > 0 && !GeometryOk(chain[i - 1], l, centered)) return false;
            totalWords += l.F.Words;
            totalLetters += l.F.Letters;
            sumH += l.B - l.T;
        }
        Line last = chain[count - 1];
        if (!last.F.Terminal || last.F.Words < 3 || last.F.Letters < 6) return false;
        if (totalWords < 8 || totalLetters < 40) return false;
        for (int i = 1; i < count - 1; i++)
        {
            if (chain[i].F.Words < 3 || chain[i].F.Letters < 8) return false;
        }

        source = JoinLines(chain, count);
        if (source.Length == 0 || source.Length > MaxSourceChars) return false;
        if (CountEnglishStopWords(source) < 2) return false;

        double avgH = sumH / count;
        if (!centered)
        {
            double l0 = first.L;
            double tol = Math.Max(4.0, avgH * 0.55);
            for (int i = 1; i < count; i++)
                if (Math.Abs((double)(chain[i].L - l0)) > tol) return false;
        }
        else
        {
            double c0 = CenterX(first);
            double tol = Math.Max(3.0, avgH * 0.45);
            double maxW = 0;
            for (int i = 0; i < count; i++)
            {
                if (Math.Abs(CenterX(chain[i]) - c0) > tol) return false;
                maxW = Math.Max(maxW, chain[i].R - chain[i].L);
            }
            if (maxW < 160) return false;
            if (count == 2)
            {
                if (first.F.Words < 7 || last.F.Words < 7) return false;
                if (first.F.Letters < 32 || last.F.Letters < 32) return false;
                double w1 = first.R - first.L, w2 = last.R - last.L;
                if (Math.Min(w1, w2) < maxW * 0.55) return false;
                if (Math.Abs(CenterX(first) - CenterX(last)) > Math.Max(2.0, avgH * 0.30)) return false;
            }
            else
            {
                for (int i = 0; i < count - 1; i++)
                {
                    double w = chain[i].R - chain[i].L;
                    if (w < maxW * 0.55) return false;
                }
            }
        }
        return true;
    }

    static bool IsListMarker(string t)
    {
        if (t.Length == 0) return false;
        char c = t[0];
        if ("•●○▪■□◆◇‣⁃∙·".IndexOf(c) >= 0) return true;
        if ((c == '-' || c == '\u2013' || c == '\u2014' || c == '*' || c == '+') && (t.Length == 1 || t[1] == ' '))
            return true;
        int j = 0;
        while (j < t.Length && t[j] >= '0' && t[j] <= '9') j++;
        if (j > 0 && j <= 3 && j < t.Length && (t[j] == '.' || t[j] == ')') &&
            (j + 1 == t.Length || t[j + 1] == ' '))
            return true;
        if (t.Length >= 2 && char.IsLetter(t[0]) && (t[1] == '.' || t[1] == ')') &&
            (t.Length == 2 || t[2] == ' '))
            return true;
        return false;
    }

    static bool TryAnalyzeEnglishLine(string text, out TextInfo info)
    {
        info = default;
        int latinAscii = 0, latinExt = 0, otherLetters = 0, digits = 0, symbols = 0;
        int lowerCount = 0;
        foreach (char c in text)
        {
            if (c == ' ') continue;
            if (IsAsciiLetter(c)) latinAscii++;
            else if (IsLatinExtendedLetter(c)) latinExt++;
            else if (char.IsLetter(c)) otherLetters++;
            else if (char.IsDigit(c)) digits++;
            else if (IsAllowedProseSymbol(c)) symbols++;
            else return false;
            if (char.IsLower(c)) lowerCount++;
        }
        if (otherLetters > 0) return false;
        int letters = latinAscii + latinExt;
        if (letters < 2 || lowerCount == 0) return false;
        if (latinExt > 1 && latinExt * 20 > letters) return false;
        if (HasHardCodeChars(text) || LooksLikeCodePattern(text)) return false;
        if (symbols > 0 && symbols * 100 > (letters + digits) * 65 + 30) return false;

        string[] tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int words = 0, codeTokens = 0;
        foreach (string token in tokens)
        {
            string core = TrimTokenPunct(token);
            if (core.Length == 0) continue;
            bool hasLetter = HasLetter(core);
            bool hasDigit = HasDigit(core);
            if (hasLetter || hasDigit) words++;
            if (hasLetter && (core.IndexOf('_') >= 0 || (hasDigit && core.Length >= 3) || HasAttachedCall(core)))
                codeTokens++;
        }
        if (words == 0) return false;
        if (codeTokens >= 2 && codeTokens * 2 >= words) return false;

        info.Words = words;
        info.Letters = letters;
        info.Len = text.Length;
        info.Terminal = IsTerminalEnd(text);
        info.TitleLike = IsTitleLike(text, tokens);
        return true;
    }

    static bool IsTitleLike(string text, string[] tokens)
    {
        if (IsTerminalEnd(text)) return false;
        var words = new List<string>(tokens.Length);
        foreach (string token in tokens)
        {
            string core = TrimTokenPunct(token);
            if (core.Length == 0 || !HasLetter(core)) continue;
            words.Add(core);
            if (words.Count > 10) return false;
        }
        if (words.Count < 2 || words.Count > 9) return false;
        int significant = 0, capped = 0;
        foreach (string core in words)
        {
            string lower = core.ToLowerInvariant();
            if (MinorTitleWords.Contains(lower)) continue;
            significant++;
            if (char.IsUpper(core[0])) capped++;
        }
        return significant > 0 && capped * 10 >= significant * 8;
    }

    static int CountEnglishStopWords(string source)
    {
        int count = 0;
        foreach (string token in source.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string core = CoreWord(token);
            if (core.Length > 0 && EnglishStopWords.Contains(core)) count++;
        }
        return count;
    }

    static bool HasHardCodeChars(string text)
    {
        const string hard = "{}`\\|~^=<>[]";
        for (int i = 0; i < text.Length; i++)
            if (hard.IndexOf(text[i]) >= 0) return true;
        return false;
    }

    static bool LooksLikeCodePattern(string text)
    {
        if (text.IndexOf("://", StringComparison.Ordinal) >= 0) return true;
        if (text.IndexOf("www.", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (text.IndexOf("()", StringComparison.Ordinal) >= 0) return true;
        if (text.IndexOf(");", StringComparison.Ordinal) >= 0) return true;
        if (text.IndexOf("};", StringComparison.Ordinal) >= 0) return true;
        if (text[text.Length - 1] == ';') return true;
        string[] patterns = { "=>", "->", "::", "==", "!=", "<=", ">=", "&&", "||", "++", "--", "#include", "#!/" };
        foreach (string pattern in patterns)
            if (text.IndexOf(pattern, StringComparison.Ordinal) >= 0) return true;
        return false;
    }

    static bool HasAttachedCall(string core)
    {
        for (int i = 1; i < core.Length; i++)
        {
            char c = core[i], prev = core[i - 1];
            if (c == '(' && (char.IsLetterOrDigit(prev) || prev == '_')) return true;
            if (c == '[' && (char.IsLetterOrDigit(prev) || prev == '_')) return true;
        }
        return false;
    }

    static string CoreWord(string token)
    {
        int a = 0, b = token.Length - 1;
        while (a <= b && !char.IsLetterOrDigit(token[a])) a++;
        while (b >= a && !char.IsLetterOrDigit(token[b])) b--;
        return a > b ? "" : token.Substring(a, b - a + 1).ToLowerInvariant();
    }

    static string TrimTokenPunct(string token)
    {
        int a = 0, b = token.Length - 1;
        while (a <= b && IsTokenEdgePunct(token[a])) a++;
        while (b >= a && IsTokenEdgePunct(token[b])) b--;
        return a > b ? "" : token.Substring(a, b - a + 1);
    }

    static bool IsTokenEdgePunct(char c)
        => !char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '@' && c != '#' && c != '+' && c != '/' && c != '%';

    static bool HasLetter(string token)
    {
        foreach (char c in token) if (char.IsLetter(c)) return true;
        return false;
    }

    static bool HasDigit(string token)
    {
        foreach (char c in token) if (char.IsDigit(c)) return true;
        return false;
    }

    static bool IsAsciiLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
    static bool IsLatinExtendedLetter(char c)
        => ((c >= '\u00C0' && c <= '\u024F') || (c >= '\u1E00' && c <= '\u1EFF')) && char.IsLetter(c);

    static bool IsRussianLetter(char c)
    {
        if (c >= '\u0410' && c <= '\u044F') return true;
        return c == '\u0401' || c == '\u0451';
    }

    static bool IsAllowedProseSymbol(char c)
    {
        if (c >= 0x21 && c <= 0x7E) return true;
        return AllowedTypographicSymbols.IndexOf(c) >= 0;
    }

    static string? CleanText(string? raw)
    {
        if (raw is null) return null;
        var sb = new StringBuilder(Math.Min(raw.Length, 512));
        bool pending = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) pending = true;
                continue;
            }
            if (char.IsControl(c) || char.IsSurrogate(c) || c == '\uFFFD' || c == '\uFEFF' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return null;
            if (pending) { sb.Append(' '); pending = false; }
            sb.Append(c);
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    // ------------------------------------------------------------------ reflow

    internal static string[]? Reflow(string source, string translated, IReadOnlyList<Row> rows, int extraLast=0)
    {
        if (source is null || translated is null || rows is null) return null;
        if (rows.Count <= 0 || rows.Count > MaxRows) return null;
        if (source.Length > MaxSourceChars * 4 || translated.Length > MaxTranslatedChars * 4) return null;

        string? src = CleanText(source);
        string? tr = CleanText(translated);
        if (src is null || tr is null) return null;
        if (src.Length > MaxSourceChars || tr.Length > MaxTranslatedChars) return null;
        if (!ValidateSourceForReflow(src)) return null;
        if (!ValidateTranslatedForReflow(tr)) return null;
        if (!NumbersPreserved(src, tr)) return null;
        if (!IdentifiersPreserved(src, tr)) return null;

        string[] words = tr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int lineCount = rows.Count;
        if (words.Length < lineCount || words.Length > MaxWords) return null;

        var boxes = new LayoutBox[lineCount];
        for (int i = 0; i < lineCount; i++)
        {
            Row r = rows[i];
            Rectangle b = r.Box;
            if (b.Width <= 0 || b.Height <= 0) return null;
            boxes[i] = new LayoutBox
            {
                Original = i, Id = r.Id, L = b.X, T = b.Y,
                R = (long)b.X + b.Width, B = (long)b.Y + b.Height,
                W = b.Width, H = b.Height, Text = r.Text
            };
        }
        Array.Sort(boxes, CompareBoxes);

        var heights = new double[lineCount];
        for (int i = 0; i < lineCount; i++) heights[i] = boxes[i].H;
        Array.Sort(heights);
        double medianH = lineCount % 2 == 0
            ? (heights[lineCount / 2 - 1] + heights[lineCount / 2]) * 0.5
            : heights[lineCount / 2];
        double heightScale = Math.Max(2.0, medianH * 0.5);

        var ratios = new List<double>(lineCount);
        for (int i = 0; i < lineCount; i++)
        {
            string? rt = boxes[i].Text;
            if (rt is null || rt.Length < 2 || rt.Length > MaxSourceChars) continue;
            double units = MeasureScaleText(rt);
            if (units < 3.0) continue;
            double ratio = boxes[i].W / units;
            if (!double.IsFinite(ratio) || ratio <= 0) continue;
            if (ratio < heightScale * 0.35 || ratio > heightScale * 4.0) continue;
            ratios.Add(ratio);
        }
        double scale = heightScale;
        if (ratios.Count > 0)
        {
            ratios.Sort();
            double candidate = ratios[ratios.Count / 2];
            if (double.IsFinite(candidate) && candidate > 0) scale = candidate;
        }

        double[] cap = new double[lineCount];
        for (int i = 0; i < lineCount; i++)
        {
            // The measured Latin glyphs still set the scale. Additional room
            // changes only the wrap budget, never the estimate of font size.
            int bonus=i==lineCount-1?Math.Clamp(extraLast,0,256):0;
            cap[i] = ((double)boxes[i].W+bonus) / scale * (extraLast>0?1.015:CapacityPadding);
            if (!double.IsFinite(cap[i]) || cap[i] <= 0) return null;
        }

        int wordCount = words.Length;
        double[] prefix = new double[wordCount + 1];
        for (int i = 0; i < wordCount; i++) prefix[i + 1] = prefix[i] + MeasureUnits(words[i]);

        const double Inf = 1e100;
        double[,] dp = new double[lineCount + 1, wordCount + 1];
        int[,] prev = new int[lineCount + 1, wordCount + 1];
        for (int k = 0; k <= lineCount; k++)
            for (int i = 0; i <= wordCount; i++) { dp[k, i] = Inf; prev[k, i] = -1; }
        dp[0, 0] = 0;

        for (int k = 1; k <= lineCount; k++)
        {
            int minI = k;
            int maxI = wordCount - (lineCount - k);
            for (int i = minI; i <= maxI; i++)
            {
                double best = Inf;
                int bestJ = -1;
                for (int j = k - 1; j < i; j++)
                {
                    double before = dp[k - 1, j];
                    if (before >= Inf * 0.5) continue;
                    int count = i - j;
                    double width = prefix[i] - prefix[j] + (count - 1) * SpaceWidth;
                    if (width > cap[k - 1] + 1e-7) continue;
                    double cost = before + LineCost(k - 1, j, i, width, cap[k - 1], words, lineCount);
                    if (cost < best - 1e-9) { best = cost; bestJ = j; }
                }
                dp[k, i] = best;
                prev[k, i] = bestJ;
            }
        }
        if (dp[lineCount, wordCount] >= Inf * 0.5) return null;

        var result = new string[lineCount];
        int end = wordCount;
        for (int k = lineCount; k >= 1; k--)
        {
            int start = prev[k, end];
            if (start < 0 || start >= end) return null;
            result[k - 1] = string.Join(" ", words, start, end - start);
            end = start;
        }
        if (end != 0) return null;
        for (int i = 0; i < result.Length; i++)
            if (string.IsNullOrWhiteSpace(result[i])) return null;
        if (!string.Equals(string.Join(" ", result), tr, StringComparison.Ordinal)) return null;
        return result;
    }

    static int CompareBoxes(LayoutBox a, LayoutBox b)
    {
        int c = a.T.CompareTo(b.T); if (c != 0) return c;
        c = a.L.CompareTo(b.L); if (c != 0) return c;
        c = a.B.CompareTo(b.B); if (c != 0) return c;
        c = a.R.CompareTo(b.R); if (c != 0) return c;
        c = a.Id.CompareTo(b.Id); if (c != 0) return c;
        return a.Original.CompareTo(b.Original);
    }

    static double LineCost(int lineIndex, int start, int end, double width, double cap, string[] words, int lineCount)
    {
        double slack = Math.Max(0, cap - width);
        double ratio = cap > 0 ? slack / cap : 1.0;
        bool last = lineIndex == lineCount - 1;
        double cost = last ? ratio * ratio * 14.0 : ratio * ratio * 110.0 + ratio * 6.0;
        int count = end - start;
        string lastWord = CoreWord(words[end - 1]);
        string firstWord = CoreWord(words[start]);
        if (count == 1)
        {
            cost += 220.0;
            if (RussianDangling.Contains(lastWord)) cost += last ? 4500.0 : 700.0;
            else if (RussianConjunctions.Contains(lastWord)) cost += last ? 1500.0 : 250.0;
        }
        else if (RussianDangling.Contains(lastWord))
        {
            cost += last ? 450.0 : 90.0;
            if (RussianConjunctions.Contains(lastWord)) cost += last ? 400.0 : 60.0;
        }
        if (lineIndex > 0 && RussianConjunctions.Contains(firstWord)) cost += 12.0;
        return cost;
    }

    static double MeasureUnits(string s)
    {
        double w = 0;
        for (int i = 0; i < s.Length; i++) w += GlyphWidth(s[i]);
        return w;
    }

    static double MeasureScaleText(string? s)
    {
        if (s is null) return 0;
        int limit = Math.Min(s.Length, MaxSourceChars);
        double w = 0;
        bool any = false;
        for (int i = 0; i < limit; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c))
            {
                if (any) w += SpaceWidth;
            }
            else
            {
                w += GlyphWidth(c);
                any = true;
            }
        }
        return w;
    }

    static double GlyphWidth(char c)
    {
        if (char.IsWhiteSpace(c)) return SpaceWidth;
        if (c >= '0' && c <= '9') return 0.60;
        if (c >= 'A' && c <= 'Z')
        {
            switch (c)
            {
                case 'I': return 0.34;
                case 'M': case 'W': return 1.05;
                case 'J': return 0.55;
                case 'L': return 0.62;
                default: return 0.74;
            }
        }
        if (c >= 'a' && c <= 'z')
        {
            switch (c)
            {
                case 'i': case 'l': case 'j': return 0.28;
                case 'f': case 't': case 'r': return 0.40;
                case 'm': case 'w': return 0.92;
                case 's': case 'c': case 'z': case 'v': return 0.52;
                default: return 0.58;
            }
        }
        if (IsRussianLetter(c))
        {
            if (char.IsUpper(c))
            {
                double baseW = GlyphWidth(char.ToLowerInvariant(c));
                return baseW + (baseW > 0.75 ? 0.16 : 0.14);
            }
            switch (c)
            {
                case 'ж': return 0.90;
                case 'ш': return 0.82;
                case 'щ': return 0.86;
                case 'ю': return 0.82;
                case 'ф': return 0.68;
                case 'ы': return 0.72;
                case 'м': return 0.74;
                case 'т': case 'с': return 0.52;
                case 'ч': return 0.54;
                case 'ь': return 0.50;
                case 'ъ': return 0.58;
                case 'а': case 'е': case 'ё': case 'о': return 0.55;
                case 'г': case 'з': case 'к': return 0.54;
                case 'д': case 'б': return 0.60;
                case 'в': case 'и': case 'й': case 'н': case 'п': return 0.58;
                case 'р': case 'у': return 0.56;
                case 'ц': case 'х': case 'э': case 'я': return 0.58;
                default: return 0.58;
            }
        }
        switch (c)
        {
            case '.': case ',': case ':': case ';': case '!': case '\'': case '`': case '|': return 0.28;
            case '"': return 0.36;
            case '(': case ')': case '[': case ']': case '{': case '}': return 0.38;
            case '-': return 0.36;
            case '\u2013': return 0.52;
            case '\u2014': case '\u2026': return 0.95;
            case '/': case '\\': return 0.45;
            case '%': return 0.75;
            case '@': return 0.85;
            case '&': return 0.72;
            case '?': return 0.46;
            case '+': case '=': case '<': case '>': return 0.58;
            case '_': return 0.50;
            case '#': return 0.60;
            default: return char.IsLetter(c) ? 0.60 : 0.55;
        }
    }

    static bool ValidateSourceForReflow(string s)
    {
        int letters = 0, digits = 0, symbols = 0;
        foreach (char c in s)
        {
            if (c == ' ') continue;
            if (IsAsciiLetter(c)) letters++;
            else if (IsLatinExtendedLetter(c)) letters++;
            else if (char.IsLetter(c)) return false;
            else if (char.IsDigit(c)) digits++;
            else if (IsAllowedProseSymbol(c)) symbols++;
            else return false;
        }
        if (letters < 1) return false;
        if (HasHardCodeChars(s)) return false;
        if (symbols > 0 && symbols * 100 > (letters + digits + symbols) * 45) return false;
        return true;
    }

    static bool ValidateTranslatedForReflow(string s)
    {
        int cyr = 0, latin = 0, digits = 0, symbols = 0, otherLetters = 0;
        foreach (char c in s)
        {
            if (c == ' ') continue;
            if (IsRussianLetter(c)) cyr++;
            else if (IsAsciiLetter(c) || IsLatinExtendedLetter(c)) latin++;
            else if (char.IsLetter(c)) otherLetters++;
            else if (char.IsDigit(c)) digits++;
            else if (IsAllowedProseSymbol(c)) symbols++;
            else return false;
        }
        if (otherLetters > 0) return false;
        int letters = cyr + latin;
        if (letters < 2 || cyr < 2) return false;
        if (cyr * 100 < letters * 40) return false;
        if (HasHardCodeChars(s)) return false;
        if (symbols > 0 && symbols * 100 > (letters + digits + symbols) * 45) return false;

        string[] tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (LooksRepeatedTokens(tokens)) return false;
        if (LooksLikeVowellessGibberish(tokens)) return false;
        return true;
    }

    static bool LooksRepeatedTokens(string[] tokens)
    {
        var cores = new List<string>(tokens.Length);
        foreach (string token in tokens)
        {
            string core = CoreWord(token);
            if (core.Length > 0) cores.Add(core);
        }
        int n = cores.Count;
        for (int i = 1; i < n; i++)
            if (cores[i] == cores[i - 1]) return true;
        for (int i = 0; i + 2 < n; i++)
            if (cores[i] == cores[i + 2] && RussianConjunctions.Contains(cores[i + 1])) return true;
        for (int k = 2; k <= 4; k++)
        {
            for (int i = 0; i + 2 * k <= n; i++)
            {
                bool same = true;
                for (int t = 0; t < k; t++)
                    if (cores[i + t] != cores[i + k + t]) { same = false; break; }
                if (same) return true;
            }
        }
        if (n >= 2 && n % 2 == 0)
        {
            int half = n / 2;
            bool same = true;
            for (int i = 0; i < half; i++)
                if (cores[i] != cores[i + half]) { same = false; break; }
            if (same) return true;
        }
        return false;
    }

    static bool LooksLikeVowellessGibberish(string[] tokens)
    {
        foreach (string token in tokens)
        {
            string raw = TrimTokenPunct(token);
            if (raw.Length < 3) continue;
            bool allCyr = true, anyLower = false;
            foreach (char c in raw)
            {
                if (IsRussianLetter(c)) { if (char.IsLower(c)) anyLower = true; }
                else { allCyr = false; break; }
            }
            if (!allCyr || !anyLower) continue;
            bool vowel = false;
            foreach (char c in raw)
            {
                char lc = char.ToLowerInvariant(c);
                if ("аеёиоуыэюя".IndexOf(lc) >= 0) { vowel = true; break; }
            }
            if (!vowel) return true;
        }
        return false;
    }

    static bool NumbersPreserved(string source, string translated)
    {
        var a = ExtractDigitRuns(source);
        var b = ExtractDigitRuns(translated);
        if (a.Count != b.Count) return false;
        a.Sort(StringComparer.Ordinal);
        b.Sort(StringComparer.Ordinal);
        for (int i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }

    static List<string> ExtractDigitRuns(string s)
    {
        var result = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            if (s[i] >= '0' && s[i] <= '9')
            {
                int start = i;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                result.Add(s.Substring(start, i - start));
            }
            else i++;
        }
        return result;
    }

    static bool IdentifiersPreserved(string source, string translated)
    {
        var a = ExtractIdentifiers(source);
        var b = ExtractIdentifiers(translated);
        if (a.Count != b.Count) return false;
        foreach (var pair in a)
        {
            if (!b.TryGetValue(pair.Key, out int count) || count != pair.Value) return false;
        }
        return true;
    }

    static Dictionary<string, int> ExtractIdentifiers(string s)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string token in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string t = TrimIdentifierToken(token);
            if (t.Length < 2 || !IsProtectedIdentifier(t)) continue;
            result.TryGetValue(t, out int count);
            result[t] = count + 1;
        }
        return result;
    }

    static string TrimIdentifierToken(string token)
    {
        int a = 0, b = token.Length - 1;
        while (a <= b && IsIdentifierEdgePunct(token[a])) a++;
        while (b >= a && IsIdentifierEdgePunct(token[b])) b--;
        return a > b ? "" : token.Substring(a, b - a + 1);
    }

    static bool IsIdentifierEdgePunct(char c)
        => !char.IsLetterOrDigit(c) && c != '_' && c != '@' && c != '#' && c != '+' && c != '-';

    static bool IsProtectedIdentifier(string token)
    {
        bool hasLetter = false, hasDigit = false, hasUnderscore = false, internalUpper = false;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (char.IsLetter(c))
            {
                hasLetter = true;
                if (i > 0 && char.IsUpper(c) && char.IsLower(token[i - 1])) internalUpper = true;
            }
            else if (char.IsDigit(c)) hasDigit = true;
            else if (c == '_') hasUnderscore = true;
        }
        if (hasUnderscore && hasLetter) return true;
        if (internalUpper && hasLetter) return true;
        if (hasLetter && hasDigit) return true;
        return false;
    }
}
