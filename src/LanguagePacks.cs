using System.Text;
using System.Text.Json;

namespace LocalLens;

internal enum PackKind { Ocr, Model }

internal sealed record PackRequirement(
    PackKind Kind,
    string Id,
    string Label,
    string? From,
    string? To,
    string? TessCode,
    bool Installed,
    bool Bundled,
    bool Unavailable,
    long SizeBytes);

internal sealed record RouteFiles(string Directory, string FilesJson);

// Local language catalog, model-pack planner and on-demand downloader.
// Translations and OCR stay on this machine; the network is used only when the
// person explicitly presses a download button in Settings.
internal static class LanguagePacks
{
    public static readonly string PacksRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalLens", "packs");
    public static readonly string TessdataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalLens", "tessdata");
    static readonly string EngineDir = Path.Combine(AppContext.BaseDirectory, "engine");
    static readonly string BundledTessdata = Path.Combine(AppContext.BaseDirectory, "tessdata");
    const string TessBaseUrl = "https://github.com/tesseract-ocr/tessdata_fast/raw/main/";

    sealed class ModelFile
    {
        public string Kind = "";
        public string Path = "";
        public long Size;
        public string? Sha256;
    }

    sealed class ModelEntry
    {
        public string From = "", To = "";
        public string Architecture = "";
        public List<ModelFile> Files = new();
    }

    static readonly object Gate = new();
    static bool loaded;
    static string baseUrl = "";
    static readonly Dictionary<string, ModelEntry> models = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, string> tessCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["af"]="afr", ["ar"]="ara", ["az"]="aze", ["be"]="bel", ["bg"]="bul", ["bn"]="ben", ["bs"]="bos",
        ["ca"]="cat", ["cs"]="ces", ["da"]="dan", ["de"]="deu", ["el"]="ell", ["en"]="eng", ["es"]="spa",
        ["et"]="est", ["eu"]="eus", ["fa"]="fas", ["fi"]="fin", ["fr"]="fra", ["gl"]="glg", ["gu"]="guj",
        ["he"]="heb", ["hi"]="hin", ["hr"]="hrv", ["hu"]="hun", ["id"]="ind", ["is"]="isl", ["it"]="ita",
        ["ja"]="jpn", ["kn"]="kan", ["ko"]="kor", ["lt"]="lit", ["lv"]="lav", ["ml"]="mal", ["mr"]="mar",
        ["ms"]="msa", ["nb"]="nor", ["nl"]="nld", ["no"]="nor", ["pl"]="pol", ["pt"]="por", ["ro"]="ron",
        ["ru"]="rus", ["sk"]="slk", ["sl"]="slv", ["sq"]="sqi", ["sr"]="srp", ["sv"]="swe", ["ta"]="tam",
        ["te"]="tel", ["th"]="tha", ["tl"]="tgl", ["tr"]="tur", ["ug"]="uig", ["uk"]="ukr", ["ur"]="urd",
        ["vi"]="vie", ["zh"]="chi_sim", ["zh_hant"]="chi_tra",
    };
    static readonly Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["af"]="Африкаанс", ["ar"]="Арабский", ["az"]="Азербайджанский", ["be"]="Белорусский", ["bg"]="Болгарский",
        ["bn"]="Бенгальский", ["bs"]="Боснийский", ["ca"]="Каталанский", ["cs"]="Чешский", ["da"]="Датский",
        ["de"]="Немецкий", ["el"]="Греческий", ["en"]="Английский", ["es"]="Испанский", ["et"]="Эстонский",
        ["eu"]="Баскский", ["fa"]="Персидский", ["fi"]="Финский", ["fr"]="Французский", ["gl"]="Галисийский",
        ["gu"]="Гуджарати", ["he"]="Иврит", ["hi"]="Хинди", ["hr"]="Хорватский", ["hu"]="Венгерский",
        ["id"]="Индонезийский", ["is"]="Исландский", ["it"]="Итальянский", ["ja"]="Японский", ["kn"]="Каннада",
        ["ko"]="Корейский", ["lt"]="Литовский", ["lv"]="Латышский", ["ml"]="Малаялам", ["mr"]="Маратхи",
        ["ms"]="Малайский", ["nb"]="Норвежский (букмол)", ["nl"]="Нидерландский", ["no"]="Норвежский",
        ["pl"]="Польский", ["pt"]="Португальский", ["ro"]="Румынский", ["ru"]="Русский", ["sk"]="Словацкий",
        ["sl"]="Словенский", ["sq"]="Албанский", ["sr"]="Сербский", ["sv"]="Шведский", ["ta"]="Тамильский",
        ["te"]="Телугу", ["th"]="Тайский", ["tl"]="Тагальский", ["tr"]="Турецкий", ["ug"]="Уйгурский",
        ["uk"]="Украинский", ["ur"]="Урду", ["vi"]="Вьетнамский", ["zh"]="Китайский (упр.)",
        ["zh_hant"]="Китайский (трад.)", ["hbs"]="Сербохорватский",
    };

    static void EnsureLoaded()
    {
        if (loaded) return;
        lock (Gate)
        {
            if (loaded) return;
            loaded = true;
            try
            {
                string manifest = Path.Combine(EngineDir, "models.json");
                if (!File.Exists(manifest)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest, Encoding.UTF8));
                var root = doc.RootElement;
                baseUrl = root.TryGetProperty("baseUrl", out var bu) ? bu.GetString() ?? "" : "";
                if (!root.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Object) return;
                foreach (var prop in list.EnumerateObject())
                {
                    var v = prop.Value;
                    var entry = new ModelEntry
                    {
                        From = v.TryGetProperty("from", out var f) ? f.GetString() ?? "" : "",
                        To = v.TryGetProperty("to", out var t) ? t.GetString() ?? "" : "",
                        Architecture = v.TryGetProperty("architecture", out var a) ? a.GetString() ?? "" : ""
                    };
                    if (v.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var fileProp in files.EnumerateObject())
                        {
                            var file = fileProp.Value;
                            var mf = new ModelFile
                            {
                                Kind = fileProp.Name,
                                Path = file.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "",
                                Size = file.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? sz : 0,
                                Sha256 = file.TryGetProperty("sha256", out var sh) ? sh.GetString() : null
                            };
                            if (mf.Path.Length > 0) entry.Files.Add(mf);
                        }
                    }
                    if (entry.From.Length > 0 && entry.To.Length > 0 && entry.Files.Count > 0)
                        models[entry.From + "-" + entry.To] = entry;
                }
            }
            catch { /* bundled en-ru still works without a manifest */ }
        }
    }

    public static string LanguageName(string code)
    {
        if (string.Equals(code, "auto", StringComparison.OrdinalIgnoreCase)) return "Все языки (авто)";
        return names.TryGetValue(code, out string? n) ? n : code.ToUpperInvariant();
    }

    public static string PairLabel(string source, string target)
    {
        string from = string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase) ? "Авто" : LanguageName(source);
        return from + " / " + LanguageName(target);
    }

    public static string? TessCode(string code)
        => tessCodes.TryGetValue(code, out string? t) ? t : null;

    public static bool HasModel(string from, string to)
    {
        EnsureLoaded();
        return models.ContainsKey(from + "-" + to);
    }

    public static bool HasRoute(string from, string to)
    {
        EnsureLoaded();
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return true;
        if (models.ContainsKey(from + "-" + to)) return true;
        if (from != "en" && to != "en" && models.ContainsKey(from + "-en") && models.ContainsKey("en-" + to)) return true;
        return false;
    }

    public static List<string> Sources()
    {
        EnsureLoaded();
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "en" };
        foreach (var m in models.Values) set.Add(m.From);
        return OrderCodes(set);
    }

    public static List<string> Targets()
    {
        EnsureLoaded();
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in models.Values) set.Add(m.To);
        if (set.Count == 0) set.Add("ru");
        return OrderCodes(set);
    }

    static List<string> OrderCodes(IEnumerable<string> codes)
    {
        string[] popular = { "ru", "en", "de", "fr", "es", "it", "zh", "ja", "ko", "pt", "pl", "uk", "tr" };
        var all = codes.ToList();
        var ordered = new List<string>();
        foreach (string p in popular)
        {
            string? hit = all.FirstOrDefault(c => string.Equals(c, p, StringComparison.OrdinalIgnoreCase));
            if (hit != null) { ordered.Add(hit); all.Remove(hit); }
        }
        ordered.AddRange(all.OrderBy(LanguageName, StringComparer.CurrentCultureIgnoreCase));
        return ordered;
    }

    public static string RouteLabel(string from, string to) => LanguageName(from) + " / " + LanguageName(to);

    public static long RouteSizeBytes(string from, string to)
    {
        EnsureLoaded();
        long sum = 0;
        if (models.TryGetValue(from + "-" + to, out var m))
        {
            foreach (var f in m.Files)
            {
                if (f.Size > 0) sum += f.Size;
                else if (f.Kind == "lexicalShortlist") sum += 4_500_000;
                else if (f.Kind.Contains("Vocab", StringComparison.OrdinalIgnoreCase) || f.Kind == "vocab") sum += 1_200_000;
            }
        }
        return sum > 0 ? sum : 35_000_000;
    }

    public static string FormatSize(long bytes)
    {
        double mb = bytes / 1048576.0;
        if (mb < 1) return "<1 МБ";
        return (mb >= 10 ? Math.Round(mb).ToString("0") : mb.ToString("0.0")) + " МБ";
    }

    static string PackDir(string from, string to) => Path.Combine(PacksRoot, from + "-" + to);

    static bool Bundled(string from, string to)
        => from == "en" && to == "ru"
           && File.Exists(Path.Combine(EngineDir, "model.bin"))
           && File.Exists(Path.Combine(EngineDir, "vocab.bin"))
           && File.Exists(Path.Combine(EngineDir, "lexicalShortlist.bin"));

    static bool RouteInstalled(string from, string to)
    {
        if (Bundled(from, to)) return true;
        EnsureLoaded();
        string dir = PackDir(from, to);
        if (!File.Exists(Path.Combine(dir, "model.bin")) || !File.Exists(Path.Combine(dir, "lexicalShortlist.bin")))
            return false;
        if (File.Exists(Path.Combine(dir, "vocab.bin"))) return true;
        return File.Exists(Path.Combine(dir, "srcVocab.bin")) && File.Exists(Path.Combine(dir, "trgVocab.bin"));
    }

    // Returns the worker launch description for a downloaded/bundled route or
    // null when the route is not installed (or does not exist in the manifest).
    public static RouteFiles? GetRouteFiles(string from, string to)
    {
        if (from == "en" && to == "ru" && Bundled(from, to))
            return new RouteFiles(EngineDir,
                "{\"model\":\"model.bin\",\"shortlist\":\"lexicalShortlist.bin\",\"vocabs\":[\"vocab.bin\"]}");
        EnsureLoaded();
        if (!models.ContainsKey(from + "-" + to) || !RouteInstalled(from, to)) return null;
        string dir = PackDir(from, to);
        bool twoVocabs = File.Exists(Path.Combine(dir, "srcVocab.bin")) && File.Exists(Path.Combine(dir, "trgVocab.bin"));
        string files = twoVocabs
            ? "{\"model\":\"model.bin\",\"shortlist\":\"lexicalShortlist.bin\",\"vocabs\":[\"srcVocab.bin\",\"trgVocab.bin\"]}"
            : "{\"model\":\"model.bin\",\"shortlist\":\"lexicalShortlist.bin\",\"vocabs\":[\"vocab.bin\"]}";
        return new RouteFiles(dir, files);
    }

    static bool OcrInstalled(string lang)
    {
        if (lang == "auto") return true;
        string? tess = TessCode(lang);
        if (tess != null)
        {
            if (File.Exists(Path.Combine(TessdataRoot, tess + ".traineddata"))) return true;
            if (tess == "eng" && File.Exists(Path.Combine(BundledTessdata, "eng.traineddata"))) return true;
        }
        return WindowsText.HasWindowsLanguage(lang);
    }

    static bool NeedsOcrDownload(string lang)
    {
        if (lang == "auto" || OcrInstalled(lang)) return false;
        // Latin and Cyrillic UI text is read by the bilingual Windows OCR engine.
        string script = SourceLanguage.ScriptOf(lang);
        if ((script == "latin" || script == "cyrillic") && WindowsText.HasBilingualReader()) return false;
        return TessCode(lang) != null;
    }

    public static List<PackRequirement> Plan(string source, string target)
    {
        EnsureLoaded();
        var list = new List<PackRequirement>();
        void AddRoute(string from, string to)
        {
            if (from == to) return;
            string id = from + "-" + to;
            if (list.Any(r => r.Kind == PackKind.Model && r.Id == id)) return;
            bool exists = models.ContainsKey(id);
            bool installed = exists && RouteInstalled(from, to);
            bool bundled = installed && Bundled(from, to);
            bool viaPivot = !exists && from != "en" && to != "en"
                && models.ContainsKey(from + "-en") && models.ContainsKey("en-" + to);
            if (viaPivot)
            {
                AddRoute(from, "en");
                AddRoute("en", to);
                return;
            }
            list.Add(new PackRequirement(PackKind.Model, id, RouteLabel(from, to), from, to, null,
                installed, bundled, !exists, RouteSizeBytes(from, to)));
        }

        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            // nothing to translate
        }
        else if (string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase))
        {
            if (target == "ru")
            {
                AddRoute("en", "ru");
            }
            else
            {
                if (target != "ru") AddRoute("ru", "en");
                AddRoute("en", target);
            }
        }
        else if (models.ContainsKey(source + "-" + target) || source == "en" || target == "en")
        {
            AddRoute(source, target);
        }
        else if (models.ContainsKey(source + "-en") && models.ContainsKey("en-" + target))
        {
            AddRoute(source, "en");
            AddRoute("en", target);
        }
        else
        {
            list.Add(new PackRequirement(PackKind.Model, source + "-" + target,
                RouteLabel(source, target), source, target, null, false, false, true, 0));
        }

        if (!string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string script = SourceLanguage.ScriptOf(source);
            bool windowsHandles = (script == "latin" || script == "cyrillic") && WindowsText.HasBilingualReader();
            bool installed = OcrInstalled(source) || windowsHandles;
            bool needs = NeedsOcrDownload(source);
            if (!installed)
            {
                string? tess = TessCode(source);
                list.Add(new PackRequirement(PackKind.Ocr, "ocr-" + source,
                    "OCR: " + LanguageName(source), null, null, tess, false, false, tess == null, 3_500_000));
            }
            else if (needs)
            {
                // unreachable (installed and needs are complementary)
            }
        }
        return list;
    }

    public static bool PairReady(string source, string target)
        => Plan(source, target).All(r => r.Installed);

    static readonly HttpClient Http = CreateHttp();
    static HttpClient CreateHttp()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("LocalLens/1.0");
        return c;
    }

    static string ManifestFileName(string kind) => kind switch
    {
        "model" => "model.bin",
        "lexicalShortlist" => "lexicalShortlist.bin",
        "vocab" => "vocab.bin",
        "srcVocab" => "srcVocab.bin",
        "trgVocab" => "trgVocab.bin",
        _ => kind + ".bin"
    };

    public static async Task EnsureAsync(PackRequirement req, IProgress<double>? progress, CancellationToken ct)
    {
        if (req.Installed) { progress?.Report(1); return; }
        if (req.Unavailable) throw new InvalidOperationException("Для этого языка нет доступного пакета.");
        if (req.Kind == PackKind.Ocr)
        {
            await DownloadTessdataAsync(req.TessCode ?? throw new InvalidOperationException("Нет кода OCR"), progress, ct).ConfigureAwait(false);
            return;
        }
        await DownloadRouteAsync(req.From!, req.To!, progress, ct).ConfigureAwait(false);
    }

    static async Task DownloadTessdataAsync(string tess, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(TessdataRoot);
        string final = Path.Combine(TessdataRoot, tess + ".traineddata");
        string temp = final + ".part";
        using var resp = await Http.GetAsync(TessBaseUrl + tess + ".traineddata", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0;
        await using (var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
        {
            byte[] buffer = new byte[65536];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (total > 0) progress?.Report(Math.Clamp(done / (double)total, 0, 1));
            }
        }
        if (new FileInfo(temp).Length < 100_000)
        {
            try { File.Delete(temp); } catch { }
            throw new IOException("Загруженный OCR-файл повреждён.");
        }
        File.Move(temp, final, true);
        progress?.Report(1);
    }

    static async Task DownloadRouteAsync(string from, string to, IProgress<double>? progress, CancellationToken ct)
    {
        EnsureLoaded();
        string key = from + "-" + to;
        if (!models.TryGetValue(key, out var entry) || entry.Files.Count == 0)
            throw new InvalidOperationException("Модель " + RouteLabel(from, to) + " отсутствует в каталоге.");
        string dir = PackDir(from, to);
        Directory.CreateDirectory(dir);
        long totalBytes = 0;
        var sizes = new Dictionary<string, long>();
        // Sizes in the manifest are uncompressed. Compressed downloads are not
        // listed, so use a rough ratio only for the progress bar denominator.
        foreach (var f in entry.Files) { long s = f.Size > 0 ? f.Size : f.Kind == "lexicalShortlist" ? 4_500_000 : 1_200_000; sizes[f.Kind] = s; totalBytes += s; }
        long completedBase = 0;
        foreach (var f in entry.Files)
        {
            ct.ThrowIfCancellationRequested();
            long fileSize = sizes[f.Kind];
            string final = Path.Combine(dir, ManifestFileName(f.Kind));
            if (File.Exists(final) && new FileInfo(final).Length > 0)
            {
                completedBase += fileSize;
                continue;
            }
            string url = baseUrl.TrimEnd('/') + "/" + f.Path;
            string gzTemp = final + ".gz.part";
            string outTemp = final + ".part";
            using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long gzTotal = resp.Content.Headers.ContentLength ?? 0;
                await using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(gzTemp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
                byte[] buffer = new byte[65536];
                long done = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    if (gzTotal > 0)
                        progress?.Report(Math.Clamp((completedBase + fileSize * (done / (double)gzTotal)) / Math.Max(1, totalBytes), 0, 1));
                }
            }
            await using (var gz = File.OpenRead(gzTemp))
            await using (var gunzip = new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionMode.Decompress))
            await using (var output = new FileStream(outTemp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                await gunzip.CopyToAsync(output, ct).ConfigureAwait(false);
            try { File.Delete(gzTemp); } catch { }
            var info = new FileInfo(outTemp);
            if (f.Size > 0 && info.Length != f.Size)
            {
                try { File.Delete(outTemp); } catch { }
                throw new IOException("Размер файла модели не совпал с каталогом.");
            }
            if (!string.IsNullOrEmpty(f.Sha256))
            {
                string sha;
                await using (var read = File.OpenRead(outTemp))
                    sha = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(read, ct).ConfigureAwait(false)).ToLowerInvariant();
                if (!string.Equals(sha, f.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(outTemp); } catch { }
                    throw new IOException("Контрольная сумма файла модели не совпала.");
                }
            }
            File.Move(outTemp, final, true);
            completedBase += fileSize;
            progress?.Report(Math.Clamp(completedBase / (double)Math.Max(1, totalBytes), 0, 1));
        }
        progress?.Report(1);
    }
}

// Persisted source/target selection. Legacy ocr.txt stays untouched.
internal sealed class LanguagePreferences
{
    public string Source { get; set; } = "auto";
    public string Target { get; set; } = "ru";
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalLens", "language.tsv");

    public static LanguagePreferences Load()
    {
        var p = new LanguagePreferences();
        try
        {
            if (!File.Exists(FilePath)) return p;
            foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                string k = line[..tab].Trim(), v = line[(tab + 1)..].Trim();
                if (k == "source" && v.Length > 0) p.Source = v;
                else if (k == "target" && v.Length > 0) p.Target = v;
            }
        }
        catch { }
        if (!LanguagePacks.Sources().Any(c => string.Equals(c, p.Source, StringComparison.OrdinalIgnoreCase)))
            p.Source = "auto";
        if (!LanguagePacks.Targets().Any(c => string.Equals(c, p.Target, StringComparison.OrdinalIgnoreCase)))
            p.Target = "ru";
        return p;
    }

    public static void Save(string source, string target)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, "source\t" + source + "\r\ntarget\t" + target + "\r\n", new UTF8Encoding(false));
        }
        catch { }
    }
}
