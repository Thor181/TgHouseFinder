using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using global::Telegram.Bot;
using global::Telegram.Bot.Polling;
using global::Telegram.Bot.Types;
using global::Telegram.Bot.Types.Enums;
using global::Telegram.Bot.Types.ReplyMarkups;
using TgHouseFinder.Data;
using TgHouseFinder.Llm;
using TgHouseFinder.Pipeline;

namespace TgHouseFinder.Telegram;

/// <summary>Bot API bot: owner-only commands for configuration and delivery of matching posts.</summary>
public sealed class ControlBotService(
    IOptions<BotOptions> options,
    Store store,
    IUserbot userbot,
    IPostClassifier classifier,
    SwitchingClassifier switcher,
    IOptions<LlmOptions> llmOptions,
    ILogger<ControlBotService> log) : BackgroundService, INotifier
{
    private const int PageSize = 20;
    private readonly BotOptions _opt = options.Value;
    private TelegramBotClient? _bot;

    /// <summary>What the next plain-text message from the owner should be used for (after pressing a button).</summary>
    private enum PendingInput { None, Criteria, Watch, Test }
    private volatile PendingInput _pending = PendingInput.None;

    // Reply-keyboard labels → commands.
    private const string BtnCriteria = "📋 Критерии";
    private const string BtnChats = "💬 Мои чаты";
    private const string BtnWatched = "👁 Отслеживаемые";
    private const string BtnTest = "🧪 Тест текста";
    private const string BtnTestLast = "🔁 Тест последних";
    private const string BtnRejected = "🚫 Отклонённые";
    private const string BtnMinScore = "🎯 Порог";
    private const string BtnPause = "⏯ Пауза / старт";
    private const string BtnStats = "📊 Статистика";
    private const string BtnHelp = "❓ Помощь";

    private static readonly Dictionary<string, string> ButtonCommands = new()
    {
        [BtnCriteria] = "/criteria",
        [BtnChats] = "/chats",
        [BtnWatched] = "/watched",
        [BtnTest] = "/test",
        [BtnTestLast] = "/testlast",
        [BtnRejected] = "/rejected",
        [BtnMinScore] = "/minscore",
        [BtnPause] = "/toggle",
        [BtnStats] = "/stats",
        [BtnHelp] = "/help",
    };

    private static readonly ReplyKeyboardMarkup MainKeyboard = new(new[]
    {
        new KeyboardButton[] { BtnCriteria, BtnChats },
        new KeyboardButton[] { BtnTest, BtnTestLast },
        new KeyboardButton[] { BtnRejected, BtnWatched },
        new KeyboardButton[] { BtnMinScore, BtnPause },
        new KeyboardButton[] { BtnStats, BtnHelp },
    })
    {
        ResizeKeyboard = true,
        IsPersistent = true,
    };

    private static readonly BotCommand[] MenuCommands =
    [
        new() { Command = "criteria", Description = "Критерии поиска" },
        new() { Command = "chats", Description = "Выбрать чаты для отслеживания" },
        new() { Command = "watched", Description = "Отслеживаемые чаты" },
        new() { Command = "test", Description = "Проверить текст объявления" },
        new() { Command = "testlast", Description = "Прогнать последние сообщения" },
        new() { Command = "rejected", Description = "Отклонённые посты и причины" },
        new() { Command = "minscore", Description = "Порог оценки" },
        new() { Command = "pause", Description = "Приостановить" },
        new() { Command = "resume", Description = "Возобновить" },
        new() { Command = "stats", Description = "Статистика" },
        new() { Command = "model", Description = "Модель: LLM или Jev" },
        new() { Command = "help", Description = "Помощь и кнопки" },
    ];

    private const string Help = """
        <b>TgHouseFinder</b> — читаю группы и присылаю только подходящие посты.
        Всё доступно кнопками внизу 👇 Команды тоже работают:

        /criteria &lt;текст&gt; — что ищем, обычным языком (без текста — показать текущее)
        /chats — мои группы/каналы, отметить кнопками, за какими следить
        /watch &lt;@username | ссылка | id&gt; — следить за чатом
        /unwatch &lt;@username | id&gt; — перестать следить
        /watched — список отслеживаемых
        /minscore &lt;0-100&gt; — минимальная оценка для уведомления
        /pause, /resume — приостановить/возобновить
        /test &lt;текст&gt; — проверить текст на текущих критериях
        /testlast &lt;n&gt; [чат] — прогнать последние n сообщений (из всех отслеживаемых или из одного чата)
        /rejected [n] — последние n отклонённых постов и почему (по умолчанию 10)
        /stats — статистика
        /model [llm | jev] — какая модель классифицирует посты, переключить LLM ↔ Jev
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_opt.Token))
        {
            log.LogError("Bot:Token is not configured (create a bot with @BotFather). Control bot disabled.");
            return;
        }

        _bot = new TelegramBotClient(_opt.Token, cancellationToken: stoppingToken);
        var me = await _bot.GetMe(stoppingToken);
        log.LogInformation("Control bot @{Username} started", me.Username);
        if (_opt.OwnerUserId == 0)
            log.LogWarning("Bot:OwnerUserId is not set. Write /start to @{Username} to see your id.", me.Username);

        try { await _bot.SetMyCommands(MenuCommands, cancellationToken: stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Failed to set bot menu commands"); }

        _bot.StartReceiving(HandleUpdate, HandleError,
            new ReceiverOptions { AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery], DropPendingUpdates = true },
            stoppingToken);

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    private Task HandleError(ITelegramBotClient bot, Exception ex, HandleErrorSource source, CancellationToken ct)
    {
        log.LogWarning(ex, "Bot API error ({Source})", source);
        return Task.CompletedTask;
    }

    private async Task HandleUpdate(ITelegramBotClient bot, Update update, CancellationToken ct)
    {
        try
        {
            if (update.Message is { Text: { } text, From: { } from } msg && msg.Chat.Type == ChatType.Private)
            {
                if (_opt.OwnerUserId == 0)
                {
                    await Reply(msg.Chat.Id, $"Ваш user id: <code>{from.Id}</code>\nУкажите его в <code>Bot:OwnerUserId</code> и перезапустите.", ct);
                    return;
                }
                if (from.Id != _opt.OwnerUserId) return; // silently ignore strangers
                await HandleText(msg.Chat.Id, text, ct);
            }
            else if (update.CallbackQuery is { Data: { } data, From.Id: var uid, Message: { } cbMsg } cb && uid == _opt.OwnerUserId)
            {
                await HandleCallback(cb.Id, cbMsg, data, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Error handling update");
            if (update.Message is { } m)
                await Reply(m.Chat.Id, "⚠️ Ошибка: " + Esc(ex.Message), ct);
        }
    }

    /// <summary>Routes owner text: keyboard buttons and /commands first, otherwise the answer to a pending prompt.</summary>
    private async Task HandleText(long chatId, string text, CancellationToken ct)
    {
        if (ButtonCommands.TryGetValue(text.Trim(), out var buttonCmd))
        {
            _pending = PendingInput.None;
            await HandleCommand(chatId, buttonCmd, ct);
            return;
        }
        if (text.StartsWith('/'))
        {
            _pending = PendingInput.None;
            await HandleCommand(chatId, text, ct);
            return;
        }

        var pending = _pending;
        _pending = PendingInput.None;
        switch (pending)
        {
            case PendingInput.Criteria: await HandleCommand(chatId, "/criteria " + text, ct); break;
            case PendingInput.Watch: await HandleCommand(chatId, "/watch " + text, ct); break;
            case PendingInput.Test: await HandleCommand(chatId, "/test " + text, ct); break;
            default:
                await Reply(chatId, "Выберите действие кнопкой внизу 👇 (или /help).", ct, MainKeyboard);
                break;
        }
    }

    private async Task HandleCommand(long chatId, string text, CancellationToken ct)
    {
        var space = text.IndexOf(' ');
        var cmd = (space < 0 ? text : text[..space]).Split('@')[0].ToLowerInvariant();
        var arg = space < 0 ? "" : text[(space + 1)..].Trim();

        switch (cmd)
        {
            case "/start" or "/help":
                await Reply(chatId, Help, ct, MainKeyboard);
                break;

            case "/criteria":
                if (arg.Length == 0)
                {
                    var current = store.Criteria;
                    var edit = new InlineKeyboardMarkup(InlineKeyboardButton.WithCallbackData("✏️ Изменить критерии", "ask:criteria"));
                    await Reply(chatId, current.Length == 0
                        ? "Критерии не заданы. Нажмите кнопку и опишите, что ищете, например:\n<i>Сдаётся 1-комнатная квартира или студия, до 40 000 ₽ в месяц, рядом с метро, без комиссии, не от агентства</i>"
                        : "Текущие критерии:\n<blockquote>" + Esc(current) + "</blockquote>", ct, edit);
                }
                else
                {
                    store.Criteria = arg;
                    await Reply(chatId, "✅ Критерии сохранены. Проверьте их кнопками «🧪 Тест текста» или «🔁 Тест последних».", ct);
                }
                break;

            case "/toggle":
                await HandleCommand(chatId, store.Paused ? "/resume" : "/pause", ct);
                break;

            case "/chats":
                if (!userbot.IsReady) { await Reply(chatId, "Userbot ещё не залогинен — проверьте консоль.", ct); break; }
                await userbot.GetMyChatsAsync(refresh: true);
                var (body, kb) = await ChatsPage(0);
                await _bot!.SendMessage(chatId, body, ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
                break;

            case "/watch":
            {
                if (arg.Length == 0)
                {
                    _pending = PendingInput.Watch;
                    await Reply(chatId, "Отправьте @username или ссылку на группу/канал (или выберите из «💬 Мои чаты»).", ct);
                    break;
                }
                if (!userbot.IsReady) { await Reply(chatId, "Userbot ещё не залогинен — проверьте консоль.", ct); break; }
                var info = await userbot.ResolveAsync(arg);
                if (info is null) { await Reply(chatId, "Не нашёл такой чат.", ct); break; }
                store.AddWatched(info.Id, info.Title, info.Username);
                var member = (await userbot.GetMyChatsAsync()).Any(c => c.Id == info.Id);
                await Reply(chatId, $"👁 Слежу за <b>{Esc(info.Title)}</b>" +
                    (member ? "" : "\n⚠️ Ваш аккаунт не состоит в этом чате — вступите в него, иначе новые сообщения не будут приходить."), ct);
                break;
            }

            case "/unwatch":
            {
                var watched = store.GetWatchedChats();
                var target = watched.FirstOrDefault(w =>
                    w.ChatId.ToString() == arg ||
                    (w.Username is not null && string.Equals(w.Username, arg.TrimStart('@'), StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(w.Title, arg, StringComparison.CurrentCultureIgnoreCase));
                if (target is null) { await Reply(chatId, "Такого чата нет в списке. /watched — список.", ct); break; }
                store.RemoveWatched(target.ChatId);
                await Reply(chatId, $"Больше не слежу за <b>{Esc(target.Title)}</b>", ct);
                break;
            }

            case "/watched":
            {
                var (watchedBody, watchedKb) = WatchedView();
                await Reply(chatId, watchedBody, ct, watchedKb);
                break;
            }

            case "/minscore":
                if (int.TryParse(arg, out var score) && score is >= 0 and <= 100)
                {
                    store.MinScore = score;
                    await Reply(chatId, $"🎯 Порог: {score}", ct);
                }
                else await Reply(chatId,
                    $"Текущий порог: <b>{store.MinScore}</b>. Посты с оценкой ниже не присылаются.\nВыберите новый (или /minscore 65):",
                    ct, MinScoreKeyboard(store.MinScore));
                break;

            case "/pause":
                store.Paused = true;
                await Reply(chatId, "⏸ Пауза. Новые посты не обрабатываются.", ct);
                break;

            case "/resume":
                store.Paused = false;
                await Reply(chatId, "▶️ Работаю.", ct);
                break;

            case "/test":
            {
                if (arg.Length == 0)
                {
                    _pending = PendingInput.Test;
                    await Reply(chatId, "Отправьте текст объявления — проверю его на текущих критериях.", ct);
                    break;
                }
                var criteria = store.Criteria;
                if (criteria.Length == 0) { await Reply(chatId, "Сначала задайте /criteria", ct); break; }
                try
                {
                    var r = await classifier.ClassifyAsync(criteria, arg, ct);
                    var verdict = r.Match && r.Score >= store.MinScore ? "✅ прислал бы" : "❌ не прислал бы";
                    await Reply(chatId, $"{verdict}\n{FormatResult(r)}", ct);
                }
                catch (ClassificationException ex)
                {
                    await Reply(chatId, "⚠️ LLM: " + Esc(ex.Message), ct);
                }
                break;
            }

            case "/testlast":
                if (arg.Length == 0)
                {
                    var buttons = new[] { 5, 10, 20, 50 }
                        .Select(n => InlineKeyboardButton.WithCallbackData(n.ToString(), $"tl:{n}"));
                    await Reply(chatId,
                        "Сколько последних сообщений прогнать из каждого отслеживаемого чата?\n" +
                        "<i>Для одного чата: /testlast 20 @username</i>", ct, new InlineKeyboardMarkup(buttons));
                    break;
                }
                await TestLast(chatId, arg, ct);
                break;

            case "/rejected":
            {
                var limit = int.TryParse(arg, out var l) ? Math.Clamp(l, 1, 50) : 10;
                var rows = store.GetRecentRejected(limit);
                if (rows.Count == 0) { await Reply(chatId, "Отклонённых постов пока нет.", ct); break; }

                var minScore = store.MinScore;
                var lines = rows.Select(d =>
                {
                    var when = DateTime.TryParse(d.CreatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                        ? t.ToLocalTime().ToString("dd.MM HH:mm") : "";
                    var snippet = Esc(Shorten(OneLine(d.Snippet ?? "(текст не сохранён)"), 80));
                    var linked = d.Link is null ? snippet : $"<a href=\"{Esc(d.Link)}\">{snippet}</a>";
                    var (icon, verdict) = d.Status == nameof(ProcessedStatus.Error)
                        ? ("⚠️", "ошибка LLM")
                        : d.LlmMatch == 1
                            ? ("🟡", $"оценка {d.Score} &lt; порога {minScore}")
                            : ("❌", $"оценка {d.Score}");
                    return $"{icon} <b>{Esc(d.ChatTitle ?? d.ChatId.ToString())}</b> · {when} · {verdict}\n{linked}" +
                           (string.IsNullOrWhiteSpace(d.Reason) ? "" : $"\n<i>{Esc(Shorten(d.Reason, 300))}</i>");
                });
                await SendChunked(chatId, $"Последние отклонённые ({rows.Count}):", lines.Select(l => "\n" + l), ct);
                break;
            }

            case "/stats":
            {
                var s = store.GetStats();
                await Reply(chatId,
                    $"Просмотрено постов: {s.Total}\nОтправлено вам: {s.Matched}\nДубликатов: {s.Duplicates}\nОшибок LLM: {s.Errors}\n" +
                    $"Отслеживается чатов: {store.GetWatchedChats().Count}\nПорог: {store.MinScore}\n" +
                    $"Статус: {(store.Paused ? "⏸ пауза" : "▶️ работаю")}\nLLM: <code>{Esc(classifier.Describe())}</code>", ct);
                break;
            }

            case "/model":
            {
                if (arg.Length > 0)
                {
                    if (!SwitchingClassifier.TryParseKind(arg, out var kind))
                    {
                        await Reply(chatId, "Укажите <code>llm</code> или <code>jev</code>.", ct);
                        break;
                    }
                    await Reply(chatId, SelectModel(kind), ct, ModelKeyboard());
                    break;
                }
                await Reply(chatId, ModelText(), ct, ModelKeyboard());
                break;
            }

            default:
                await Reply(chatId, "Не понял. /help", ct);
                break;
        }
    }

    private string ModelText() =>
        $"Сейчас посты проверяет: <b>{(switcher.Current == ClassifierKind.Jev ? "Jev" : "LLM")}</b>\n" +
        $"<code>{Esc(classifier.Describe())}</code>\n\n" +
        "LLM — обычная языковая модель: подробная причина, извлекает цену/комнаты/район.\n" +
        "Jev — быстрая decision-модель TypeSafe: даёт вероятности и оценку, без цены и района." +
        (switcher.IsAvailable(ClassifierKind.Jev) ? "" : "\n\n<i>Jev недоступен: задайте Jev:ApiKey в конфиге.</i>");

    private string SelectModel(ClassifierKind kind)
    {
        if (!switcher.IsAvailable(kind))
            return "⚠️ Jev не настроен: задайте <code>Jev:ApiKey</code> (и при необходимости <code>Jev:BaseUrl</code>) и перезапустите.\n\n" + ModelText();
        switcher.Select(kind);
        return "✅ Переключено.\n" + ModelText();
    }

    private InlineKeyboardMarkup ModelKeyboard()
    {
        var current = switcher.Current;
        string Label(ClassifierKind k, string name) => (current == k ? "● " : "") + name;
        return new InlineKeyboardMarkup(new[]
        {
            InlineKeyboardButton.WithCallbackData(Label(ClassifierKind.Llm, "LLM"), "md:llm"),
            InlineKeyboardButton.WithCallbackData(Label(ClassifierKind.Jev, "Jev"), "md:jev"),
        });
    }

    private async Task HandleCallback(string callbackId, Message cbMsg, string data, CancellationToken ct)
    {
        var parts = data.Split(':', 3);
        if (parts is ["w", var idStr, var pageStr] && long.TryParse(idStr, out var id) && int.TryParse(pageStr, out var page))
        {
            var chat = (await userbot.GetMyChatsAsync()).FirstOrDefault(c => c.Id == id);
            string note;
            if (store.IsWatched(id)) { store.RemoveWatched(id); note = "Больше не слежу"; }
            else if (chat is not null) { store.AddWatched(chat.Id, chat.Title, chat.Username); note = "Слежу"; }
            else note = "Чат не найден";

            await _bot!.AnswerCallbackQuery(callbackId, note, cancellationToken: ct);
            var (body, kb) = await ChatsPage(page);
            await _bot!.EditMessageText(cbMsg.Chat.Id, cbMsg.MessageId, body, ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
        }
        else if (parts is ["p", var p] && int.TryParse(p, out var newPage))
        {
            await _bot!.AnswerCallbackQuery(callbackId, cancellationToken: ct);
            var (body, kb) = await ChatsPage(newPage);
            await _bot!.EditMessageText(cbMsg.Chat.Id, cbMsg.MessageId, body, ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
        }
        else if (parts is ["ask", var what])
        {
            await _bot!.AnswerCallbackQuery(callbackId, cancellationToken: ct);
            (_pending, var prompt) = what switch
            {
                "criteria" => (PendingInput.Criteria, "Отправьте новый текст критериев одним сообщением — опишите обычным языком, что ищете."),
                "watch" => (PendingInput.Watch, "Отправьте @username или ссылку на группу/канал."),
                _ => (PendingInput.None, ""),
            };
            if (prompt.Length > 0) await Reply(cbMsg.Chat.Id, prompt, ct);
        }
        else if (parts is ["uw", var uwId] && long.TryParse(uwId, out var unwatchId))
        {
            store.RemoveWatched(unwatchId);
            await _bot!.AnswerCallbackQuery(callbackId, "Больше не слежу", cancellationToken: ct);
            var (body, kb) = WatchedView();
            await _bot!.EditMessageText(cbMsg.Chat.Id, cbMsg.MessageId, body, ParseMode.Html, replyMarkup: kb, cancellationToken: ct);
        }
        else if (parts is ["ms", var msStr] && int.TryParse(msStr, out var ms))
        {
            store.MinScore = ms;
            await _bot!.AnswerCallbackQuery(callbackId, $"Порог: {ms}", cancellationToken: ct);
            await _bot!.EditMessageText(cbMsg.Chat.Id, cbMsg.MessageId,
                $"🎯 Порог: <b>{ms}</b>. Посты с оценкой ниже не присылаются.", ParseMode.Html,
                replyMarkup: MinScoreKeyboard(ms), cancellationToken: ct);
        }
        else if (parts is ["md", var mdStr] && SwitchingClassifier.TryParseKind(mdStr, out var mdKind))
        {
            var text = SelectModel(mdKind);
            await _bot!.AnswerCallbackQuery(callbackId, switcher.Current == mdKind ? "Готово" : "Jev не настроен", cancellationToken: ct);
            await _bot!.EditMessageText(cbMsg.Chat.Id, cbMsg.MessageId, text, ParseMode.Html,
                replyMarkup: ModelKeyboard(), cancellationToken: ct);
        }
        else if (parts is ["tl", var tlStr] && int.TryParse(tlStr, out var tl))
        {
            await _bot!.AnswerCallbackQuery(callbackId, cancellationToken: ct);
            await TestLast(cbMsg.Chat.Id, tl.ToString(), ct);
        }
        else if (parts is ["chats"])
        {
            await _bot!.AnswerCallbackQuery(callbackId, cancellationToken: ct);
            await HandleCommand(cbMsg.Chat.Id, "/chats", ct);
        }
        else
        {
            await _bot!.AnswerCallbackQuery(callbackId, cancellationToken: ct);
        }
    }

    private async Task<(string Body, InlineKeyboardMarkup Keyboard)> ChatsPage(int page)
    {
        var chats = await userbot.GetMyChatsAsync();
        var pages = Math.Max(1, (chats.Count + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);

        var rows = chats.Skip(page * PageSize).Take(PageSize)
            .Select(c => new[]
            {
                InlineKeyboardButton.WithCallbackData(
                    $"{(store.IsWatched(c.Id) ? "✅" : "➕")} {(c.IsChannel ? "📢" : "👥")} {Shorten(c.Title, 40)}",
                    $"w:{c.Id}:{page}"),
            })
            .ToList();

        var nav = new List<InlineKeyboardButton>();
        if (page > 0) nav.Add(InlineKeyboardButton.WithCallbackData("◀️", $"p:{page - 1}"));
        if (page < pages - 1) nav.Add(InlineKeyboardButton.WithCallbackData("▶️", $"p:{page + 1}"));
        if (nav.Count > 0) rows.Add(nav.ToArray());

        var body = chats.Count == 0
            ? "Аккаунт не состоит ни в одной группе/канале."
            : $"Нажмите на чат, чтобы следить за ним (✅) или перестать. Стр. {page + 1}/{pages}";
        return (body, new InlineKeyboardMarkup(rows));
    }

    public async Task SendMatchAsync(IncomingPost post, ClassificationResult result, CancellationToken ct)
    {
        if (_bot is null || _opt.OwnerUserId == 0)
        {
            log.LogWarning("Match found but control bot is not configured: {Chat}/{Msg}", post.ChatTitle, post.MessageId);
            return;
        }

        var sb = new StringBuilder();
        sb.Append("🏠 <b>").Append(Esc(post.ChatTitle)).Append("</b>");
        if (post.Link is not null) sb.Append(" — <a href=\"").Append(Esc(post.Link)).Append("\">открыть пост</a>");
        sb.Append('\n').Append(FormatResult(result)).Append("\n\n");
        sb.Append("<blockquote expandable>").Append(Esc(Shorten(post.Text, 2500))).Append("</blockquote>");

        await _bot.SendMessage(_opt.OwnerUserId, sb.ToString(), ParseMode.Html,
            linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, cancellationToken: ct);
    }

    private static string FormatResult(ClassificationResult r)
    {
        var facts = new List<string>();
        if (r.Price is { } p) facts.Add($"💰 {p:N0}");
        if (r.Rooms is { } rooms) facts.Add(rooms == 0 ? "студия" : $"{rooms}-комн.");
        if (!string.IsNullOrEmpty(r.District)) facts.Add("📍 " + Esc(r.District));
        return $"Оценка: <b>{r.Score}</b>/100" +
               (facts.Count > 0 ? " · " + string.Join(" · ", facts) : "") +
               (r.Reason.Length > 0 ? "\n<i>" + Esc(r.Reason) + "</i>" : "");
    }

    private const int TestLastMax = 50;

    /// <summary>
    /// Dry run: classifies the last n messages of watched chats (or one chat) with the current criteria
    /// and reports every verdict. Nothing is written to the history, so real processing is unaffected.
    /// </summary>
    private async Task TestLast(long chatId, string arg, CancellationToken ct)
    {
        var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || !int.TryParse(parts[0], out var n) || n < 1)
        {
            await Reply(chatId, $"Использование: /testlast &lt;n&gt; [@username | id | название]\nn — от 1 до {TestLastMax} сообщений на чат.", ct);
            return;
        }
        n = Math.Min(n, TestLastMax);

        var criteria = store.Criteria;
        if (criteria.Length == 0) { await Reply(chatId, "Сначала задайте /criteria", ct); return; }
        if (!userbot.IsReady) { await Reply(chatId, "Userbot ещё не залогинен — проверьте консоль.", ct); return; }

        // Which chats: the one named, or all watched.
        List<(long Id, string Title)> targets;
        if (parts.Length > 1)
        {
            var q = parts[1];
            var watched = store.GetWatchedChats().FirstOrDefault(w =>
                w.ChatId.ToString() == q ||
                (w.Username is not null && string.Equals(w.Username, q.TrimStart('@'), StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(w.Title, q, StringComparison.CurrentCultureIgnoreCase));
            if (watched is not null) targets = [(watched.ChatId, watched.Title)];
            else if (await userbot.ResolveAsync(q) is { } info) targets = [(info.Id, info.Title)];
            else { await Reply(chatId, "Не нашёл такой чат.", ct); return; }
        }
        else
        {
            targets = store.GetWatchedChats().Select(w => (w.ChatId, w.Title)).ToList();
            if (targets.Count == 0) { await Reply(chatId, "Нет отслеживаемых чатов. Укажите чат: /testlast 10 @username", ct); return; }
        }

        var posts = new List<IncomingPost>();
        foreach (var (id, title) in targets)
        {
            try { posts.AddRange(await userbot.GetRecentPostsAsync(id, n)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await Reply(chatId, $"⚠️ {Esc(title)}: не удалось прочитать историю — {Esc(ex.Message)}", ct);
            }
        }
        if (posts.Count == 0) { await Reply(chatId, "Текстовых сообщений не нашлось.", ct); return; }

        await Reply(chatId, $"🔎 Проверяю {posts.Count} сообщ. из {targets.Count} чат(ов) моделью <code>{Esc(classifier.Describe())}</code>…", ct);

        var minScore = store.MinScore;
        var results = new (IncomingPost Post, ClassificationResult? Result, string? Error)[posts.Count];
        await Parallel.ForAsync(0, posts.Count,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, llmOptions.Value.MaxConcurrency), CancellationToken = ct },
            async (i, token) =>
            {
                try { results[i] = (posts[i], await classifier.ClassifyAsync(criteria, posts[i].Text, token), null); }
                catch (ClassificationException ex) { results[i] = (posts[i], null, ex.Message); }
            });

        int matched = 0, errors = 0;
        var lines = new List<string>();
        foreach (var group in results.GroupBy(r => r.Post.ChatTitle))
        {
            lines.Add($"\n<b>{Esc(group.Key)}</b>");
            foreach (var (post, r, error) in group)
            {
                var snippet = Esc(Shorten(OneLine(post.Text), 70));
                var linked = post.Link is null ? snippet : $"<a href=\"{Esc(post.Link)}\">{snippet}</a>";
                if (r is null)
                {
                    errors++;
                    lines.Add($"⚠️ {linked}\n    <i>ошибка: {Esc(Shorten(error ?? "", 100))}</i>");
                    continue;
                }
                var pass = r.Match && r.Score >= minScore;
                if (pass) matched++;
                var icon = pass ? "✅" : r.Match ? "🟡" : "❌";
                lines.Add($"{icon} <b>{r.Score}</b> {linked}" + (r.Reason.Length > 0 ? $"\n    <i>{Esc(Shorten(r.Reason, 150))}</i>" : ""));
            }
        }

        var header = $"Итог: ✅ прислал бы {matched} из {posts.Count}" +
                     (errors > 0 ? $", ⚠️ ошибок {errors}" : "") +
                     $" (порог {minScore}; 🟡 — подходит, но ниже порога)";
        await SendChunked(chatId, header, lines, ct);
    }

    /// <summary>Sends lines in as few messages as possible, staying under Telegram's 4096-char limit.</summary>
    private async Task SendChunked(long chatId, string header, IEnumerable<string> lines, CancellationToken ct)
    {
        var sb = new StringBuilder(header);
        foreach (var line in lines)
        {
            if (sb.Length + line.Length + 1 > 3800)
            {
                await Reply(chatId, sb.ToString(), ct);
                sb.Clear();
            }
            sb.Append('\n').Append(line);
        }
        if (sb.Length > 0) await Reply(chatId, sb.ToString(), ct);
    }

    private static string OneLine(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private (string Body, InlineKeyboardMarkup Keyboard) WatchedView()
    {
        var watched = store.GetWatchedChats();
        var rows = watched
            .Select(w => new[] { InlineKeyboardButton.WithCallbackData($"✖ {Shorten(w.Title, 40)}", $"uw:{w.ChatId}") })
            .Append(new[]
            {
                InlineKeyboardButton.WithCallbackData("💬 Выбрать из моих чатов", "chats"),
                InlineKeyboardButton.WithCallbackData("➕ По ссылке", "ask:watch"),
            });
        var body = watched.Count == 0
            ? "Пока ни за чем не слежу. Добавьте чаты кнопками ниже."
            : "Отслеживаю (нажмите ✖, чтобы убрать):\n" + string.Join("\n", watched.Select(w =>
                $"• {Esc(w.Title)}{(w.Username is null ? "" : " @" + w.Username)}"));
        return (body, new InlineKeyboardMarkup(rows));
    }

    private static InlineKeyboardMarkup MinScoreKeyboard(int current) =>
        new(new[] { 30, 40, 50, 60, 70, 80, 90 }
            .Select(v => InlineKeyboardButton.WithCallbackData(v == current ? $"• {v} •" : v.ToString(), $"ms:{v}"))
            .Chunk(4));

    private Task Reply(long chatId, string html, CancellationToken ct, ReplyMarkup? markup = null) =>
        _bot!.SendMessage(chatId, html, ParseMode.Html, replyMarkup: markup,
            linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, cancellationToken: ct);

    private static string Esc(string s) => WebUtility.HtmlEncode(s);

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
