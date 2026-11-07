using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TgHouseFinder.Data;
using TgHouseFinder.Llm;

namespace TgHouseFinder.Pipeline;

public sealed record IncomingPost(
    long ChatId,
    string ChatTitle,
    int MessageId,
    string Text,
    string? Link,
    DateTime Date);

public interface INotifier
{
    Task SendMatchAsync(IncomingPost post, ClassificationResult result, CancellationToken ct);
}

public enum ProcessOutcome
{
    Paused, NotWatched, TooShort, NoCriteria, AlreadySeen, Duplicate, Error, Rejected, BelowThreshold, Notified,
}

/// <summary>Reads posts from the userbot queue, filters cheaply, asks the LLM and notifies about matches.</summary>
public sealed partial class PostProcessor(
    Channel<IncomingPost> queue,
    Store store,
    IPostClassifier classifier,
    INotifier notifier,
    IOptions<AppOptions> appOptions,
    IOptions<LlmOptions> llmOptions,
    ILogger<PostProcessor> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(
            queue.Reader.ReadAllAsync(stoppingToken),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, llmOptions.Value.MaxConcurrency),
                CancellationToken = stoppingToken,
            },
            async (post, ct) =>
            {
                try
                {
                    var outcome = await ProcessAsync(post, ct);
                    log.LogDebug("{Chat}/{Msg}: {Outcome}", post.ChatTitle, post.MessageId, outcome);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Failed to process {Chat}/{Msg}", post.ChatTitle, post.MessageId);
                }
            });

    public async Task<ProcessOutcome> ProcessAsync(IncomingPost post, CancellationToken ct)
    {
        if (store.Paused) return ProcessOutcome.Paused;
        if (!store.IsWatched(post.ChatId)) return ProcessOutcome.NotWatched;
        if (post.Text.Trim().Length < appOptions.Value.MinTextLength) return ProcessOutcome.TooShort;

        var criteria = store.Criteria;
        if (string.IsNullOrWhiteSpace(criteria))
        {
            log.LogWarning("No criteria set — use /criteria in the bot. Skipping post.");
            return ProcessOutcome.NoCriteria;
        }

        var hash = TextHash(post.Text);
        var snippet = post.Text.Length <= 300 ? post.Text : post.Text[..300];
        if (!store.TryClaim(post.ChatId, post.MessageId, hash, post.ChatTitle, snippet, post.Link))
            return ProcessOutcome.AlreadySeen;

        if (store.IsDuplicateText(post.ChatId, post.MessageId, hash))
        {
            store.Complete(post.ChatId, post.MessageId, ProcessedStatus.Duplicate);
            return ProcessOutcome.Duplicate;
        }

        ClassificationResult result;
        try
        {
            result = await classifier.ClassifyAsync(criteria, post.Text, ct);
        }
        catch (ClassificationException ex)
        {
            log.LogWarning("Classification failed for {Chat}/{Msg}: {Error}", post.ChatTitle, post.MessageId, ex.Message);
            store.Complete(post.ChatId, post.MessageId, ProcessedStatus.Error, reason: ex.Message);
            return ProcessOutcome.Error;
        }

        var notify = result.Match && result.Score >= store.MinScore;
        store.Complete(post.ChatId, post.MessageId, ProcessedStatus.Done, notify, result.Score, result.Match, result.Reason);
        log.LogInformation("{Chat}/{Msg}: match={Match} score={Score} — {Reason}",
            post.ChatTitle, post.MessageId, result.Match, result.Score, result.Reason);

        if (!result.Match) return ProcessOutcome.Rejected;
        if (!notify) return ProcessOutcome.BelowThreshold;

        await notifier.SendMatchAsync(post, result, ct);
        return ProcessOutcome.Notified;
    }

    /// <summary>Hash of normalized text so the same ad reposted with different spacing/case is detected.</summary>
    public static string TextHash(string text)
    {
        var normalized = Whitespace().Replace(text.ToLowerInvariant(), " ").Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
