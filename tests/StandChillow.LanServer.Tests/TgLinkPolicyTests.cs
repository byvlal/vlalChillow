using StandChillow.LanServer.Net;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Привязка Telegram: один выключатель на лобби и сайт. Без привязки играть нельзя
/// никому, включая админов; отсутствие хранилища привязок — ошибка конфигурации,
/// а не разрешение. Снимает требование только <c>test.noTelegramBinding</c>.
/// </summary>
public sealed class TgLinkPolicyTests
{
    [Theory]
    [InlineData(false, true)]  // обычный сервер — привязка обязательна
    [InlineData(true, false)]  // тестовая фича — не обязательна
    public void BindingIsRequiredUnlessTestFeatureDisablesIt(
        bool noTelegramBinding, bool expected)
    {
        Assert.Equal(expected, TgLinkPolicy.IsRequired(noTelegramBinding));
    }
}
