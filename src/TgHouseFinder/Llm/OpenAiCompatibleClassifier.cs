using System.ClientModel;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;

namespace TgHouseFinder.Llm;

/// <summary>
/// Classifier over any OpenAI-compatible Chat Completions API
/// (OpenAI, OpenRouter, DeepSeek, Groq, Together, Anthropic compat endpoint, Ollama, LM Studio, vLLM...).
/// </summary>
public sealed class OpenAiCompatibleClassifier : IPostClassifier
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "match":    { "type": "boolean" },
            "score":    { "type": "integer" },
            "reason":   { "type": "string" },
            "price":    { "type": ["integer", "null"] },
            "rooms":    { "type": ["integer", "null"] },
            "district": { "type": ["string", "null"] }
          },
          "required": ["match", "score", "reason", "price", "rooms", "district"],
          "additionalProperties": false
        }
        """;

    private readonly ChatClient _chat;
    private readonly LlmOptions _options;
    private readonly ILogger<OpenAiCompatibleClassifier> _log;

    public OpenAiCompatibleClassifier(IOptions<LlmOptions> options, ILogger<OpenAiCompatibleClassifier> log)
    {
        _options = options.Value;
        _log = log;

        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(_options.BaseUrl),
            NetworkTimeout = TimeSpan.FromSeconds(_options.TimeoutSeconds),
        };
        // Local servers (Ollama, LM Studio) accept any key, but the SDK requires a non-empty one.
        var key = string.IsNullOrWhiteSpace(_options.ApiKey) ? "not-needed" : _options.ApiKey;
        _chat = new ChatClient(_options.Model, new ApiKeyCredential(key), clientOptions);
    }

    public string Describe() => $"{_options.Model} @ {_options.BaseUrl} (format: {_options.ResponseFormat})";

    public static string BuildSystemPrompt(string criteria) => $$"""
        Ты — фильтр постов из Telegram-групп. Пользователь ищет объявления по своим критериям.
        Прочитай пост и реши, подходит ли он под критерии пользователя.

        Критерии пользователя:
        <<<
        {{criteria.Trim()}}
        >>>

        Правила:
        - Если пост не является объявлением того типа, который ищет пользователь (реклама, вопрос, спам, поиск жилья вместо сдачи и т.п.) — match=false.
        - Если какой-то критерий в посте не указан, не считай это нарушением, но снижай score.
        - Если пост явно нарушает хотя бы один жёсткий критерий — match=false.
        - score: 0..100 — насколько пост соответствует критериям.
        - reason: 1–2 коротких предложения по-русски, почему подходит/не подходит.
        - price: цена в месяц числом (без валюты) или null; rooms: число комнат (студия = 0) или null; district: район/метро или null.

        Ответь ТОЛЬКО JSON-объектом без пояснений, строго в формате:
        {"match": true|false, "score": 0-100, "reason": "...", "price": число|null, "rooms": число|null, "district": "..."|null}
        """;

    public async Task<ClassificationResult> ClassifyAsync(string criteria, string postText, CancellationToken ct = default)
    {
        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(BuildSystemPrompt(criteria)),
            new UserChatMessage($"Пост:\n<<<\n{postText}\n>>>"),
        };

        string? lastRaw = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            ChatCompletion completion;
            try
            {
                completion = (await _chat.CompleteChatAsync(messages, BuildOptions(), ct)).Value;
            }
            catch (ClientResultException ex)
            {
                // SDK already retried 429/5xx; anything left is a config or provider problem.
                throw new ClassificationException($"LLM API error {ex.Status}: {ex.Message}", ex);
            }

            lastRaw = string.Concat(completion.Content
                .Where(p => p.Kind == ChatMessageContentPartKind.Text)
                .Select(p => p.Text));

            if (JsonExtractor.TryParse(lastRaw, out var result))
                return result;

            _log.LogWarning("Model returned unparsable answer (attempt {Attempt}): {Raw}", attempt, Truncate(lastRaw, 300));
        }

        throw new ClassificationException($"Model did not return valid JSON: {Truncate(lastRaw, 200)}");
    }

    private ChatCompletionOptions BuildOptions()
    {
        var o = new ChatCompletionOptions();
        if (_options.Temperature is { } t) o.Temperature = t;
        if (_options.MaxTokens is { } m) o.MaxOutputTokenCount = m;

        switch (_options.ResponseFormat.Trim().ToLowerInvariant())
        {
            case "json_schema":
                o.ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(
                    "post_classification", BinaryData.FromString(Schema), jsonSchemaIsStrict: true);
                break;
            case "json_object":
                o.ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat();
                break;
            case "text":
                break;
            default:
                throw new ClassificationException(
                    $"Unknown Llm:ResponseFormat '{_options.ResponseFormat}'. Use json_schema, json_object or text.");
        }
        return o;
    }

    private static string Truncate(string? s, int max) =>
        s is null ? "<null>" : s.Length <= max ? s : s[..max] + "…";
}
