using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgHouseFinder.Data;
using TgHouseFinder.Llm;
using TgHouseFinder.Pipeline;

namespace TgHouseFinder.Tests;

public sealed class PostProcessorTests : IDisposable
{
    private const long ChatA = -1001;
    private const long ChatB = -1002;
    private const string AdText = "Сдаётся однокомнатная квартира у метро Сокол, 35 000 в месяц, собственник";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"tghf-{Guid.NewGuid():N}.db");
    private readonly Store _store;
    private readonly FakeClassifier _classifier = new();
    private readonly FakeNotifier _notifier = new();
    private readonly PostProcessor _processor;

    public PostProcessorTests()
    {
        _store = new Store(_dbPath);
        _store.Criteria = "однушка до 40к";
        _store.MinScore = 60;
        _store.AddWatched(ChatA, "Аренда A", null);
        _store.AddWatched(ChatB, "Аренда B", "arenda_b");

        _processor = new PostProcessor(
            Channel.CreateUnbounded<IncomingPost>(), _store, _classifier, _notifier,
            Options.Create(new AppOptions { MinTextLength = 30 }),
            Options.Create(new LlmOptions()),
            NullLogger<PostProcessor>.Instance);
    }

    private static IncomingPost Post(long chat, int id, string text = AdText) =>
        new(chat, "chat", id, text, null, DateTime.UtcNow);

    [Fact]
    public async Task NotifiesOnMatchAboveThreshold()
    {
        _classifier.Next = new ClassificationResult(true, 80, "ok");
        Assert.Equal(ProcessOutcome.Notified, await _processor.ProcessAsync(Post(ChatA, 1), default));
        Assert.Single(_notifier.Sent);
        Assert.Equal(1, _store.GetStats().Matched);
    }

    [Fact]
    public async Task DoesNotNotifyBelowThresholdOrOnReject()
    {
        _classifier.Next = new ClassificationResult(true, 40, "meh");
        Assert.Equal(ProcessOutcome.BelowThreshold, await _processor.ProcessAsync(Post(ChatA, 1), default));

        _classifier.Next = new ClassificationResult(false, 90, "no");
        Assert.Equal(ProcessOutcome.Rejected, await _processor.ProcessAsync(Post(ChatA, 2, AdText + " другая"), default));

        Assert.Empty(_notifier.Sent);
    }

    [Fact]
    public async Task SkipsWithoutCallingLlm()
    {
        Assert.Equal(ProcessOutcome.NotWatched, await _processor.ProcessAsync(Post(-999, 1), default));
        Assert.Equal(ProcessOutcome.TooShort, await _processor.ProcessAsync(Post(ChatA, 2, "привет"), default));

        _store.Paused = true;
        Assert.Equal(ProcessOutcome.Paused, await _processor.ProcessAsync(Post(ChatA, 3), default));
        _store.Paused = false;

        _store.Criteria = "";
        Assert.Equal(ProcessOutcome.NoCriteria, await _processor.ProcessAsync(Post(ChatA, 4), default));

        Assert.Equal(0, _classifier.Calls);
    }

    [Fact]
    public async Task SameMessageIsProcessedOnce()
    {
        Assert.Equal(ProcessOutcome.Notified, await _processor.ProcessAsync(Post(ChatA, 7), default));
        Assert.Equal(ProcessOutcome.AlreadySeen, await _processor.ProcessAsync(Post(ChatA, 7), default));
        Assert.Equal(1, _classifier.Calls);
    }

    [Fact]
    public async Task SameTextInAnotherGroupIsDuplicate()
    {
        Assert.Equal(ProcessOutcome.Notified, await _processor.ProcessAsync(Post(ChatA, 1), default));
        var reposted = "  " + AdText.ToUpperInvariant().Replace(" ", "   ") + "\n";
        Assert.Equal(ProcessOutcome.Duplicate, await _processor.ProcessAsync(Post(ChatB, 5, reposted), default));
        Assert.Equal(1, _classifier.Calls);
        Assert.Single(_notifier.Sent);
    }

    [Fact]
    public async Task ClassifierFailureIsRecordedAsError()
    {
        _classifier.Throw = true;
        Assert.Equal(ProcessOutcome.Error, await _processor.ProcessAsync(Post(ChatA, 1), default));
        Assert.Equal(1, _store.GetStats().Errors);
        Assert.Empty(_notifier.Sent);
    }

    [Fact]
    public async Task RejectedPostsKeepReasonForBot()
    {
        _classifier.Next = new ClassificationResult(false, 10, "Это агентство с комиссией");
        await _processor.ProcessAsync(Post(ChatA, 1), default);

        _classifier.Next = new ClassificationResult(true, 40, "Дороговато");
        await _processor.ProcessAsync(Post(ChatA, 2, AdText + " вторая"), default);

        _classifier.Throw = true;
        await _processor.ProcessAsync(Post(ChatA, 3, AdText + " третья"), default);
        _classifier.Throw = false;

        _classifier.Next = new ClassificationResult(true, 95, "Отлично");
        await _processor.ProcessAsync(Post(ChatA, 4, AdText + " четвёртая"), default); // sent — must not be listed

        var rejected = _store.GetRecentRejected(10);
        Assert.Equal(3, rejected.Count);
        Assert.Contains(rejected, d => d.MsgId == 1 && d.Reason == "Это агентство с комиссией" && d.LlmMatch == 0 && d.Score == 10);
        Assert.Contains(rejected, d => d.MsgId == 2 && d.Reason == "Дороговато" && d.LlmMatch == 1);
        Assert.Contains(rejected, d => d.MsgId == 3 && d.Status == "Error" && d.Reason == "boom");
        Assert.All(rejected, d => Assert.Equal("chat", d.ChatTitle));
        Assert.All(rejected, d => Assert.StartsWith("Сдаётся", d.Snippet));
        Assert.DoesNotContain(rejected, d => d.MsgId == 4);
    }

    [Fact]
    public void MigratesDatabaseFromOlderVersion()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tghf-old-{Guid.NewGuid():N}.db");
        try
        {
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE processed (chat_id INTEGER NOT NULL, msg_id INTEGER NOT NULL, text_hash TEXT,
                        status TEXT NOT NULL, matched INTEGER NOT NULL DEFAULT 0, score INTEGER, created_at TEXT NOT NULL,
                        PRIMARY KEY (chat_id, msg_id));
                    INSERT INTO processed VALUES (1, 1, 'h', 'Done', 0, 5, '2026-01-01T00:00:00Z');
                    """;
                cmd.ExecuteNonQuery();
            }

            var store = new Store(path);
            var old = Assert.Single(store.GetRecentRejected(10));
            Assert.Null(old.Reason);
            Assert.Null(old.Snippet);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                try { File.Delete(f); } catch (IOException) { }
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            try { File.Delete(f); } catch (IOException) { }
    }

    private sealed class FakeClassifier : IPostClassifier
    {
        public ClassificationResult Next { get; set; } = new(true, 90, "fake");
        public bool Throw { get; set; }
        public int Calls { get; private set; }

        public Task<ClassificationResult> ClassifyAsync(string criteria, string postText, CancellationToken ct = default)
        {
            Calls++;
            if (Throw) throw new ClassificationException("boom");
            return Task.FromResult(Next);
        }

        public string Describe() => "fake";
    }

    private sealed class FakeNotifier : INotifier
    {
        public List<(IncomingPost Post, ClassificationResult Result)> Sent { get; } = [];

        public Task SendMatchAsync(IncomingPost post, ClassificationResult result, CancellationToken ct)
        {
            Sent.Add((post, result));
            return Task.CompletedTask;
        }
    }
}
