using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Защита входа по IP: доверенные адреса, заявки на подтверждение и история попыток.
/// </summary>
/// <remarks>
/// <para>
/// Привязанный Telegram — это личность, но не доказательство, что за компьютер сел
/// владелец. Поэтому первый вход с незнакомого адреса уходит в теневой лобби, а в
/// Telegram приходит заявка с кнопками «да/нет». Подтверждённый адрес запоминается и
/// больше не спрашивается, пока человек сам его не забудет.
/// </para>
/// <para>
/// Время в заявках и истории хранится в UTC-миллисекундах — оно не зависит от часового
/// пояса сервера. Наружу (бот, сайт) отдаём уже готовую строку UTC+7: это время, по
/// которому владелец узнаёт попытку.
/// </para>
/// <para>
/// IPv6 сравнивается по /64: у телефона младшие 64 бита могут меняться при каждом
/// выходе в сеть, и точное сравнение заставляло бы подтверждать каждый вход заново.
/// </para>
/// </remarks>
public sealed class LoginGuard
{
    /// <summary>Сколько живёт заявка на подтверждение.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(30);

    /// <summary>Как часто бот может напомнить о неотвеченной заявке.</summary>
    public static readonly TimeSpan RemindInterval = TimeSpan.FromMinutes(30);

    private const int MaxHistory = 3000;
    private const int MaxPending = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly string _trustedPath;
    private readonly string _pendingPath;
    private readonly string _historyPath;
    private readonly Dictionary<int, List<TrustedIp>> _trusted = new();
    private readonly Dictionary<string, PendingApproval> _pending = new();
    private readonly List<LoginAttempt> _history = new();

    public LoginGuard(string directory)
    {
        Directory = directory;
        _trustedPath = Path.Combine(directory, "trusted-ips.json");
        _pendingPath = Path.Combine(directory, "pending-approvals.json");
        _historyPath = Path.Combine(directory, "login-history.json");
        LoadTrusted();
        LoadPending();
        LoadHistory();
    }

    /// <summary>Каталог <c>auth/</c>, где лежат три файла.</summary>
    public string Directory { get; }

    /// <summary>Доверенный адрес игрока.</summary>
    public sealed class TrustedIp
    {
        public string Ip { get; set; } = "";
        public long SinceUtcMs { get; set; }
    }

    /// <summary>Заявка «подтверди вход с нового IP».</summary>
    public sealed class PendingApproval
    {
        public string Token { get; set; } = "";
        public int PlayerId { get; set; }
        public string Nick { get; set; } = "";
        public string Ip { get; set; } = "";
        /// <summary><c>game</c> или <c>site</c>.</summary>
        public string Place { get; set; } = "";
        public long CreatedUtcMs { get; set; }
        public long ExpiresUtcMs { get; set; }
        /// <summary><c>pending</c>, <c>approved</c>, <c>denied</c> или <c>expired</c>.</summary>
        public string Status { get; set; } = "pending";
        public long DecidedUtcMs { get; set; }
        public long DecidedByTgId { get; set; }
        /// <summary>Когда бот последний раз показал заявку (0 — ещё не показывал).</summary>
        public long NotifiedUtcMs { get; set; }
    }

    /// <summary>Одна попытка входа — то, что видно в «Безопасности» на сайте.</summary>
    public sealed class LoginAttempt
    {
        public int PlayerId { get; set; }
        public string Nick { get; set; } = "";
        public string Ip { get; set; } = "";
        public string Place { get; set; } = "";
        /// <summary><c>ok</c>, <c>new_ip</c>, <c>denied</c>, <c>no_tg</c>, <c>banned</c>.</summary>
        public string Result { get; set; } = "";
        public long AtUtcMs { get; set; }
    }

    // ── доверенные адреса ────────────────────────────────────────────────────

    /// <summary>Доверенный ли адрес для этого игрока.</summary>
    public bool IsTrusted(int playerId, string? address)
    {
        var key = Normalize(address);
        if (playerId <= 0 || key.Length == 0)
            return false;

        lock (_gate)
            return _trusted.TryGetValue(playerId, out var list)
                   && list.Any(t => t.Ip == key);
    }

    /// <summary>Добавить адрес в доверенные. Повтор не плодит записи.</summary>
    public bool Trust(int playerId, string? address)
    {
        var key = Normalize(address);
        if (playerId <= 0 || key.Length == 0)
            return false;

        lock (_gate)
        {
            if (!_trusted.TryGetValue(playerId, out var list))
                _trusted[playerId] = list = new List<TrustedIp>();

            if (list.Any(t => t.Ip == key))
                return true;

            list.Add(new TrustedIp
            {
                Ip = key,
                SinceUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
            return SaveTrustedLocked();
        }
    }

    /// <summary>Забыть один адрес.</summary>
    public bool Forget(int playerId, string? address)
    {
        var key = Normalize(address);
        if (playerId <= 0 || key.Length == 0)
            return false;

        lock (_gate)
        {
            if (!_trusted.TryGetValue(playerId, out var list) || list.Count == 0)
                return false;

            list.RemoveAll(t => t.Ip == key);
            if (list.Count == 0)
                _trusted.Remove(playerId);
            SaveTrustedLocked();
            return true;
        }
    }

    /// <summary>Забыть все адреса игрока.</summary>
    public bool ForgetAll(int playerId)
    {
        if (playerId <= 0)
            return false;

        lock (_gate)
        {
            if (!_trusted.Remove(playerId))
                return false;
            SaveTrustedLocked();
            return true;
        }
    }

    /// <summary>Список доверенных адресов игрока (копия).</summary>
    public IReadOnlyList<TrustedIp> Trusted(int playerId)
    {
        lock (_gate)
        {
            return _trusted.TryGetValue(playerId, out var list)
                ? list.OrderByDescending(t => t.SinceUtcMs)
                      .Select(t => new TrustedIp { Ip = t.Ip, SinceUtcMs = t.SinceUtcMs })
                      .ToArray()
                : Array.Empty<TrustedIp>();
        }
    }

    // ── заявки ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Заявка на подтверждение адреса. Если такая же уже висит — возвращается она,
    /// чтобы переподключение не спамило владельца новыми сообщениями.
    /// </summary>
    public PendingApproval EnsurePending(int playerId, string nick, string? address, string place)
    {
        var key = Normalize(address);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var placeNorm = place == "site" ? "site" : "game";

        lock (_gate)
        {
            ExpireLocked(now);

            // Та же пара «игрок + адрес + место»: активная или недавно отклонённая.
            foreach (var existing in _pending.Values)
            {
                if (existing.PlayerId != playerId || existing.Ip != key
                    || existing.Place != placeNorm)
                    continue;

                if (existing.Status == "pending" && existing.ExpiresUtcMs > now)
                    return Clone(existing);

                if (existing.Status == "denied"
                    && existing.DecidedUtcMs + (long)PendingLifetime.TotalMilliseconds > now)
                    return Clone(existing);
            }

            // Не даём одному аккаунту наплодить сотни заявок с разных адресов.
            var mine = _pending.Values
                .Where(p => p.PlayerId == playerId && p.Status == "pending")
                .OrderBy(p => p.CreatedUtcMs)
                .ToList();
            while (mine.Count >= 3)
            {
                mine[0].Status = "expired";
                mine[0].DecidedUtcMs = now;
                mine.RemoveAt(0);
            }

            var approval = new PendingApproval
            {
                Token = NewToken(),
                PlayerId = playerId,
                Nick = nick,
                Ip = key.Length > 0 ? key : "неизвестен",
                Place = placeNorm,
                CreatedUtcMs = now,
                ExpiresUtcMs = now + (long)PendingLifetime.TotalMilliseconds,
                Status = "pending",
            };
            _pending[approval.Token] = approval;
            TrimPendingLocked();
            SavePendingLocked();
            return Clone(approval);
        }
    }

    /// <summary>Заявка по токену (копия) или <c>null</c>.</summary>
    public PendingApproval? Find(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        lock (_gate)
        {
            ExpireLocked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return _pending.TryGetValue(token, out var found) ? Clone(found) : null;
        }
    }

    /// <summary>
    /// Заявки, которые боту пора показать: живые и либо ещё не отправленные, либо
    /// с последнего напоминания прошло <see cref="RemindInterval"/>.
    /// </summary>
    public IReadOnlyList<PendingApproval> ForBot(int limit = 20)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var remind = (long)RemindInterval.TotalMilliseconds;

        lock (_gate)
        {
            ExpireLocked(now);
            return _pending.Values
                .Where(p => p.Status == "pending" && p.ExpiresUtcMs > now
                            && (p.NotifiedUtcMs == 0 || now - p.NotifiedUtcMs >= remind))
                .OrderBy(p => p.CreatedUtcMs)
                .Take(Math.Clamp(limit, 1, 100))
                .Select(Clone)
                .ToArray();
        }
    }

    /// <summary>Бот показал заявку — больше не шлём, пока не истечёт напоминание.</summary>
    public bool MarkSent(string token)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(token, out var found))
                return false;
            found.NotifiedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SavePendingLocked();
            return true;
        }
    }

    /// <summary>
    /// Подтвердить адрес. Кто нажал, проверяет вызывающий: <paramref name="tgId"/>
    /// только фиксируется в заявке для журнала и не сравнивается здесь.
    /// </summary>
    public PendingApproval? Approve(string token, long tgId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        PendingApproval? result;
        lock (_gate)
        {
            if (!_pending.TryGetValue(token, out var found)
                || found.Status != "pending" || found.ExpiresUtcMs <= now)
                return null;

            found.Status = "approved";
            found.DecidedUtcMs = now;
            found.DecidedByTgId = tgId;

            if (!_trusted.TryGetValue(found.PlayerId, out var list))
                _trusted[found.PlayerId] = list = new List<TrustedIp>();
            if (!list.Any(t => t.Ip == found.Ip))
            {
                list.Add(new TrustedIp { Ip = found.Ip, SinceUtcMs = now });
            }

            result = Clone(found);
            SaveTrustedLocked();
            SavePendingLocked();
        }

        Console.WriteLine(
            $"[login] IP подтверждён: '{result.Nick}' (ID {result.PlayerId}) " +
            $"{result.Ip} ({result.Place})");
        return result;
    }

    /// <summary>Отклонить заявку. Адрес не становится доверенным.</summary>
    public PendingApproval? Deny(string token, long tgId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        PendingApproval? result;
        lock (_gate)
        {
            if (!_pending.TryGetValue(token, out var found)
                || found.Status != "pending" || found.ExpiresUtcMs <= now)
                return null;

            found.Status = "denied";
            found.DecidedUtcMs = now;
            found.DecidedByTgId = tgId;
            result = Clone(found);
            SavePendingLocked();
        }

        Console.WriteLine(
            $"[login] вход отклонён: '{result.Nick}' (ID {result.PlayerId}) " +
            $"{result.Ip} ({result.Place})");
        return result;
    }

    // ── история ──────────────────────────────────────────────────────────────

    /// <summary>Записать попытку входа. Хранится последняя тысяча на игрока.</summary>
    public void Record(int playerId, string nick, string? address, string place, string result)
    {
        if (playerId <= 0)
            return;

        var key = Normalize(address);
        var attempt = new LoginAttempt
        {
            PlayerId = playerId,
            Nick = nick,
            Ip = key.Length > 0 ? key : "неизвестен",
            Place = place == "site" ? "site" : "game",
            Result = result,
            AtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        lock (_gate)
        {
            _history.Add(attempt);
            if (_history.Count > MaxHistory)
                _history.RemoveRange(0, _history.Count - MaxHistory);
            SaveHistoryLocked();
        }
    }

    /// <summary>Последние попытки игрока, новые сверху.</summary>
    public IReadOnlyList<LoginAttempt> History(int playerId, int limit = 10)
    {
        lock (_gate)
        {
            return _history
                .Where(a => a.PlayerId == playerId)
                .OrderByDescending(a => a.AtUtcMs)
                .Take(Math.Clamp(limit, 1, 100))
                .ToArray();
        }
    }

    // ── время для людей ──────────────────────────────────────────────────────

    /// <summary>UTC+7 в виде <c>02.12.2026 14:05</c> — без зависимости от пояса сервера.</summary>
    public static string FormatUtc7(long utcMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(utcMs)
            .ToOffset(TimeSpan.FromHours(7))
            .ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);

    // ── хранение ─────────────────────────────────────────────────────────────

    private static string Normalize(string? address)
    {
        var text = (address ?? "").Trim();
        if (text.Length == 0)
            return "";

        // Прокси может прислать список — берём первый адрес.
        var comma = text.IndexOf(',');
        if (comma >= 0)
            text = text[..comma].Trim();

        if (!IPAddress.TryParse(text, out var ip))
            return text;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            var prefix = new byte[16];
            Array.Copy(bytes, prefix, 8);
            return new IPAddress(prefix) + "/64";
        }

        return ip.ToString();
    }

    private static string NewToken()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static PendingApproval Clone(PendingApproval p) => new()
    {
        Token = p.Token,
        PlayerId = p.PlayerId,
        Nick = p.Nick,
        Ip = p.Ip,
        Place = p.Place,
        CreatedUtcMs = p.CreatedUtcMs,
        ExpiresUtcMs = p.ExpiresUtcMs,
        Status = p.Status,
        DecidedUtcMs = p.DecidedUtcMs,
        DecidedByTgId = p.DecidedByTgId,
        NotifiedUtcMs = p.NotifiedUtcMs,
    };

    private void ExpireLocked(long now)
    {
        var changed = false;
        foreach (var pending in _pending.Values)
        {
            if (pending.Status != "pending" || pending.ExpiresUtcMs > now)
                continue;
            pending.Status = "expired";
            pending.DecidedUtcMs = now;
            changed = true;
        }

        if (changed)
            SavePendingLocked();
    }

    private void TrimPendingLocked()
    {
        if (_pending.Count <= MaxPending)
            return;

        foreach (var old in _pending.Values
                     .OrderBy(p => p.CreatedUtcMs)
                     .Take(_pending.Count - MaxPending)
                     .ToList())
            _pending.Remove(old.Token);
    }

    private void LoadTrusted()
    {
        try
        {
            if (!File.Exists(_trustedPath))
                return;

            var dto = JsonSerializer.Deserialize<TrustedFile>(File.ReadAllText(_trustedPath), JsonOptions);
            foreach (var player in dto?.Players ?? new List<TrustedPlayer>())
            {
                if (player.PlayerId <= 0 || player.Ips is null)
                    continue;
                var list = new List<TrustedIp>();
                foreach (var item in player.Ips)
                {
                    var key = Normalize(item.Ip);
                    if (key.Length == 0 || list.Any(t => t.Ip == key))
                        continue;
                    list.Add(new TrustedIp { Ip = key, SinceUtcMs = item.SinceUtcMs });
                }
                if (list.Count > 0)
                    _trusted[player.PlayerId] = list;
            }

            Console.WriteLine($"[login] доверенных IP: {_trusted.Sum(p => p.Value.Count)} у {_trusted.Count} игроков");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[login] WARN не прочитал {_trustedPath}: {ex.Message}");
        }
    }

    private void LoadPending()
    {
        try
        {
            if (!File.Exists(_pendingPath))
                return;

            var items = JsonSerializer.Deserialize<List<PendingApproval>>(
                File.ReadAllText(_pendingPath), JsonOptions);
            foreach (var item in items ?? new List<PendingApproval>())
            {
                if (item.PlayerId <= 0 || string.IsNullOrWhiteSpace(item.Token))
                    continue;
                if (item.Status != "pending")
                    continue;
                _pending[item.Token] = item;
            }

            ExpireLocked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (_pending.Count > 0)
                Console.WriteLine($"[login] незакрытых заявок: {_pending.Count}");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[login] WARN не прочитал {_pendingPath}: {ex.Message}");
        }
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(_historyPath))
                return;

            var items = JsonSerializer.Deserialize<List<LoginAttempt>>(
                File.ReadAllText(_historyPath), JsonOptions);
            if (items is not null)
                _history.AddRange(items.TakeLast(MaxHistory));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[login] WARN не прочитал {_historyPath}: {ex.Message}");
        }
    }

    private bool SaveTrustedLocked()
    {
        var dto = new TrustedFile
        {
            Version = 1,
            Players = _trusted
                .Where(p => p.Value.Count > 0)
                .OrderBy(p => p.Key)
                .Select(p => new TrustedPlayer
                {
                    PlayerId = p.Key,
                    Ips = p.Value.OrderBy(t => t.SinceUtcMs).ToList(),
                })
                .ToList(),
        };
        return WriteAtomic(_trustedPath, dto);
    }

    private bool SavePendingLocked()
    {
        var items = _pending.Values
            .OrderByDescending(p => p.CreatedUtcMs)
            .Take(MaxPending)
            .ToList();
        return WriteAtomic(_pendingPath, items);
    }

    private bool SaveHistoryLocked()
    {
        return WriteAtomic(_historyPath, _history);
    }

    private static bool WriteAtomic<T>(string path, T value)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(value, JsonOptions);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[login] WARN не записал {path}: {ex.Message}");
            return false;
        }
    }

    private sealed class TrustedFile
    {
        public int Version { get; set; }
        public List<TrustedPlayer> Players { get; set; } = new();
    }

    private sealed class TrustedPlayer
    {
        public int PlayerId { get; set; }
        public List<TrustedIp> Ips { get; set; } = new();
    }
}
