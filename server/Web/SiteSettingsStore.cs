using System.Text.Json;
using System.Text.Json.Serialization;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Настройки сайта на сервере: приватность, уведомления и всё, что должно пережить
/// смену телефона и переустановку браузера.
/// </summary>
/// <remarks>
/// <para>
/// Файл лежит в <c>auth/site-settings.json</c> рядом с привязками и сессиями, поэтому
/// бэкап <c>auth/</c> забирает и настройки. Запись атомарная: сначала <c>.tmp</c>, потом
/// замена основного файла. Перед заменой предыдущая версия остаётся в <c>.bak</c>.
/// </para>
/// <para>
/// Если файл не читается, настройки не выдумываются заново молча: повреждённый файл
/// сохраняется как <c>.broken-*</c>, а сервер пишет об этом в журнал. Потеря настроек
/// неприятна, но не должна останавливать игру.
/// </para>
/// <para>
/// Версия новее поддерживаемой означает «читаю, но не перезаписываю»: старый сервер
/// не имеет права затереть поля, которых ещё не знает.
/// </para>
/// </remarks>
public sealed class SiteSettingsStore
{
    public const int CurrentVersion = 1;
    public const int MaxPlayers = 100_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Dictionary<int, PlayerSettings> _players = new();
    private bool _readOnly;

    public SiteSettingsStore(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>Настройки одного игрока. Значения по умолчанию — приватность открыта.</summary>
    public sealed class PlayerSettings
    {
        /// <summary>Не показывать в списке «кто сейчас онлайн».</summary>
        public bool HideOnline { get; set; }

        /// <summary>Скрыть статистику и последние катки в публичном профиле.</summary>
        public bool HideStats { get; set; }

        /// <summary>Не отдавать аватар другим (себе он остаётся виден).</summary>
        public bool HideAvatar { get; set; }

        /// <summary>Уведомление в браузере: твоя комната начала катку.</summary>
        public bool NotifyRoomStart { get; set; } = true;

        /// <summary>Уведомление в браузере: твоя комната заполнилась.</summary>
        public bool NotifyRoomFull { get; set; } = true;

        /// <summary>Уведомление в браузере: админ разобрал жалобу.</summary>
        public bool NotifyReports { get; set; } = true;

        /// <summary>Когда настройки последний раз менялись (unix ms).</summary>
        public long UpdatedUtcMs { get; set; }

        public PlayerSettings Clone() => (PlayerSettings)MemberwiseClone();
    }

    /// <summary>Частичное изменение: <c>null</c> — поле не трогаем.</summary>
    public sealed record SettingsPatch(
        bool? HideOnline = null,
        bool? HideStats = null,
        bool? HideAvatar = null,
        bool? NotifyRoomStart = null,
        bool? NotifyRoomFull = null,
        bool? NotifyReports = null)
    {
        public bool IsEmpty =>
            HideOnline is null && HideStats is null && HideAvatar is null
            && NotifyRoomStart is null && NotifyRoomFull is null && NotifyReports is null;
    }

    /// <summary>Сколько игроков уже сохранили настройки.</summary>
    public int Count
    {
        get { lock (_gate) return _players.Count; }
    }

    /// <summary>Файл, который читает и пишет хранилище.</summary>
    public string Path => _path;

    /// <summary>Версия файла оказалась новее — только чтение.</summary>
    public bool IsReadOnly
    {
        get { lock (_gate) return _readOnly; }
    }

    /// <summary>Настройки игрока или значения по умолчанию.</summary>
    public PlayerSettings Get(int playerId)
    {
        if (playerId <= 0)
            return new PlayerSettings();

        lock (_gate)
            return _players.TryGetValue(playerId, out var found)
                ? found.Clone()
                : new PlayerSettings();
    }

    /// <summary>
    /// Применить частичное изменение. Возвращает сохранённые настройки или ошибку.
    /// Ошибки: <c>bad_player</c>, <c>read_only</c>, <c>too_many</c>, <c>save_failed</c>.
    /// </summary>
    public bool TryApply(
        int playerId,
        SettingsPatch patch,
        out PlayerSettings saved,
        out string error)
    {
        saved = new PlayerSettings();
        error = "";

        if (playerId <= 0)
        {
            error = "bad_player";
            return false;
        }

        if (patch.IsEmpty)
        {
            error = "empty";
            return false;
        }

        lock (_gate)
        {
            if (_readOnly)
            {
                error = "read_only";
                return false;
            }

            var existed = _players.TryGetValue(playerId, out var current);
            if (!existed && _players.Count >= MaxPlayers)
            {
                error = "too_many";
                return false;
            }

            var next = (current ?? new PlayerSettings()).Clone();
            if (patch.HideOnline is { } hideOnline)
                next.HideOnline = hideOnline;
            if (patch.HideStats is { } hideStats)
                next.HideStats = hideStats;
            if (patch.HideAvatar is { } hideAvatar)
                next.HideAvatar = hideAvatar;
            if (patch.NotifyRoomStart is { } notifyRoomStart)
                next.NotifyRoomStart = notifyRoomStart;
            if (patch.NotifyRoomFull is { } notifyRoomFull)
                next.NotifyRoomFull = notifyRoomFull;
            if (patch.NotifyReports is { } notifyReports)
                next.NotifyReports = notifyReports;
            next.UpdatedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            _players[playerId] = next;
            if (!SaveLocked())
            {
                if (existed)
                    _players[playerId] = current!;
                else
                    _players.Remove(playerId);
                error = "save_failed";
                return false;
            }

            saved = next.Clone();
            return true;
        }
    }

    private void Load()
    {
        if (!File.Exists(_path))
            return;

        var candidates = new List<string> { _path, _path + ".tmp", _path + ".bak" };
        var errors = new List<string>();

        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (!File.Exists(candidate))
                    continue;

                var json = File.ReadAllText(candidate);
                if (string.IsNullOrWhiteSpace(json))
                    throw new InvalidDataException("файл пустой");

                var dto = JsonSerializer.Deserialize<FileDto>(json, JsonOptions);
                if (dto?.Players is null)
                    throw new InvalidDataException("нет списка players");

                ResetLocked();
                _readOnly = dto.Version > CurrentVersion;
                foreach (var pair in dto.Players)
                {
                    if (!int.TryParse(pair.Key, out var id) || id <= 0 || pair.Value is null)
                        continue;
                    if (_players.Count >= MaxPlayers)
                        break;
                    pair.Value.UpdatedUtcMs = pair.Value.UpdatedUtcMs > 0
                        ? pair.Value.UpdatedUtcMs
                        : 0;
                    _players[id] = pair.Value;
                }

                if (candidate != _path)
                {
                    Console.WriteLine(
                        $"[settings] основной файл повреждён — восстановлен из " +
                        $"{System.IO.Path.GetFileName(candidate)} ({_players.Count} игроков)");
                    SaveLocked();
                }

                if (_readOnly)
                {
                    Console.WriteLine(
                        $"[settings] {_path}: версия {dto.Version} новее поддерживаемой " +
                        $"{CurrentVersion} — читаю, но сохранять не буду");
                }

                return;
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException
                          or JsonException or InvalidDataException)
            {
                errors.Add($"{System.IO.Path.GetFileName(candidate)}: {ex.Message}");
            }
        }

        // Настройки — не личность и не баны: останавливать сервер из-за них нельзя.
        // Но и молча стирать нельзя — сохраняем повреждённый файл рядом.
        var message =
            $"[settings] не смог прочитать {_path}: {string.Join("; ", errors)}. " +
            "Начинаю с пустых настроек, повреждённый файл сохранён рядом.";
        Console.WriteLine(message);
        try
        {
            if (File.Exists(_path))
            {
                var broken = _path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(_path, broken, overwrite: false);
                Console.WriteLine($"[settings] повреждённый файл: {broken}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[settings] WARN не сохранил повреждённый файл: {ex.Message}");
        }

        ResetLocked();
    }

    private void ResetLocked()
    {
        _players.Clear();
        _readOnly = false;
    }

    private bool SaveLocked()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);

            var dto = new FileDto
            {
                Version = CurrentVersion,
                Players = _players
                    .OrderBy(pair => pair.Key)
                    .ToDictionary(
                        pair => pair.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        pair => pair.Value),
            };

            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto, JsonOptions));

            if (File.Exists(_path))
            {
                try { File.Copy(_path, _path + ".bak", overwrite: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"[settings] WARN не сделал .bak: {ex.Message}");
                }
            }

            File.Move(tmp, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[settings] WARN не записал {_path}: {ex.Message}");
            return false;
        }
    }

    private sealed class FileDto
    {
        public int Version { get; set; }
        public Dictionary<string, PlayerSettings> Players { get; set; } = new();
    }
}
