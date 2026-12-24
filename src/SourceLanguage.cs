using System.Drawing;
using System.Text.RegularExpressions;

namespace LocalLens;

// Local-only source-language guard. The translator is English -> Russian, and
// the OCR engine must never feed an already-Russian surface into the model as
// pseudo-English: a Russian paragraph read by an English-only model turns into
// Latin lookalike gibberish ("r naBHafi VIAefi...") and then into nonsense.
internal static class SourceLanguage
{
    public static bool ContainsCyrillic(string? text)
        => !string.IsNullOrEmpty(text) && text.Any(c => c is >= '\u0400' and <= '\u04FF');

    public static int CountCyrillic(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int n = 0;
        foreach (char c in text) if (c is >= '\u0400' and <= '\u04FF') n++;
        return n;
    }

    public static int CountLatin(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int n = 0;
        foreach (char c in text)
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '\u00C0' && c <= '\u024F' && char.IsLetter(c))) n++;
        return n;
    }

    static bool IsHan(char c) => c is >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF';
    static bool IsKana(char c) => c is >= '\u3040' and <= '\u30FF' or >= '\u31F0' and <= '\u31FF';
    static bool IsHangul(char c) => c is >= '\uAC00' and <= '\uD7AF' or >= '\u1100' and <= '\u11FF';

    public static (int han, int kana, int hangul) CountCjk(string? text)
    {
        int h = 0, k = 0, g = 0;
        if (string.IsNullOrEmpty(text)) return (0, 0, 0);
        foreach (char c in text)
        {
            if (IsHan(c)) h++;
            else if (IsKana(c)) k++;
            else if (IsHangul(c)) g++;
        }
        return (h, k, g);
    }

    static readonly HashSet<string> CyrillicLangs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ru", "uk", "bg", "be", "sr", "mk", "kk", "ky", "tg", "mn", "ba", "tt"
    };

    public static string ScriptOf(string? code)
    {
        string c = (code ?? "").ToLowerInvariant();
        if (CyrillicLangs.Contains(c)) return "cyrillic";
        if (c is "zh" or "zh_hant" or "ja" or "ko") return "cjk";
        return "latin";
    }

    // Checks that an OCR/UIA label belongs to the requested source language's
    // script. Keeps already-Russian UI out of an English source and lets a
    // Russian source actually translate Cyrillic labels.
    public static bool AcceptsText(string text, string? sourceCode)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string script = ScriptOf(sourceCode);
        int cyr = CountCyrillic(text), lat = CountLatin(text);
        var (han, kana, hangul) = CountCjk(text);
        int cjk = han + kana + hangul;
        return script switch
        {
            "latin" => lat >= 2 && cyr == 0 && cjk == 0,
            "cyrillic" => cyr >= 2 && cyr * 100 >= (cyr + lat) * 40,
            "cjk" => cjk >= 1 && cjk * 100 >= (cjk + lat) * 25,
            _ => lat + cyr + cjk > 0
        };
    }

    // Auto source detection for the bilingual Windows OCR output (Latin and
    // Cyrillic) plus the most common CJK scripts when an OCR pack supplies them.
    public static string? DetectAutoSource(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int cyr = CountCyrillic(text), lat = CountLatin(text);
        var (han, kana, hangul) = CountCjk(text);
        int cjk = han + kana + hangul;
        int total = cyr + lat + cjk;
        if (total < 2) return null;
        if (cyr >= 6 && cyr * 100 >= total * 30) return "ru";
        if (kana >= 4 && kana * 100 >= total * 20) return "ja";
        if (hangul >= 4 && hangul * 100 >= total * 20) return "ko";
        if (han >= 4 && han * 100 >= total * 20) return "zh";
        if (lat >= 2 && lat * 100 >= total * 35) return "en";
        return null;
    }

    public static string? DetectAutoSource(IEnumerable<string?> texts)
        => DetectAutoSource(string.Join(" ", texts.Where(t => !string.IsNullOrEmpty(t))));

    // Target-aware auto detection for mixed-language surfaces (for example a
    // Russian browser UI with an English image inside). Instead of letting the
    // dominant UI language park the whole screen, pick the language we can
    // actually translate toward targetCode and let ExtractPatches drop lines
    // that belong to the other script.
    public static string? DetectAutoSource(IEnumerable<string?> texts, string? targetCode)
    {
        var lines = texts.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
        if (lines.Count == 0) return null;
        string target = (targetCode ?? "").ToLowerInvariant();
        int enLetters = 0, enLines = 0, ruLetters = 0, ruLines = 0;
        int han = 0, kana = 0, hangul = 0;
        foreach (string line in lines)
        {
            int cyr = CountCyrillic(line), lat = CountLatin(line);
            var (h, k, g) = CountCjk(line);
            han += h; kana += k; hangul += g;
            if (lat >= 2 && cyr == 0 && h + k + g == 0) { enLetters += lat; enLines++; }
            if (cyr >= 2 && cyr * 100 >= (cyr + lat) * 40 && h + k + g == 0) { ruLetters += cyr; ruLines++; }
        }
        int totalText = Math.Max(1, enLetters + ruLetters + han + kana + hangul);
        string? cjk = null;
        if (kana >= 4 && kana * 100 >= totalText * 15) cjk = "ja";
        else if (hangul >= 4 && hangul * 100 >= totalText * 15) cjk = "ko";
        else if (han >= 4 && han * 100 >= totalText * 15) cjk = target == "zh_hant" ? "zh_hant" : "zh";
        bool hasEn = enLines >= 1 && enLetters >= 2;
        bool hasRu = ruLines >= 1 && ruLetters >= 2;
        if (target == "en")
        {
            if (hasRu) return "ru";
            if (hasEn) return "en";
            return cjk;
        }
        if (target == "ru")
        {
            if (hasEn) return "en";
            if (cjk != null) return cjk;
            if (hasRu) return "ru";
            return null;
        }
        if (hasEn) return "en";
        if (hasRu) return "ru";
        return cjk;
    }

    public static string? DetectAutoSource(string? text, string? targetCode)
        => DetectAutoSource(string.IsNullOrWhiteSpace(text) ? Array.Empty<string?>() : new[] { text }, targetCode);

    // Is a model answer plausible in the requested target script?
    public static bool TargetLooksValid(string? targetCode, string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return false;
        string script = ScriptOf(targetCode);
        int cyr = CountCyrillic(result), lat = CountLatin(result);
        var (han, kana, hangul) = CountCjk(result);
        int cjk = han + kana + hangul;
        return script switch
        {
            "latin" => lat > 0 && cyr == 0 && cjk == 0,
            "cyrillic" => cyr > 0,
            "cjk" => cjk > 0,
            _ => lat + cyr + cjk > 0
        };
    }

    // A surface is already Russian/Cyrillic when its OCR/Automation text holds
    // meaningful Cyrillic content (not one stray letter in an English window).
    public static bool IsCyrillicHeavy(string? text)
    {
        int cyr = CountCyrillic(text), lat = CountLatin(text);
        return cyr >= 6 && cyr * 100 >= (cyr + lat) * 30;
    }

    public static bool IsCyrillicHeavy(IEnumerable<string?> texts)
    {
        int cyr = 0, lat = 0;
        foreach (string? text in texts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (char c in text)
            {
                if (c is >= '\u0400' and <= '\u04FF') cyr++;
                else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) lat++;
            }
        }
        return cyr >= 6 && cyr * 100 >= (cyr + lat) * 30;
    }

    // Fallback for the rare machine without the Russian Windows OCR engine:
    // English OCR misreads Cyrillic as tokens mixing letters with digits or
    // punctuation, or with arbitrary lower->upper case switches, e.g.
    // "KOTOP)ft0", "3aJIOXVlJ1", "BOCnPVlHVlMaTbCfi". Clean English UI tokens
    // ("Settings", "New Game", "LocalLens", "Ctrl+S") stay below the threshold.
    public static bool LooksGarbled(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (ContainsCyrillic(text)) return true;
        int total = 0, weird = 0;
        foreach (string raw in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = raw.Trim('.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '[', ']', '{', '}', '—', '–', '«', '»');
            int letters = token.Count(char.IsLetter);
            if (letters == 0) continue;
            total++;
            bool nonAscii = token.Any(c => c > 127);
            bool internalDigit = Regex.IsMatch(token, @"[A-Za-z][0-9]|[0-9][A-Za-z]") && letters >= 2 && token.Length >= 4;
            bool internalSymbol = Regex.IsMatch(token, @"[A-Za-z][()<>\[\]{}•/\\][A-Za-z0-9]|[0-9][()<>•][A-Za-z]");
            bool oddCase = Regex.IsMatch(token, @"[a-z][A-Z]");
            if (nonAscii || internalDigit || internalSymbol || oddCase) weird++;
        }
        return weird >= 2 && weird * 100 >= total * 25;
    }
}
