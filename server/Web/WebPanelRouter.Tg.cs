using System.Text;
using System.Text.Json;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Привязка Telegram со стороны панели: <c>POST /api/tg-sync</c>.
/// </summary>
/// <remarks>
/// <para>
/// Бот — единственный, кто знает «Telegram ↔ игрок». При старте он заливает свои
/// привязки сюда, и человеку, который уже когда-то вводил код в бота, ничего заново
/// привязывать не надо: после выкатки он просто играет.
/// </para>
/// <para>
/// Путь общий с сайтом (бот ходит через <c>/api/bot/…</c>, префикс срезается), поэтому
/// ключ бота проверяется ещё раз прямо здесь: без ключа маршрут не отвечает.
/// </para>
/// </remarks>
public sealed partial class WebPanelRouter
{
    /// <summary>Путь заливки привязок.</summary>
    public const string TgSyncPath = "/api/tg-sync";

    private WebResponse TgSync(WebRequestContext request)
    {
        // Затвор повторно: путь доступен и без префикса бота, а данные тут — личные.
        request.Headers.TryGetValue(BotKeyHeader, out var provided);
        if (_options.BotKey is null || !_options.BotKey.Matches(provided))
            return ApiError(403, "bad_bot_key", "ключ бота не подходит");

        if (_options.TgLinks is null)
            return ApiError(503, "tg_off", "привязки на этом сервере выключены");

        TgSyncRequest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<TgSyncRequest>(request.Body, JsonOptions);
        }
        catch (JsonException)
        {
            return ApiError(400, "bad_json", "тело запроса — не JSON");
        }

        if (parsed is null)
            return ApiError(400, "bad_json", "пустое тело запроса");

        // Имя бота нужно сайту для ссылки t.me/…?start=код.
        _options.Bot?.Set(parsed.Username);

        var pairs = new List<(int, long, string?)>();
        foreach (var link in parsed.Links ?? new List<TgLinkDto>())
        {
            if (link is null)
                continue;
            pairs.Add((link.PlayerId, link.TgId, link.Name));
        }

        var added = _options.TgLinks.SyncFromBot(pairs);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", true);
            writer.WriteNumber("added", added);
            writer.WriteNumber("total", _options.TgLinks.Count);
            writer.WriteEndObject();
        }

        Console.WriteLine(
            $"[tg] бот залил привязки: прислал {pairs.Count}, новых {added}, " +
            $"всего {_options.TgLinks.Count}");

        return WebResponse.Json(Encoding.UTF8.GetString(stream.ToArray()));
    }

    /// <summary>
    /// Отказ «сначала привяжи Telegram»: код для бота и готовая ссылка.
    /// </summary>
    private WebResponse TgRequired(SiteSession session)
    {
        var code = _options.LoginCodeFor?.Invoke(session.PlayerId, session.Nick);
        var url = _options.Bot?.DeepLink(code);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("code", "need_tg");
            writer.WriteString("message", "для игры привяжи Telegram в боте");
            writer.WriteString("tgCode", code);
            writer.WriteString("tgUrl", url);
            writer.WriteEndObject();
        }

        return WebResponse.Json(Encoding.UTF8.GetString(stream.ToArray()), 403);
    }

    private sealed record TgSyncRequest(string? Username, List<TgLinkDto>? Links);

    private sealed record TgLinkDto(int PlayerId, long TgId, string? Name);
}
