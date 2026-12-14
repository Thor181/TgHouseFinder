using Microsoft.Extensions.Options;
using TgHouseFinder.Data;

namespace TgHouseFinder.Llm;

public enum ClassifierKind { Llm, Jev }

/// <summary>
/// Routes each call to the classifier chosen in the bot (/model), falling back to App:Classifier from config.
/// The choice is stored in the database, so it survives restarts and applies without one.
/// </summary>
public sealed class SwitchingClassifier(
    OpenAiCompatibleClassifier llm,
    JevClassifier jev,
    Store store,
    IOptions<AppOptions> options) : IPostClassifier
{
    private const string SettingKey = "classifier";

    public static bool TryParseKind(string? s, out ClassifierKind kind)
    {
        switch (s?.Trim().ToLowerInvariant())
        {
            case "llm" or "openai": kind = ClassifierKind.Llm; return true;
            case "jev": kind = ClassifierKind.Jev; return true;
            default: kind = ClassifierKind.Llm; return false;
        }
    }

    public ClassifierKind Current =>
        TryParseKind(store.GetSetting(SettingKey), out var k) ? k
        : TryParseKind(options.Value.Classifier, out k) ? k
        : ClassifierKind.Llm;

    public bool IsAvailable(ClassifierKind kind) => kind != ClassifierKind.Jev || jev.IsConfigured;

    public void Select(ClassifierKind kind) => store.SetSetting(SettingKey, kind.ToString().ToLowerInvariant());

    public string Describe(ClassifierKind kind) => kind == ClassifierKind.Jev ? jev.Describe() : llm.Describe();

    private IPostClassifier Active => Current == ClassifierKind.Jev ? jev : llm;

    public Task<ClassificationResult> ClassifyAsync(string criteria, string postText, CancellationToken ct = default) =>
        Active.ClassifyAsync(criteria, postText, ct);

    public string Describe() => Active.Describe();
}
