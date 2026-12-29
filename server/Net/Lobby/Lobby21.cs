using System.Text;

namespace StandChillow.LanServer.Net.Lobby;

/// <summary>
/// Всё, что отличается у клиента 2.1 (Alpha 3) от встроенного 2.07.
/// Каждое значение снято с живого клиента (op6 character_loadout, op7 selected_game_mode),
/// а не придумано: 2.07-путь этими методами не пользуется вообще.
/// </summary>
public static class Lobby21
{
    /// <summary>Ник серверного слота в лобби для 2.1-клиента.</summary>
    public const string ServerDisplayName = "byvlal";

    /// <summary>Лимит, который клиент 2.1 показывает в лобби (серверный лимит не трогаем).</summary>
    public const byte SnapshotMaxMembers = 5;

    /// <summary>Аватар серверного слота — байты из живого JoinLobbyRequest (embedded resource).</summary>
    public static byte[]? ServerAvatar { get; } = LoadAvatar();

    private static byte[]? LoadAvatar()
    {
        try
        {
            var asm = typeof(Lobby21).Assembly;
            using var stream = asm.GetManifestResourceStream("server_avatar.jpg");
            if (stream is null) return null;
            var buffer = new byte[stream.Length];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Агенты Т: dkqi=1, dkqk=44 (сняты с op6 живого клиента).</summary>
    private static readonly string[] AgentsT =
    {
        "AgentTGeneric", "inventory/10005", "inventory/10006", "inventory/10008",
        "inventory/10002", "inventory/10010", "inventory/10012", "inventory/10013",
    };

    /// <summary>Агенты КТ: dkqi=2, dkqk=43.</summary>
    private static readonly string[] AgentsCt =
    {
        "AgentCTGeneric", "inventory/10001", "inventory/10003", "inventory/10004",
        "inventory/10007", "inventory/10009", "inventory/10011",
    };

    /// <summary>
    /// Случайный агент для серверного слота: на каждый вход новый, сторона (Т/КТ) тоже
    /// случайная — «хоть кт, хоть т».
    /// </summary>
    public static string RandomAgentLoadout()
    {
        var isT = Random.Shared.Next(2) == 0;
        var pool = isT ? AgentsT : AgentsCt;
        var prefab = pool[Random.Shared.Next(pool.Length)];
        var inventoryId = prefab.StartsWith("inventory/", StringComparison.Ordinal)
            && int.TryParse(prefab.AsSpan("inventory/".Length), out var id)
                ? id
                : (int?)null;

        var sb = new StringBuilder(160);
        sb.Append("{\"dkqi\":").Append(isT ? 1 : 2)
          .Append(",\"dkqj\":\"").Append(prefab)
          .Append("\",\"dkqk\":").Append(isT ? 44 : 43)
          .Append(",\"dkql\":").Append(inventoryId?.ToString() ?? "null");
        for (var i = 0; i < 8; i++)
            sb.Append(",\"dkq").Append((char)('m' + i)).Append("\":null");
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// Профиль пробы-клиента на проводе: ровно то, что сервер шлёт для своего слота
    /// (аватар + <c>character_loadout</c>). 2.07-провод не меняется — там пусто,
    /// как у серверной строки в 2.07-ростере.
    /// </summary>
    public static (byte[]? Avatar, List<(string Key, LobbyVariant Value)>? Props) ProbeProfile(
        bool is21) =>
        is21
            ? (ServerAvatar,
                new List<(string Key, LobbyVariant Value)>
                {
                    ("character_loadout", LobbyVariant.FromString(RandomAgentLoadout())),
                })
            : ((byte[]?)null, null);

    /// <summary>
    /// Карта 2.07 → путь уровня 2.1: 2.1 ищет уровни в каталоге как <c>map/&lt;Name&gt;</c>,
    /// снято с живого клиента: <c>map/Sandstone_2v2</c>, <c>map/Sandyards</c>, <c>map/Prison_2v2</c>.
    /// </summary>
    public static string LevelTo21(string level)
    {
        if (string.IsNullOrWhiteSpace(level)) return level;
        if (level.StartsWith("map/", StringComparison.Ordinal)) return level;

        var name = level.Replace(" 2x2 Alt", " 2v2 Alt", StringComparison.Ordinal)
                        .Replace(" 2x2", " 2v2", StringComparison.Ordinal)
                        .Replace(' ', '_');
        return "map/" + name;
    }

    /// <summary>
    /// Id уровня для матч-канала (C1). Живой 2.1-хост шлёт там имя каталога без префикса:
    /// <c>C1 = 'Sandyards'</c>, а 2v2-карта — <c>Sandstone_2v2</c>; префикс <c>map/</c>
    /// живёт только в лобби-пропсе selected_game_mode.
    /// </summary>
    public static string MatchLevelId(string level)
    {
        var path = LevelTo21(level);
        return path.StartsWith("map/", StringComparison.Ordinal) ? path["map/".Length..] : path;
    }

    /// <summary>
    /// Режимы, которых нет в самом клиенте 2.1: для них там нет карт и логики.
    /// Список читают только 2.1-гейты — команда /join в лобби и флаг в /api/modes
    /// для сайта. Провод 2.07 этими методами не пользуется.
    /// </summary>
    private static readonly HashSet<string> UnsupportedModes21 =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Escalation",   // /join esc
            "Ranked2v2Alt", // /join 2v2alt
        };

    /// <summary>
    /// Ник с префиксом версии — только для показа игрокам в катке: <c>[2.07] Senator</c>,
    /// <c>[2.1] влал</c>. В базах, бане, реконнекте и id остаётся чистый ник.
    /// </summary>
    public static string WithVersionTag(string nick, bool is21) =>
        $"[{(is21 ? "2.1" : "2.07")}] {nick}";

    /// <summary>Режим недоступен в 2.1 — его нет в этой версии игры.</summary>
    public static bool IsModeUnsupported21(string? modeId) =>
        modeId is { Length: > 0 } && UnsupportedModes21.Contains(modeId);

    public static IReadOnlyList<string> LevelsTo21(IEnumerable<string> levels) =>
        levels.Select(LevelTo21).ToList();
}
