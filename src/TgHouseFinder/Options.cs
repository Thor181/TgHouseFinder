namespace TgHouseFinder;

/// <summary>Userbot (MTProto) credentials from https://my.telegram.org.</summary>
public sealed class TelegramApiOptions
{
    public int ApiId { get; set; }
    public string ApiHash { get; set; } = "";
    public string Phone { get; set; } = "";
    public string SessionPath { get; set; } = "userbot.session";
}

/// <summary>Control bot (Bot API) settings from @BotFather.</summary>
public sealed class BotOptions
{
    public string Token { get; set; } = "";

    /// <summary>Telegram user id of the only person allowed to control the bot. 0 = not configured yet.</summary>
    public long OwnerUserId { get; set; }
}

/// <summary>Any OpenAI-compatible Chat Completions endpoint.</summary>
public sealed class LlmOptions
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "gpt-4o-mini";

    /// <summary>json_schema | json_object | text</summary>
    public string ResponseFormat { get; set; } = "json_schema";

    /// <summary>null = do not send (some reasoning models reject a custom temperature).</summary>
    public float? Temperature { get; set; } = 0f;

    /// <summary>null = do not send.</summary>
    public int? MaxTokens { get; set; }

    public int TimeoutSeconds { get; set; } = 60;
    public int MaxConcurrency { get; set; } = 2;
}

/// <summary>TypeSafe Jev decision model (AI/ML API format: POST {BaseUrl}/decisions).</summary>
public sealed class JevOptions
{
    public string BaseUrl { get; set; } = "https://api.aimlapi.com/v1";
    public string ApiKey { get; set; } = "";

    /// <summary>typesafe/jev (latest) or pinned typesafe/jev-1.14, typesafe/jev-1.13.</summary>
    public string Model { get; set; } = "typesafe/jev";

    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class AppOptions
{
    /// <summary>Default post classifier: llm (<see cref="LlmOptions"/>) or jev (<see cref="JevOptions"/>). Can be switched in the bot with /model.</summary>
    public string Classifier { get; set; } = "llm";

    public string DatabasePath { get; set; } = "tghousefinder.db";

    /// <summary>Posts shorter than this are skipped without calling the LLM.</summary>
    public int MinTextLength { get; set; } = 30;
}
