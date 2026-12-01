using System.Text.Json;

namespace StandChillow.LanServer.Web;

/// <summary>
/// Привязки «игрок ↔ Telegram»: одна на человека и одна на аккаунт.
/// </summary>
/// <remarks>
/// <para>
/// Раньше привязка жила только в базе бота: сайт и игра о ней не знали. Теперь без неё
/// не поиграть, поэтому сервер держит свою копию — файл <c>auth/tg-links.json</c> рядом
/// с паролями админов.
/// </para>
/// <para>
/// Правила жёсткие и в обе стороны: у игрока один Telegram, у Telegram один игрок.
/// Вторую привязку не выдаём, а не «переносим»: иначе сменой ника можно было бы обойти
/// бан и завести сколько угодно аккаунтов на один Telegram.
/// </para>
/// <para>
/// Запись атомарная (tmp → замена), хранилище одно на процесс: панель и игровой хост
/// видят одно и то же без перезапуска.
/// </para>
/// </remarks>
public sealed class TgLinks
{
    /// <summary>Одна привязка: кто, к какому Telegram и когда.</summary>
    public sealed record Link(int PlayerId, long TgId, string TgName, DateTime BoundUtc);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Dictionary<int, Link> _byPlayer = new();
    private readonly Dictionary<long, int> _byTg = new();

    public TgLinks(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>Сколько привязок сейчас есть.</summary>
    public int Count
    {
        get { lock (_gate) return _byPlayer.Count; }
    }

    /// <summary>Файл хранилища — для логов.</summary>
    public string FilePath => _path;

    /// <summary>Есть ли у игрока привязка. Только это и спрашивает игра на входе.</summary>
    public bool IsLinked(int playerId)
    {
        if (playerId <= 0)
            return false;
        lock (_gate)
            return _byPlayer.ContainsKey(playerId);
    }

    /// <summary>Привязка игрока или <c>null</c>.</summary>
    public Link? Of(int playerId)
    {
        lock (_gate)
            return _byPlayer.TryGetValue(playerId, out var link) ? link : null;
    }

    /// <summary>Игрок, привязанный к этому Telegram, или <c>0</c>.</summary>
    public int PlayerOf(long tgId)
    {
        lock (_gate)
            return _byTg.TryGetValue(tgId, out var id) ? id : 0;
    }

    /// <summary>
    /// Привязать Telegram к игроку. Повтор той же пары — не ошибка, а обновление имени.
    /// </summary>
    /// <param name="playerId">Серверный ID игрока (аккаунта).</param>
    /// <param name="tgId">Telegram user id.</param>
    /// <param name="tgName">Имя в Telegram — для админки и уведомлений.</param>
    /// <param name="error">Код ошибки для API: <c>bad_id</c>, <c>tg_taken</c>, <c>player_taken</c>.</param>
    public bool TryBind(int playerId, long tgId, string? tgName, out string error)
    {
        error = "";
        if (playerId <= 0 || tgId <= 0)
        {
            error = "bad_id";
            return false;
        }

        var name = (tgName ?? "").Trim();
        if (name.Length > 64)
            name = name[..64];

        lock (_gate)
        {
            if (_byPlayer.TryGetValue(playerId, out var mine))
            {
                if (mine.TgId != tgId)
                {
                    error = "player_taken";
                    return false;
                }

                if (name.Length > 0 && name != mine.TgName)
                {
                    _byPlayer[playerId] = mine with { TgName = name, BoundUtc = mine.BoundUtc };
                    if (!SaveLocked())
                    {
                        // Привязка не записалась — не делаем вид, что имя обновилось.
                        _byPlayer[playerId] = mine;
                        error = "save_failed";
                        return false;
                    }
                }

                return true;
            }

            if (_byTg.TryGetValue(tgId, out var owner))
            {
                error = "tg_taken";
                Console.WriteLine(
                    $"[tg] Telegram {tgId} уже привязан к ID {owner} — отказ для ID {playerId}");
                return false;
            }

            var link = new Link(playerId, tgId, name, DateTime.UtcNow);
            _byPlayer[playerId] = link;
            _byTg[tgId] = playerId;
            if (!SaveLocked())
            {
                // Диск не записал — привязки нет. Иначе после рестарта она бы исчезла,
                // а человек считал бы себя привязанным.
                _byPlayer.Remove(playerId);
                _byTg.Remove(tgId);
                error = "save_failed";
                return false;
            }
        }

        Console.WriteLine($"[tg] привязан: ID {playerId} ↔ Telegram {tgId} ({name})");
        return true;
    }

    /// <summary>
    /// Залить привязки из базы бота: у кого в боте привязка уже есть, тому код из лобби
    /// заново вводить не надо. Конфликты молча пропускаем — сервер главнее бота.
    /// </summary>
    /// <returns>Сколько привязок добавлено.</returns>
    public int SyncFromBot(IEnumerable<(int PlayerId, long TgId, string? TgName)> links)
    {
        var added = 0;
        var addedPairs = new List<(int PlayerId, long TgId)>();
        lock (_gate)
        {
            foreach (var (playerId, tgId, tgName) in links)
            {
                if (playerId <= 0 || tgId <= 0)
                    continue;
                if (_byPlayer.ContainsKey(playerId) || _byTg.ContainsKey(tgId))
                    continue;

                var name = (tgName ?? "").Trim();
                if (name.Length > 64)
                    name = name[..64];

                _byPlayer[playerId] = new Link(playerId, tgId, name, DateTime.UtcNow);
                _byTg[tgId] = playerId;
                addedPairs.Add((playerId, tgId));
                added++;
            }

            if (added > 0 && !SaveLocked())
            {
                // Файл не записался — откатываем всё, иначе после рестарта привязки
                // исчезнут, а игроки будут думать, что они привязаны.
                foreach (var (playerId, tgId) in addedPairs)
                {
                    _byPlayer.Remove(playerId);
                    _byTg.Remove(tgId);
                }
                added = 0;
            }
        }

        if (added > 0)
            Console.WriteLine($"[tg] из бота залито привязок: {added} (всего {Count})");

        return added;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
                return;

            var items = JsonSerializer.Deserialize<List<Link>>(File.ReadAllText(_path));
            if (items is null)
                return;

            foreach (var link in items)
            {
                if (link.PlayerId <= 0 || link.TgId <= 0)
                    continue;
                // Файл могли поправить руками: первый по времени выигрывает, дубли отбрасываем.
                if (_byPlayer.ContainsKey(link.PlayerId) || _byTg.ContainsKey(link.TgId))
                    continue;
                _byPlayer[link.PlayerId] = link;
                _byTg[link.TgId] = link.PlayerId;
            }

            Console.WriteLine($"[tg] привязок из файла: {_byPlayer.Count} ({_path})");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[tg] WARN не прочитал {_path}: {ex.Message}");
        }
    }

    private bool SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var items = _byPlayer.Values.OrderBy(l => l.BoundUtc).ToList();
            var json = JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true });
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[tg] WARN не записал {_path}: {ex.Message}");
            return false;
        }
    }
}
