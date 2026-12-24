using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LocalLens;

internal sealed class OpenCodeException : Exception
{
    public OpenCodeException(string message) : base(message) { }
}

// Minimal OpenCode Go (OpenAI-compatible) client used only for explicit quick
// translation actions: selected text or right-clicked image. Requests carry the
// user's API key in the Authorization header and the routing session header.
internal static class OpenCodeClient
{
    public const string DefaultEndpoint = "https://opencode.ai/inference/go/openai/v1/chat/completions";
    static readonly HttpClient Http = CreateHttp();
    static readonly string SessionId = Guid.NewGuid().ToString("N");
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Test hook: route requests to a local mock server without touching network.
    internal static string? EndpointOverride;

    static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    static string Endpoint
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(EndpointOverride)) return EndpointOverride!;
            string? env = Environment.GetEnvironmentVariable("LOCAL_LENS_OPENCODE_URL");
            if (!string.IsNullOrWhiteSpace(env)) return env!;
            return DefaultEndpoint;
        }
    }

    public static async Task<string> TranslateTextAsync(string apiKey, string model, string text,
        string targetCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new OpenCodeException("Не указан ключ OpenCode Go. Откройте настройки LocalLens и вставьте ключ из OpenCode Console.");
        if (string.IsNullOrWhiteSpace(text)) return "";
        string targetName = LanguagePacks.LanguageName(targetCode);
        string targetLabel = $"{targetName} ({targetCode})";
        string system = "Ты — профессиональный переводчик. Переведи текст пользователя на язык: " + targetLabel +
                        ". Сохраняй переносы строк, абзацы, списки, пунктуацию и форматирование. " +
                        "Не добавляй пояснений, заголовков или кавычек — верни только перевод.";
        var payload = new
        {
            model = QuickSettings.NormalizeModel(model),
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = text }
            },
            temperature = 0.1,
            stream = false
        };
        string content = await PostAsync(payload, apiKey, ct).ConfigureAwait(false);
        string result = content.Trim();
        if (result.Length == 0)
            throw new OpenCodeException("OpenCode Go вернул пустой перевод.");
        return result;
    }

    public static async Task<List<ImageTranslationBlock>> TranslateImageAsync(string apiKey, string model,
        byte[] png, int width, int height, string targetCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new OpenCodeException("Не указан ключ OpenCode Go. Откройте настройки LocalLens и вставьте ключ из OpenCode Console.");
        if (png is null || png.Length == 0)
            throw new OpenCodeException("Не удалось получить изображение.");
        string targetName = LanguagePacks.LanguageName(targetCode);
        string dataUrl = "data:image/png;base64," + Convert.ToBase64String(png);
        string system =
            "Ты — OCR-переводчик изображений. Найди весь видимый текст на изображении и переведи его на язык: " +
            targetName + " (" + targetCode + "). Верни строго JSON без markdown и пояснений в формате: " +
            "{\"blocks\":[{\"text\":\"исходный текст\",\"translation\":\"перевод\",\"box\":[x,y,w,h]}]}. " +
            "Координаты box задавай в тысячных долях (0..1000) от ширины и высоты изображения: x,y — левый верхний угол, w,h — размер блока. " +
            "Один блок — одна строка или отдельный элемент интерфейса; не объединяй далеко расположенные элементы. " +
            "Если текста нет — верни {\"blocks\":[]}.";
        string instructions =
            "Переведи весь текст на изображении на " + targetName + ". Сохрани расположение блоков. " +
            "Верни только JSON-объект с массивом blocks. Размер изображения: " + width + "x" + height + " px.";
        var payload = new
        {
            model = QuickSettings.NormalizeModel(model),
            messages = new object[]
            {
                new { role = "system", content = system },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = instructions },
                        new { type = "image_url", image_url = new { url = dataUrl } }
                    }
                }
            },
            temperature = 0.1,
            stream = false
        };
        string content = await PostAsync(payload, apiKey, ct).ConfigureAwait(false);
        var blocks = ImageTranslationParser.Parse(content, width, height);
        if (blocks.Count == 0)
            throw new OpenCodeException("Модель не нашла текст на изображении или вернула неожиданный формат ответа.");
        return blocks;
    }

    static async Task<string> PostAsync(object payload, string apiKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(70));
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        request.Headers.TryAddWithoutValidation("x-opencode-session", SessionId);
        request.Headers.TryAddWithoutValidation("User-Agent", "LocalLens/1.0");
        request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OpenCodeException("Сервис OpenCode Go не ответил вовремя. Попробуйте ещё раз.");
        }
        catch (HttpRequestException ex)
        {
            throw new OpenCodeException("Нет связи с OpenCode Go: " + ex.Message);
        }
        using (response)
        {
            string body;
            try { body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new OpenCodeException("Сервис OpenCode Go не ответил вовремя. Попробуйте ещё раз.");
            }
            if (!response.IsSuccessStatusCode)
                throw new OpenCodeException(DescribeHttpError(response.StatusCode, body));
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err))
                    throw new OpenCodeException(DescribeErrorObject(err, (int)response.StatusCode));
                if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    throw new OpenCodeException("OpenCode Go вернул ответ без choices.");
                var message = choices[0].TryGetProperty("message", out var m) ? m : default;
                if (message.ValueKind == JsonValueKind.Object &&
                    message.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
                    if (content.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (var part in content.EnumerateArray())
                            if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                                sb.Append(t.GetString());
                        return sb.ToString();
                    }
                }
                throw new OpenCodeException("OpenCode Go вернул ответ в неизвестном формате.");
            }
            catch (JsonException)
            {
                throw new OpenCodeException("OpenCode Go вернул некорректный JSON.");
            }
        }
    }

    static string DescribeHttpError(HttpStatusCode status, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
                return DescribeErrorObject(err, (int)status);
        }
        catch { }
        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                "Ключ OpenCode Go недействителен или истёк. Обновите ключ в настройках LocalLens.",
            HttpStatusCode.TooManyRequests => "OpenCode Go просит подождать: слишком много запросов. Повторите позже.",
            _ => "OpenCode Go вернул ошибку " + (int)status + ". Попробуйте ещё раз."
        };
    }

    static string DescribeErrorObject(JsonElement err, int status)
    {
        string type = err.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
        string code = err.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        string message = err.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        if (status == 401 || status == 403 || type.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
            code.Contains("api_key", StringComparison.OrdinalIgnoreCase))
            return "Ключ OpenCode Go недействителен или истёк. Обновите ключ в настройках LocalLens.";
        if (status == 429 || type.Contains("rate", StringComparison.OrdinalIgnoreCase))
            return "OpenCode Go просит подождать: слишком много запросов. Повторите позже.";
        if (code.Contains("missing_session", StringComparison.OrdinalIgnoreCase))
            return "OpenCode Go отклонил запрос без сессии. Обновите LocalLens.";
        string detail = message.Trim();
        if (detail.Length > 220) detail = detail[..219] + "…";
        if (detail.Length == 0) detail = type.Length > 0 ? type : "ошибка " + status;
        return "OpenCode Go: " + detail;
    }
}
