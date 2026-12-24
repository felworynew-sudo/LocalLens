using System.Text;

namespace LocalLens;

// Local settings for the OpenCode Go powered quick translation (selected text
// popup + image right-click). The API key never leaves this machine except in
// the Authorization header of requests explicitly triggered by the user.
internal sealed class QuickSettings
{
    static readonly object Gate = new();
    static QuickSettings? current;
    public static event Action? Changed;

    public bool Enabled = false;
    public string Model = "deepseek-v4.1-flash";
    public string ApiKey = "";
    public string Target = "ru";

    public const string DefaultModel = "deepseek-v4.1-flash";
    public static readonly (string Code, string Label)[] ModelOptions =
    {
        ("deepseek-v4.1-flash", "DeepSeek V4.1 Flash 1214"),
        ("hy4", "Hy4")
    };

    public static QuickSettings Current
    {
        get
        {
            lock (Gate) return current ??= Load();
        }
    }

    public static string SettingsPath
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("LOCAL_LENS_QUICK_FILE");
            if (!string.IsNullOrWhiteSpace(overridden)) return overridden!;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LocalLens", "quick.tsv");
        }
    }

    public static string NormalizeModel(string? model)
    {
        if (string.Equals(model, "hy4", StringComparison.OrdinalIgnoreCase)) return "hy4";
        return DefaultModel;
    }

    public static string ModelLabel(string model)
    {
        string normalized = NormalizeModel(model);
        foreach (var (code, label) in ModelOptions)
            if (code == normalized) return label;
        return normalized;
    }

    public static QuickSettings Load(string? path = null)
    {
        path ??= SettingsPath;
        var s = new QuickSettings();
        try
        {
            if (File.Exists(path))
            {
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw[..eq].Trim();
                    string value = raw[(eq + 1)..].Trim();
                    switch (key.ToLowerInvariant())
                    {
                        case "enabled": s.Enabled = value is "1" or "true" or "on"; break;
                        case "model": s.Model = NormalizeModel(value); break;
                        case "key":
                        case "apikey":
                            s.ApiKey = value;
                            break;
                        case "target":
                            if (!string.IsNullOrWhiteSpace(value)) s.Target = value.ToLowerInvariant();
                            break;
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return s;
    }

    public void Save(string? path = null)
    {
        path ??= SettingsPath;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var text = new StringBuilder();
            text.Append("enabled=").Append(Enabled ? "1" : "0").Append('\n');
            text.Append("model=").Append(NormalizeModel(Model)).Append('\n');
            text.Append("key=").Append((ApiKey ?? "").Replace("\r", "").Replace("\n", "").Trim()).Append('\n');
            text.Append("target=").Append(string.IsNullOrWhiteSpace(Target) ? "ru" : Target.Trim().ToLowerInvariant()).Append('\n');
            string temp = path + ".tmp";
            File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void Update(Action<QuickSettings> change)
    {
        lock (Gate)
        {
            current ??= Load();
            change(current);
            current.Model = NormalizeModel(current.Model);
            if (string.IsNullOrWhiteSpace(current.Target)) current.Target = "ru";
            if (current.ApiKey != null) current.ApiKey = current.ApiKey.Trim();
            current.Save();
        }
        Changed?.Invoke();
    }

}
