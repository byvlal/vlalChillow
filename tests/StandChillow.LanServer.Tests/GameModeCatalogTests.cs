using StandChillow.LanServer.Net.Lobby;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Какие режимы сайт даёт создать. Дуэль разрешена после того, как bootstrap совпал
/// с телефоном-хостом; нерасшифрованные режимы остаются приглушёнными.
/// </summary>
public sealed class GameModeCatalogTests
{
    [Fact]
    public void DuelIsCreatableFromTheSite()
    {
        Assert.True(GameModeCatalog.TryResolveMode("duel", out var mode));
        Assert.Equal("Duel", mode.GameModeId);
        Assert.True(GameModeCatalog.IsImplemented(mode.GameModeId));
    }

    [Theory]
    [InlineData("tdm")]
    [InlineData("arms")]
    [InlineData("ffa")]
    [InlineData("esc")]
    public void UndecodedModesStayDimmed(string alias)
    {
        Assert.True(GameModeCatalog.TryResolveMode(alias, out var mode));
        Assert.False(GameModeCatalog.IsImplemented(mode.GameModeId));
    }
}
