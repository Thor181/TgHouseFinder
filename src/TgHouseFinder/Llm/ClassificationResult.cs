namespace TgHouseFinder.Llm;

public sealed record ClassificationResult(
    bool Match,
    int Score,
    string Reason,
    int? Price = null,
    int? Rooms = null,
    string? District = null);

public interface IPostClassifier
{
    /// <summary>Decides whether <paramref name="postText"/> matches the user's <paramref name="criteria"/>.</summary>
    /// <exception cref="ClassificationException">The model did not return a usable answer.</exception>
    Task<ClassificationResult> ClassifyAsync(string criteria, string postText, CancellationToken ct = default);

    /// <summary>Human-readable description of the configured provider/model.</summary>
    string Describe();
}

public sealed class ClassificationException(string message, Exception? inner = null) : Exception(message, inner);
