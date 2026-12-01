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
    [InlineData(true, false, true)]   // привязки есть, фича выключена — нужна
    [InlineData(true, true, false)]   // фича включена — не нужна
    [InlineData(false, false, false)] // привязок нет вовсе — не нужна
    [InlineData(false, true, false)]  // и с фичей тоже
    public void BindingIsRequiredOnlyWhenConfiguredAndNotDisabledByTestFeature(
        bool linksConfigured, bool noTelegramBinding, bool expected)
    {
        Assert.Equal(expected, TgLinkPolicy.IsRequired(noTelegramBinding, linksConfigured));
    }
}
