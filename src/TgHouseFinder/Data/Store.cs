using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace TgHouseFinder.Data;

public sealed record WatchedChat(long ChatId, string Title, string? Username);

public sealed record Stats(long Total, long Matched, long Errors, long Duplicates);

public enum ProcessedStatus { Processing, Done, Error, Duplicate }

public sealed record Decision(
    long ChatId, long MsgId, string? ChatTitle, string? Snippet, string? Link,
    string Status, long? LlmMatch, long? Score, string? Reason, string CreatedAt);

/// <summary>SQLite storage for settings, watched chats and processed posts.</summary>
public sealed class Store
{
    private readonly string _connectionString;

    public Store(IOptions<AppOptions> options) : this(options.Value.DatabasePath) { }

    public Store(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = true }.ToString();
        Init();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private void Init()
    {
        using var c = Open();
        c.Execute("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS watched_chats (
                chat_id  INTEGER PRIMARY KEY,
                title    TEXT NOT NULL,
                username TEXT
            );
            CREATE TABLE IF NOT EXISTS settings (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS processed (
                chat_id    INTEGER NOT NULL,
                msg_id     INTEGER NOT NULL,
                text_hash  TEXT,
                status     TEXT NOT NULL,
                matched    INTEGER NOT NULL DEFAULT 0,
                score      INTEGER,
                created_at TEXT NOT NULL,
                PRIMARY KEY (chat_id, msg_id)
            );
            CREATE INDEX IF NOT EXISTS ix_processed_hash ON processed(text_hash);
            """);

        // Columns added later: migrate databases created by older versions.
        var existing = c.Query<string>("SELECT name FROM pragma_table_info('processed')").ToHashSet();
        foreach (var (name, type) in new[]
                 {
                     ("chat_title", "TEXT"), ("snippet", "TEXT"), ("link", "TEXT"),
                     ("llm_match", "INTEGER"), ("reason", "TEXT"),
                 })
            if (!existing.Contains(name))
                c.Execute($"ALTER TABLE processed ADD COLUMN {name} {type}");
    }

    // ---- watched chats ----

    public IReadOnlyList<WatchedChat> GetWatchedChats()
    {
        using var c = Open();
        return c.Query<WatchedChat>(
            "SELECT chat_id AS ChatId, title AS Title, username AS Username FROM watched_chats ORDER BY title").AsList();
    }

    public bool IsWatched(long chatId)
    {
        using var c = Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM watched_chats WHERE chat_id = @chatId", new { chatId }) > 0;
    }

    public void AddWatched(long chatId, string title, string? username)
    {
        using var c = Open();
        c.Execute("""
            INSERT INTO watched_chats(chat_id, title, username) VALUES (@chatId, @title, @username)
            ON CONFLICT(chat_id) DO UPDATE SET title = excluded.title, username = excluded.username
            """, new { chatId, title, username });
    }

    public bool RemoveWatched(long chatId)
    {
        using var c = Open();
        return c.Execute("DELETE FROM watched_chats WHERE chat_id = @chatId", new { chatId }) > 0;
    }

    // ---- settings ----

    public string? GetSetting(string key)
    {
        using var c = Open();
        return c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key = @key", new { key });
    }

    public void SetSetting(string key, string value)
    {
        using var c = Open();
        c.Execute("""
            INSERT INTO settings(key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """, new { key, value });
    }

    public string Criteria
    {
        get => GetSetting("criteria") ?? "";
        set => SetSetting("criteria", value);
    }

    public int MinScore
    {
        get => int.TryParse(GetSetting("min_score"), out var v) ? v : 60;
        set => SetSetting("min_score", Math.Clamp(value, 0, 100).ToString());
    }

    public bool Paused
    {
        get => GetSetting("paused") == "1";
        set => SetSetting("paused", value ? "1" : "0");
    }

    // ---- processed posts ----

    /// <summary>Atomically claims a post for processing. Returns false if it was already seen.</summary>
    public bool TryClaim(long chatId, int msgId, string textHash, string? chatTitle = null, string? snippet = null, string? link = null)
    {
        using var c = Open();
        return c.Execute("""
            INSERT OR IGNORE INTO processed(chat_id, msg_id, text_hash, status, created_at, chat_title, snippet, link)
            VALUES (@chatId, @msgId, @textHash, @status, @now, @chatTitle, @snippet, @link)
            """, new
        {
            chatId, msgId, textHash, chatTitle, snippet, link,
            status = nameof(ProcessedStatus.Processing),
            now = DateTime.UtcNow.ToString("O"),
        }) > 0;
    }

    /// <summary>True if an identical text was already processed (e.g. the same ad reposted in another group).</summary>
    public bool IsDuplicateText(long chatId, int msgId, string textHash)
    {
        using var c = Open();
        return c.ExecuteScalar<long>("""
            SELECT COUNT(*) FROM processed
            WHERE text_hash = @textHash AND NOT (chat_id = @chatId AND msg_id = @msgId)
              AND status IN ('Done', 'Processing')
            """, new { textHash, chatId, msgId }) > 0;
    }

    /// <param name="matched">The post was sent to the user.</param>
    /// <param name="llmMatch">The model's own verdict (may be true while the score is below the threshold).</param>
    /// <param name="reason">The model's explanation, or the error text for <see cref="ProcessedStatus.Error"/>.</param>
    public void Complete(long chatId, int msgId, ProcessedStatus status, bool matched = false, int? score = null,
        bool? llmMatch = null, string? reason = null)
    {
        using var c = Open();
        c.Execute("""
            UPDATE processed SET status = @status, matched = @matched, score = @score, llm_match = @llmMatch, reason = @reason
            WHERE chat_id = @chatId AND msg_id = @msgId
            """, new { chatId, msgId, status = status.ToString(), matched = matched ? 1 : 0, score, llmMatch, reason });
    }

    /// <summary>Most recent posts that were not sent: rejected by the model, below the threshold, or failed.</summary>
    public IReadOnlyList<Decision> GetRecentRejected(int limit)
    {
        using var c = Open();
        return c.Query<Decision>("""
            SELECT chat_id AS ChatId, msg_id AS MsgId, chat_title AS ChatTitle, snippet AS Snippet, link AS Link,
                   status AS Status, llm_match AS LlmMatch, score AS Score, reason AS Reason, created_at AS CreatedAt
            FROM processed
            WHERE matched = 0 AND status IN ('Done', 'Error')
            ORDER BY created_at DESC
            LIMIT @limit
            """, new { limit }).AsList();
    }

    public Stats GetStats()
    {
        using var c = Open();
        return c.QuerySingle<Stats>("""
            SELECT COUNT(*) AS Total,
                   COALESCE(SUM(matched), 0) AS Matched,
                   COALESCE(SUM(CASE WHEN status = 'Error' THEN 1 ELSE 0 END), 0) AS Errors,
                   COALESCE(SUM(CASE WHEN status = 'Duplicate' THEN 1 ELSE 0 END), 0) AS Duplicates
            FROM processed
            """);
    }
}
