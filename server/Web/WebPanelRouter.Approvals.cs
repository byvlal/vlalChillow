using System.Text;
using System.Text.Json;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Подтверждение нового IP через Telegram-бота: список заявок, «да» и «нет».
/// </summary>
/// <remarks>
/// <para>
/// Маршруты живут под <c>/api/bot/…</c>, но доступны и напрямую, поэтому ключ бота
/// проверяется здесь ещё раз — ровно как у <c>/api/tg-sync</c>.
/// </para>
/// <para>
/// Кнопку нажимает человек в Telegram. Бот присылает его <c>tgId</c>, а сервер сверяет
/// с привязкой аккаунта: подтвердить чужой вход нельзя, даже зная токен заявки.
/// </para>
/// </remarks>
public sealed partial class WebPanelRouter
{
    /// <summary>Список живых заявок для бота.</summary>
    public const string ApprovalsPath = "/api/approvals";

    /// <summary>Подтвердить заявку.</summary>
    public const string ApprovePath = "/api/approvals/approve";

    /// <summary>Отклонить заявку.</summary>
    public const string DenyPath = "/api/approvals/deny";

    /// <summary>Бот показал заявку — не повторять, пока не истечёт напоминание.</summary>
    public const string ApprovalSentPath = "/api/approvals/sent";

    private bool BotKeyOk(WebRequestContext request)
    {
        request.Headers.TryGetValue(BotKeyHeader, out var provided);
        return _options.BotKey is not null && _options.BotKey.Matches(provided);
    }

    private WebResponse PendingApprovals(WebRequestContext request)
    {
        if (!BotKeyOk(request))
            return ApiError(403, "bad_bot_key", "ключ бота не подходит");

        if (_options.LoginGuard is null)
            return ApiError(503, "login_guard_off", "подтверждение IP на сервере выключено");

        var items = _options.LoginGuard.ForBot();

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("now", LoginGuard.FormatUtc7(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            writer.WriteStartArray("approvals");
            foreach (var item in items)
            {
                writer.WriteStartObject();
                writer.WriteString("token", item.Token);
                writer.WriteNumber("playerId", item.PlayerId);
                // Кому слать: база бота могла не знать о привязке, сделанной через
                // сайт, поэтому источник истины — сервер, а не BotStore.
                writer.WriteNumber("tgId", _options.TgLinks?.Of(item.PlayerId)?.TgId ?? 0);
                writer.WriteString("nick", item.Nick);
                writer.WriteString("ip", item.Ip);
                writer.WriteString("place", item.Place);
                writer.WriteString("created", LoginGuard.FormatUtc7(item.CreatedUtcMs));
                writer.WriteString("expires", LoginGuard.FormatUtc7(item.ExpiresUtcMs));
                writer.WriteNumber("createdUtcMs", item.CreatedUtcMs);
                writer.WriteNumber("expiresUtcMs", item.ExpiresUtcMs);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return WebResponse.Json(Encoding.UTF8.GetString(stream.ToArray()));
    }

    private WebResponse ApproveLogin(WebRequestContext request) =>
        DecideLogin(request, approve: true);

    private WebResponse DenyLogin(WebRequestContext request) =>
        DecideLogin(request, approve: false);

    private WebResponse MarkApprovalSent(WebRequestContext request)
    {
        if (!BotKeyOk(request))
            return ApiError(403, "bad_bot_key", "ключ бота не подходит");

        if (_options.LoginGuard is not { } guard)
            return ApiError(503, "login_guard_off", "подтверждение IP на сервере выключено");

        LoginDecision? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<LoginDecision>(request.Body, JsonOptions);
        }
        catch (JsonException)
        {
            return ApiError(400, "bad_json", "тело запроса — не JSON");
        }

        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Token))
            return ApiError(400, "bad_token", "не передан токен заявки");

        guard.MarkSent(parsed.Token);
        return WebResponse.Json("{\"ok\":true}");
    }

    private WebResponse DecideLogin(WebRequestContext request, bool approve)
    {
        if (!BotKeyOk(request))
            return ApiError(403, "bad_bot_key", "ключ бота не подходит");

        if (_options.LoginGuard is not { } guard)
            return ApiError(503, "login_guard_off", "подтверждение IP на сервере выключено");

        if (_options.TgLinks is not { } links)
            return ApiError(503, "tg_off", "привязки на этом сервере выключены");

        LoginDecision? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<LoginDecision>(request.Body, JsonOptions);
        }
        catch (JsonException)
        {
            return ApiError(400, "bad_json", "тело запроса — не JSON");
        }

        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Token))
            return ApiError(400, "bad_token", "не передан токен заявки");

        if (parsed.TgId is not > 0)
            return ApiError(400, "bad_tg", "не передан Telegram ID");

        var pending = guard.Find(parsed.Token);
        if (pending is null)
            return ApiError(404, "not_found", "заявка не найдена или уже истекла");

        // Подтверждать может только владелец привязанного Telegram.
        var owner = links.Of(pending.PlayerId);
        if (owner is null)
            return ApiError(409, "no_link", "у аккаунта нет привязки Telegram");
        if (owner.TgId != parsed.TgId.Value)
        {
            Console.WriteLine(
                $"[login] чужое нажатие: Telegram {parsed.TgId} пытался " +
                $"{(approve ? "подтвердить" : "отклонить")} заявку ID {pending.PlayerId}");
            return ApiError(403, "not_owner", "эта заявка принадлежит другому Telegram");
        }

        var decided = approve
            ? guard.Approve(pending.Token, parsed.TgId.Value)
            : guard.Deny(pending.Token, parsed.TgId.Value);

        if (decided is null)
            return ApiError(409, "already_decided", "заявка уже закрыта или истекла");

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", true);
            writer.WriteString("status", decided.Status);
            writer.WriteNumber("playerId", decided.PlayerId);
            writer.WriteString("nick", decided.Nick);
            writer.WriteString("ip", decided.Ip);
            writer.WriteString("place", decided.Place);
            writer.WriteString("at", LoginGuard.FormatUtc7(decided.DecidedUtcMs));
            writer.WriteEndObject();
        }

        return WebResponse.Json(Encoding.UTF8.GetString(stream.ToArray()));
    }

    private sealed record LoginDecision(string? Token, long? TgId);
}
