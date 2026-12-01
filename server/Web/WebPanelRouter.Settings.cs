using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using StandChillow.LanServer.Bans;
using StandChillow.LanServer.Net;
using StandChillow.LanServer.Stats;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Настройки сайта, безопасность, экспорт данных и диагностика.
/// </summary>
/// <remarks>
/// <para>
/// Читать настройки и историю входов можно с любого IP: иначе человек с нового адреса
/// не увидит, что случилось, и не поймёт, что нажимать в Telegram. Менять — только с
/// привязанным Telegram и с подтверждённого адреса. Незнакомый адрес не блокирует вход
/// и чтение, но любое изменение превращается в заявку «да/нет» в боте.
/// </para>
/// <para>
/// Это та же защита, что у игры: <see cref="LoginGuard"/> общий, поэтому подтверждение
/// в Telegram открывает и игру, и настройки. Отдельного «доверенного для сайта» списка
/// нет — один адрес, один уровень доверия.
/// </para>
/// </remarks>
public sealed partial class WebPanelRouter
{
    public const string SettingsPath = "/api/settings";
    public const string SecurityPath = "/api/security";
    public const string ForgetTrustedPath = "/api/security/trusted/forget";
    public const string LogoutOthersPath = "/api/security/logout-others";
    public const string ExportPath = "/api/export";
    public const string DiagnosticsPath = "/api/diagnostics";

    private WebResponse GetSiteSettings(WebRequestContext request)
    {
        if (SessionOf(request) is not { } session)
            return ApiError(401, "no_auth", "нужно ввести код из лобби");

        if (BannedRefusal(session) is { } banned)
            return banned;

        if (_options.SiteSettings is not { } store)
            return ApiError(503, "settings_off", "настройки на этом сервере не подключены");

        var settings = store.Get(session.PlayerId);
        return WebResponse.Json(BuildSettingsJson(session.PlayerId, settings));
    }

    private WebResponse SaveSiteSettings(WebRequestContext request)
    {
        if (SessionOf(request) is not { } session)
            return ApiError(401, "no_auth", "нужно ввести код из лобби");

        if (BannedRefusal(session) is { } banned)
            return banned;

        if (!OriginAllowed(request))
            return ApiError(403, "bad_origin", "запрос пришёл с чужого адреса");

        if (_options.SiteSettings is not { } store)
            return ApiError(503, "settings_off", "настройки на этом сервере не подключены");

        SaveSettingsRequest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<SaveSettingsRequest>(request.Body, JsonOptions);
        }
        catch (JsonException)
        {
            return ApiError(400, "bad_json", "тело запроса — не JSON");
        }

        if (parsed is null)
            return ApiError(400, "bad_json", "пустое тело запроса");

        var patch = new SiteSettingsStore.SettingsPatch(
            parsed.Privacy?.HideOnline,
            parsed.Privacy?.HideStats,
            parsed.Privacy?.HideAvatar,
            parsed.Notifications?.RoomStart,
            parsed.Notifications?.RoomFull,
            parsed.Notifications?.Reports);

        if (patch.IsEmpty)
            return ApiError(400, "empty", "в запросе нет ни одной настройки");

        if (SettingsChangeRefusal(session, request) is { } refused)
            return refused;

        if (!store.TryApply(session.PlayerId, patch, out var saved, out var error))
        {
            return error switch
            {
                "read_only" => ApiError(503, "read_only",
                    "настройки на сервере новее этой версии — сохранение временно закрыто"),
                "too_many" => ApiError(503, "too_many_players",
                    "на сервере слишком много сохранённых настроек"),
                "save_failed" => ApiError(503, "save_failed",
                    "не удалось сохранить настройки на сервере — попробуй ещё раз"),
                _ => ApiError(400, "bad_settings", "настройки не приняты"),
            };
        }

        return WebResponse.Json(BuildSettingsJson(session.PlayerId, saved));
    }

    private WebResponse GetSecurity(WebRequestContext request)
    {
        if (SessionOf(request) is not { } session)
            return ApiError(401, "no_auth", "нужно ввести код из лобби");

        if (BannedRefusal(session) is { } banned)
            return banned;

        var ip = request.RemoteAddress?.ToString() ?? "";
        var guard = _options.LoginGuard;
        var tg = _options.TgLinks?.Of(session.PlayerId);
        var trusted = guard?.Trusted(session.PlayerId) ?? Array.Empty<LoginGuard.TrustedIp>();
        var history = guard?.History(session.PlayerId, 30) ?? Array.Empty<LoginGuard.LoginAttempt>();

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", true);
            writer.WriteString("currentIp", ip);
            writer.WriteBoolean("currentTrusted",
                guard is null || guard.IsTrusted(session.PlayerId, ip));

            writer.WriteStartObject("tg");
            writer.WriteBoolean("linked", tg is not null);
            writer.WriteString("name", tg?.TgName);
            writer.WriteEndObject();

            writer.WriteNumber("sessions",
                _options.Sessions?.CountForPlayer(session.PlayerId) ?? 0);

            writer.WriteStartArray("trusted");
            foreach (var item in trusted.OrderByDescending(t => t.SinceUtcMs))
            {
                writer.WriteStartObject();
                writer.WriteString("ip", item.Ip);
                writer.WriteNumber("sinceUtcMs", item.SinceUtcMs);
                writer.WriteString("since", LoginGuard.FormatUtc7(item.SinceUtcMs));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("history");
            foreach (var item in history)
            {
                writer.WriteStartObject();
                writer.WriteString("ip", item.Ip);
                writer.WriteString("place", item.Place);
                writer.WriteString("result", item.Result);
                writer.WriteNumber("atUtcMs", item.AtUtcMs);
                writer.WriteString("at", LoginGuard.FormatUtc7(item.AtUtcMs));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return WebResponse.Json(Encoding.UTF8.GetString(stream.ToArray()));
    }

    private WebResponse ForgetTrustedIp(WebRequestContext request)
    {
        if (SessionOf(request) is not { } session)
            return ApiError(401, "no_auth", "нужно ввести код из лобби");

        if (BannedRefusal(session) is { } banned)
            return banned;

        if (!OriginAllowed(request))
            return ApiError(403, "bad_origin", "запрос пришёл с чужого адреса");

        if (_options.LoginGuard is not { } guard)
            return ApiError(503, "login_guard_off", "подтверждение IP на сервере выключено");

        ForgetIpRequest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<ForgetIpRequest>(request.Body, JsonOptions);
        }
        catch (JsonException)
        {
            return ApiError(400, "bad_json", "тело запроса — не JSON");
        }

        var ip = (parsed?.Ip ?? "").Trim();
        if (ip.Length == 0 || ip.Length > 64)
            return ApiError(400, "bad_ip", "не передан адрес");

        if (SettingsChangeRefusal(session, request) is { } refused)
            return refused;

        if (!guard.Forget(session.PlayerId, ip))
            return ApiError(404, "not_found", "такого доверенного адреса нет");

        Console.WriteLine(
            $"[login] '{session.Nick}' (ID {session.PlayerId}) забыл IP {ip}");
        return WebResponse.Json("{\"ok\":true}");
    }

    private WebResponse LogoutOtherSessions(WebRequestContext request)
    {
        if (SessionOf(request) is not { } session)
            return ApiError(401, "no_auth", "нужно ввести код из лобби");

        if (BannedRefusal(session) is { } banned)
            return banned;

        if (!OriginAllowed(request))
            return ApiError(403, "bad_origin", "запрос пришёл с чужого адреса");

        if (SettingsChangeRefusal(session, request) is { } refused)
            return refused;

        var token = SiteCookie.ReadToken(request.Headers);
        var dropped = _options.Sessions?.DropOthers(token) ?? 0;

        Console.WriteLine(
            $"[web] '{session.Nick}' (ID {session.PlayerId}) завершил другие сессии: {dropped}");
        return WebResponse.Json(
            "{\"ok\":true,\"dropped\":" +
            dropped.ToString(CultureInfo.InvariantCulture) + "}");
    }

    /// <summary>Всё, что сервер знает об игроке, одним JSON — для скачивания.</summary>
    private WebResponse ExportPlayerData(WebRequestContext request)
    {
        if (SessionOf(request) is not { } session)
            return ApiError(401, "no_auth", "нужно ввести код из лобби");

        if (BannedRefusal(session) is { } banned)
            return banned;

        _ = request;
        var id = session.PlayerId;
        var settings = _options.SiteSettings?.Get(id) ?? new SiteSettingsStore.PlayerSettings();
        var tg = _options.TgLinks?.Of(id);
        var guard = _options.LoginGuard;
        var trusted = guard?.Trusted(id) ?? Array.Empty<LoginGuard.TrustedIp>();
        var history = guard?.History(id, 100) ?? Array.Empty<LoginGuard.LoginAttempt>();
        var stats = _options.Stats?.Get(id);
        var matches = _options.Matches?.ForPlayer(id, 50)
                      ?? (IReadOnlyList<MatchHistoryRecord>)Array.Empty<MatchHistoryRecord>();
        var reports = _options.Reports?.ListByReporter(id, 1, 50);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("site", "vlalchillow");
            writer.WriteString("generated", DateTime.UtcNow.ToString("O"));

            writer.WriteStartObject("player");
            writer.WriteNumber("id", id);
            writer.WriteString("nick", session.Nick);
            writer.WriteString("displayId",
                _options.CustomIdGet?.Invoke(id) ?? id.ToString(CultureInfo.InvariantCulture));
            writer.WriteBoolean("admin", _options.IsAdminById?.Invoke(id) ?? false);
            writer.WriteString("sessionSince", session.IssuedUtc.ToString("O"));
            writer.WriteBoolean("telegramLinked", tg is not null);
            writer.WriteString("telegramName", tg?.TgName);
            writer.WriteEndObject();

            writer.WritePropertyName("settings");
            WriteSettingsObject(writer, settings);

            writer.WriteStartObject("stats");
            writer.WriteNumber("kills", stats?.Kills ?? 0);
            writer.WriteNumber("deaths", stats?.Deaths ?? 0);
            writer.WriteNumber("kd", stats is null ? 0 : PlayerStatsStore.Kd(stats));
            writer.WriteNumber("seconds", stats?.Seconds ?? 0);
            writer.WriteNumber("matches", stats?.Matches ?? 0);
            writer.WriteEndObject();

            writer.WriteStartArray("matches");
            foreach (var match in matches)
                WriteMatchSummary(writer, match, id);
            writer.WriteEndArray();

            writer.WriteStartArray("trustedIps");
            foreach (var item in trusted)
            {
                writer.WriteStartObject();
                writer.WriteString("ip", item.Ip);
                writer.WriteString("since", LoginGuard.FormatUtc7(item.SinceUtcMs));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("loginHistory");
            foreach (var item in history)
            {
                writer.WriteStartObject();
                writer.WriteString("ip", item.Ip);
                writer.WriteString("place", item.Place);
                writer.WriteString("result", item.Result);
                writer.WriteString("at", LoginGuard.FormatUtc7(item.AtUtcMs));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            if (reports is not null)
            {
                writer.WriteStartArray("reports");
                foreach (var report in reports.Items)
                    WriteReport(writer, report);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        var body = Encoding.UTF8.GetString(stream.ToArray());
        var headers = new List<(string, string)>
        {
            ("Content-Disposition",
                $"attachment; filename=\"vlalchillow-{id}.json\""),
        };
        return new WebResponse(
            200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(body), 0, headers);
    }

    /// <summary>Публичная диагностика: версия, аптайм и размеры хранилищ. Без секретов.</summary>
    private WebResponse ServerDiagnostics(WebRequestContext request)
    {
        _ = request;
        var version = typeof(WebPanelRouter).Assembly.GetName().Version?.ToString(3) ?? "dev";
        var uptime = 0L;
        try
        {
            uptime = (long)Math.Max(0,
                (DateTime.UtcNow - Process.GetCurrentProcess().StartTime.ToUniversalTime())
                .TotalSeconds);
        }
        catch (Exception)
        {
            // Песочница может запрещать сведения о процессе — не повод падать.
        }

        var rooms = _rooms.Snapshot();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", true);
            writer.WriteString("version", version);
            writer.WriteString("serverUtc", DateTime.UtcNow.ToString("O"));
            writer.WriteNumber("uptimeSec", uptime);
            writer.WriteNumber("onlineLobby", _options.OnlinePlayers?.Invoke().Count ?? 0);
            writer.WriteNumber("rooms", rooms.Count);
            writer.WriteNumber("roomsMax", _rooms.MaxRooms);
            writer.WriteNumber("artFiles", _options.Art?.Count ?? 0);
            writer.WriteNumber("settingsPlayers", _options.SiteSettings?.Count ?? 0);
            writer.WriteNumber("statusBuilds", _status.BuildCount);
            writer.WriteBoolean("settingsWritable",
                _options.SiteSettings is { IsReadOnly: false });
            writer.WriteEndObject();
        }

        return WebResponse.Json(Encoding.UTF8.GetString(stream.ToArray()));
    }

    // ── общее ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Можно ли менять состояние с этого адреса. <c>null</c> — можно.
    /// </summary>
    /// <remarks>
    /// Проверка стоит до записи на диск: без неё новый IP мог бы поменять настройки
    /// до того, как владелец нажал «да» в Telegram. Чтение и вход она не трогает.
    /// </remarks>
    private WebResponse? SettingsChangeRefusal(
        SiteSession session, WebRequestContext request)
    {
        var noTg = _options.TestNoTelegramBinding?.Invoke() ?? false;
        if (!TgLinkPolicy.IsRequired(noTg))
            return null;

        var tg = _options.TgLinks?.Of(session.PlayerId);
        if (tg is null)
        {
            return ApiError(403, "tg_required",
                "изменять настройки можно только с привязанным Telegram — " +
                "нажми «привязать в боте» и повтори");
        }

        var guard = _options.LoginGuard;
        if (guard is null)
            return null;

        var ip = request.RemoteAddress?.ToString();
        if (guard.IsTrusted(session.PlayerId, ip))
            return null;

        var pending = guard.EnsurePending(session.PlayerId, session.Nick, ip, "site");
        if (pending.Status == "denied")
        {
            return ApiError(403, "ip_denied",
                "вход с этого IP отклонён в Telegram — изменения не сохранены");
        }

        Console.WriteLine(
            $"[login] '{session.Nick}' (ID {session.PlayerId}) меняет настройки " +
            $"с нового IP {pending.Ip} — заявка {pending.Token[..8]}…");

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("code", "new_ip");
            writer.WriteString("message",
                "новый IP — подтверди вход кнопкой «Да» в Telegram, потом повтори");
            writer.WriteString("ip", pending.Ip);
            writer.WriteString("place", pending.Place);
            writer.WriteString("created", LoginGuard.FormatUtc7(pending.CreatedUtcMs));
            writer.WriteString("expires", LoginGuard.FormatUtc7(pending.ExpiresUtcMs));
            writer.WriteEndObject();
        }

        return WebResponse.Json(Encoding.UTF8.GetString(stream.ToArray()), 403);
    }

    private string BuildSettingsJson(int playerId, SiteSettingsStore.PlayerSettings settings)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonText.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", true);
            writer.WriteNumber("player", playerId);
            writer.WritePropertyName("settings");
            WriteSettingsObject(writer, settings);
            if (settings.UpdatedUtcMs > 0)
            {
                writer.WriteString("updated", LoginGuard.FormatUtc7(settings.UpdatedUtcMs));
                writer.WriteNumber("updatedUtcMs", settings.UpdatedUtcMs);
            }
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteSettingsObject(
        Utf8JsonWriter writer, SiteSettingsStore.PlayerSettings settings)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("privacy");
        writer.WriteBoolean("hideOnline", settings.HideOnline);
        writer.WriteBoolean("hideStats", settings.HideStats);
        writer.WriteBoolean("hideAvatar", settings.HideAvatar);
        writer.WriteEndObject();
        writer.WriteStartObject("notifications");
        writer.WriteBoolean("roomStart", settings.NotifyRoomStart);
        writer.WriteBoolean("roomFull", settings.NotifyRoomFull);
        writer.WriteBoolean("reports", settings.NotifyReports);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>Тело <c>POST /api/settings</c>.</summary>
    private sealed record SaveSettingsRequest(PrivacyPatch? Privacy, NotifyPatch? Notifications);

    private sealed record PrivacyPatch(bool? HideOnline, bool? HideStats, bool? HideAvatar);

    private sealed record NotifyPatch(bool? RoomStart, bool? RoomFull, bool? Reports);

    private sealed record ForgetIpRequest(string? Ip);
}
