namespace LocalLens;

internal sealed partial class Live
{
    // Source selection: "auto" (all languages) or a concrete code. Target is a
    // concrete language code from the local model catalog.
    string sourceSetting = "auto";
    string targetSetting = "ru";
    string effectiveSource = "en";
    string? languageIssue;

    void InitializeLanguages(LanguagePreferences? prefs=null)
    {
        prefs ??= LanguagePreferences.Load();
        sourceSetting = prefs.Source;
        targetSetting = prefs.Target;
        effectiveSource = string.Equals(sourceSetting, "auto", StringComparison.OrdinalIgnoreCase) ? "en" : sourceSetting;
        try { lex.Configure(effectiveSource, targetSetting); } catch { }
    }

    bool TranslationPairReady()
    {
        string from = string.Equals(sourceSetting, "auto", StringComparison.OrdinalIgnoreCase) ? effectiveSource : sourceSetting;
        return !string.Equals(from, targetSetting, StringComparison.OrdinalIgnoreCase)
               && Offline.CanTranslatePair(from, targetSetting);
    }

    static string? MissingRequirementText(string source, string target)
    {
        if (!string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            return null;
        var missing = LanguagePacks.Plan(source, target).FirstOrDefault(r => !r.Installed);
        if (missing == null) return null;
        if (missing.Unavailable)
            return missing.Kind == PackKind.Model
                ? "Нет офлайн-модели: " + LanguagePacks.PairLabel(source, target)
                : "Нет OCR для языка: " + LanguagePacks.LanguageName(source);
        return missing.Kind == PackKind.Model
            ? "Нужен языковой пакет: " + LanguagePacks.RouteLabel(missing.From ?? source, missing.To ?? target)
            : "Нужен OCR-пакет: " + LanguagePacks.LanguageName(source);
    }

    void ApplyLanguageSettings(string source, string target)
    {
        if (disposed) return;
        var sources = LanguagePacks.Sources();
        var targets = LanguagePacks.Targets();
        if (!string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase) &&
            !sources.Any(c => string.Equals(c, source, StringComparison.OrdinalIgnoreCase)))
            source = "auto";
        if (!targets.Any(c => string.Equals(c, target, StringComparison.OrdinalIgnoreCase)))
            target = "ru";
        sourceSetting = string.Equals(source, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : source.ToLowerInvariant();
        targetSetting = target.ToLowerInvariant();
        effectiveSource = sourceSetting == "auto" ? "en" : sourceSetting;
        LanguagePreferences.Save(sourceSetting, targetSetting);
        try { lex.Configure(effectiveSource, targetSetting); } catch { }
        Reset();
        if (sourceSetting != "auto")
            languageIssue = MissingRequirementText(sourceSetting, targetSetting);
        if (tick.Enabled)
        {
            Status(languageIssue ?? "Поиск текста…");
            RequestTick();
        }
        else Status(languageIssue ?? "Выключен");
        RefreshPanel();
    }

    string TrayPairShort()
        => string.Equals(sourceSetting, "auto", StringComparison.OrdinalIgnoreCase)
            ? "Авто / " + LanguagePacks.LanguageName(targetSetting)
            : LanguagePacks.PairLabel(sourceSetting, targetSetting);
}
