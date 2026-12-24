using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LocalLens;

// Opt-in, local-only diagnostics. Disabled unless LOCAL_LENS_TRACE points to a
// file. Events carry monotonic QPC timestamps and never contain screen pixels;
// text is replaced with a stable hash unless LOCAL_LENS_TRACE_TEXT=1. Dumping
// raw text is intended only for synthetic fixtures.
internal static class Diag
{
    static readonly object Gate = new();
    static StreamWriter? writer;
    static bool initialized, frames, rawText;
    static long dropped;

    public static bool Enabled => Open();
    public static bool FramesEnabled => Open() && frames;
    public static bool TextEnabled => Open() && rawText;

    static bool Open()
    {
        if (initialized) return writer != null;
        initialized = true;
        string? path = Environment.GetEnvironmentVariable("LOCAL_LENS_TRACE");
        if (string.IsNullOrWhiteSpace(path)) return false;
        frames = Environment.GetEnvironmentVariable("LOCAL_LENS_TRACE_FRAMES") == "1";
        rawText = Environment.GetEnvironmentVariable("LOCAL_LENS_TRACE_TEXT") == "1";
        try
        {
            string full = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var stream = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            Append("{\"e\":\"meta\",\"freq\":" + Stopwatch.Frequency.ToString(CultureInfo.InvariantCulture) +
                   ",\"pid\":" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "}");
        }
        catch
        {
            writer = null;
        }
        return writer != null;
    }

    public static long Ticks() => Stopwatch.GetTimestamp();
    public static double Seconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public static string Key(string text)
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in text)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }
    }

    public static void Event(string type, params (string Key, object? Value)[] fields)
    {
        if (!Enabled) return;
        var sb = new StringBuilder(160);
        sb.Append("{\"e\":\"").Append(type).Append("\",\"ts\":")
          .Append(Stopwatch.GetTimestamp().ToString(CultureInfo.InvariantCulture));
        foreach (var (key, value) in fields)
        {
            sb.Append(",\"").Append(key).Append("\":");
            switch (value)
            {
                case null:
                    sb.Append("null");
                    break;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    break;
                case int i:
                    sb.Append(i.ToString(CultureInfo.InvariantCulture));
                    break;
                case long l:
                    sb.Append(l.ToString(CultureInfo.InvariantCulture));
                    break;
                case double d:
                    sb.Append(double.IsFinite(d) ? d.ToString("0.###", CultureInfo.InvariantCulture) : "0");
                    break;
                case float f:
                    sb.Append(float.IsFinite(f) ? f.ToString("0.###", CultureInfo.InvariantCulture) : "0");
                    break;
                default:
                    AppendQuoted(sb, value.ToString() ?? "");
                    break;
            }
        }
        sb.Append('}');
        Append(sb.ToString());
    }

    static void AppendQuoted(StringBuilder sb, string text)
    {
        sb.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    static void Append(string line)
    {
        lock (Gate)
        {
            if (writer == null) return;
            try
            {
                writer.WriteLine(line);
            }
            catch
            {
                writer = null;
            }
        }
    }

    public static void Drop(string reason)
    {
        if (!Enabled) return;
        Interlocked.Increment(ref dropped);
        Event("diag_drop", ("reason", reason), ("total", Interlocked.Read(ref dropped)));
    }
}
