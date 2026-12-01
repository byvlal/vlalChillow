using System.Net;
using System.Text;
using System.Text.Json;
using StandChillow.LanServer.Net.Match.Kernel;
using StandChillow.LanServer.Reports;
using StandChillow.LanServer.Stats;
using StandChillow.LanServer.Web;
using Xunit;
using WebResponse = StandChillow.LanServer.Web.WebResponse;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Настройки сайта: файл, приватность и правило «новый IP сначала подтверди».
/// </summary>
public sealed class SiteSettingsTests
{
    private static readonly byte[] Jpeg =
    {
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46,
        0x49, 0x46, 0x00, 0x01,
    };

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vlal-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Drop(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch { /* тестовый мусор не должен ронять прогон */ }
    }

    [Fact]
    public void StoreWritesAndReadsPlayerSettings()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "site-settings.json");
            var store = new SiteSettingsStore(path);

            Assert.True(store.TryApply(
                1000,
                new SiteSettingsStore.SettingsPatch(
                    HideOnline: true, NotifyReports: false),
                out var saved, out var error), error);

            Assert.True(saved.HideOnline);
            Assert.False(saved.NotifyReports);
            Assert.True(saved.NotifyRoomStart);
            Assert.True(File.Exists(path));

            var again = new SiteSettingsStore(path);
            var loaded = again.Get(1000);
            Assert.True(loaded.HideOnline);
            Assert.False(loaded.NotifyReports);
            Assert.True(loaded.NotifyRoomStart);
            Assert.Equal(1, again.Count);
        }
        finally
        {
            Drop(dir);
        }
    }

    [Fact]
    public void BrokenMainFileRestoresFromBackup()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "site-settings.json");
            File.WriteAllText(path + ".bak",
                "{\"version\":1,\"players\":{\"42\":{\"hideStats\":true}}}");
            File.WriteAllText(path, "{ это не json");

            var store = new SiteSettingsStore(path);

            Assert.True(store.Get(42).HideStats);
            Assert.Equal(1, store.Count);
            // Восстановленный файл становится основным, а не остаётся только в памяти.
            Assert.Contains("\"hideStats\": true", File.ReadAllText(path));
        }
        finally
        {
            Drop(dir);
        }
    }

    [Fact]
    public void NewerFileIsReadOnly()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "site-settings.json");
            File.WriteAllText(path,
                "{\"version\":99,\"players\":{\"42\":{\"hideOnline\":true}}}");

            var store = new SiteSettingsStore(path);
            Assert.True(store.IsReadOnly);
            Assert.True(store.Get(42).HideOnline);

            Assert.False(store.TryApply(
                42,
                new SiteSettingsStore.SettingsPatch(HideStats: true),
                out _, out var error));
            Assert.Equal("read_only", error);
        }
        finally
        {
            Drop(dir);
        }
    }

    [Fact]
    public void EmptyPatchIsRejected()
    {
        var dir = NewDir();
        try
        {
            var store = new SiteSettingsStore(Path.Combine(dir, "site-settings.json"));
            Assert.False(store.TryApply(
                1, new SiteSettingsStore.SettingsPatch(), out _, out var error));
            Assert.Equal("empty", error);
        }
        finally
        {
            Drop(dir);
        }
    }

    // ── API ─────────────────────────────────────────────────────────────────

    private sealed class Fixture
    {
        public required string Dir;
        public required SiteSettingsStore Settings;
        public required LoginGuard Guard;
        public required TgLinks Links;
        public required SiteSessions Sessions;
        public required WebPanelRouter Router;
        public required PlayerStatsStore Stats;

        public string Token(int playerId) =>
            Sessions.Create(playerId, "игрок " + playerId, DateTime.UtcNow)!.Token;

        public WebRequestContext Get(string path, int playerId = 0) =>
            Request("GET", path, "", playerId);

        public WebRequestContext Post(string path, string json, int playerId = 0) =>
            Request("POST", path, json, playerId);

        private WebRequestContext Request(string method, string path, string json, int playerId)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (playerId > 0)
                headers["Cookie"] = "sc_session=" + Token(playerId);

            // Как настоящий сервер: путь и строка запроса приходят раздельно.
            var query = "";
            var mark = path.IndexOf('?');
            if (mark >= 0)
            {
                query = path[(mark + 1)..];
                path = path[..mark];
            }

            return new WebRequestContext(
                method, path, query, Encoding.UTF8.GetBytes(json),
                IPAddress.Parse("203.0.113.5"), headers);
        }
    }

    private static Fixture NewFixture(bool linked = true, bool trusted = false)
    {
        var dir = NewDir();
        var settings = new SiteSettingsStore(Path.Combine(dir, "site-settings.json"));
        var guard = new LoginGuard(dir);
        var links = new TgLinks(Path.Combine(dir, "tg-links.json"));
        if (linked)
            Assert.True(links.TryBind(1000, 777_000, "влал", out var bindError), bindError);
        if (trusted)
            Assert.True(guard.Trust(1000, "203.0.113.5"));

        var stats = new PlayerStatsStore(Path.Combine(dir, "stats.json"));
        stats.NoteKill(1000, "влал");

        var sessions = new SiteSessions();
        var router = new WebPanelRouter(
            new RoomRegistry(),
            () => "<html></html>",
            new StatusSnapshotCache(),
            new WebPanelRouterOptions
            {
                Sessions = sessions,
                TgLinks = links,
                LoginGuard = guard,
                SiteSettings = settings,
                Stats = stats,
                TestNoTelegramBinding = () => false,
                IsBanned = _ => false,
                PublicAvatarById = _ => Jpeg,
                // Как в WebPanelHost: спрятанный аватар не попадает в публичные списки.
                HasPublicAvatar = id => settings.Get(id).HideAvatar != true,
                HasAvatar = _ => true,
                OnlinePlayers = () => new List<(int Id, string Nick)> { (1000, "влал") },
                ReportPlayerLookup = query =>
                {
                    if (!int.TryParse(query, out var id) || (id != 1000 && id != 2001))
                        return null;
                    return new ReportTarget(
                        id,
                        id == 1000 ? "влал" : "скрытый",
                        null,
                        id.ToString(),
                        false,
                        "offline",
                        true,
                        false,
                        null,
                        Array.Empty<string>(),
                        null);
                },
            });

        return new Fixture
        {
            Dir = dir,
            Settings = settings,
            Guard = guard,
            Links = links,
            Sessions = sessions,
            Router = router,
            Stats = stats,
        };
    }

    private static string Body(WebResponse response) =>
        Encoding.UTF8.GetString(response.Body);

    [Fact]
    public void SettingsRequireSession()
    {
        var f = NewFixture();
        try
        {
            Assert.Equal(401, f.Router.Route(f.Get("/api/settings")).Status);
            Assert.Equal(401, f.Router.Route(f.Get("/api/security")).Status);
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void SettingsChangeWithoutTelegramIsRefused()
    {
        var f = NewFixture(linked: false, trusted: true);
        try
        {
            var response = f.Router.Route(f.Post(
                "/api/settings", "{\"privacy\":{\"hideOnline\":true}}", 1000));

            Assert.Equal(403, response.Status);
            Assert.Contains("tg_required", Body(response));
            Assert.False(f.Settings.Get(1000).HideOnline);
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void SettingsChangeFromNewIpCreatesPendingAndWritesNothing()
    {
        var f = NewFixture(linked: true, trusted: false);
        try
        {
            var denied = f.Router.Route(f.Post(
                "/api/settings", "{\"privacy\":{\"hideStats\":true}}", 1000));

            Assert.Equal(403, denied.Status);
            Assert.Contains("new_ip", Body(denied));
            Assert.False(f.Settings.Get(1000).HideStats);

            var pending = Assert.Single(f.Guard.ForBot());
            Assert.Equal("site", pending.Place);
            Assert.Equal("203.0.113.5", pending.Ip);

            // «Да» в боте делает адрес доверенным — и только теперь запись проходит.
            Assert.NotNull(f.Guard.Approve(pending.Token, 777_000));

            var saved = f.Router.Route(f.Post(
                "/api/settings", "{\"privacy\":{\"hideStats\":true}}", 1000));
            Assert.Equal(200, saved.Status);
            Assert.True(f.Settings.Get(1000).HideStats);
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void SettingsChangeFromTrustedIpIsSaved()
    {
        var f = NewFixture(linked: true, trusted: true);
        try
        {
            var response = f.Router.Route(f.Post(
                "/api/settings",
                "{\"notifications\":{\"roomStart\":false,\"roomFull\":false}}",
                1000));

            Assert.Equal(200, response.Status);
            var saved = f.Settings.Get(1000);
            Assert.False(saved.NotifyRoomStart);
            Assert.False(saved.NotifyRoomFull);
            Assert.True(saved.NotifyReports);
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void SettingsApiReportsReadOnlyStore()
    {
        var f = NewFixture(linked: true, trusted: true);
        try
        {
            // Файл новее поддерживаемого: читаем, но не пишем.
            File.WriteAllText(f.Settings.Path,
                "{\"version\":99,\"players\":{\"1000\":{\"hideOnline\":true}}}");
            var store = new SiteSettingsStore(f.Settings.Path);
            var router = new WebPanelRouter(
                new RoomRegistry(),
                () => "<html></html>",
                new StatusSnapshotCache(),
                new WebPanelRouterOptions
                {
                    Sessions = f.Sessions,
                    TgLinks = f.Links,
                    LoginGuard = f.Guard,
                    SiteSettings = store,
                    TestNoTelegramBinding = () => false,
                    IsBanned = _ => false,
                });

            var response = router.Route(f.Post(
                "/api/settings", "{\"privacy\":{\"hideStats\":true}}", 1000));

            Assert.Equal(503, response.Status);
            Assert.Contains("read_only", Body(response));
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void HiddenStatsAreNotShownInTop()
    {
        var f = NewFixture();
        try
        {
            f.Stats.NoteKill(2001, "скрытый");
            Assert.True(f.Settings.TryApply(
                2001,
                new SiteSettingsStore.SettingsPatch(HideStats: true),
                out _, out var error), error);

            var response = f.Router.Route(f.Get("/api/top?sort=kills"));
            var json = Body(response);

            Assert.Equal(200, response.Status);
            Assert.Contains("\"id\":1000", json);
            Assert.DoesNotContain("\"id\":2001", json);
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void HiddenAvatarIsNotServedPublicly()
    {
        var f = NewFixture();
        try
        {
            Assert.Equal(200, f.Router.Route(f.Get("/api/player/avatar?id=1000")).Status);

            Assert.True(f.Settings.TryApply(
                1000,
                new SiteSettingsStore.SettingsPatch(HideAvatar: true),
                out _, out var error), error);

            Assert.Equal(404, f.Router.Route(f.Get("/api/player/avatar?id=1000")).Status);
        }
        finally { Drop(f.Dir); }
    }

    /// <summary>
    /// Спрятанный аватар не исчезает из списков совсем: остаётся нейтральный силуэт,
    /// а флаг <c>hasAvatar</c> говорит странице, что картинку просить не нужно.
    /// </summary>
    [Fact]
    public void HiddenAvatarIsFlaggedInTopAndProfile()
    {
        var f = NewFixture();
        try
        {
            f.Stats.NoteKill(2001, "скрытый");
            Assert.True(f.Settings.TryApply(
                2001,
                new SiteSettingsStore.SettingsPatch(HideAvatar: true),
                out _, out var error), error);

            using (var doc = JsonDocument.Parse(Body(f.Router.Route(f.Get("/api/top")))))
            {
                var rows = doc.RootElement.GetProperty("players")
                    .EnumerateArray()
                    .ToDictionary(row => row.GetProperty("id").GetInt32());

                Assert.True(rows[1000].GetProperty("hasAvatar").GetBoolean());
                Assert.False(rows[2001].GetProperty("hasAvatar").GetBoolean());
            }

            using (var doc = JsonDocument.Parse(
                Body(f.Router.Route(f.Get("/api/player?q=2001")))))
            {
                Assert.False(doc.RootElement.GetProperty("hasAvatar").GetBoolean());
            }

            using (var doc = JsonDocument.Parse(
                Body(f.Router.Route(f.Get("/api/player?q=1000")))))
            {
                Assert.True(doc.RootElement.GetProperty("hasAvatar").GetBoolean());
            }
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void SecurityShowsTrustedIpsAndHistory()
    {
        var f = NewFixture(linked: true, trusted: true);
        try
        {
            f.Guard.Record(1000, "влал", "203.0.113.5", "site", "ok");

            var response = f.Router.Route(f.Get("/api/security", 1000));
            var json = Body(response);

            Assert.Equal(200, response.Status);
            Assert.Contains("203.0.113.5", json);
            Assert.Contains("\"currentTrusted\":true", json);
            Assert.Contains("\"place\":\"site\"", json);
        }
        finally { Drop(f.Dir); }
    }

    [Fact]
    public void LogoutOthersKeepsCurrentSession()
    {
        var f = NewFixture(linked: true, trusted: true);
        try
        {
            var current = f.Token(1000);
            var other = f.Sessions.Create(1000, "влал", DateTime.UtcNow)!.Token;

            var response = f.Router.Route(new WebRequestContext(
                "POST", "/api/security/logout-others", "",
                Array.Empty<byte>(), IPAddress.Parse("203.0.113.5"),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Cookie"] = "sc_session=" + current,
                }));

            Assert.Equal(200, response.Status);
            Assert.NotNull(f.Sessions.Renew(current, DateTime.UtcNow));
            Assert.Null(f.Sessions.Renew(other, DateTime.UtcNow));
        }
        finally { Drop(f.Dir); }
    }
}
