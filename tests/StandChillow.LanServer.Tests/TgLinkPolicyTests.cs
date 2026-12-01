using StandChillow.LanServer.Net;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Привязка Telegram: один выключатель на лобби и сайт. Тестовая фича
/// <c>test.noTelegramBinding</c> должна снимать требование в обоих входах,
/// иначе человек создаст комнату на сайте и всё равно попадёт в теневой лобби.
/// </summary>
public sealed class TgLinkPolicyTests
{
    [Theory]
    [InlineData(linksConfigured: true, noTelegramBinding: false, true)]
    [InlineData(linksConfigured: true, noTelegramBinding: true, false)]
    [InlineData(linksConfigured: false, noTelegramBinding: false, false)]
    [InlineData(linksConfigured: false, noTelegramBinding: true, false)]
    public void BindingIsRequiredOnlyWhenConfiguredAndNotDisabledByTestFeature(
        bool linksConfigured, bool noTelegramBinding, bool expected)
    {
        Assert.Equal(expected, TgLinkPolicy.IsRequired(noTelegramBinding, linksConfigured));
    }
}
