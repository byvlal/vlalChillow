using Microsoft.Data.Sqlite;
using StandChillow.Bot;
using Xunit;

namespace StandChillow.Bot.Tests;

/// <summary>
/// Хранилище групп и уже объявленных комнат: одна строка на чат, повторный заход
/// не плодит дубли, старая база мигрирует без потери привязок.
/// </summary>
public sealed class BotStoreChatsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _db;

    public BotStoreChatsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "stch-chats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "bot.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // Тестовый мусор не должен ронять прогон.
        }
    }

    [Fact]
    public void Chat_IsStoredOnce_AndUpdatedOnReturn()
    {
        using var store = new BotStore(_db);
        store.EnsureCreated();

        store.TouchChat(-1001, "Первая", "Group");
        store.TouchChat(-1001, "Переименованная", "Supergroup");

        var chats = store.ListChats();
        var chat = Assert.Single(chats);
        Assert.Equal(-1001, chat.ChatId);
        Assert.Equal("Переименованная", chat.Title);
        Assert.Equal("Supergroup", chat.Kind);
        Assert.True(chat.Enabled);
    }

    [Fact]
    public void DisabledChat_IsSkippedUnlessAsked()
    {
        using var store = new BotStore(_db);
        store.EnsureCreated();

        store.TouchChat(-1001, "Первая", "Group");
        store.TouchChat(-1002, "Вторая", "Group");
        store.DisableChat(-1001);

        var enabled = store.ListChats();
        Assert.Single(enabled);
        Assert.Equal(-1002, enabled[0].ChatId);

        var all = store.ListChats(onlyEnabled: false);
        Assert.Equal(2, all.Count);
        Assert.False(all.Single(c => c.ChatId == -1001).Enabled);
    }

    [Fact]
    public void RemovedAndReaddedBot_IsEnabledAgain()
    {
        using var store = new BotStore(_db);
        store.EnsureCreated();

        store.TouchChat(-1001, "Группа", "Group");
        store.DisableChat(-1001);
        store.TouchChat(-1001, "Группа", "Group");

        Assert.Single(store.ListChats());
    }

    [Fact]
    public void Rooms_AreRememberedOnce_AndSurviveReopen()
    {
        var first = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var second = first.AddMinutes(5);

        using (var store = new BotStore(_db))
        {
            store.EnsureCreated();
            store.RememberRoom(1, first);
            store.RememberRoom(1, first);
            store.RememberRoom(2, second);
        }

        using (var store = new BotStore(_db))
        {
            store.EnsureCreated();
            var known = store.KnownRooms();
            Assert.Equal(2, known.Count);
            Assert.Contains((1, first.ToUniversalTime().ToString("O")), known);
            Assert.Contains((2, second.ToUniversalTime().ToString("O")), known);
        }
    }

    /// <summary>
    /// Номер комнаты — это слот, он переиспользуется. Новая комната в том же слоте
    /// должна считаться новой, иначе бот молчит про неё (так и случилось в бою).
    /// </summary>
    [Fact]
    public void SameSlot_NewRoom_IsNotConsideredAnnounced()
    {
        var first = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var again = first.AddMinutes(10);

        using var store = new BotStore(_db);
        store.EnsureCreated();

        store.RememberRoom(1, first);

        var known = store.KnownRooms();
        Assert.Contains((1, first.ToUniversalTime().ToString("O")), known);
        Assert.DoesNotContain((1, again.ToUniversalTime().ToString("O")), known);
    }

    /// <summary>Старая база: announced_rooms знал только номер — таблица пересоздаётся.</summary>
    [Fact]
    public void OldAnnouncedRoomsTable_IsMigrated()
    {
        using (var connection = new SqliteConnection($"Data Source={_db}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE announced_rooms (
                    number        INTEGER NOT NULL PRIMARY KEY,
                    announced_utc TEXT    NOT NULL
                );
                INSERT INTO announced_rooms VALUES (7, '2026-11-01T00:00:00+00:00');
                """;
            command.ExecuteNonQuery();
        }

        using var store = new BotStore(_db);
        store.EnsureCreated();

        // История сброшена: первый опрос после старта всё равно знакомится заново.
        Assert.Empty(store.KnownRooms());

        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        store.RememberRoom(7, now);
        Assert.Single(store.KnownRooms());
    }

    [Fact]
    public void OldDatabase_WithoutChatsTable_MigratesAndKeepsBindings()
    {
        // База прежнего бота: только users. Миграция обязана добавить chats и не тронуть людей.
        using (var connection = new SqliteConnection($"Data Source={_db}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE users (
                    telegram_id   INTEGER NOT NULL PRIMARY KEY,
                    player_id     INTEGER NOT NULL,
                    nick          TEXT    NOT NULL,
                    session_token TEXT    NOT NULL,
                    created_utc   TEXT    NOT NULL,
                    updated_utc   TEXT    NOT NULL
                );
                INSERT INTO users VALUES (555, 1000, 'влал', 'token', '2026-11-01T00:00:00+00:00',
                                         '2026-11-01T00:00:00+00:00');
                """;
            command.ExecuteNonQuery();
        }

        using var store = new BotStore(_db);
        store.EnsureCreated();

        var binding = store.Get(555);
        Assert.NotNull(binding);
        Assert.Equal("влал", binding!.Nick);

        store.TouchChat(-1001, "Группа", "Group");
        Assert.Single(store.ListChats());
    }
}
