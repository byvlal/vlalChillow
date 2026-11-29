using StandChillow.Bot;
using StandChillow.Bot.Contracts;
using Xunit;

namespace StandChillow.Bot.Tests;

/// <summary>
/// Что бот делает с комнатой из списка. Здесь была боевая ошибка: номер комнаты —
/// это слот, он переиспользуется, а бот помнил только номер и молчал про новую
/// комнату в освободившемся слоте.
/// </summary>
public sealed class RoomPlanTests
{
    private static readonly DateTimeOffset T0 =
        new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private static RoomSummary Room(int number, DateTimeOffset created) => new()
    {
        Number = number,
        CreatedUtc = created,
    };

    [Fact]
    public void NewRoom_WithChats_IsAnnounced()
    {
        var room = Room(1, T0);
        var known = new HashSet<(int, string)>();

        Assert.Equal(RoomAction.Announce, RoomPlan.Decide(room, known, chatCount: 1, firstPoll: false));
    }

    [Fact]
    public void KnownRoom_IsSkipped()
    {
        var room = Room(1, T0);
        var known = new HashSet<(int, string)> { RoomPlan.Key(room) };

        Assert.Equal(RoomAction.Skip, RoomPlan.Decide(room, known, chatCount: 1, firstPoll: false));
    }

    /// <summary>Номер тот же, время другое — это другая комната, объявляем.</summary>
    [Fact]
    public void SameNumber_NewCreatedTime_IsAnnounced()
    {
        var old = Room(1, T0);
        var fresh = Room(1, T0.AddMinutes(10));
        var known = new HashSet<(int, string)> { RoomPlan.Key(old) };

        Assert.Equal(
            RoomAction.Announce, RoomPlan.Decide(fresh, known, chatCount: 1, firstPoll: false));
    }

    [Fact]
    public void FirstPoll_OnlyRemembers()
    {
        var room = Room(1, T0);

        Assert.Equal(
            RoomAction.Remember,
            RoomPlan.Decide(room, new HashSet<(int, string)>(), chatCount: 3, firstPoll: true));
    }

    [Fact]
    public void NoChats_OnlyRemembers()
    {
        var room = Room(1, T0);

        Assert.Equal(
            RoomAction.Remember,
            RoomPlan.Decide(room, new HashSet<(int, string)>(), chatCount: 0, firstPoll: false));
    }

    [Fact]
    public void Key_IsStableAcrossTimeZones()
    {
        var utc = Room(3, T0);
        var offset = Room(3, T0.ToOffset(TimeSpan.FromHours(7)));

        Assert.Equal(RoomPlan.Key(utc), RoomPlan.Key(offset));
    }
}
