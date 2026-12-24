using System.Diagnostics;
using System.Windows.Automation;
using System.Drawing;

namespace LocalLens;

// One instance per UIA scan. No live calls for ordinary controls, and no UIA
// objects or literal strings from the screen retained between scans.
internal sealed class FontHints(IntPtr window)
{
    readonly record struct Key(IntPtr Window, IntPtr Control, Rectangle Box, int NameHash);
    static readonly Dictionary<Key,(long Until,string? Family)> Cache = new();
    static readonly Dictionary<string,FontFamily?> Faces = new(StringComparer.OrdinalIgnoreCase);
    int probes;
    long spent;

    internal string? Read(AutomationElement node,IntPtr control,Rectangle box,string text)
    {
        if (node.GetCachedPropertyValue(AutomationElement.IsTextPatternAvailableProperty) is not true)
            return null;
        var key = new Key(window,control,box,StringComparer.Ordinal.GetHashCode(text));
        long now = Environment.TickCount64;
        lock (Cache)
            if (Cache.TryGetValue(key,out var entry) && entry.Until>now)
                return entry.Family;

        // A provider can block one call. Limit subsequent probes by both count
        // and elapsed time on the UIA worker. OCR and rendering stay independent.
        if (probes>=6 || spent>=Stopwatch.Frequency/250) return null;
        probes++;
        long start = Stopwatch.GetTimestamp();
        string? family = null;
        try
        {
            if (node.TryGetCurrentPattern(TextPattern.Pattern,out var obj) && obj is TextPattern pattern &&
                pattern.DocumentRange.GetAttributeValue(TextPattern.FontNameAttribute) is string raw)
            {
                string value = raw.Trim();
                if (Usable(value)) family = value;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Stale providers, unsupported and mixed attributes use the default face.
        }
        spent += Stopwatch.GetTimestamp()-start;
        lock (Cache)
        {
            if (Cache.Count>=512) Cache.Clear();
            Cache[key] = (now+5000,family);
        }
        return family;
    }

    static bool Usable(string name) => name.Length is >0 and <=64 &&
        !name.Any(char.IsControl) && name.IndexOfAny(['/', '\\', ':', '@'])<0 &&
        !name.Contains("symbol",StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("dings",StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("icon",StringComparison.OrdinalIgnoreCase);

    // At most 32 shared families live for the process. A failed lookup is
    // cached as null. FontFamily resolves local names only, never remote URIs.
    internal static FontFamily Resolve(string? name, FontFamily fallback)
    {
        if (string.IsNullOrEmpty(name) || !Usable(name)) return fallback;
        lock (Faces)
        {
            if (Faces.TryGetValue(name,out var cached)) return cached??fallback;
            if (Faces.Count>=32) return fallback;
            FontFamily? family = null;
            try
            {
                family = new FontFamily(name);
                if (!family.IsStyleAvailable(FontStyle.Regular))
                {
                    family.Dispose();
                    family = null;
                }
            }
            catch (Exception e) when (e is ArgumentException or System.Runtime.InteropServices.ExternalException)
            {
                family?.Dispose();
                family = null;
            }
            Faces[name] = family;
            return family??fallback;
        }
    }
}
