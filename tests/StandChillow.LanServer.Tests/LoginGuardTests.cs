using StandChillow.LanServer.Web;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Защита входа по IP: доверенные адреса, заявки и их сохранность между запусками.
/// </summary>
public sealed class LoginGuardTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vlal-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Drop(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch { /* тестовый мусор не должен ронять прогон */ }
    }

    [Fact]
    public void Ipv6IsComparedBySlash64()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);
            Assert.True(guard.Trust(1000, "2001:db8:1:2:aaaa::1"));

            // Младшие 64 бита у телефона меняются — это тот же адрес.
            Assert.True(guard.IsTrusted(1000, "2001:db8:1:2:bbbb::2"));
            Assert.False(guard.IsTrusted(1000, "2001:db8:1:3::1"));
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void Ipv4MappedAddressIsTheSameAsIpv4()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);
            Assert.True(guard.Trust(1000, "::ffff:203.0.113.5"));

            Assert.True(guard.IsTrusted(1000, "203.0.113.5"));
            Assert.False(guard.IsTrusted(1001, "203.0.113.5"));
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void PendingRequestIsReusedInsteadOfSpamming()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);

            var first = guard.EnsurePending(1000, "влал", "203.0.113.5", "site");
            var again = guard.EnsurePending(1000, "влал", "203.0.113.5", "site");

            Assert.Equal(first.Token, again.Token);
            Assert.Single(guard.ForBot());

            // Другое место — другая заявка: сайт и игра подтверждаются раздельно.
            var game = guard.EnsurePending(1000, "влал", "203.0.113.5", "game");
            Assert.NotEqual(first.Token, game.Token);
            Assert.Equal(2, guard.ForBot().Count);
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void ApproveMakesAddressTrustedAndClosesTheRequest()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);
            var pending = guard.EnsurePending(1000, "влал", "203.0.113.5", "site");

            var approved = guard.Approve(pending.Token, 777_000);

            Assert.NotNull(approved);
            Assert.Equal("approved", approved!.Status);
            Assert.Equal(777_000, approved.DecidedByTgId);
            Assert.True(guard.IsTrusted(1000, "203.0.113.5"));
            Assert.Null(guard.Approve(pending.Token, 777_000));
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void DenyDoesNotTrustTheAddress()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);
            var pending = guard.EnsurePending(1000, "влал", "198.51.100.7", "game");

            var denied = guard.Deny(pending.Token, 777_000);

            Assert.NotNull(denied);
            Assert.Equal("denied", denied!.Status);
            Assert.False(guard.IsTrusted(1000, "198.51.100.7"));
            Assert.Empty(guard.ForBot());
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void TrustAndPendingSurviveRestart()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);
            Assert.True(guard.Trust(1000, "203.0.113.5"));
            var pending = guard.EnsurePending(1000, "влал", "198.51.100.7", "site");

            var again = new LoginGuard(dir);

            Assert.True(again.IsTrusted(1000, "203.0.113.5"));
            var loaded = again.Find(pending.Token);
            Assert.NotNull(loaded);
            Assert.Equal("pending", loaded!.Status);
            Assert.Equal("198.51.100.7", loaded.Ip);
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void ForgetRemovesOnlyOneAddress()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);
            Assert.True(guard.Trust(1000, "203.0.113.5"));
            Assert.True(guard.Trust(1000, "198.51.100.7"));

            Assert.True(guard.Forget(1000, "203.0.113.5"));

            Assert.False(guard.IsTrusted(1000, "203.0.113.5"));
            Assert.True(guard.IsTrusted(1000, "198.51.100.7"));
            Assert.Single(guard.Trusted(1000));
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void HistoryShowsOnlyThatPlayer()
    {
        var dir = NewDir();
        try
        {
            var guard = new LoginGuard(dir);
            guard.Record(1000, "влал", "203.0.113.5", "site", "ok");
            guard.Record(1001, "другой", "198.51.100.7", "game", "banned");

            var mine = guard.History(1000);

            Assert.Single(mine);
            Assert.Equal("влал", mine[0].Nick);
            Assert.Equal("site", mine[0].Place);
            Assert.Equal("ok", mine[0].Result);
        }
        finally { Drop(dir); }
    }

    [Fact]
    public void FormatUtc7IsSevenHoursAhead()
    {
        var utc = new DateTimeOffset(2026, 12, 2, 7, 5, 0, TimeSpan.Zero)
            .ToUnixTimeMilliseconds();

        Assert.Equal("02.12.2026 14:05", LoginGuard.FormatUtc7(utc));
    }
}
