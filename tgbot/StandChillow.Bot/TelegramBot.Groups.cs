using StandChillow.Bot.Contracts;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace StandChillow.Bot;

/// <summary>
/// Группы: бот молчит на команды, упоминания и ответы — это правило, а не настройка.
/// Работают только две вещи: анонс созданной комнаты и ответ на просьбу поиграть.
/// </summary>
/// <remarks>
/// <para>
/// Анонсы идут поллером <c>/api/rooms</c>: так в группу попадают и комнаты, созданные
/// на сайте, а не только кнопкой в боте. Первый опрос после старта ничего не объявляет —
/// иначе после перезапуска бот завалил бы группы старыми комнатами.
/// </para>
/// <para>
/// Ответ на «го катку» ограничен двумя паузами: на чат и на человека. Без них одна
/// живая беседа превращается в спам.
/// </para>
/// </remarks>
public sealed partial class TelegramBot
{
    // ── входящее из группы ──────────────────────────────────────────────────

    /// <summary>
    /// В группе бот не отвечает ни на что, кроме сообщения, в котором есть знакомое
    /// слово. Чат запоминается от любого сообщения — и от команды тоже, но молча:
    /// так анонсы знают, куда идти, даже если в группе только жмут «/start».
    /// </summary>
    private async Task HandleGroupMessageAsync(Message message, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        _store.TouchChat(chatId, message.Chat.Title ?? string.Empty, message.Chat.Type.ToString());

        // Подпись к фото/видео — тоже текст: «го катку» под скриншотом считается.
        var text = message.Text ?? message.Caption;
        if (string.IsNullOrWhiteSpace(text))
        {
            TraceGroup(chatId, message, text, "мимо: без текста");
            return;
        }

        // Команды и упоминания в группе не работают: реакции нет вообще.
        if (BotMessageFilter.LooksLikeCommand(text.Trim()))
        {
            TraceGroup(chatId, message, text, "мимо: команда");
            return;
        }

        if (!_playIntent.Matches(text, out var word))
        {
            TraceGroup(chatId, message, text, "мимо: нет знакомых слов");
            return;
        }

        var from = message.From;
        if (from is null || from.IsBot)
            return;

        var now = DateTime.UtcNow;
        if (!_groupLimiter.TryTake(chatId, from.Id, text, now, out var reason))
        {
            TraceGroup(chatId, message, text, $"мимо: {reason}");
            return;
        }

        var username = _botUsername;
        if (string.IsNullOrWhiteSpace(username))
        {
            TraceGroup(chatId, message, text, "мимо: ещё не знаю свой @username");
            return;
        }

        TraceGroup(chatId, message, text, $"ответ (слово «{word}»)");

        var reply =
            "🎮 Комнаты создаются в боте: " +
            $"<a href=\"https://t.me/{Fmt.E(username)}\">@{Fmt.E(username)}</a>\n\n" +
            "Открой бота → «Создать» → режим, карта, размер команды.\n" +
            "Вход в игру — по коду из лобби.\n\n" +
            "Готовые комнаты я пишу сюда, команду для входа можно скопировать.";

        var keyboard = new InlineKeyboardMarkup(new[]
        {
            new[]
            {
                new InlineKeyboardButton("Открыть бота")
                {
                    Url = $"https://t.me/{username}",
                },
            },
        });

        var target = new ChatTarget(chatId, from.Id);
        try
        {
            await SendReplyAsync(target, message.Id, reply, keyboard, ct);
        }
        catch (Exception ex)
        {
            Log($"группа {chatId}: ответ не ушёл ({ex.Message})");
        }
    }

    /// <summary>
    /// Строка в журнал на каждое сообщение из группы: что написали и что бот решил.
    /// Без неё «бот молчит» — загадка; с ней видно, дело в словаре, паузе или доставке.
    /// </summary>
    private void TraceGroup(long chatId, Message message, string? text, string verdict)
    {
        if (!_config.GroupTrace)
            return;

        var who = message.From switch
        {
            { Username: { Length: > 0 } username } => "@" + username,
            { Id: var id } => id.ToString(),
            _ => "?",
        };

        var shown = (text ?? string.Empty).Replace('\n', ' ').Trim();
        if (shown.Length > 80)
            shown = shown[..80] + "…";

        Log($"группа {chatId} {who}: «{shown}» → {verdict}");
    }

    /// <summary>Бота добавили в группу или выгнали: помним чат или гасим анонсы.</summary>
    private void HandleBotMembership(ChatMemberUpdated update)
    {
        var chat = update.Chat;
        if (!BotMessageFilter.IsGroup(chat.Type))
            return;

        if (update.NewChatMember.Status is ChatMemberStatus.Left or ChatMemberStatus.Kicked)
        {
            _store.DisableChat(chat.Id);
            Log($"вышел из группы {chat.Id} «{chat.Title}»: анонсы туда выключены");
            return;
        }

        _store.TouchChat(chat.Id, chat.Title ?? string.Empty, chat.Type.ToString());
        Log($"в группе {chat.Id} «{chat.Title}»: {update.NewChatMember.Status}");
    }

    private async Task AnswerCallbackQuietlyAsync(string id, CancellationToken ct)
    {
        try
        {
            await _bot.AnswerCallbackQuery(id, cancellationToken: ct);
        }
        catch
        {
            // Просроченная кнопка — не повод шуметь в логе.
        }
    }

    // ── анонсы комнат ───────────────────────────────────────────────────────

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        // Первый опрос — знакомство: всё, что уже стоит, запоминаем молча, иначе после
        // перезапуска бот завалит группы старыми комнатами.
        var firstPoll = true;
        var attempts = new Dictionary<(int, string), int>();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var rooms = await _panel.GetRoomsAsync(null, ct);
                var known = _store.KnownRooms();
                var chats = _store.ListChats();

                foreach (var room in rooms.Rooms)
                {
                    var action = RoomPlan.Decide(room, known, chats.Count, firstPoll);
                    if (action == RoomAction.Skip)
                        continue;

                    var key = RoomPlan.Key(room);
                    if (action == RoomAction.Remember)
                    {
                        _store.RememberRoom(room.Number, room.CreatedUtc);
                        continue;
                    }

                    var sent = await AnnounceRoomAsync(room, chats, ct);
                    if (sent > 0)
                    {
                        _store.RememberRoom(room.Number, room.CreatedUtc);
                        attempts.Remove(key);
                        continue;
                    }

                    // Не ушло ни в одну группу: пробуем ещё, но не бесконечно.
                    attempts.TryGetValue(key, out var tries);
                    tries++;
                    attempts[key] = tries;

                    if (tries >= MaxAnnounceAttempts)
                    {
                        Log($"комната #{room.Number}: сдаюсь после {tries} попыток");
                        _store.RememberRoom(room.Number, room.CreatedUtc);
                        attempts.Remove(key);
                    }
                }

                firstPoll = false;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log($"анонсы: {ex.Message}");
            }

            try
            {
                await Task.Delay(_config.AnnouncePoll, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Сколько раз пробуем отправить анонс, прежде чем оставить комнату в покое.</summary>
    private const int MaxAnnounceAttempts = 5;

    /// <summary>Разослать анонс по группам. Возвращает, сколько групп приняло сообщение.</summary>
    private async Task<int> AnnounceRoomAsync(
        RoomSummary room, IReadOnlyList<BotChat> chats, CancellationToken ct)
    {
        var text = RoomAnnouncement(room);
        var sent = 0;

        foreach (var chat in chats)
        {
            if (!_config.AllowsAnnounce(chat.ChatId))
                continue;

            var target = new ChatTarget(chat.ChatId, 0);
            try
            {
                await SendAsync(target, text, null, ct);
                sent++;
            }
            catch (Exception ex)
            {
                Log($"комната #{room.Number} в {chat.ChatId}: {ex.Message}");
            }
        }

        Log($"комната #{room.Number}: анонс в {sent} из {chats.Count} групп");
        return sent;
    }

    /// <summary>
    /// Текст анонса. Команда входа и адрес — отдельными строками в <c>&lt;code&gt;</c>:
    /// так их можно скопировать одним касанием, а не выуживать из абзаца.
    /// </summary>
    private string RoomAnnouncement(RoomSummary room)
    {
        var lines = new List<string?>
        {
            $"🎮 <b>Новая комната #{room.Number}</b>",
            string.IsNullOrWhiteSpace(room.Owner)
                ? null
                : $"Создал: <b>{Fmt.E(room.Owner)}</b>",
            string.IsNullOrWhiteSpace(room.Name)
                ? $"{Fmt.E(room.ModeName)} · {Fmt.E(room.Level)}"
                : $"{Fmt.E(room.ModeName)} · {Fmt.E(room.Level)}\nНазвание: «{Fmt.E(room.Name)}»",
            $"Игроки: {room.Players}/{room.MaxPlayers}" +
            (string.IsNullOrWhiteSpace(room.TeamLabel)
                ? string.Empty
                : $" · {Fmt.E(room.TeamLabel)}"),
            string.Empty,
            "Команда для входа:",
            $"<code>{Fmt.E(room.JoinCommand)}</code>",
            string.Empty,
            "Сервер:",
            $"<code>{Fmt.E(_config.GameAddress)}</code>",
        };

        if (!string.IsNullOrWhiteSpace(_botUsername))
            lines.Add($"Создать свою — @{Fmt.E(_botUsername)}");

        return Fmt.JoinLines(lines.ToArray());
    }

    /// <summary>Ответ на сообщение в группе: видно, на что бот отвечает.</summary>
    private async Task SendReplyAsync(
        ChatTarget chat, int messageId, string text,
        InlineKeyboardMarkup? keyboard, CancellationToken ct)
    {
        await _limiter.WaitAsync(chat.ChatId, chat.IsGroup, ct);
        await _bot.SendMessage(
            chat.ChatId, text,
            parseMode: ParseMode.Html,
            replyParameters: new ReplyParameters { MessageId = messageId },
            replyMarkup: keyboard,
            cancellationToken: ct);
    }
}
