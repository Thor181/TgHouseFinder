using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace TgHouseFinder.Llm;

/// <summary>
/// Classifier over TypeSafe Jev, a "System One" decision model: instead of generating text it answers
/// typed questions (noul = yes-probability, choice, score) about a state. Fast and cheap, but it can't
/// write a free-text reason or return arbitrary values: price is judged against the budget
/// (within / above / not stated) instead of extracted, so Price and District stay null.
/// Endpoint: POST {BaseUrl}/decisions (AI/ML API format).
/// </summary>
public sealed class JevClassifier : IPostClassifier, IDisposable
{
    private static readonly string[] FitLevels =
    [
        "Совсем не подходит под критерии",
        "Скорее не подходит: нарушен важный критерий",
        "Частично подходит: часть критериев не указана или под вопросом",
        "Подходит почти по всем критериям",
        "Полностью подходит под все критерии",
    ];

    private const string PriceWithin = "within", PriceAbove = "above", PriceUnknown = "unknown", PriceNoBudget = "no_budget";

    private readonly JevOptions _options;
    private readonly HttpClient _http;
    private readonly ILogger<JevClassifier> _log;

    public JevClassifier(IOptions<JevOptions> options, ILogger<JevClassifier> log)
    {
        _options = options.Value;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds) };
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.ApiKey);

    public string Describe() => $"Jev {_options.Model} @ {_options.BaseUrl}";

    public static JsonObject BuildRequest(string model, string criteria, string postText) => new()
    {
        ["model"] = model,
        ["state"] = postText,
        ["questions"] = new JsonObject
        {
            ["is_offer"] = new JsonObject
            {
                ["type"] = "noul",
                ["instructions"] = "Это объявление того типа, который ищет пользователь (а не реклама, вопрос, спам или поиск вместо предложения)? Что ищет пользователь: " + criteria.Trim(),
            },
            ["match"] = new JsonObject
            {
                ["type"] = "noul",
                ["instructions"] = "Не нарушает ли пост ни одного жёсткого критерия пользователя? Неуказанный в посте критерий нарушением не считается. Критерии: " + criteria.Trim(),
            },
            ["fit"] = new JsonObject
            {
                ["type"] = "score",
                ["instructions"] = "Насколько пост соответствует критериям пользователя? Критерии: " + criteria.Trim(),
                ["criteria"] = new JsonArray(FitLevels.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()),
            },
            ["price"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = "Как цена в посте соотносится с бюджетом пользователя? Критерии пользователя: " + criteria.Trim(),
                ["criteria"] = new JsonObject
                {
                    [PriceWithin] = "Цена указана и не выше бюджета пользователя (ниже или равна)",
                    [PriceAbove] = "Цена указана и выше бюджета пользователя",
                    [PriceUnknown] = "Цена в посте не указана",
                    [PriceNoBudget] = "Пользователь не указал бюджет в критериях",
                },
            },
            ["rooms"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = "Сколько комнат в предлагаемом жилье?",
                ["criteria"] = new JsonObject
                {
                    ["0"] = "Студия",
                    ["1"] = "Одна комната",
                    ["2"] = "Две комнаты",
                    ["3"] = "Три комнаты",
                    ["4"] = "Четыре комнаты и больше",
                    ["unknown"] = "Не указано или это не жильё",
                },
            },
        },
    };

    public async Task<ClassificationResult> ClassifyAsync(string criteria, string postText, CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new ClassificationException("Jev:ApiKey is not configured.");

        var body = BuildRequest(_options.Model, criteria, postText).ToJsonString();
        var url = _options.BaseUrl.TrimEnd('/') + "/decisions";

        for (int attempt = 1; ; attempt++)
        {
            HttpResponseMessage resp;
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                resp = await _http.PostAsync(url, content, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (attempt < 3) { await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct); continue; }
                throw new ClassificationException($"Jev request failed: {ex.Message}", ex);
            }

            using (resp)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    if (TryParseResponse(text, out var result)) return result;
                    throw new ClassificationException($"Jev returned an unexpected answer: {Truncate(text, 200)}");
                }

                bool retriable = resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500;
                if (retriable && attempt < 3)
                {
                    _log.LogWarning("Jev HTTP {Status} (attempt {Attempt}), retrying", (int)resp.StatusCode, attempt);
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                    continue;
                }
                throw new ClassificationException($"Jev API error {(int)resp.StatusCode}: {Truncate(text, 200)}");
            }
        }
    }

    public static bool TryParseResponse(string json, out ClassificationResult result)
    {
        result = null!;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("answers", out var answers)) return false;

            var isOffer = GetNumber(answers, "is_offer", "noul");
            var match = GetNumber(answers, "match", "noul");
            var fit = GetNumber(answers, "fit", "score");
            if (isOffer is null || match is null || fit is null) return false;

            int? rooms = null;
            if (answers.TryGetProperty("rooms", out var r) && r.TryGetProperty("choice", out var c)
                && int.TryParse(c.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                rooms = n;

            // Price: Jev can't return the number, but it can judge it against the user's budget.
            string? priceChoice = null;
            double pAbove = 0;
            if (answers.TryGetProperty("price", out var pr))
            {
                if (pr.TryGetProperty("choice", out var pc)) priceChoice = pc.GetString();
                if (pr.TryGetProperty("probabilities", out var pp) && pp.TryGetProperty(PriceAbove, out var pa)
                    && pa.ValueKind == JsonValueKind.Number)
                    pAbove = pa.GetDouble();
                else if (priceChoice == PriceAbove)
                    pAbove = pr.TryGetProperty("confidence", out var conf) && conf.ValueKind == JsonValueKind.Number ? conf.GetDouble() : 1;
            }
            bool overBudget = pAbove >= 0.5;

            bool isMatch = isOffer >= 0.5 && match >= 0.5 && !overBudget;
            // fit is a fractional level index 0..(levels-1); map to 0..100.
            int score = (int)Math.Round(Math.Clamp(fit.Value / (FitLevels.Length - 1), 0, 1) * 100);
            if (!isMatch) score = Math.Min(score, 49);

            var level = FitLevels[(int)Math.Round(Math.Clamp(fit.Value, 0, FitLevels.Length - 1))];
            var priceText = overBudget ? $"выше бюджета ({Pct(pAbove)})" : priceChoice switch
            {
                PriceWithin => "в бюджете",
                PriceUnknown => "не указана",
                PriceNoBudget => "бюджет не задан",
                PriceAbove => $"выше бюджета ({Pct(pAbove)})",
                _ => null,
            };
            var reason = (overBudget ? "Цена выше бюджета. " : $"{level}. ") +
                         $"Объявление: {Pct(isOffer.Value)}, без нарушений критериев: {Pct(match.Value)}" +
                         (priceText is null || overBudget ? "." : $", цена: {priceText}.");

            result = new ClassificationResult(isMatch, score, reason, Price: null, Rooms: rooms, District: null);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static double? GetNumber(JsonElement answers, string key, string field) =>
        answers.TryGetProperty(key, out var a) && a.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : null;

    private static string Pct(double p) => $"{Math.Round(p * 100)}%";

    private static string Truncate(string? s, int max) =>
        s is null ? "<null>" : s.Length <= max ? s : s[..max] + "…";

    public void Dispose() => _http.Dispose();
}
