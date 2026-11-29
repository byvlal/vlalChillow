using System.Globalization;
using Microsoft.Data.Sqlite;

namespace StandChillow.Bot;

/// <summary>Группа (или супергруппа), где сидит бот.</summary>
public sealed record BotChat(
    long ChatId,
    string Title,
    string Kind,
    bool Enabled,
    DateTimeOffset AddedUtc,
    DateTimeOffset LastSeenUtc);

/// <summary>
/// Хранилище групп и уже объявленных комнат.
/// </summary>
/// <remarks>
/// <para>
/// Бот узнаёт о группе из любого сообщения в ней, даже если не отвечает: политика
/// «в группе молчим» не мешает запомнить чат. Анонсы уходят только в
/// <c>enabled = 1</c>: выключить группу можно командой в консоли сервера или
/// запросом к базе, не выгоняя бота.
/// </para>
/// <para>
/// <c>announced_rooms</c> защищает от повторов: после перезапуска бот не объявит
/// заново комнаты, о которых уже писал, и не устроит спам в группах.
/// </para>
/// </remarks>
public sealed partial class BotStore
{
    public void TouchChat(long chatId, string title, string kind)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO chats (chat_id, title, kind, enabled, added_utc, last_seen_utc)
            VALUES ($id, $title, $kind, 1, $now, $now)
            ON CONFLICT(chat_id) DO UPDATE SET
                title = excluded.title,
                kind = excluded.kind,
                enabled = 1,
                last_seen_utc = excluded.last_seen_utc;
            """;
        command.Parameters.AddWithValue("$id", chatId);
        command.Parameters.AddWithValue("$title", title ?? string.Empty);
        command.Parameters.AddWithValue("$kind", kind ?? string.Empty);
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
    }

    /// <summary>Бот вышел из группы или его выгнали: анонсы туда больше не шлём.</summary>
    public void DisableChat(long chatId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE chats SET enabled = 0 WHERE chat_id = $id;";
        command.Parameters.AddWithValue("$id", chatId);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<BotChat> ListChats(bool onlyEnabled = true)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = onlyEnabled
            ? """
              SELECT chat_id, title, kind, enabled, added_utc, last_seen_utc
              FROM chats WHERE enabled = 1 ORDER BY chat_id;
              """
            : """
              SELECT chat_id, title, kind, enabled, added_utc, last_seen_utc
              FROM chats ORDER BY chat_id;
              """;

        var result = new List<BotChat>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new BotChat(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                ParseTime(reader.GetString(4)),
                ParseTime(reader.GetString(5))));
        }

        return result;
    }

    /// <summary>
    /// Запомнить комнату. Ключ — номер и время создания: номер слота переиспользуется,
    /// и новая комната в освободившемся слоте не должна считаться старой.
    /// </summary>
    public void RememberRoom(int number, DateTimeOffset createdUtc)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO announced_rooms (number, created_utc, announced_utc)
            VALUES ($n, $created, $now)
            ON CONFLICT(number, created_utc) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$n", number);
        command.Parameters.AddWithValue("$created", createdUtc.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public HashSet<(int Number, string Created)> KnownRooms()
    {
        var result = new HashSet<(int, string)>();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT number, created_utc FROM announced_rooms;";

        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add((reader.GetInt32(0), reader.GetString(1)));

        return result;
    }

    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
