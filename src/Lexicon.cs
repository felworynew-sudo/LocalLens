using System.Text;
using System.Text.RegularExpressions;

namespace LocalLens;

internal sealed class Lexicon
{
    private const int MaxWrapperDepth = 16;
    private const int MaxFallbackWords = 12;

    // Shortcut syntax shared by the trailing-suffix splitter and the fallback tokenizer.
    private const string ModifierPattern = @"(?:Ctrl|Control|Shift|Alt|Win|Windows|Cmd|Command|Option|Meta|Super|Fn)";
    private const string NamedKeyPattern = @"(?:Enter|Return|Esc|Escape|Tab|Space(?:bar)?|Backspace|Delete|Del|Insert|Ins|Home|End|Page\s*Up|Page\s*Down|PgUp|PgDn|Up|Down|Left|Right|Caps\s*Lock|Num\s*Lock|Scroll\s*Lock|Print\s*Screen|Pause|Break|Shift|Ctrl|Control|Alt|Win|Windows|Cmd|Command|Option|Meta|Super|Fn)";
    private const string KeyPattern = @"(?:[A-Za-z0-9]|F(?:[1-9]|1[0-9]|2[0-4])|" + NamedKeyPattern + @")";
    private const string FunctionKeyPattern = @"F(?:[1-9]|1[0-9]|2[0-4])";
    private const string PureKeyPattern = @"(?:Caps\s*Lock|Num\s*Lock|Scroll\s*Lock|Page\s*Up|Page\s*Down|Backspace|PgUp|PgDn|Escape|Control|Shift|Ctrl|Alt|Esc|Tab|Del|Ins)";
    private const string ShortcutTokenPattern = @"(?:(?:" + ModifierPattern + @")\s*\+\s*)+" + KeyPattern + @"|" + FunctionKeyPattern + @"|" + KeyPattern + @"|\d+\s*[-–—]\s*\d+";
    private const string ShortcutTailPattern = @"(?:(?:" + ModifierPattern + @")\s*\+\s*)+" + KeyPattern + @"|" + FunctionKeyPattern + @"|" + PureKeyPattern;

    // These expressions are reached on the first non-dictionary label
    // with punctuation or numbers, often mid-pan. Use the shared interpreter
    // so the window thread never JITs a separate runner for each rule.
    private static readonly Regex TrailingShortcutRegex = new(
        @"^(?<core>.+?)(?<sep>\s+[-–—:]\s+|\s*[|·•–—]\s*|\s+)(?<expr>" + ShortcutTailPattern + @")\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TrailingNamedKeyRegex = new(
        @"^(?<core>.+?)(?<sep>\s+[-–—:]\s+|\s*[|·•–—]\s*|\s+)(?<expr>Enter|Return|Space(?:bar)?|Home|End|Delete|Insert|Pause|Break|Print\s*Screen|Up|Down|Left|Right)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TrailingNumberRegex = new(
        @"^(?<core>.+?)(?<sep>\s+)(?<num>(?:[xX×]\s*)?[#№]?\d+)\s*$",
        RegexOptions.CultureInvariant);

    // Leading list/counter wrapper: "1. Settings", "2) Settings", "3 - Settings", "4 Settings".
    private static readonly Regex LeadingNumberRegex = new(
        @"^(?<prefix>\d{1,4}(?:\s*[.)]\s*|\s*[:\-–—]\s+|\s+))(?<rest>[^\d\s].*)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ShortcutOnlyRegex = new(
        @"^(?:" + ShortcutTokenPattern + @")$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ShortcutActionRegex = new(
        @"^(?:press|hold|tap|use|click)\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ChordAtRegex = new(
        @"\G(?:" + ModifierPattern + @")\s*\+\s*(?:(?:" + ModifierPattern + @")\s*\+\s*)*" + KeyPattern + @"(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FunctionKeyAtRegex = new(
        @"\G" + FunctionKeyPattern + @"(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PureKeyAtRegex = new(
        @"\G" + PureKeyPattern + @"(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PrintfPlaceholderRegex = new(
        @"\G%(?:\d+\$)?[-+0#']*\d*(?:\.\d+)?[a-zA-Z%]",
        RegexOptions.CultureInvariant);

    private enum TokenKind
    {
        Word,
        Space,
        Pass
    }

    private readonly struct Token
    {
        public Token(TokenKind kind, string text)
        {
            Kind = kind;
            Text = text;
        }

        public TokenKind Kind { get; }

        public string Text { get; }
    }

    private readonly Dictionary<string, string> _phrases = new(StringComparer.OrdinalIgnoreCase);

    public Lexicon(string path)
        : this(new[] { path })
    {
    }

    // Files are loaded in order, so a later file overrides an earlier one.
    public Lexicon(IEnumerable<string> paths)
    {
        if (paths is null) return;
        foreach (string path in paths) Load(path);
    }

    // Exact phrase lookup plus wrapper peeling (brackets, placeholders, list
    // numbers, shortcuts, outer punctuation, ellipsis). Never composes a
    // sentence word by word: that conservative fallback is only Draft's job.
    internal string? Exact(string text)=>LookupPhrase(Canonical(text));

    public string? Translate(string text)
    {
        return ResolveText(text, LookupPhrase);
    }

    // Same exact/wrapper resolution against another immutable-by-key store,
    // used for the bounded model cache after the authoritative tables miss.
    public string? TranslateUsing(string text, Func<string, string?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return ResolveText(text, lookup);
    }

    // Fully covered preview: every word must be covered by a phrase entry
    // (primary table first, then optional cached lookup). Numbers, placeholders
    // and shortcut tokens pass through untouched; one unknown word rejects all.
    public string? Draft(string text, Func<string, string?>? cachedLookup = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string raw = text.Trim();
        return raw.Length == 0 ? null : Fallback(raw, cachedLookup);
    }

    private string? LookupPhrase(string canonicalKey)
    {
        return _phrases.TryGetValue(canonicalKey, out string? value) ? value : null;
    }

    private void Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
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
                if (tab <= 0) continue;
                int nextTab = line.IndexOf('\t', tab + 1);
                string value = (nextTab < 0 ? line[(tab + 1)..] : line[(tab + 1)..nextTab]).Trim();
                string key = Canonical(line[..tab]);
                if (key.Length == 0 || value.Length == 0) continue;
                _phrases[key] = value;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
        catch (System.Security.SecurityException) { }
    }

    // Folds typographic/whitespace variants only for dictionary comparisons;
    // display text is always rebuilt from the original characters so numeric
    // values, punctuation and ellipsis glyphs are preserved as displayed.
    internal static string Canonical(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (c is '\uFEFF' or '\u200B' or '\u200C' or '\u200D' or '\u00AD') continue;
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            switch (c)
            {
                case '\u2026': sb.Append("..."); break;
                case '\u2018':
                case '\u2019':
                case '\u02BC': sb.Append('\''); break;
                case '\u201C':
                case '\u201D':
                case '\u201E': sb.Append('"'); break;
                case '\u2010':
                case '\u2011':
                case '\u2012':
                case '\u2013':
                case '\u2014':
                case '\u2212': sb.Append('-'); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private string? ResolveText(string text, Func<string, string?> lookup)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string raw = text.Trim();
        return raw.Length == 0 ? null : ResolveCore(raw, 0, lookup);
    }

    private string? ResolveCore(string raw, int depth, Func<string, string?> lookup)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return null;

        string key = Canonical(raw);
        if (key.Length > 0)
        {
            string? exact = lookup(key);
            if (exact is not null) return PreserveDecoration(exact, raw);
        }

        // A single word contains no brackets, shortcut or punctuation to
        // unwrap. Avoid compiling the wrapper expressions on a scrolling
        // frame just because OCR delivered a fragment of a word.
        if (depth >= MaxWrapperDepth || raw.All(char.IsLetter)) return null;

        // Trailing "(...)", "[...]" or "{...}" group, optionally followed by punctuation.
        if (TrySplitTrailingBracket(raw, out string bracketCore, out string gap, out char open, out string groupInner, out char close, out string tail))
        {
            bool passThrough = IsPassThroughGroup(open, groupInner);
            string? groupTranslation = passThrough ? groupInner : ResolveCore(groupInner, depth + 1, lookup);
            if (groupTranslation is not null)
            {
                string? coreTranslation = ResolveCore(bracketCore, depth + 1, lookup);
                if (coreTranslation is not null)
                    return Combine(string.Empty, coreTranslation, gap + open + groupTranslation + close + tail);
            }
        }

        // Unparenthesized trailing shortcut such as "Save changes Ctrl+S" or "Exit F5".
        if (TrySplitTrailingShortcut(raw, out string shortcutCore, out string shortcutSuffix))
        {
            string? coreTranslation = ResolveCore(shortcutCore, depth + 1, lookup);
            if (coreTranslation is not null)
                return Combine(string.Empty, coreTranslation, shortcutSuffix);
        }

        // Trailing numeric wrapper: "Player 2", "Settings x2".
        if (TrySplitTrailingNumber(raw, out string numberCore, out string numberSuffix))
        {
            string? coreTranslation = ResolveCore(numberCore, depth + 1, lookup);
            if (coreTranslation is not null)
                return Combine(string.Empty, coreTranslation, numberSuffix);
        }

        // A leading placeholder or shortcut, such as "$PLAYER: Settings",
        // "Ctrl+S: Save" or "1. Settings".
        if (TrySplitLeadingWrapper(raw, out string leadingPrefix, out string leadingRest))
        {
            string? remainderTranslation = ResolveCore(leadingRest, depth + 1, lookup);
            if (remainderTranslation is not null)
                return Combine(leadingPrefix, remainderTranslation, string.Empty);
        }

        // A leading translated group, such as "(Advanced) Settings".
        if (TrySplitLeadingBracket(raw, out string leadingGroup, out string leadingInner, out char leadingOpen, out char leadingClose, out string leadingGap, out string leadingTail))
        {
            bool passThrough = IsPassThroughGroup(leadingOpen, leadingInner);
            string? innerTranslation = passThrough ? leadingInner : ResolveCore(leadingInner, depth + 1, lookup);
            if (innerTranslation is not null)
            {
                string? tailTranslation = ResolveCore(leadingTail, depth + 1, lookup);
                if (tailTranslation is not null)
                    return Combine(leadingGroup, innerTranslation, leadingClose + leadingGap + tailTranslation);
            }
        }

        // Trailing ellipsis as one wrapper so the source glyph/count is adopted
        // instead of appending duplicates to a translation that already has one.
        if (TryGetTrailingEllipsis(raw, out int ellipsisStart, out string rawEllipsis) && ellipsisStart > 0)
        {
            string? coreTranslation = ResolveCore(raw[..ellipsisStart], depth + 1, lookup);
            if (coreTranslation is not null)
                return Combine(string.Empty, coreTranslation, rawEllipsis);
        }

        // Outer punctuation: peel one layer at a time so an entry that itself
        // ends in punctuation ("Are you sure?") still matches when the label
        // adds another mark ("Are you sure?!", quoted or wrapped).
        int start = IsDecoration(raw[0]) ? 1 : 0;
        while (start < raw.Length && char.IsWhiteSpace(raw[start])) start++;
        int end = raw.Length - 1;
        if (!(end >= start && IsDecoration(raw[end])) || end <= start) end = raw.Length;
        while (end > start && char.IsWhiteSpace(raw[end - 1])) end--;
        if (start > 0 || end < raw.Length)
        {
            if (start < end && end - start < raw.Length)
            {
                string inner = raw[start..end];
                string? innerTranslation = ResolveCore(inner, depth + 1, lookup);
                if (innerTranslation is not null)
                    return Combine(raw[..start], innerTranslation, raw[end..]);
            }
        }

        // Ambiguous key names (Enter, Space, Home, Delete, arrows) count as a
        // trailing shortcut only when the key name itself is not a real table
        // word. Otherwise "Go Home" would become a mixed-language final string
        // instead of being left for the model (and a fully covered Draft).
        if (TrySplitTrailingNamedKey(raw, out string namedCore, out string namedSuffix, out string namedKey)
            && !_phrases.ContainsKey(Canonical(namedKey)))
        {
            string? namedTranslation = ResolveCore(namedCore, depth + 1, lookup);
            if (namedTranslation is not null)
                return Combine(string.Empty, namedTranslation, namedSuffix);
        }

        return null;
    }

    private static bool TrySplitTrailingBracket(
        string raw,
        out string core,
        out string gap,
        out char open,
        out string inner,
        out char close,
        out string tail)
    {
        core = string.Empty;
        gap = string.Empty;
        inner = string.Empty;
        tail = string.Empty;
        open = '\0';
        close = '\0';

        // Punctuation after the bracket group (for example "Sprint (Shift)!").
        // A closing bracket always belongs to the group, so stop at one.
        int closePos = raw.Length;
        while (closePos > 0)
        {
            char c = raw[closePos - 1];
            if (IsDecoration(c) && c is not (')' or ']' or '}')) closePos--;
            else break;
        }
        if (closePos <= 1) return false;

        char closer = raw[closePos - 1];
        char opener = closer switch
        {
            ')' => '(',
            ']' => '[',
            '}' => '{',
            _ => '\0'
        };
        if (opener == '\0') return false;

        int depth = 0;
        int index = -1;
        for (int i = closePos - 1; i >= 0; i--)
        {
            if (raw[i] == closer) depth++;
            else if (raw[i] == opener)
            {
                depth--;
                if (depth == 0)
                {
                    index = i;
                    break;
                }
            }
        }
        if (index <= 0) return false;

        int cut = index;
        while (cut > 0 && char.IsWhiteSpace(raw[cut - 1])) cut--;
        if (cut == 0) return false;

        core = raw[..cut];
        gap = raw[cut..index];
        inner = raw[(index + 1)..(closePos - 1)];
        tail = raw[closePos..];
        open = opener;
        close = closer;
        return true;
    }

    private static bool TrySplitLeadingBracket(
        string raw,
        out string group,
        out string inner,
        out char open,
        out char close,
        out string gap,
        out string tail)
    {
        group = string.Empty;
        inner = string.Empty;
        gap = string.Empty;
        tail = string.Empty;
        open = '\0';
        close = '\0';
        if (raw.Length < 3) return false;

        char opener = raw[0];
        char closer = opener switch
        {
            '(' => ')',
            '[' => ']',
            '{' => '}',
            _ => '\0'
        };
        if (closer == '\0') return false;

        int depth = 0;
        int closeIndex = -1;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == opener) depth++;
            else if (raw[i] == closer)
            {
                depth--;
                if (depth == 0)
                {
                    closeIndex = i;
                    break;
                }
            }
        }
        if (closeIndex <= 0 || closeIndex >= raw.Length - 1) return false;

        int restStart = closeIndex + 1;
        while (restStart < raw.Length && char.IsWhiteSpace(raw[restStart])) restStart++;
        if (restStart >= raw.Length) return false;

        open = opener;
        close = closer;
        group = raw[..1];
        inner = raw[1..closeIndex];
        gap = raw[(closeIndex + 1)..restStart];
        tail = raw[restStart..];
        return true;
    }

    private static bool TrySplitTrailingShortcut(string raw, out string core, out string suffix)
    {
        core = string.Empty;
        suffix = string.Empty;
        if (raw.Length < 3) return false;
        Match match = TrailingShortcutRegex.Match(raw);
        if (!match.Success) return false;
        string expr = match.Groups["expr"].Value;
        // Ordinary lowercase words such as "Close tab" or "Night shift" are
        // labels, not trailing key hints.
        if (IsAmbiguousPureKey(expr) && !char.IsUpper(expr[0])) return false;
        core = match.Groups["core"].Value;
        if (core.Length == 0) return false;
        suffix = raw[core.Length..];
        return true;
    }

    private static bool TrySplitTrailingNamedKey(string raw, out string core, out string suffix, out string key)
    {
        core = string.Empty;
        suffix = string.Empty;
        key = string.Empty;
        if (raw.Length < 3) return false;
        Match match = TrailingNamedKeyRegex.Match(raw);
        if (!match.Success) return false;
        core = match.Groups["core"].Value;
        if (core.Length == 0) return false;
        key = match.Groups["expr"].Value;
        suffix = raw[core.Length..];
        return true;
    }

    private static bool TrySplitTrailingNumber(string raw, out string core, out string suffix)
    {
        core = string.Empty;
        suffix = string.Empty;
        if (raw.Length < 3) return false;
        Match match = TrailingNumberRegex.Match(raw);
        if (!match.Success) return false;
        core = match.Groups["core"].Value;
        if (core.Length == 0) return false;
        suffix = raw[core.Length..];
        return true;
    }

    private static bool TrySplitLeadingWrapper(string raw, out string prefix, out string rest)
    {
        prefix = string.Empty;
        rest = string.Empty;
        if (raw.Length < 2) return false;

        if (TryMatchPassThrough(raw, 0, out int length) && length > 0 && length < raw.Length)
        {
            int next = length;
            while (next < raw.Length && char.IsWhiteSpace(raw[next])) next++;
            if (next < raw.Length)
            {
                string matched = raw[..length];
                bool boundary = next > length || !char.IsLetterOrDigit(raw[length]);
                bool ordinaryWord = false;
                if (IsAmbiguousPureKey(matched) && next > length)
                {
                    // "Escape Room" / "Tab Settings" are ordinary phrases unless
                    // an explicit separator makes the leading key a clear hint.
                    ordinaryWord = !IsDecoration(raw[next]);
                }
                if (boundary && !ordinaryWord)
                {
                    prefix = raw[..next];
                    rest = raw[next..];
                    return true;
                }
            }
        }

        Match number = LeadingNumberRegex.Match(raw);
        if (number.Success)
        {
            string candidate = number.Groups["prefix"].Value;
            if (candidate.Length > 0 && candidate.Length < raw.Length)
            {
                prefix = candidate;
                rest = raw[candidate.Length..];
                return true;
            }
        }
        return false;
    }

    private static bool IsAmbiguousPureKey(string text)
    {
        string s = text.Trim();
        return s.Equals("tab", StringComparison.OrdinalIgnoreCase)
            || s.Equals("shift", StringComparison.OrdinalIgnoreCase)
            || s.Equals("control", StringComparison.OrdinalIgnoreCase)
            || s.Equals("escape", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKeyCased(string key)
    {
        return !IsAmbiguousPureKey(key) || char.IsUpper(key[0]);
    }

    private static bool IsPassThroughGroup(char open, string inner)
    {
        if (open == '{') return true;
        string s = inner.Trim();
        if (s.Length == 0) return true;
        if (IsShortcutHint(s)) return true;
        if (s[0] is '$' or '%' or '#' or '@' or '{') return true;
        if (IsNumericOnly(s)) return true;
        if (IsDotsOnly(s)) return true;
        return open == '[' && LooksLikePlaceholder(s);
    }

    private static bool IsNumericOnly(string s)
    {
        bool digit = false;
        foreach (char c in s)
        {
            if (char.IsDigit(c)) { digit = true; continue; }
            if (c is '.' or ',' or ':' or '/' or '-' or '+' or '%' || char.IsWhiteSpace(c)) continue;
            return false;
        }
        return digit;
    }

    private static bool IsDotsOnly(string s)
    {
        foreach (char c in s)
            if (c is not ('.' or '\u2026')) return false;
        return s.Length > 0;
    }

    private static bool IsShortcutHint(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return false;
        if (ShortcutOnlyRegex.IsMatch(trimmed)) return true;
        Match action = ShortcutActionRegex.Match(trimmed);
        return action.Success && ShortcutOnlyRegex.IsMatch(action.Groups[1].Value.Trim());
    }

    private static bool LooksLikePlaceholder(string text)
    {
        string s = text.Trim();
        if (s.Length == 0 || s.Length > 64) return false;
        char first = s[0];
        if (first is '$' or '%' or '#' or '{' or '@') return true;

        bool numeric = true;
        foreach (char c in s)
        {
            if (!(char.IsDigit(c) || c is '.' or ',' or ':' or '/' or '-' or '+' or '%' || char.IsWhiteSpace(c)))
            {
                numeric = false;
                break;
            }
        }
        if (numeric) return true;

        // Lowercase identifiers such as [name] or [player_name] are treated as
        // placeholders; capitalized words such as [Recommended] are translated.
        if (!(first == '_' || char.IsLower(first))) return false;
        foreach (char c in s)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ' ')) return false;
        }
        return true;
    }

    // Adds source punctuation to an exact match only when the table value does
    // not already carry its own outer decoration. Ellipsis follows the source.
    private static string PreserveDecoration(string value, string raw)
    {
        if (value.Length == 0) return value;

        if (TryGetTrailingEllipsis(raw, out _, out string rawEllipsis))
        {
            if (TryGetTrailingDots(value, out int dotsStart))
                value = value[..dotsStart] + rawEllipsis;
            else
                value += rawEllipsis;
        }

        DecorationBounds(raw, out int start, out int end);
        if ((start == 0 && end == raw.Length) || start >= end) return value;

        string prefix = raw[..start];
        string suffix = raw[end..];

        if (prefix.Length > 0 && !IsDecoration(value[0]) && HasBracketPartners(prefix, suffix, forPrefix: true))
            value = prefix + value;

        if (suffix.Length > 0 && !IsDecoration(value[^1]) && HasBracketPartners(prefix, suffix, forPrefix: false))
            value += suffix;

        return value;
    }

    private static bool HasBracketPartners(string prefix, string suffix, bool forPrefix)
    {
        return Check('(', ')') && Check('[', ']') && Check('{', '}') && Check('<', '>');

        bool Check(char open, char close)
        {
            int opens = 0;
            int closes = 0;
            foreach (char c in prefix)
                if (c == open) opens++;
            foreach (char c in suffix)
                if (c == close) closes++;
            return forPrefix ? opens <= closes : closes <= opens;
        }
    }

    private static string Combine(string prefix, string translation, string suffix)
    {
        // A translation that already ends in an ellipsis must not get another one
        // from the source; adopt the source glyph/count instead. A lone sentence
        // period adds nothing after an existing translated ellipsis.
        if (TryGetTrailingEllipsis(translation, out int translationDots, out _))
        {
            if (TryGetLeadingEllipsis(suffix, out int suffixLength, out string suffixEllipsis))
            {
                translation = translation[..translationDots] + suffixEllipsis;
                suffix = suffix[suffixLength..];
            }
            else if (suffix.Length > 0 && suffix[0] == '.')
            {
                suffix = suffix[1..];
            }
        }
        return prefix + translation + suffix;
    }

    private static bool IsDecoration(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    private static void DecorationBounds(string text, out int start, out int end)
    {
        start = 0;
        end = text.Length;
        while (start < end && IsDecoration(text[start])) start++;
        while (end > start && IsDecoration(text[end - 1])) end--;
    }

    private static bool TryGetTrailingEllipsis(string text, out int start, out string ellipsis)
    {
        start = text.Length;
        ellipsis = string.Empty;
        if (text.Length == 0) return false;

        int i = text.Length;
        if (text[i - 1] == '\u2026')
        {
            while (i > 0 && text[i - 1] == '\u2026') i--;
            start = i;
            ellipsis = text[i..];
            return true;
        }
        if (text[i - 1] == '.')
        {
            while (i > 0 && text[i - 1] == '.') i--;
            if (text.Length - i >= 2)
            {
                start = i;
                ellipsis = text[i..];
                return true;
            }
        }
        return false;
    }

    private static bool TryGetLeadingEllipsis(string text, out int length, out string ellipsis)
    {
        length = 0;
        ellipsis = string.Empty;
        if (text.Length == 0) return false;

        int i = 0;
        if (text[0] == '\u2026')
        {
            while (i < text.Length && text[i] == '\u2026') i++;
            length = i;
            ellipsis = text[..i];
            return true;
        }
        if (text[0] == '.')
        {
            while (i < text.Length && text[i] == '.') i++;
            if (i >= 2)
            {
                length = i;
                ellipsis = text[..i];
                return true;
            }
        }
        return false;
    }

    private static bool TryGetTrailingDots(string text, out int start)
    {
        start = text.Length;
        if (text.Length == 0) return false;
        char last = text[^1];
        if (last != '.' && last != '\u2026') return false;

        int i = text.Length;
        while (i > 0 && (text[i - 1] == '.' || text[i - 1] == '\u2026')) i--;
        start = i;
        return true;
    }

    // Conservative preview fallback: every word must be covered by a phrase
    // entry, either as a multi-word entry or individually. Numbers, placeholders
    // and shortcuts pass through untouched. A label with an uncovered word stays
    // untranslated rather than showing a partial mixture.
    private string? Fallback(string raw, Func<string, string?>? cachedLookup)
    {
        List<Token> tokens = Tokenize(raw);
        var output = new StringBuilder(raw.Length + 16);
        bool translatedAny = false;
        int i = 0;

        while (i < tokens.Count)
        {
            Token token = tokens[i];
            if (token.Kind != TokenKind.Word)
            {
                output.Append(token.Text);
                i++;
                continue;
            }

            int lastWord = i;
            while (lastWord + 2 < tokens.Count
                && tokens[lastWord + 1].Kind == TokenKind.Space
                && tokens[lastWord + 2].Kind == TokenKind.Word)
            {
                lastWord += 2;
            }

            int firstCandidate = Math.Max(i, lastWord - 2 * (MaxFallbackWords - 1));
            string? translation = null;
            int matchedLast = -1;
            for (int candidateLast = lastWord; candidateLast >= firstCandidate; candidateLast -= 2)
            {
                string key = BuildPhraseKey(tokens, i, candidateLast);
                if (_phrases.TryGetValue(key, out string? found))
                {
                    translation = found;
                    matchedLast = candidateLast;
                    break;
                }
                if (cachedLookup is not null && cachedLookup(key) is string cached && cached.Length > 0)
                {
                    translation = cached;
                    matchedLast = candidateLast;
                    break;
                }
            }

            if (translation is null) return null;
            output.Append(translation);
            translatedAny = true;
            i = matchedLast + 1;
        }

        return translatedAny ? output.ToString() : null;
    }

    private static string BuildPhraseKey(List<Token> tokens, int first, int last)
    {
        var sb = new StringBuilder();
        for (int i = first; i <= last; i += 2)
        {
            if (i > first) sb.Append(' ');
            sb.Append(tokens[i].Text);
        }
        return Canonical(sb.ToString());
    }

    private List<Token> Tokenize(string raw)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < raw.Length)
        {
            char c = raw[i];

            if (char.IsWhiteSpace(c))
            {
                int start = i;
                while (i < raw.Length && char.IsWhiteSpace(raw[i])) i++;
                tokens.Add(new Token(TokenKind.Space, raw[start..i]));
                continue;
            }

            if (TryMatchPassThrough(raw, i, out int passLength))
            {
                tokens.Add(new Token(TokenKind.Pass, raw.Substring(i, passLength)));
                i += passLength;
                continue;
            }

            if (char.IsLetter(c))
            {
                int start = i;
                i++;
                while (i < raw.Length)
                {
                    if (char.IsLetter(raw[i]))
                    {
                        i++;
                        continue;
                    }
                    if (IsApostrophe(raw[i]) && i + 1 < raw.Length && char.IsLetter(raw[i + 1]))
                    {
                        i++;
                        continue;
                    }
                    break;
                }
                tokens.Add(new Token(TokenKind.Word, raw[start..i]));
                continue;
            }

            // Numbers, punctuation, symbols and any remaining non-letter run.
            int passStart = i;
            i++;
            while (i < raw.Length && !char.IsWhiteSpace(raw[i]) && !char.IsLetter(raw[i])) i++;
            tokens.Add(new Token(TokenKind.Pass, raw[passStart..i]));
        }
        return tokens;
    }

    private static bool TryMatchPassThrough(string s, int index, out int length)
    {
        length = 0;
        char c = s[index];

        // Bracketed shortcut hints or placeholders: (Ctrl+S), [F5], (Press E), {name}, [player_name].
        if (c is '(' or '[' or '{')
        {
            char expectedClose = c == '(' ? ')' : c == '[' ? ']' : '}';
            int closeIndex = s.IndexOf(expectedClose, index + 1);
            if (closeIndex > index)
            {
                string inner = s[(index + 1)..closeIndex];
                bool allowed = c == '{'
                    || (inner.Length > 0 && (IsShortcutHint(inner) || (c == '[' && LooksLikePlaceholder(inner))));
                if (allowed)
                {
                    length = closeIndex - index + 1;
                    return true;
                }
            }
        }

        // Common localization placeholders: {0}, {name}, %s, %1$d, $PLAYER, ${name}, #{id}, @user, <tag>.
        if (c == '$' && index + 1 < s.Length)
        {
            char next = s[index + 1];
            if (next == '{')
            {
                int closeIndex = s.IndexOf('}', index + 2);
                if (closeIndex > index + 2)
                {
                    length = closeIndex - index + 1;
                    return true;
                }
            }
            if (next == '(')
            {
                int closeIndex = s.IndexOf(')', index + 2);
                if (closeIndex > index + 2)
                {
                    length = closeIndex - index + 1;
                    return true;
                }
            }
            if (char.IsLetterOrDigit(next) || next == '_')
            {
                int j = index + 2;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
                length = j - index;
                return true;
            }
        }
        if (c == '%')
        {
            Match printf = PrintfPlaceholderRegex.Match(s, index);
            if (printf.Success)
            {
                length = printf.Length;
                return true;
            }
        }
        if (c == '#' && index + 1 < s.Length && s[index + 1] == '{')
        {
            int closeIndex = s.IndexOf('}', index + 2);
            if (closeIndex > index + 2)
            {
                length = closeIndex - index + 1;
                return true;
            }
        }
        if (c == '@' && index + 1 < s.Length && (char.IsLetter(s[index + 1]) || s[index + 1] == '_'))
        {
            int j = index + 2;
            while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] is '_' or '.')) j++;
            length = j - index;
            return true;
        }
        if (c == '<')
        {
            int closeIndex = s.IndexOf('>', index + 1);
            if (closeIndex > index + 1 && closeIndex - index <= 80 && !char.IsWhiteSpace(s[index + 1]))
            {
                length = closeIndex - index + 1;
                return true;
            }
        }

        // Key chords and standalone key names. Ambiguous words such as Home,
        // Enter or Delete are left to the dictionary unless bracketed.
        if (char.IsLetter(c))
        {
            Match chord = ChordAtRegex.Match(s, index);
            if (chord.Success)
            {
                length = chord.Length;
                return true;
            }
            Match functionKey = FunctionKeyAtRegex.Match(s, index);
            if (functionKey.Success)
            {
                length = functionKey.Length;
                return true;
            }
            Match pureKey = PureKeyAtRegex.Match(s, index);
            if (pureKey.Success && IsKeyCased(pureKey.Value))
            {
                length = pureKey.Length;
                return true;
            }

            // A standalone capital letter is normally a key hint (E, F, W A S D).
            if (c is >= 'A' and <= 'Z'
                && (index + 1 >= s.Length || (!char.IsLetter(s[index + 1]) && !char.IsDigit(s[index + 1]))))
            {
                length = 1;
                return true;
            }
        }

        return false;
    }

    private static bool IsApostrophe(char c) => c is '\'' or '\u2019' or '\u2018' or '\u02BC';
}
