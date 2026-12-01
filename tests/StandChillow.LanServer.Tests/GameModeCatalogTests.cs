using StandChillow.LanServer.Net.Lobby;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Какие режимы сайт даёт создать. Дуэль и TDM разрешены после сверки провода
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

    /// <summary>
    /// TDM открыт после сверки провода с телефоном-gold: фазы 21/30/200/201,
    /// пять сцен-менеджеров (Radar=4, Chat=5), смерти и чат. Алиас `tdm` ведёт в DeathMatch.
    /// </summary>
    [Fact]
    public void TdmIsCreatableFromTheSite()
    {
        Assert.True(GameModeCatalog.TryResolveMode("tdm", out var mode));
        Assert.Equal("DeathMatch", mode.GameModeId);
        Assert.True(GameModeCatalog.IsImplemented(mode.GameModeId));
    }

    [Theory]
    [InlineData("arms")]
    [InlineData("ffa")]
    [InlineData("esc")]
    public void UndecodedModesStayDimmed(string alias)
    {
        Assert.True(GameModeCatalog.TryResolveMode(alias, out var mode));
        Assert.False(GameModeCatalog.IsImplemented(mode.GameModeId));
    }
}
