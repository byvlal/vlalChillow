using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using StandChillow.LanServer.Config;

namespace StandChillow.LanServer.Bans;

/// <summary>
/// Одна личность в <c>banlist.json</c>: ник(и), IP(и), устройства, время бана и причина.
/// </summary>
/// <remarks>
/// <para>
/// Записей ровно столько, сколько людей забанили: алиасы, адреса и устройства одного
/// нарушителя дописываются в <b>его</b> запись, а не размножаются на новых. Поэтому 200
/// банов читаются как 200 личностей, без «склеивания» и без путаницы.
/// </para>
/// <para>
/// Время хранится в unix-миллисекундах (UTC) — это единственный формат, который не
/// поедет, если на сервере сменят часовой пояс или переведут часы на летнее время.
/// Смещение и локальная строка пишутся рядом только для чтения глазами.
/// </para>
/// </remarks>
public sealed class BanRecord
{
    /// <summary>Ник, которого забанил админ (нормализованный).</summary>
    public string Nick { get; set; } = "";

    /// <summary>
    /// Номер бана (<c>B-XXXXXXXX</c>). Стабилен на всю жизнь записи: по нему журнал
    /// связывает действие с откатом, а игрок видит его в сообщении.
    /// </summary>
    public string BanId { get; set; } = "";

    /// <summary>
    /// Другие ники этой же личности. Учатся только по жёсткому совпадению — userId
    /// или IP; вход под забаненным ником с новым адресом и новым userId ничего не учит.
    /// </summary>
    public List<string> Aliases { get; set; } = new();

    /// <summary>Все IP этой личности: LAN, Hamachi, VPN, публичный — без разницы.</summary>
    public List<string> Ips { get; set; } = new();

    /// <summary>
    /// Стабильные ключи установок (<c>LB&lt;md5&gt;</c>) из 2.07-handshake. В отличие от ника
    /// и IP, не меняются при смене ника и включении VPN — это главный якорь бана.
    /// </summary>
    public List<string> Devices { get; set; } = new();

    /// <summary>
    /// Публичные id аккаунтов (<see cref="AccountStore.FirstId"/> и выше), под которыми
    /// личность попала в бан. Это настоящий ключ: аккаунт постоянен, а поиск по нему
    /// включается только вместе с устройством, которому он принадлежит.
    /// </summary>
    public List<int> MatchIds { get; set; } = new();

    /// <summary>
    /// Telegram ID, привязанные к личности. Забаненный Telegram не может привязаться
    /// к новому аккаунту: смена ника не спасает.
    /// </summary>
    public List<long> TgIds { get; set; } = new();

    public string Reason { get; set; } = "";
    public string BannedBy { get; set; } = "Server";

    /// <summary>Когда выдан бан (unix ms, UTC) — источник истины для срока.</summary>
    public long CreatedUtcMs { get; set; }

    /// <summary>Когда бан кончается (unix ms, UTC).</summary>
    public long ExpiresUtcMs { get; set; }

    /// <summary>Срок, который выдал админ (для «забанен на 30м»).</summary>
    public int DurationSeconds { get; set; }

    /// <summary>Смещение часового пояса сервера в момент бана (минуты от UTC).</summary>
    public int UtcOffsetMinutes { get; set; }

    /// <summary>Локальное время выдачи бана строкой — только для чтения глазами.</summary>
    public string CreatedLocalIso { get; set; } = "";

    [JsonIgnore]
    public DateTime CreatedUtc => DateTimeOffset.FromUnixTimeMilliseconds(CreatedUtcMs).UtcDateTime;

    [JsonIgnore]
    public DateTime ExpiresUtc => DateTimeOffset.FromUnixTimeMilliseconds(ExpiresUtcMs).UtcDateTime;

    [JsonIgnore]
    public TimeSpan Duration => TimeSpan.FromSeconds(Math.Max(0, DurationSeconds));

    /// <summary>UTC → unix ms без неявных локальных сдвигов.</summary>
    public static long ToUnixMs(DateTime utc)
    {
        var asUtc = utc.Kind == DateTimeKind.Utc
            ? utc
            : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return new DateTimeOffset(asUtc).ToUnixTimeMilliseconds();
    }

    /// <summary>Смещение текущего пояса сервера в минутах (для записи в banlist).</summary>
    public static int CurrentUtcOffsetMinutes() =>
        (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalMinutes;

    /// <summary>Локальная строка с смещением, например <c>2026-11-13T15:12:33+03:00</c>.</summary>
    public static string LocalIsoNow() =>
        DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public bool IsActive(DateTime nowUtc) => ExpiresUtcMs > ToUnixMs(nowUtc);

    public TimeSpan Remaining(DateTime nowUtc)
    {
        var left = ExpiresUtcMs - ToUnixMs(nowUtc);
        return left <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(left);
    }

    /// <summary>
    /// Совпадает ли адрес с одним из записанных. Сравнение только по канону:
    /// <c>::ffff:192.168.1.5</c> и <c>192.168.1.5</c> — один и тот же адрес.
    /// </summary>
    public bool HasIp(string? ip)
    {
        var normalized = NormalizeIp(ip);
        return normalized.Length > 0
               && Ips.Any(i => string.Equals(
                   NormalizeIp(i), normalized, StringComparison.Ordinal));
    }

    /// <summary>
    /// Канонический вид адреса: без пробелов и zone id, IPv4-mapped IPv6 → IPv4.
    /// Неразборчивая строка возвращается в нижнем регистре — лучше сравнить как есть,
    /// чем потерять ключ.
    /// </summary>
    public static string NormalizeIp(string? ip)
    {
        var value = (ip ?? string.Empty).Trim();
        if (value.Length == 0)
            return string.Empty;

        var zone = value.IndexOf('%');
        if (zone >= 0)
            value = value[..zone].Trim();
        if (value.Length == 0)
            return string.Empty;

        if (!IPAddress.TryParse(value, out var parsed))
            return value.ToLowerInvariant();

        if (parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();

        return parsed.ToString();
    }

    /// <summary>Выдать номер бана, если его ещё нет (старые записи после миграции).</summary>
    public string EnsureBanId()
    {
        if (string.IsNullOrWhiteSpace(BanId))
            BanId = NewBanId();
        return BanId;
    }

    /// <summary>Новый номер бана: <c>B-</c> и 4 случайных байта.</summary>
    public static string NewBanId() =>
        "B-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4));

    /// <summary>Есть ли это устройство в записи. Регистр hex-части не важен.</summary>
    public bool HasDevice(string? device)
    {
        var normalized = NormalizeDevice(device);
        return normalized.Length > 0
               && Devices is not null
               && Devices.Any(d => string.Equals(
                   NormalizeDevice(d), normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Привести ключ устройства к виду <c>LB&lt;32 hex&gt;</c>. Принимает и полный
    /// <c>CLB…_…</c> из лога (лишний хвост отбрасывается вызывающим), и готовый
    /// <c>LB…</c>. Всё, что не похоже на 2.07-токен, — пустая строка: legacy userId
    /// устройством не считается.
    /// </summary>
    public static string NormalizeDevice(string? device)
    {
        var value = (device ?? string.Empty).Trim();
        if (value.Length == 35 && (value[0] == 'C' || value[0] == 'c'))
            value = value[1..];

        if (value.Length != 34
            || (value[0] != 'L' && value[0] != 'l')
            || (value[1] != 'B' && value[1] != 'b'))
            return "";

        for (var i = 2; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
                return "";
        }

        return value.ToUpperInvariant();
    }

    public bool HasNick(string? nick)
    {
        var normalized = ServerConfig.NormalizeNick(nick);
        if (normalized.Length == 0)
            return false;

        return string.Equals(Nick, normalized, StringComparison.OrdinalIgnoreCase)
               || Aliases.Any(a => string.Equals(a, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public bool HasMatchId(int id) => id != 0 && MatchIds.Contains(id);

    /// <summary>Есть ли этот Telegram среди ключей записи.</summary>
    public bool HasTgId(long tgId) => tgId > 0 && TgIds is not null && TgIds.Contains(tgId);

    /// <summary>Есть ли этот id аккаунта среди ключей записи.</summary>
    public bool HasPublicId(int id) => HasMatchId(id);

    /// <summary>Ник для логов/чата; если бана по нику не было — первый IP.</summary>
    [JsonIgnore]
    public string DisplayNick =>
        string.IsNullOrWhiteSpace(Nick) ? Ips.FirstOrDefault() ?? "?" : Nick;
}
