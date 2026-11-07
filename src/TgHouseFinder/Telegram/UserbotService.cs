using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TgHouseFinder.Pipeline;
using TL;

namespace TgHouseFinder.Telegram;

/// <summary>A group or channel the userbot account is a member of. Id uses Bot-API style (-100… for channels/supergroups).</summary>
public sealed record ChatInfo(long Id, string Title, string? Username, bool IsChannel);

public interface IUserbot
{
    bool IsReady { get; }
    Task<IReadOnlyList<ChatInfo>> GetMyChatsAsync(bool refresh = false);
    Task<ChatInfo?> ResolveAsync(string query);
    Task<IReadOnlyList<IncomingPost>> GetRecentPostsAsync(long chatId, int limit);
}

/// <summary>Reads messages from groups/channels via MTProto on behalf of the user's own account.</summary>
public sealed partial class UserbotService(
    IOptions<TelegramApiOptions> options,
    Channel<IncomingPost> queue,
    ILogger<UserbotService> log) : BackgroundService, IUserbot
{
    private readonly TelegramApiOptions _opt = options.Value;
    private readonly ConcurrentDictionary<long, ChatInfo> _chats = new();
    private readonly ConcurrentDictionary<long, ChatBase> _raw = new();
    private WTelegram.Client? _client;
    private WTelegram.UpdateManager? _manager;

    public bool IsReady { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_opt.ApiId == 0 || string.IsNullOrWhiteSpace(_opt.ApiHash))
        {
            log.LogError("TelegramApi:ApiId / ApiHash are not configured (get them at https://my.telegram.org). Userbot disabled.");
            return;
        }

        WTelegram.Helpers.Log = (level, text) => { if (level >= 3) log.LogWarning("WTelegram: {Text}", text); };

        _client = new WTelegram.Client(Config);
        _manager = _client.WithUpdateManager(OnUpdate);

        var me = await _client.LoginUserIfNeeded();
        log.LogInformation("Userbot logged in as {User} (id {Id})", me, me.id);

        await GetMyChatsAsync(refresh: true);
        IsReady = true;

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    private string? Config(string what) => what switch
    {
        "api_id" => _opt.ApiId.ToString(),
        "api_hash" => _opt.ApiHash,
        "phone_number" => string.IsNullOrWhiteSpace(_opt.Phone) ? Ask("Номер телефона (+7...): ") : _opt.Phone,
        "session_pathname" => _opt.SessionPath,
        "verification_code" => Ask("Код подтверждения из Telegram: "),
        "password" => Ask("Пароль двухфакторной аутентификации: "),
        "first_name" or "last_name" => null,
        _ => null,
    };

    private static string? Ask(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine();
    }

    private Task OnUpdate(Update update)
    {
        // UpdateNewChannelMessage derives from UpdateNewMessage.
        if (update is not UpdateNewMessage { message: Message msg }) return Task.CompletedTask;
        if (msg.flags.HasFlag(Message.Flags.out_)) return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(msg.message)) return Task.CompletedTask;

        var chatId = ToBotApiId(msg.peer_id);
        if (chatId is null) return Task.CompletedTask; // private dialogs are ignored

        var info = _chats.TryGetValue(chatId.Value, out var cached) ? cached : FromManager(msg.peer_id);
        var post = ToPost(msg, chatId.Value, info);

        if (!queue.Writer.TryWrite(post))
            log.LogWarning("Queue is full, dropping message {Chat}/{Msg}", post.ChatTitle, post.MessageId);
        return Task.CompletedTask;
    }

    private static IncomingPost ToPost(Message msg, long chatId, ChatInfo? info) => new(
        ChatId: chatId,
        ChatTitle: info?.Title ?? chatId.ToString(),
        MessageId: msg.id,
        Text: msg.message,
        Link: BuildLink(msg.peer_id, info?.Username, msg.id),
        Date: msg.date);

    /// <summary>Last <paramref name="limit"/> text messages of a chat, newest first (service/media-only messages skipped).</summary>
    public async Task<IReadOnlyList<IncomingPost>> GetRecentPostsAsync(long chatId, int limit)
    {
        if (_client is null) return [];
        if (!_raw.ContainsKey(chatId)) await GetMyChatsAsync(refresh: true);
        if (!_raw.TryGetValue(chatId, out var chat))
            throw new InvalidOperationException("Чат не найден среди чатов аккаунта.");

        var info = ToInfo(chat);
        var posts = new List<IncomingPost>(limit);
        int offsetId = 0;
        // Pages of up to 100; keep going while we have too few text posts (media without captions are skipped).
        for (int page = 0; page < 10 && posts.Count < limit; page++)
        {
            var history = await _client.Messages_GetHistory(chat, offset_id: offsetId, limit: 100);
            if (history.Messages.Length == 0) break;
            foreach (var m in history.Messages)
                if (m is Message msg && !string.IsNullOrWhiteSpace(msg.message) && posts.Count < limit)
                    posts.Add(ToPost(msg, chatId, info));
            offsetId = history.Messages[^1].ID;
        }
        return posts;
    }

    private ChatInfo? FromManager(Peer peer)
    {
        if (_manager is null) return null;
        var id = peer switch { PeerChannel pc => pc.channel_id, PeerChat pc => pc.chat_id, _ => 0 };
        return _manager.Chats.TryGetValue(id, out var chat) ? ToInfo(chat) : null;
    }

    public async Task<IReadOnlyList<ChatInfo>> GetMyChatsAsync(bool refresh = false)
    {
        if (_client is null) return [];
        if (refresh || _chats.IsEmpty)
        {
            var all = await _client.Messages_GetAllChats();
            _chats.Clear();
            foreach (var chat in all.chats.Values)
                if (ToInfo(chat) is { } info)
                {
                    _chats[info.Id] = info;
                    _raw[info.Id] = chat;
                }
        }
        return _chats.Values.OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Accepts @username, t.me/username links or a numeric Bot-API-style id.</summary>
    public async Task<ChatInfo?> ResolveAsync(string query)
    {
        if (_client is null) return null;
        query = query.Trim();

        if (long.TryParse(query, out var id))
        {
            var chats = await GetMyChatsAsync();
            return chats.FirstOrDefault(c => c.Id == id) ?? (await GetMyChatsAsync(refresh: true)).FirstOrDefault(c => c.Id == id);
        }

        var m = UsernameRegex().Match(query);
        if (!m.Success) return null;

        var resolved = await _client.Contacts_ResolveUsername(m.Groups[1].Value);
        return resolved.Chat is { } chat ? ToInfo(chat) : null;
    }

    private static ChatInfo? ToInfo(ChatBase chat) => chat switch
    {
        TL.Channel ch => new ChatInfo(-1_000_000_000_000 - ch.id, ch.title, ch.MainUsername, !ch.IsGroup),
        Chat ch => new ChatInfo(-ch.id, ch.title, null, false),
        _ => null, // ChatForbidden / ChannelForbidden
    };

    public static long? ToBotApiId(Peer peer) => peer switch
    {
        PeerChannel pc => -1_000_000_000_000 - pc.channel_id,
        PeerChat pc => -pc.chat_id,
        _ => null,
    };

    public static string? BuildLink(Peer peer, string? username, int msgId) => peer switch
    {
        PeerChannel when !string.IsNullOrEmpty(username) => $"https://t.me/{username}/{msgId}",
        PeerChannel pc => $"https://t.me/c/{pc.channel_id}/{msgId}",
        _ => null, // basic groups have no message links
    };

    // @name, name, t.me/name, https://t.me/name/123
    [GeneratedRegex(@"^(?:https?://)?(?:t\.me/|telegram\.me/|@)?([A-Za-z][A-Za-z0-9_]{3,})(?:/\d+)?/?$")]
    private static partial Regex UsernameRegex();

    public override void Dispose()
    {
        _client?.Dispose();
        base.Dispose();
    }
}
