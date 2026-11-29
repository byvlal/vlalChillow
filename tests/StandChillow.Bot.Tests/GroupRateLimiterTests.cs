using StandChillow.Bot;
using Xunit;

namespace StandChillow.Bot.Tests;

/// <summary>
/// Паузы на ответы в группе. Именно из-за них бот казался «сломанным»: первая
/// реплика получала ответ, а следующие десять минут — тишину.
/// </summary>
public sealed class GroupRateLimiterTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private static GroupRateLimiter Make(
        int chatSec = 3, int userSec = 0, int repeatSec = 600) =>
        new(TimeSpan.FromSeconds(chatSec),
            TimeSpan.FromSeconds(userSec),
            TimeSpan.FromSeconds(repeatSec));

    [Fact]
    public void DifferentPhrases_AreAnsweredOneByOne()
    {
        var limiter = Make();

        // Владелец проверяет три фразы подряд — все три должны получить ответ.
        Assert.True(limiter.TryTake(-100, 1, "кто играть", T0, out _));
        Assert.True(limiter.TryTake(-100, 1, "го играть", T0.AddSeconds(4), out _));
        Assert.True(limiter.TryTake(-100, 1, "создайте", T0.AddSeconds(8), out _));
    }

    [Fact]
    public void SamePhrase_IsNotRepeated()
    {
        var limiter = Make();

        Assert.True(limiter.TryTake(-100, 1, "го", T0, out _));
        Assert.False(limiter.TryTake(-100, 1, "го", T0.AddMinutes(1), out var reason));
        Assert.Contains("уже отвечал", reason);

        // Через десять минут — снова можно.
        Assert.True(limiter.TryTake(-100, 1, "го", T0.AddMinutes(11), out _));
    }

    [Fact]
    public void SamePhrase_InDifferentCase_IsTheSamePhrase()
    {
        var limiter = Make();

        Assert.True(limiter.TryTake(-100, 1, "ГО катку", T0, out _));
        Assert.False(limiter.TryTake(-100, 1, "го  катку", T0.AddSeconds(10), out _));
    }

    [Fact]
    public void OtherPerson_IsNotBlockedByFirst()
    {
        var limiter = Make(chatSec: 3);

        Assert.True(limiter.TryTake(-100, 1, "го", T0, out _));
        Assert.False(limiter.TryTake(-100, 2, "катка", T0.AddSeconds(1), out var reason));
        Assert.Contains("пауза в чате", reason);

        Assert.True(limiter.TryTake(-100, 2, "катка", T0.AddSeconds(4), out _));
    }

    [Fact]
    public void ZeroCooldowns_MeanNoCooldowns()
    {
        var limiter = Make(chatSec: 0, userSec: 0, repeatSec: 0);

        for (var i = 0; i < 5; i++)
            Assert.True(limiter.TryTake(-100, 1, "го", T0.AddSeconds(i), out _));
    }

    [Fact]
    public void UserCooldown_WorksWhenEnabled()
    {
        var limiter = Make(chatSec: 0, userSec: 60);

        Assert.True(limiter.TryTake(-100, 1, "го", T0, out _));
        Assert.False(limiter.TryTake(-100, 1, "катка", T0.AddSeconds(30), out var reason));
        Assert.Contains("на человека", reason);
        Assert.True(limiter.TryTake(-100, 1, "катка", T0.AddSeconds(61), out _));
    }

    [Fact]
    public void DifferentChats_DoNotInterfere()
    {
        var limiter = Make();

        Assert.True(limiter.TryTake(-100, 1, "го", T0, out _));
        Assert.True(limiter.TryTake(-200, 1, "го", T0, out _));
    }
}
