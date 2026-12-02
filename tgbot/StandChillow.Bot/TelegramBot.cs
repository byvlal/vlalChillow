using System.Collections.Concurrent;
using System.Net;
using System.Text;
using StandChillow.Bot.Contracts;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace StandChillow.Bot;

/// <summary>
/// Кнопочный Telegram-бот влалChillow: вход по коду из лобби, комнаты, профиль,
/// матчи, жалобы и администрация — без админки сайта.
/// </summary>
/// <remarks>
/// <para>
/// Один процесс обслуживает всех: сессия игрока не лежит в поле класса, а приходит
/// из SQLite по Telegram ID. Поэтому два человека могут одновременно сидеть в боте
/// и не видеть чужие данные.
/// </para>
/// <para>
/// Состояние визардов (создание комнаты, жалоба, поиск) — в памяти: после перезапуска
/// бот просто попросит начать заново, а привязка и сессия останутся.
/// </para>
/// </remarks>
public sealed partial class TelegramBot
{
    private readonly BotConfig _config;
    private readonly BotStore _store;
    private readonly PanelClient _panel;
    private readonly ITelegramBotClient _bot;
    private readonly OutgoingRateLimiter _limiter = new();
    private readonly ConcurrentDictionary<long, UserState> _states = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _locks = new();
    private readonly GroupRateLimiter _groupLimiter;
    private readonly PlayIntent _playIntent;
    private string? _botUsername;
    private long _botId;

    public TelegramBot(
        BotConfig config, BotStore store, PanelClient panel)
    {
        _config = config;
        _store = store;
        _panel = panel;
        _groupLimiter = new GroupRateLimiter(
            config.GroupReplyCooldown, config.GroupUserCooldown, config.GroupRepeatCooldown);
        _playIntent = PlayIntent.Load(config.DataDirectory, Log);
        Log($"словарь «хочу поиграть»: {_playIntent.WordCount} слов, " +
            $"{_playIntent.PhraseCount} фраз");

        HttpClient? http = null;
        if (!string.IsNullOrWhiteSpace(config.TelegramProxy))
        {
            http = new HttpClient(new SocketsHttpHandler
            {
                Proxy = new WebProxy(config.TelegramProxy),
                UseProxy = true,
            });
        }

        _bot = new TelegramBotClient(config.TelegramToken, http);
    }

    // ── запуск ──────────────────────────────────────────────────────────────

    public async Task RunAsync(CancellationToken ct)
    {
        Log($"сервер ({_config.Label}): панель {_config.ApiBaseUrl}, " +
            $"игра {_config.GameAddress}");
        Log($"база: {_config.DbPath}");

        try
        {
            var me = await _bot.GetMe(cancellationToken: ct);
            _botUsername = me.Username;
            _botId = me.Id;
            Log($"бот @{me.Username} на связи");
            await _bot.SetMyCommands(
                new[]
                {
                    new BotCommand("start", "главное меню"),
                    new BotCommand("menu", "меню"),
                    new BotCommand("help", "как подключиться"),
                },
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            Log($"не смог представиться: {ex.Message}");
        }

        try
        {
            var handshake = await _panel.HandshakeAsync(ct);
            Log($"панель ответила: {handshake.Service}, api {handshake.Api}");
        }
        catch (Exception ex)
        {
            Log($"панель пока не отвечает: {ex.Message}");
        }

        // Сервер могли обновить позже бота: тогда первая заливка не пройдёт,
        // и без повтора бот так и остался бы для сайта безымянным.
        if (!await SyncTgLinksAsync(ct))
            _ = Task.Run(() => RetrySyncTgLinksAsync(ct), ct);

        var receiver = new ReceiverOptions
        {
            AllowedUpdates = new[]
            {
                UpdateType.Message,
                UpdateType.CallbackQuery,
                // Без этого бот не узнает, что его добавили в группу или выгнали.
                UpdateType.MyChatMember,
            },
            DropPendingUpdates = false,
        };

        _bot.StartReceiving(HandleUpdateAsync, HandleErrorAsync, receiver, ct);
        Log("слушаю Telegram");

        // Анонсы комнат: отдельная петля, чтобы приём сообщений не ждал панель.
        _ = Task.Run(() => AnnounceLoopAsync(ct), ct);

        // Заявки «подтверди новый IP»: тоже отдельная петля.
        _ = Task.Run(() => ApprovalLoopAsync(ct), ct);

        await Task.Delay(Timeout.Infinite, ct);
    }

    private Task HandleErrorAsync(
        ITelegramBotClient bot, Exception exception, CancellationToken ct)
    {
        Log($"polling: {exception.Message}");
        return Task.CompletedTask;
    }

    private async Task HandleUpdateAsync(
        ITelegramBotClient bot, Update update, CancellationToken ct)
    {
        try
        {
            if (update.Type == UpdateType.Message && update.Message is { } message)
            {
                if (message.From is null || message.From.IsBot || message.From.Id == _botId)
                    return;

                if (!BotMessageFilter.IsSupportedChat(message.Chat.Type))
                    return;

                if (BotMessageFilter.IsStale(message.Date, DateTime.UtcNow))
                    return;

                // Группа: молчим на всё, но чат запоминаем — иначе анонсам некуда идти.
                if (BotMessageFilter.IsGroup(message.Chat.Type))
                {
                    await HandleGroupMessageAsync(message, ct);
                    return;
                }

                if (!TryAcceptMessage(message, out var text, out var intent))
                    return;

                var chat = new ChatTarget(
                    message.Chat.Id, message.From.Id, DisplayNameOf(message.From));
                await WithLockAsync(chat.UserId, () =>
                {
                    // Пока ждали очередь этого человека, сообщение могло состариться.
                    if (BotMessageFilter.IsStale(message.Date, DateTime.UtcNow))
                        return Task.CompletedTask;
                    return HandleTextAsync(chat, text, intent, ct);
                });
                return;
            }

            if (update.Type == UpdateType.MyChatMember && update.MyChatMember is { } member)
            {
                HandleBotMembership(member);
                return;
            }

            if (update.Type == UpdateType.CallbackQuery && update.CallbackQuery is { } query)
            {
                // В группах кнопок нет: анонс даёт только ссылку на бота. Нажатие
                // из группы всё равно молча подтверждаем, чтобы клиент не крутил часики.
                if (query.Message is { } source
                    && BotMessageFilter.IsGroup(source.Chat.Type))
                {
                    await AnswerCallbackQuietlyAsync(query.Id, ct);
                    return;
                }

                var chat = new ChatTarget(
                    query.Message?.Chat.Id ?? query.From.Id, query.From.Id);
                await WithLockAsync(chat.UserId, () => HandleCallbackAsync(chat, query, ct));
            }
        }
        catch (Exception ex)
        {
            Log($"update: {ex}");
        }
    }

    /// <summary>
    /// Пропустить ли сообщение в обработку: не от бота, не из канала, не старше
    /// минуты и не «обычная реплика». В личке обычный текст без ожидания — молчание.
    /// Группы сюда не доходят: у них своя ветка.
    /// </summary>
    private bool TryAcceptMessage(
        Message message, out string text, out MessageIntent intent)
    {
        text = string.Empty;
        intent = MessageIntent.Ignore;

        if (message.From is null || message.From.IsBot || message.From.Id == _botId)
            return false;

        if (!BotMessageFilter.IsSupportedChat(message.Chat.Type))
            return false;

        if (BotMessageFilter.IsStale(message.Date, DateTime.UtcNow))
            return false;

        var state = State(message.From.Id);
        intent = BotMessageFilter.Classify(
            message.Text, message.Chat.Type, IsAwaitingText(state), out text);
        return intent != MessageIntent.Ignore;
    }

    /// <summary>Бот ждёт от этого человека текст, а не кнопку.</summary>
    private static bool IsAwaitingText(UserState state) =>
        state.AwaitingCode
        || state.Wizard is CreateRoomWizard { Step: "name" }
        || state.Wizard is ReportWizard { Step: "reason" }
        || state.Wizard is PlayerLookupWizard;

    private async Task WithLockAsync(long id, Func<Task> action)
    {
        var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            gate.Release();
        }
    }

    // ── текст и команды ─────────────────────────────────────────────────────

    private async Task HandleTextAsync(
        ChatTarget chat, string raw, MessageIntent intent, CancellationToken ct)
    {
        var text = raw.Trim();
        if (text.Length == 0)
            return;

        if (intent == MessageIntent.Command)
        {
            var command = text.Split(' ', 2)[0].Split('@')[0].ToLowerInvariant();
            switch (command)
            {
                case "/start":
                    // t.me/бот?start=<код> — код приходит прямо в команде.
                    var parts = text.Split(' ', 2);
                    await OnStartAsync(
                        chat, ct, parts.Length > 1 ? parts[1].Trim() : null);
                    return;
                case "/menu":
                    await ShowMenuAsync(chat, null, ct);
                    return;
                case "/help":
                    await ShowHelpAsync(chat, null, ct);
                    return;
                case "/logout":
                    // Команда убрана из меню, но старые привычки и сохранённые
                    // сообщения её помнят: честно объясняем, почему выхода нет.
                    await ShowNoLogoutAsync(chat, null, ct);
                    return;
                case "/cancel":
                    ResetState(chat.UserId);
                    await ShowMenuAsync(chat, null, ct);
                    return;
                default:
                    await SendAsync(
                        chat, "Не знаю такую команду. Открой меню — /menu",
                        MenuKeyboard(), ct);
                    return;
            }
        }

        // Дальше — только текст, который бот сам запросил. Всё остальное молчит.
        var state = State(chat.UserId);

        if (state.AwaitingCode)
        {
            if (IsLobbyCode(text))
            {
                await TryAuthenticateAsync(chat, text, ct);
                return;
            }

            // Ждали код, прислали что-то другое: не комментируем.
            return;
        }

        switch (state.Wizard)
        {
            case CreateRoomWizard { Step: "name" } create:
                await CreateRoomAsync(chat, null, create, text, ct);
                return;
            case ReportWizard { Step: "reason" } report:
                await SubmitReportAsync(chat, null, report, text == "-" ? "" : text, ct);
                return;
            case PlayerLookupWizard:
                state.Wizard = null;
                await LookupPlayerAsync(chat, null, text, ct);
                return;
        }
    }

    private void ResetState(long userId)
    {
        var state = State(userId);
        state.Wizard = null;
        state.AwaitingCode = false;
    }

    private async Task OnStartAsync(
        ChatTarget chat, CancellationToken ct, string? payload = null)
    {
        var state = State(chat.UserId);
        state.Wizard = null;

        // Человек нажал «привязать» на сайте — код уже летит в ссылке. Заставлять
        // переписывать его руками значит терять людей на ровном месте.
        if (!string.IsNullOrWhiteSpace(payload) && IsLobbyCode(payload))
        {
            await TryAuthenticateAsync(chat, payload, ct);
            return;
        }

        if (ActiveBinding(chat.UserId) is not null)
        {
            state.AwaitingCode = false;
            await ShowMenuAsync(chat, null, ct);
            return;
        }

        // Локальной строки нет, но сервер мог сохранить привязку: старый бот при
        // выходе удалял её только у себя. Возвращаем аккаунт сами, без кода из лобби.
        switch (await TryRestoreBindingAsync(chat, null, ct))
        {
            case RestoreOutcome.Restored:
            case RestoreOutcome.Banned:
                return;

            case RestoreOutcome.Unreachable:
                await SendAsync(
                    chat,
                    $"Не смог восстановить аккаунт: сервер «{Fmt.E(_config.Label)}» " +
                    "не отвечает.\nПопробуй ещё раз через минуту.",
                    RetryKeyboard("menu"), ct);
                return;

            default:
                await ShowAuthPromptAsync(chat, null, ct);
                return;
        }
    }

    /// <summary>Код из лобби: шесть цифр обычный, девять — код теневого лобби.</summary>
    private static bool IsLobbyCode(string text) =>
        text.Length is 6 or 9 && text.All(char.IsAsciiDigit);

    private async Task TryAuthenticateAsync(ChatTarget chat, string code, CancellationToken ct)
    {
        try
        {
            await _bot.SendChatAction(chat.ChatId, ChatAction.Typing, cancellationToken: ct);
        }
        catch
        {
            // «печатает» — украшение, а не условие входа.
        }

        PanelApiException? failure = null;
        var unreachable = false;

        try
        {
            var result = await _panel.AuthenticateAsync(
                code, chat.UserId, chat.Name, ct);
            _store.Upsert(
                chat.UserId, result.Profile.Id, result.Profile.Nick, result.Token);
            var state = State(chat.UserId);
            state.Wizard = null;
            state.AwaitingCode = false;

            await ShowMenuAsync(
                chat, null, ct,
                $"✅ Ты в игре как <b>{Fmt.E(result.Profile.Nick)}</b>.\n" +
                $"Сервер: {Fmt.E(_config.Label)}.");
            return;
        }
        catch (PanelApiException ex) when (ex.Code == "bad_code")
        {
            // Код не подошёл — ниже скажем об этом одним текстом.
        }
        catch (PanelApiException ex) when (ex.IsBotKeyProblem)
        {
            Log($"auth: ключ бота не принят ({ex.Code})");
            await SendAsync(
                chat,
                "Сервер не принял ключ бота.\n" +
                "Владельцу: проверь <code>BOT_KEY</code> в <code>.env</code> и " +
                "перезапусти бота.\n" +
                "Новый ключ выдаёт <code>tgbot resetkey</code>.",
                AuthKeyboard(), ct);
            return;
        }
        catch (PanelApiException ex) when (ex.Code == "banned")
        {
            await SendAsync(
                chat,
                $"Аккаунт забанен на сервере «{Fmt.E(_config.Label)}». Вход закрыт.",
                AuthKeyboard(), ct);
            return;
        }
        catch (PanelApiException ex) when (ex.Code is "tg_taken" or "player_taken")
        {
            // Один Telegram — один аккаунт. Меняем только текст, вход не открываем.
            var text = ex.Code == "tg_taken"
                ? $"Этот Telegram уже привязан к другому аккаунту на «{Fmt.E(_config.Label)}».\n\n" +
                  "Один Telegram — один аккаунт: привязку не переносим.\n" +
                  "Верни прежний ник в игре или напиши владельцу."
                : $"К аккаунту на «{Fmt.E(_config.Label)}» уже привязан другой Telegram.\n\n" +
                  "Привязку не меняем: так бан не обойти вторым аккаунтом.";

            await SendAsync(chat, text, AuthKeyboard(), ct);
            return;
        }
        catch (PanelApiException ex)
        {
            Log($"auth: {ex.Code}: {ex.Message}");
            failure = ex;
        }
        catch (Exception ex)
        {
            Log($"auth: {ex.Message}");
            unreachable = true;
        }

        if (unreachable)
        {
            await SendAsync(
                chat,
                $"Не смог проверить код: сервер «{Fmt.E(_config.Label)}» не отвечает.\n" +
                "Попробуй ещё раз через минуту.",
                AuthKeyboard(), ct);
            return;
        }

        if (failure is not null)
        {
            await SendAsync(
                chat,
                $"Не получилось войти: {Fmt.E(failure.Message)}",
                AuthKeyboard(), ct);
            return;
        }

        await SendAsync(
            chat,
            "Код не подошёл или уже истёк.\n" +
            "Зайди в лобби ещё раз — там будет новый код из 6 цифр.",
            AuthKeyboard(), ct);
    }

    // ── меню ────────────────────────────────────────────────────────────────

    private async Task ShowMenuAsync(
        ChatTarget chat, int? messageId, CancellationToken ct, string? prefix = null)
    {
        var binding = await RequireBindingAsync(chat, messageId, ct);
        if (binding is null)
            return;

        var text = Fmt.JoinLines(
            prefix,
            "<b>влалChillow</b>",
            $"Ты в игре как <b>{Fmt.E(binding.Nick)}</b> (ID {binding.PlayerId}).",
            $"Сервер: {Fmt.E(_config.Label)}",
            "",
            "Выбери, что нужно:");

        await EditOrSendAsync(chat, messageId, text, MenuKeyboard(), ct);
    }

    private static InlineKeyboardMarkup MenuKeyboard() => new(new[]
    {
        new[]
        {
            Btn("🟢 Статус", "status"),
            Btn("🎮 Комнаты", "rooms:1"),
        },
        new[]
        {
            Btn("➕ Создать", "create"),
            Btn("🏆 Рейтинг", "top:kills:1"),
        },
        new[]
        {
            Btn("👤 Профиль", "profile"),
            Btn("📊 Матчи", "matches:0:1"),
        },
        new[]
        {
            Btn("🔍 Игрок", "player"),
            Btn("🚨 Мои жалобы", "reports:1"),
        },
        new[]
        {
            Btn("👑 Админы", "admins"),
            Btn("📖 Инструкция", "help"),
        },
    });

    private static InlineKeyboardMarkup AuthKeyboard() => new(new[]
    {
        new[] { Btn("🔑 Ввести код", "authcode") },
        new[] { Btn("📖 Инструкция", "help") },
    });

    private static InlineKeyboardMarkup RetryKeyboard(string retryData) => new(new[]
    {
        new[]
        {
            Btn("🔄 Повторить", retryData),
            Btn("🏠 Меню", "menu"),
        },
    });

    private static InlineKeyboardButton Btn(string text, string data) => new(text, data);

    /// <summary>
    /// «Нужна привязка» — без длинной инструкции и с одной кнопкой.
    /// </summary>
    /// <remarks>
    /// Сюда попадают из меню: человек уже видел приветствие, ему нужно ровно одно
    /// действие — прислать код из лобби. Лишние кнопки только размывают выбор.
    /// </remarks>
    private async Task ShowNeedBindAsync(
        ChatTarget chat, int? messageId, CancellationToken ct)
    {
        State(chat.UserId).AwaitingCode = true;

        var text = Fmt.JoinLines(
            "🔒 <b>Нужна привязка Telegram</b>",
            "",
            "Без неё сервер не пускает в игру: в лобби ты будешь видеть только",
            "себя, а команды и комнаты работать не будут.",
            "",
            "1. Запусти игру и зайди в лобби.",
            "2. Возьми там код: 6 цифр — обычный, 9 цифр — если сервер просит",
            "   привязку Telegram (такой код живёт час).",
            "3. Пришли код сюда одним сообщением.",
            "",
            "Привязка одна на человека: второй аккаунт на этот Telegram не заведёшь.",
            $"Сервер: {Fmt.E(_config.Label)}");

        await EditOrSendAsync(chat, messageId, text, NeedBindKeyboard(), ct);
    }

    private static InlineKeyboardMarkup NeedBindKeyboard() => new(new[]
    {
        new[] { Btn("🔑 Ввести код", "authcode") },
    });

    private async Task ShowAuthPromptAsync(
        ChatTarget chat, int? messageId, CancellationToken ct, string? prefix = null)
    {
        // С этого момента бот ждёт текст — и только код из лобби. Всё прочее молчит.
        State(chat.UserId).AwaitingCode = true;

        var text =
            (string.IsNullOrWhiteSpace(prefix) ? string.Empty : prefix + "\n\n") +
            "👋 Привет! Это бот <b>влалChillow</b>.\n\n" +
            "Чтобы войти:\n" +
            "1. Запусти игру и зайди в лобби.\n" +
            "2. Возьми там код: 6 цифр, а если сервер просит привязку Telegram —\n" +
            "   девять цифр (такой код живёт час и не меняется).\n" +
            "3. Пришли код сюда.\n\n" +
            $"Сервер: {Fmt.E(_config.Label)}\n" +
            $"Адрес: <code>{Fmt.E(_config.GameAddress)}</code>\n\n" +
            "Код живёт 30 минут. Бот запомнит тебя и не будет спрашивать каждый раз.";

        await EditOrSendAsync(chat, messageId, text, AuthKeyboard(), ct);
    }

    // ── статус ──────────────────────────────────────────────────────────────

    private async Task ShowStatusAsync(ChatTarget chat, int? messageId, CancellationToken ct)
    {
        try
        {
            var status = await _panel.GetStatusAsync(ct);
            var text = Fmt.JoinLines(
                $"🟢 <b>{Fmt.E(_config.Label)}</b> · в сети",
                $"В лобби: {status.OnlineLobby}",
                $"В бою: {status.OnlineMatch}",
                $"Комнат: {status.RoomsCount} / {status.RoomsMax}",
                status.MatchRunning && status.Mode.Length > 0
                    ? $"Идёт катка: {Fmt.E(status.Mode)}"
                    : null,
                status.GamePortFailed
                    ? "⚠️ Игровой порт не слушается — проверь сервер."
                    : !status.GameListening
                        ? "Игровой порт ждёт следующей комнаты."
                        : null,
                "",
                $"Адрес: <code>{Fmt.E(_config.GameAddress)}</code>");

            var keyboard = new InlineKeyboardMarkup(new[]
            {
                new[]
                {
                    Btn("🔄 Обновить", "status"),
                    Btn("🏠 Меню", "menu"),
                },
            });

            await EditOrSendAsync(chat, messageId, text, keyboard, ct);
        }
        catch (PanelApiException ex)
        {
            await HandlePanelErrorAsync(chat, messageId, ex, "status", ct);
        }
        catch (Exception ex)
        {
            await NetworkErrorAsync(chat, messageId, ex, "status", ct);
        }
    }

    // ── комнаты ─────────────────────────────────────────────────────────────

    private async Task ShowRoomsAsync(
        ChatTarget chat, int? messageId, int page, CancellationToken ct)
    {
        var binding = ActiveBinding(chat.UserId);
        try
        {
            var response = await _panel.GetRoomsAsync(binding?.SessionToken, ct);

            var rooms = response.Rooms
                .OrderByDescending(room => room.IsMine)
                .ThenBy(room => room.Number)
                .ToList();

            const int pageSize = 5;
            var pages = Math.Max(1, (rooms.Count + pageSize - 1) / pageSize);
            page = Math.Clamp(page, 1, pages);

            var text = new StringBuilder();
            text.AppendLine($"🎮 <b>Комнаты</b> · {rooms.Count} / {response.MaxRooms}");
            text.AppendLine($"Сервер: {Fmt.E(_config.Label)}");
            if (rooms.Count == 0)
            {
                text.AppendLine();
                text.AppendLine("Сейчас комнат нет. Создай свою — игроки увидят её в списке.");
            }
            else
            {
                text.AppendLine();
                text.AppendLine("Нажми на комнату, чтобы открыть карточку.");
            }

            var rows = new List<InlineKeyboardButton[]>();
            foreach (var room in rooms.Skip((page - 1) * pageSize).Take(pageSize))
            {
                var mark = room.IsMine ? "⭐ " : "";
                var label =
                    $"{mark}#{room.Number} · {Fmt.Short(room.ModeName, 12)} · " +
                    $"{room.Players}/{room.MaxPlayers}";
                rows.Add(new[] { Btn(label, $"room:{room.Number}") });
            }

            if (pages > 1)
            {
                var nav = new List<InlineKeyboardButton>();
                if (page > 1)
                    nav.Add(Btn("⬅️", $"rooms:{page - 1}"));
                nav.Add(Btn($"{page}/{pages}", $"rooms:{page}"));
                if (page < pages)
                    nav.Add(Btn("➡️", $"rooms:{page + 1}"));
                rows.Add(nav.ToArray());
            }

            rows.Add(new[]
            {
                Btn("➕ Создать", "create"),
                Btn("🔄 Обновить", $"rooms:{page}"),
            });
            rows.Add(new[] { Btn("🏠 Меню", "menu") });

            await EditOrSendAsync(
                chat, messageId, text.ToString().TrimEnd(),
                new InlineKeyboardMarkup(rows), ct);
        }
        catch (PanelApiException ex)
        {
            await HandlePanelErrorAsync(chat, messageId, ex, $"rooms:{page}", ct);
        }
        catch (Exception ex)
        {
            await NetworkErrorAsync(chat, messageId, ex, $"rooms:{page}", ct);
        }
    }

    private async Task ShowRoomAsync(
        ChatTarget chat, int? messageId, int number, CancellationToken ct)
    {
        try
        {
            var binding = await RequireBindingAsync(chat, messageId, ct);
            if (binding is null)
                return;

            var room = await _panel.GetRoomAsync(number, ct);
            var mine = room.Owner.Id == binding.PlayerId;

            var text = new StringBuilder();
            text.AppendLine($"🎮 <b>Комната #{room.Number}</b>");
            text.AppendLine($"Сервер: {Fmt.E(_config.Label)}");
            text.AppendLine($"{Fmt.State(room.State)} · {Fmt.E(room.ModeName)}");
            text.AppendLine($"Карта: {Fmt.E(room.Map)}");
            text.AppendLine($"Название: {Fmt.E(room.Name)}");
            text.AppendLine(
                $"Владелец: {Fmt.E(room.Owner.Nick)} ({Fmt.E(room.Owner.DisplayId)})");
            text.AppendLine(
                $"Игроки: {room.PlayerCount}/{room.MaxPlayers} · {Fmt.E(room.TeamLabel)}");
            text.AppendLine($"Счёт: CT {room.ScoreCt} : {room.ScoreTr} T · раунд {room.Round}");

            if (room.Players.Count > 0)
            {
                text.AppendLine();
                foreach (var group in room.Players
                             .GroupBy(player => player.Team)
                             .OrderBy(group => TeamOrder(group.Key)))
                {
                    text.AppendLine($"<b>{Fmt.Team(group.Key)}</b>");
                    foreach (var player in group.OrderByDescending(p => p.Kills))
                    {
                        text.Append("• ");
                        text.Append(Fmt.E(player.Nick));
                        text.Append($" — {player.Kills}/{player.Deaths}");
                        if (player.Left)
                            text.Append(" (вышел)");
                        text.AppendLine();
                    }
                }
            }

            if (room.MatchId is { } matchId)
                text.AppendLine($"\n🏆 Итоги: матч #{matchId}");

            var rows = new List<InlineKeyboardButton[]>
            {
                new[] { Btn("🔄 Обновить", $"room:{room.Number}") },
            };

            if (mine && room.State != "finished")
                rows.Add(new[] { Btn("🛑 Завершить", $"roomend:{room.Number}") });

            if (room.MatchId is { } id)
                rows.Add(new[]
                {
                    Btn("🏆 Итоги", $"match:{id}:{binding.PlayerId}"),
                });

            rows.Add(new[]
            {
                Btn("⬅️ Комнаты", "rooms:1"),
                Btn("🏠 Меню", "menu"),
            });

            await EditOrSendAsync(
                chat, messageId, text.ToString().TrimEnd(),
                new InlineKeyboardMarkup(rows), ct);
        }
        catch (PanelApiException ex)
        {
            await HandlePanelErrorAsync(chat, messageId, ex, $"room:{number}", ct);
        }
        catch (Exception ex)
        {
            await NetworkErrorAsync(chat, messageId, ex, $"room:{number}", ct);
        }
    }

    private static int TeamOrder(string? team) => team switch
    {
        "CT" => 0,
        "T" => 1,
        "SPEC" => 2,
        _ => 3,
    };

    private async Task ShowEndConfirmAsync(
        ChatTarget chat, int? messageId, int number, CancellationToken ct)
    {
        var text =
            $"Завершить комнату <b>#{number}</b>?\n\n" +
            "Катка закончится, игроки вернутся в лобби.";

        var keyboard = new InlineKeyboardMarkup(new[]
        {
            new[] { Btn("Да, завершить", $"roomend:{number}:yes") },
            new[] { Btn("Нет", $"room:{number}") },
        });

        await EditOrSendAsync(chat, messageId, text, keyboard, ct);
    }

    private async Task EndRoomAsync(
        ChatTarget chat, int? messageId, int number, CancellationToken ct)
    {
        var binding = await RequireBindingAsync(chat, messageId, ct);
        if (binding is null)
            return;

        try
        {
            await _panel.EndRoomAsync(binding.SessionToken, number, ct);
            var text =
                $"✅ Комната <b>#{number}</b> завершена.\n" +
                "Игроки вернулись в лобби.";
            var keyboard = new InlineKeyboardMarkup(new[]
            {
                new[]
                {
                    Btn("🎮 Комнаты", "rooms:1"),
                    Btn("🏠 Меню", "menu"),
                },
            });
            await EditOrSendAsync(chat, messageId, text, keyboard, ct);
        }
        catch (PanelApiException ex)
        {
            await HandlePanelErrorAsync(chat, messageId, ex, $"room:{number}", ct);
        }
        catch (Exception ex)
        {
            await NetworkErrorAsync(chat, messageId, ex, $"room:{number}", ct);
        }
    }

    // ── создание комнаты ────────────────────────────────────────────────────

    private async Task ShowCreateModesAsync(
        ChatTarget chat, int? messageId, CancellationToken ct)
    {
        var binding = await RequireBindingAsync(chat, messageId, ct);
        if (binding is null)
            return;

        try
        {
            var modes = (await _panel.GetModesAsync(ct)).Modes
                .Where(mode => mode.Implemented)
                .ToList();

            if (modes.Count == 0)
            {
                await EditOrSendAsync(
                    chat, messageId,
                    "Сервер не отдал ни одного режима. Попробуй позже.",
                    RetryKeyboard("create"), ct);
                return;
            }

            State(chat.UserId).Wizard = new CreateRoomWizard
            {
                Step = "mode",
                Modes = modes,
            };

            var rows = new List<InlineKeyboardButton[]>();
            for (var i = 0; i < modes.Count; i += 2)
            {
                var row = new List<InlineKeyboardButton>
                {
                    Btn(Fmt.Short(modes[i].Name, 20), $"create:mode:{modes[i].Id}"),
                };
                if (i + 1 < modes.Count)
                    row.Add(Btn(Fmt.Short(modes[i + 1].Name, 20), $"create:mode:{modes[i + 1].Id}"));
                rows.Add(row.ToArray());
            }

            rows.Add(new[] { Btn("⬅️ Отмена", "menu") });

            await EditOrSendAsync(
                chat, messageId,
                "➕ <b>Новая комната</b>\n\nВыбери режим. Показаны только те, что реально запускаются.",
                new InlineKeyboardMarkup(rows), ct);
        }
        catch (PanelApiException ex)
        {
            await HandlePanelErrorAsync(chat, messageId, ex, "create", ct);
        }
        catch (Exception ex)
        {
            await NetworkErrorAsync(chat, messageId, ex, "create", ct);
        }
    }

    private async Task ShowCreateMapsAsync(
        ChatTarget chat, int? messageId, string modeId, CancellationToken ct)
    {
        var binding = await RequireBindingAsync(chat, messageId, ct);
        if (binding is null)
            return;

        try
        {
            var state = State(chat.UserId);
            var wizard = state.Wizard as CreateRoomWizard;
            GameMode? mode = wizard?.Mode;

            if (mode is null || !mode.Id.Equals(modeId, StringComparison.Ordinal))
            {
                var modes = (await _panel.GetModesAsync(ct)).Modes;
                mode = modes.FirstOrDefault(m => m.Id.Equals(modeId, StringComparison.Ordinal));
                if (mode is null)
                {
                    await ShowCreateModesAsync(chat, messageId, ct);
                    return;
                }

                wizard = new CreateRoomWizard { Modes = modes };
                state.Wizard = wizard;
            }

            if (wizard is null)
            {
                wizard = new CreateRoomWizard();
                state.Wizard = wizard;
            }

            wizard.Mode = mode;
            wizard.Step = "map";

            var rows = new List<InlineKeyboardButton[]>();
            for (var i = 0; i < mode.Levels.Count; i += 2)
            {
                var row = new List<InlineKeyboardButton>
                {
                    Btn(Fmt.Short(mode.Levels[i], 18), $"create:map:{i}"),
                };
                if (i + 1 < mode.Levels.Count)
                    row.Add(Btn(Fmt.Short(mode.Levels[i + 1], 18), $"create:map:{i + 1}"));
                rows.Add(row.ToArray());
            }

            rows.Add(new[]
            {
                Btn("⬅️ Назад", "create"),
                Btn("🏠 Меню", "menu"),
            });

            await EditOrSendAsync(
                chat, messageId,
                $"➕ <b>Новая комната</b>\n\nРежим: <b>{Fmt.E(mode.Name)}</b>\nВыбери карту.",
                new InlineKeyboardMarkup(rows), ct);
        }
        catch (PanelApiException ex)
        {
            await HandlePanelErrorAsync(chat, messageId, ex, "create", ct);
        }
        catch (Exception ex)
        {
            await NetworkErrorAsync(chat, messageId, ex, "create", ct);
        }
    }

    private async Task ShowCreateTeamsAsync(
        ChatTarget chat, int? messageId, string modeId, int levelIndex, CancellationToken ct)
    {
        var state = State(chat.UserId);
        var wizard = state.Wizard as CreateRoomWizard;
        var mode = wizard?.Mode;
        if (wizard is null || mode is null
            || !mode.Id.Equals(modeId, StringComparison.Ordinal)
            || levelIndex < 0 || levelIndex >= mode.Levels.Count)
        {
            await ShowCreateMapsAsync(chat, messageId, modeId, ct);
            return;
        }

        wizard.Level = mode.Levels[levelIndex];

        if (mode.TeamSizes.Count <= 1)
        {
            wizard.PerTeam = mode.TeamSizes.FirstOrDefault(mode.PerTeam);
            await ShowCreateNameAsync(chat, messageId, ct);
            return;
        }

        var rows = new List<InlineKeyboardButton[]>();
        foreach (var size in mode.TeamSizes)
        {
            rows.Add(new[]
            {
                Btn($"{size} на {size}", $"create:team:{size}"),
            });
        }

        rows.Add(new[]
        {
            Btn("⬅️ Назад", $"create:mode:{mode.Id}"),
            Btn("🏠 Меню", "menu"),
        });

        await EditOrSendAsync(
            chat, messageId,
            $"➕ <b>Новая комната</b>\n\n" +
            $"Режим: <b>{Fmt.E(mode.Name)}</b>\n" +
            $"Карта: <b>{Fmt.E(wizard.Level)}</b>\n\n" +
            "Сколько игроков в команде?",
            new InlineKeyboardMarkup(rows), ct);
    }

    private async Task ShowCreateNameAsync(
        ChatTarget chat, int? messageId, CancellationToken ct)
    {
        var state = State(chat.UserId);
        if (state.Wizard is not CreateRoomWizard current
            || current.Mode is null
            || current.Level is null)
        {
            await ShowCreateModesAsync(chat, messageId, ct);
            return;
        }

        var mode = current.Mode;
        var level = current.Level;
        state.Wizard = new CreateRoomWizard
        {
            Step = "name",
            Modes = current.Modes,
            Mode = mode,
            Level = level,
            PerTeam = current.PerTeam,
        };

        var rows = new List<InlineKeyboardButton[]>
        {
            new[] { Btn("Без названия", "create:noname") },
            new[] { Btn("⬅️ Назад", $"create:mode:{mode.Id}") },
            new[] { Btn("🏠 Меню", "menu") },
        };

        await EditOrSendAsync(
            chat, messageId,
            $"➕ <b>Новая комната</b>\n\n" +
            $"Режим: <b>{Fmt.E(mode.Name)}</b>\n" +
            $"Карта: <b>{Fmt.E(level)}</b>\n\n" +
            "Пришли название комнаты (до 32 символов) или нажми «Без названия»." +
            ReplyHint(chat),
            new InlineKeyboardMarkup(rows), ct);
    }

    private async Task CreateRoomAsync(
        ChatTarget chat, int? messageId, CreateRoomWizard wizard, string rawName,
        CancellationToken ct)
    {
        var binding = await RequireBindingAsync(chat, messageId, ct);
        if (binding is null)
            return;

        if (wizard.Mode is null || wizard.Level is null)
        {
            await ShowCreateModesAsync(chat, messageId, ct);
            return;
        }

        var name = rawName.Trim();
        if (name.Length > 32)
            name = name[..32];

        try
        {
            var created = await _panel.CreateRoomAsync(
                binding.SessionToken,
                new CreateRoomRequest
                {
                    Mode = wizard.Mode.Id,
                    Level = wizard.Level,
                    Name = name,
                    PerTeam = wizard.PerTeam,
                },
                ct);

            State(chat.UserId).Wizard = null;

            var text = Fmt.JoinLines(
                $"✅ <b>Комната #{created.Number} создана</b>",
                $"{Fmt.E(created.ModeName)} · {Fmt.E(created.Level)}",
                string.IsNullOrWhiteSpace(created.Name)
                    ? null
                    : $"Название: {Fmt.E(created.Name)}",
                $"Размер: {Fmt.E(created.TeamLabel)}",
                "",
                "Команда для входа:",
                $"<code>{Fmt.E(created.JoinCommand)}</code>",
                "",
                "Скажи её игрокам или отправь в чат.");

            var keyboard = new InlineKeyboardMarkup(new[]
            {
                new[] { Btn("🎮 Открыть комнату", $"room:{created.Number}") },
                new[] { Btn("🏠 Меню", "menu") },
            });

            await EditOrSendAsync(chat, messageId, text, keyboard, ct);
        }
        catch (PanelApiException ex)
        {
            var text = ex.Code switch
            {
                "player_offline" =>
                    "Тебя нет в лобби.\nЗайди в игру, дождись лобби и создай комнату ещё раз.",
                "one_room_per_player" =>
                    "У тебя уже есть комната. Сначала заверши её.",
                "too_many_rooms" or "room_limit" =>
                    "На сервере сейчас нет места для новой комнаты.",
                "unknown_mode" or "unknown_level" or "unknown_team_size" =>
                    "Сервер не принял параметры комнаты. Обнови каталог и попробуй снова.",
                _ => $"Не получилось создать комнату: {Fmt.E(ex.Message)}",
            };

            var keyboard = ex.Code == "one_room_per_player"
                ? new InlineKeyboardMarkup(new[]
                {
                    new[] { Btn("🎮 Комнаты", "rooms:1") },
                    new[] { Btn("🏠 Меню", "menu") },
                })
                : RetryKeyboard("create");

            await EditOrSendAsync(chat, messageId, text, keyboard, ct);
        }
        catch (Exception ex)
        {
            await NetworkErrorAsync(chat, messageId, ex, "create", ct);
        }
    }

    // ── привязка ────────────────────────────────────────────────────────────

    private UserBinding? ActiveBinding(long userId) => _store.Get(userId);

    // ── общие ответы ────────────────────────────────────────────────────────

    private async Task<UserBinding?> RequireBindingAsync(
        ChatTarget chat, int? messageId, CancellationToken ct)
    {
        var binding = ActiveBinding(chat.UserId);
        if (binding is not null && !string.IsNullOrWhiteSpace(binding.SessionToken))
            return binding;

        // Привязка в боте постоянная. Даже если локальная строка потерялась
        // (старый «выход», сброс базы), сервер помнит Telegram → игрок и выдаст
        // сессию заново. Человеку не нужно снова искать код в лобби.
        switch (await TryRestoreBindingAsync(chat, messageId, ct))
        {
            case RestoreOutcome.Restored:
            case RestoreOutcome.Banned:
                // Сообщение уже показано; меню откроет кнопка «Вернуться в бота».
                return null;

            case RestoreOutcome.Unreachable:
                await EditOrSendAsync(
                    chat, messageId,
                    $"Не смог восстановить аккаунт: сервер «{Fmt.E(_config.Label)}» " +
                    "не отвечает.\nПопробуй ещё раз через минуту.",
                    RetryKeyboard("menu"), ct);
                return null;

            default:
                await ShowNeedBindAsync(chat, messageId, ct);
                return null;
        }
    }

    /// <summary>Чем закончилась попытка вернуть сессию по привязке Telegram.</summary>
    private enum RestoreOutcome
    {
        /// <summary>Сессия выдана и сохранена, человеку показано сообщение.</summary>
        Restored,

        /// <summary>Сервер не знает такой привязки — нужен код из лобби.</summary>
        NotLinked,

        /// <summary>Аккаунт забанен, восстановление запрещено.</summary>
        Banned,

        /// <summary>Сервер не ответил или ответил неожиданно.</summary>
        Unreachable,
    }

    /// <summary>
    /// Вернуть сессию по привязке Telegram. Это и есть защита «из бота не выйти»:
    /// локальный токен мог протухнуть, но привязка на сервере осталась, поэтому
    /// бот выдаёт новую сессию сам и пишет об этом человеку.
    /// </summary>
    private async Task<RestoreOutcome> TryRestoreBindingAsync(
        ChatTarget chat, int? messageId, CancellationToken ct)
    {
        var local = ActiveBinding(chat.UserId);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var restored = await _panel.RestoreSessionAsync(
                    chat.UserId, local?.Nick, ct);
                _store.Upsert(
                    chat.UserId, restored.Id, restored.Nick, restored.Token);
                await ShowRestoredAsync(chat, messageId, restored, ct);
                return RestoreOutcome.Restored;
            }
            catch (PanelApiException ex) when (ex.Code == "not_linked")
            {
                // Сервер мог потерять auth/tg-links.json. Локальная база бота —
                // запасной источник: заливаем свою строку и пробуем ещё раз.
                // Для человека без привязки это просто второй отказ.
                if (attempt == 0 && local is not null)
                {
                    await TrySyncOneLinkAsync(local, ct);
                    continue;
                }

                return RestoreOutcome.NotLinked;
            }
            catch (PanelApiException ex) when (ex.Code is "http_404" or "not_found")
            {
                // Сервер ещё старой версии и ручки восстановления не знает.
                // Это не поломка: просто просим код из лобби, как раньше.
                Log("restore: сервер не умеет восстанавливать сессию (404)");
                return RestoreOutcome.NotLinked;
            }
            catch (PanelApiException ex) when (ex.Code == "banned")
            {
                await EditOrSendAsync(
                    chat, messageId,
                    "⛔ <b>Аккаунт забанен</b>\n\n" +
                    "Восстановить вход нельзя: сервер закрыл доступ.",
                    null, ct);
                return RestoreOutcome.Banned;
            }
            catch (PanelApiException ex)
            {
                Log($"restore: {ex.Code}: {ex.Message}");
                return RestoreOutcome.Unreachable;
            }
            catch (Exception ex)
            {
                Log($"restore: {ex.Message}");
                return RestoreOutcome.Unreachable;
            }
        }

        return RestoreOutcome.NotLinked;
    }

    /// <summary>
    /// Повторно залить одну привязку: серверная копия могла пропасть, а база бота
    /// помнит пару «Telegram ↔ игрок» — по ней сессия и восстанавливается.
    /// </summary>
    private async Task TrySyncOneLinkAsync(UserBinding binding, CancellationToken ct)
    {
        try
        {
            await _panel.SyncTgAsync(
                _botUsername,
                new[] { (binding.TelegramId, binding.PlayerId, binding.Nick) },
                ct);
            Log($"restore: привязка {binding.TelegramId} залита на сервер повторно");
        }
        catch (Exception ex)
        {
            Log($"restore: не смог залить привязку: {ex.Message}");
        }
    }

    /// <summary>Сообщение об автоматическом возврате в аккаунт.</summary>
    private async Task ShowRestoredAsync(
        ChatTarget chat, int? messageId, RestoredSession restored, CancellationToken ct)
    {
        var text = Fmt.JoinLines(
            "🔐 <b>Аккаунт восстановлен автоматически</b>",
            "",
            $"Telegram привязан к аккаунту <b>{Fmt.E(restored.Nick)}</b> " +
            $"(ID {restored.Id}).",
            "Бот вернул тебя в него сам — код из лобби не нужен.",
            "",
            "Выйти из аккаунта в боте нельзя: привязка постоянная.",
            "Нажми «Вернуться в бота», чтобы открыть меню.");

        var keyboard = new InlineKeyboardMarkup(new[]
        {
            new[] { Btn("🏠 Вернуться в бота", "menu:new") },
        });

        await EditOrSendAsync(chat, messageId, text, keyboard, ct);
    }

    private async Task HandlePanelErrorAsync(
        ChatTarget chat, int? messageId, PanelApiException ex,
        string? retryData, CancellationToken ct)
    {
        var binding = ActiveBinding(chat.UserId);
        if (ex.IsAuthLost)
        {
            // Сессию погасили на сайте или сервер перезапустился. Привязка
            // осталась, поэтому возвращаемся сами, без нового кода из лобби.
            if (binding is not null)
            {
                switch (await TryRestoreBindingAsync(chat, messageId, ct))
                {
                    case RestoreOutcome.Restored:
                    case RestoreOutcome.Banned:
                        return;

                    case RestoreOutcome.Unreachable:
                        await EditOrSendAsync(
                            chat, messageId,
                            "🔒 Сессия истекла, а восстановить её сейчас не получилось: " +
                            $"сервер «{Fmt.E(_config.Label)}» не отвечает.\n" +
                            "Попробуй ещё раз через минуту.",
                            RetryKeyboard(retryData ?? "menu"), ct);
                        return;

                    default:
                        break;
                }
            }

            await ShowAuthPromptAsync(
                chat, messageId, ct,
                "🔒 Сессия истекла. Зайди в лобби и пришли новый код (6 или 9 цифр).");
            return;
        }

        var text = ex.Code switch
        {
            "bad_bot_key" or "bot_disabled" or "bot_key_unavailable" =>
                $"Сервер «{Fmt.E(_config.Label)}» не принял ключ бота.\n" +
                "Владельцу: проверь <code>BOT_KEY</code> в <code>.env</code>; " +
                "новый выдаёт <code>tgbot resetkey</code>.",
            "player_offline" =>
                "Тебя нет в лобби. Зайди в игру и попробуй снова.",
            "banned" =>
                "Аккаунт забанен. Это действие недоступно.",
            "need_tg" =>
                "🔒 Для этого нужна привязка Telegram — без неё сервер не пускает в игру.",
            "rate_limited" or "daily_limit" or "cooldown" =>
                ex.RetryAfterSec > 0
                    ? $"{Fmt.E(ex.Message)}\nПовтори через {ex.RetryAfterSec} с."
                    : Fmt.E(ex.Message),
            _ => Fmt.E(ex.Message),
        };

        if (ex.Code == "need_tg")
        {
            await ShowNeedBindAsync(chat, messageId, ct);
            return;
        }

        var keyboard = retryData is null ? MenuKeyboard() : RetryKeyboard(retryData);
        await EditOrSendAsync(chat, messageId, text, keyboard, ct);
    }

    private async Task NetworkErrorAsync(
        ChatTarget chat, int? messageId, Exception ex,
        string? retryData, CancellationToken ct)
    {
        Log($"сеть: {ex.Message}");
        var text =
            $"Сервер «{Fmt.E(_config.Label)}» не отвечает.\n" +
            "Попробуй ещё раз через минуту.";
        var keyboard = retryData is null ? MenuKeyboard() : RetryKeyboard(retryData);
        await EditOrSendAsync(chat, messageId, text, keyboard, ct);
    }

    private async Task SendAsync(
        ChatTarget chat, string text, InlineKeyboardMarkup? keyboard, CancellationToken ct)
    {
        await _limiter.WaitAsync(chat.ChatId, chat.IsGroup, ct);
        await SendCoreAsync(chat, text, keyboard, ct);
    }

    private async Task SendCoreAsync(
        ChatTarget chat, string text, InlineKeyboardMarkup? keyboard, CancellationToken ct)
    {
        await _bot.SendMessage(
            chat.ChatId, text,
            parseMode: ParseMode.Html,
            replyMarkup: keyboard,
            cancellationToken: ct);
    }

    private async Task EditOrSendAsync(
        ChatTarget chat, int? messageId, string text,
        InlineKeyboardMarkup? keyboard, CancellationToken ct)
    {
        // Правка тоже расходует лимит Telegram, поэтому ждём один раз на весь вызов:
        // если правка не удалась и ниже уйдёт новое сообщение, второй паузы не будет.
        await _limiter.WaitAsync(chat.ChatId, chat.IsGroup, ct);

        if (messageId is { } id)
        {
            try
            {
                await _bot.EditMessageText(
                    chat.ChatId, id, text,
                    parseMode: ParseMode.Html,
                    replyMarkup: keyboard,
                    cancellationToken: ct);
                return;
            }
            catch (ApiRequestException ex)
                when (ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            catch (ApiRequestException)
            {
                // Сообщение могли удалить — ниже отправим новое.
            }
        }

        await SendCoreAsync(chat, text, keyboard, ct);
    }

    private UserState State(long userId) =>
        _states.GetOrAdd(userId, _ => new UserState());

    /// <summary>
    /// Кому отвечаем и от чьего имени действуем. В личке это одно и то же число,
    /// а в группе — разные: сообщение уходит в группу, но привязка, визарды и
    /// лимиты принадлежат конкретному человеку, а не всей группе.
    /// </summary>
    private readonly record struct ChatTarget(long ChatId, long UserId, string? Name = null)
    {
        public bool IsGroup => ChatId < 0;
    }

    /// <summary>Как человека зовут в Telegram — для привязки на сервере.</summary>
    private static string? DisplayNameOf(User from)
    {
        if (!string.IsNullOrWhiteSpace(from.Username))
            return "@" + from.Username;

        var name = ((from.FirstName ?? "") + " " + (from.LastName ?? "")).Trim();
        return name.Length > 0 ? name : null;
    }

    /// <summary>
    /// Отдать серверу свои привязки и имя бота: у кого привязка уже есть, тому код
    /// из лобби заново вводить не надо, а сайту нужно имя для ссылки t.me/…?start=код.
    /// </summary>
    /// <returns><c>true</c> — сервер принял привязки.</returns>
    private async Task<bool> SyncTgLinksAsync(CancellationToken ct)
    {
        try
        {
            var links = _store.All()
                .Select(b => (b.TelegramId, b.PlayerId, b.Nick))
                .ToList();
            var result = await _panel.SyncTgAsync(_botUsername, links, ct);
            Log($"привязки на сервер: было {links.Count}, новых {result.Added}, " +
                $"всего {result.Total}");
            return true;
        }
        catch (Exception ex)
        {
            // Сервер мог ещё не подняться — это не повод не запускать бота.
            Log($"не смог залить привязки: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Догнать сервер, если первая заливка не прошла: пауза растёт до десяти минут.
    /// </summary>
    /// <remarks>
    /// Без этого порядок выкладки «сначала бот, потом сервер» оставлял бота для сайта
    /// безымянным до ручного рестарта: сайт не знает <c>@username</c> и не может дать
    /// ссылку <c>t.me/…?start=код</c>.
    /// </remarks>
    private async Task RetrySyncTgLinksAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(30);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (await SyncTgLinksAsync(ct))
            {
                Log("привязки залиты повтором — сервер обновился");
                return;
            }

            if (delay < TimeSpan.FromMinutes(10))
                delay += TimeSpan.FromSeconds(30);
        }
    }

    private static void Log(string message) =>
        Console.WriteLine($"[bot] {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} {message}");

    // ── состояние в памяти ──────────────────────────────────────────────────

    private sealed class UserState
    {
        public Wizard? Wizard { get; set; }

        /// <summary>Бот попросил код из лобби и ждёт именно его.</summary>
        public bool AwaitingCode { get; set; }
    }

    private abstract class Wizard
    {
    }

    private sealed class CreateRoomWizard : Wizard
    {
        public string Step { get; set; } = "mode";
        public List<GameMode> Modes { get; set; } = new();
        public GameMode? Mode { get; set; }
        public string? Level { get; set; }
        public int PerTeam { get; set; }
    }

    private sealed class ReportWizard : Wizard
    {
        public int TargetId { get; set; }
        public string? TargetNick { get; set; }
        public string? Category { get; set; }
        public string Step { get; set; } = "category";
    }

    private sealed class PlayerLookupWizard : Wizard
    {
    }
}
