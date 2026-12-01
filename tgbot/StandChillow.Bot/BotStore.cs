using Microsoft.Data.Sqlite;

namespace StandChillow.Bot;

/// <summary>Привязка Telegram-пользователя к игроку.</summary>
public sealed record UserBinding(
    long TelegramId,
    int PlayerId,
    string Nick,
    string SessionToken,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

/// <summary>
/// SQLite-хранилище привязок «Telegram → игрок».
/// </summary>
/// <remarks>
/// <para>
/// Ключ — <c>telegram_id</c>: у человека одна активная привязка. Новый код из лобби
/// заменяет её, а не добавляет вторую.
/// </para>
/// <para>
/// Токен сессии лежит рядом с привязкой: бот переживает перезапуск и не просит код
/// из лобби каждый раз. Сессия на сервере живёт 30 дней и продлевается при чтении;
/// когда сервер ответит 401, бот удалит привязку и попросит новый код.
/// </para>
/// </remarks>
public sealed partial class BotStore : IDisposable
{
    private readonly string _connectionString;
    private readonly string _path;

    public BotStore(string path)
    {
        _path = path;
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
            TrySetMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        }.ToString();
    }

    public string DatabasePath => _path;

    public void EnsureCreated()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        // Старая версия хранила по строке на сервер. Оставляем самую свежую:
        // у человека теперь одна привязка, а не набор серверов.
        if (HasLegacyServerColumn(connection, transaction))
            MigrateLegacy(connection, transaction);

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS users (
                    telegram_id   INTEGER NOT NULL PRIMARY KEY,
                    player_id     INTEGER NOT NULL,
                    nick          TEXT    NOT NULL,
                    session_token TEXT    NOT NULL,
                    created_utc   TEXT    NOT NULL,
                    updated_utc   TEXT    NOT NULL
                );

                -- Группы, где сидит бот: сюда уходят анонсы комнат.
                CREATE TABLE IF NOT EXISTS chats (
                    chat_id        INTEGER NOT NULL PRIMARY KEY,
                    title          TEXT    NOT NULL DEFAULT '',
                    kind           TEXT    NOT NULL DEFAULT '',
                    enabled        INTEGER NOT NULL DEFAULT 1,
                    added_utc      TEXT    NOT NULL,
                    last_seen_utc  TEXT    NOT NULL
                );

                -- Комнаты, о которых бот уже написал. Ключ — номер И время создания:
                -- номер слота переиспользуется (1…64), поэтому по одному номеру
                -- новая комната в освободившемся слоте считалась бы «уже объявленной».
                CREATE TABLE IF NOT EXISTS announced_rooms (
                    number         INTEGER NOT NULL,
                    created_utc    TEXT    NOT NULL,
                    announced_utc  TEXT    NOT NULL,
                    PRIMARY KEY (number, created_utc)
                );
                """;
            command.ExecuteNonQuery();
        }

        // База прежнего бота: announced_rooms знал только номер. Пересоздаём таблицу —
        // историю не жалко, при старте бот всё равно знакомится с текущими комнатами.
        if (!HasColumn(connection, transaction, "announced_rooms", "created_utc"))
        {
            using var drop = connection.CreateCommand();
            drop.Transaction = transaction;
            drop.CommandText = "DROP TABLE IF EXISTS announced_rooms;";
            drop.ExecuteNonQuery();

            using var create = connection.CreateCommand();
            create.Transaction = transaction;
            create.CommandText = """
                CREATE TABLE announced_rooms (
                    number         INTEGER NOT NULL,
                    created_utc    TEXT    NOT NULL,
                    announced_utc  TEXT    NOT NULL,
                    PRIMARY KEY (number, created_utc)
                );
                """;
            create.ExecuteNonQuery();
        }

        transaction.Commit();
        TrySetMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>
    /// Все привязки: при старте бот отдаёт их серверу, чтобы после выкатки никто
    /// не вводил код заново.
    /// </summary>
    public List<UserBinding> All()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT telegram_id, player_id, nick, session_token,
                   created_utc, updated_utc
            FROM users;
            """;

        var list = new List<UserBinding>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(ReadBinding(reader));
        return list;
    }

    public UserBinding? Get(long telegramId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT telegram_id, player_id, nick, session_token,
                   created_utc, updated_utc
            FROM users
            WHERE telegram_id = $tg;
            """;
        command.Parameters.AddWithValue("$tg", telegramId);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBinding(reader) : null;
    }

    /// <summary>
    /// Привязка по игроку: кому слать заявку «подтверди новый IP». Игрок один,
    /// поэтому возвращаем первую (в базе не может быть двух Telegram на аккаунт).
    /// </summary>
    public UserBinding? FindByPlayer(int playerId)
    {
        if (playerId <= 0)
            return null;

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT telegram_id, player_id, nick, session_token,
                   created_utc, updated_utc
            FROM users
            WHERE player_id = $player
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$player", playerId);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBinding(reader) : null;
    }

    public void Upsert(
        long telegramId, int playerId, string nick, string sessionToken)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO users (
                telegram_id, player_id, nick, session_token,
                created_utc, updated_utc)
            VALUES ($tg, $player, $nick, $token, $now, $now)
            ON CONFLICT(telegram_id) DO UPDATE SET
                player_id = excluded.player_id,
                nick = excluded.nick,
                session_token = excluded.session_token,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$tg", telegramId);
        command.Parameters.AddWithValue("$player", playerId);
        command.Parameters.AddWithValue("$nick", nick);
        command.Parameters.AddWithValue("$token", sessionToken);
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
    }

    public void Delete(long telegramId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM users WHERE telegram_id = $tg;";
        command.Parameters.AddWithValue("$tg", telegramId);
        command.ExecuteNonQuery();
    }

    private static bool HasLegacyServerColumn(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(users);";

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), "server_id", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>Есть ли колонка в таблице (таблицы может не быть вовсе).</summary>
    private static bool HasColumn(
        SqliteConnection connection, SqliteTransaction transaction,
        string table, string column)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({table});";

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void MigrateLegacy(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DROP TABLE IF EXISTS users_new;

            CREATE TABLE users_new (
                telegram_id   INTEGER NOT NULL PRIMARY KEY,
                player_id     INTEGER NOT NULL,
                nick          TEXT    NOT NULL,
                session_token TEXT    NOT NULL,
                created_utc   TEXT    NOT NULL,
                updated_utc   TEXT    NOT NULL
            );

            INSERT INTO users_new (
                telegram_id, player_id, nick, session_token, created_utc, updated_utc)
            SELECT telegram_id, player_id, nick, session_token, created_utc, updated_utc
            FROM users AS u
            WHERE u.rowid = (
                SELECT x.rowid
                FROM users AS x
                WHERE x.telegram_id = u.telegram_id
                ORDER BY x.updated_utc DESC, x.rowid DESC
                LIMIT 1
            );

            DROP TABLE users;
            ALTER TABLE users_new RENAME TO users;
            """;
        command.ExecuteNonQuery();
    }

    private static UserBinding ReadBinding(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetInt32(1),
            reader.GetString(2),
            reader.GetString(3),
            DateTimeOffset.Parse(reader.GetString(4), null,
                System.Globalization.DateTimeStyles.RoundtripKind),
            DateTimeOffset.Parse(reader.GetString(5), null,
                System.Globalization.DateTimeStyles.RoundtripKind));

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();

        return connection;
    }

    private static void TrySetMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (IOException)
        {
            // Права — гигиена, а не условие работы: на чужой ФС может не быть chmod.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
    }
}
