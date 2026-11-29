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
    /// В группе бот не отвечает ни на что, кроме распознанной просьбы поиграть.
    /// Чат запоминается от любого сообщения — и от команды тоже, но молча:
    /// так анонсы знают, куда идти, даже если в группе только жмут «/start».
    /// </summary>
    private async Task HandleGroupMessageAsync(Message message, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        _store.TouchChat(chatId, message.Chat.Title ?? string.Empty, message.Chat.Type.ToString());

        var text = message.Text;
        if (string.IsNullOrWhiteSpace(text))
            return;

        // Команды и упоминания в группе не работают: реакции нет вообще.
        if (BotMessageFilter.LooksLikeCommand(text.Trim()))
            return;

        if (!_playIntent.Matches(text))
            return;

        var from = message.From;
        if (from is null || from.IsBot)
            return;

        var now = DateTime.UtcNow;
        if (!GroupReplyAllowed(chatId, from.Id, now))
            return;

        var username = _botUsername;
        if (string.IsNullOrWhiteSpace(username))
            return;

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

    /// <summary>Паузы: не чаще раза в N секунд на чат и раза в M минут на человека.</summary>
    private bool GroupReplyAllowed(long chatId, long userId, DateTime nowUtc)
    {
        if (_groupReplyAt.TryGetValue(chatId, out var chatAt)
            && nowUtc - chatAt < _config.GroupReplyCooldown)
        {
            return false;
        }

        if (_groupUserAt.TryGetValue((chatId, userId), out var userAt)
            && nowUtc - userAt < _config.GroupUserCooldown)
        {
            return false;
        }

        _groupReplyAt[chatId] = nowUtc;
        _groupUserAt[(chatId, userId)] = nowUtc;
        return true;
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
        var firstPoll = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var rooms = await _panel.GetRoomsAsync(null, ct);
                var known = _store.KnownRoomNumbers();

                foreach (var room in rooms.Rooms)
                {
                    if (known.Contains(room.Number))
                        continue;

                    _store.RememberRoom(room.Number);

                    // Первый опрос — только знакомство: старые комнаты не анонсируем.
                    if (firstPoll)
                        continue;

                    await AnnounceRoomAsync(room, ct);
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

    private async Task AnnounceRoomAsync(RoomSummary room, CancellationToken ct)
    {
        var chats = _store.ListChats();
        if (chats.Count == 0)
        {
            Log($"комната #{room.Number}: групп нет, анонс некуда слать");
            return;
        }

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
