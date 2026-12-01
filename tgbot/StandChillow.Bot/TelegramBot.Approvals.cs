using StandChillow.Bot.Contracts;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace StandChillow.Bot;

/// <summary>
/// Заявки «подтверди вход с нового IP»: рассылка владельцу и кнопки «да/нет».
/// </summary>
/// <remarks>
/// <para>
/// Сервер не умеет писать в Telegram сам, поэтому бот опрашивает панель раз в две
/// секунды. Отправленные заявки бот отмечает на сервере — иначе одно и то же
/// сообщение уходило бы на каждом круге.
/// </para>
/// <para>
/// Нажатие проверяет сервер: он сверяет Telegram ID нажавшего с привязкой аккаунта.
/// Бот только передаёт ID, подделать его из callback нельзя.
/// </para>
/// </remarks>
public sealed partial class TelegramBot
{
    private static readonly TimeSpan ApprovalPollInterval = TimeSpan.FromSeconds(2);

    private async Task ApprovalLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pending = await _panel.GetPendingApprovalsAsync(ct);
                foreach (var item in pending.Approvals)
                {
                    // Сервер знает привязку даже тогда, когда база бота её потеряла
                    // (например, привязка сделана на сайте). Своя база — запасной путь.
                    var tgId = item.TgId > 0
                        ? item.TgId
                        : _store.FindByPlayer(item.PlayerId)?.TelegramId ?? 0;
                    if (tgId <= 0)
                    {
                        Log($"заявка ID {item.PlayerId}: не знаю Telegram — отправлять некуда");
                        continue;
                    }

                    try
                    {
                        var keyboard = new InlineKeyboardMarkup(new[]
                        {
                            new[]
                            {
                                InlineKeyboardButton.WithCallbackData(
                                    "✅ Да, это я", "apr:" + item.Token),
                                InlineKeyboardButton.WithCallbackData(
                                    "❌ Нет", "den:" + item.Token),
                            },
                        });

                        await _limiter.WaitAsync(tgId, false, ct);
                        await _bot.SendMessage(
                            tgId,
                            BuildApprovalText(item),
                            replyMarkup: keyboard,
                            cancellationToken: ct);

                        await _panel.MarkApprovalSentAsync(item.Token, ct);
                        Log($"заявка на вход: ID {item.PlayerId} {item.Ip} — отправлена");
                    }
                    catch (ApiRequestException ex)
                    {
                        // Заблокировал бота или чат недоступен: не отмечаем, попробуем позже.
                        Log($"заявка ID {item.PlayerId}: не отправил ({ex.Message})");
                    }
                    catch (PanelApiException ex)
                    {
                        Log($"заявка ID {item.PlayerId}: панель отказала ({ex.Message})");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log($"опрос заявок: {ex.Message}");
            }

            try
            {
                await Task.Delay(ApprovalPollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static string BuildApprovalText(PendingApprovalInfo item)
    {
        var place = item.Place == "site" ? "сайт" : "игра";
        return
            "🔐 Новый вход с незнакомого IP\n\n" +
            $"Игрок: {item.Nick} (ID {item.PlayerId})\n" +
            $"IP: {item.Ip}\n" +
            $"Где: {place}\n" +
            $"Когда: {item.Created} UTC+7\n" +
            $"Заявка действует до: {item.Expires} UTC+7\n\n" +
            "Это ты? Подтверди вход — иначе сервер не пустит.";
    }

    private async Task HandleApprovalCallbackAsync(
        ChatTarget chat, int? messageId, bool approve, string token, CancellationToken ct)
    {
        if (token.Length < 16)
        {
            await EditOrSendAsync(
                chat, messageId, "Заявка повреждена — открой игру заново.",
                MenuKeyboard(), ct);
            return;
        }

        try
        {
            var result = approve
                ? await _panel.ApproveLoginAsync(token, chat.UserId, ct)
                : await _panel.DenyLoginAsync(token, chat.UserId, ct);

            var text = approve
                ? "✅ Вход подтверждён\n\n" +
                  $"{result.Nick} • {result.Ip}\n" +
                  "IP добавлен в доверенные. Вернись в игру и перезайди."
                : "❌ Вход отклонён\n\n" +
                  $"{result.Nick} • {result.Ip}\n" +
                  "Этот IP больше не пустят. Если это был не ты — проверь аккаунт.";

            await EditDecisionAsync(chat, messageId, text, ct);
        }
        catch (PanelApiException ex)
        {
            var text = ex.Code switch
            {
                "not_owner" => "Эта заявка принадлежит другому Telegram.",
                "not_found" or "already_decided" or "expired" =>
                    "Заявка уже закрыта или истекла.",
                "no_link" => "У аккаунта нет привязки Telegram.",
                _ => "Не получилось: " + ex.Message,
            };
            await EditDecisionAsync(chat, messageId, text, ct);
        }
        catch (Exception ex)
        {
            Log($"решение по заявке: {ex.Message}");
            await EditDecisionAsync(
                chat, messageId, "Сервер не ответил — попробуй нажать ещё раз.", ct);
        }
    }

    private async Task EditDecisionAsync(
        ChatTarget chat, int? messageId, string text, CancellationToken ct)
    {
        if (messageId is { } id)
        {
            try
            {
                await _bot.EditMessageText(
                    chat.ChatId, id, text,
                    replyMarkup: null,
                    cancellationToken: ct);
                return;
            }
            catch (ApiRequestException)
            {
                // Сообщение могли удалить — ниже отправим новое.
            }
        }

        await _bot.SendMessage(chat.ChatId, text, cancellationToken: ct);
    }
}
