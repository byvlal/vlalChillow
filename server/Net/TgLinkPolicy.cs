namespace StandChillow.LanServer.Net;

/// <summary>
/// Нужна ли привязка Telegram. Один ответ на два входа — лобби и сайт: раньше это
/// решали два независимых условия, и тестовая фича должна выключать оба сразу.
/// </summary>
/// <remarks>
/// Привязки «нет вообще» (сервер без бота, тесты) и «выключена флагом» — разные вещи,
/// но для игры результат один: пускать без теневого лобби. Флаг
/// <c>test.noTelegramBinding</c> существует только для тестового сервера.
/// </remarks>
internal static class TgLinkPolicy
{
    /// <param name="noTelegramBinding">
    /// <c>test.noTelegramBinding</c>: игра и сайт работают без привязки.
    /// </param>
    /// <param name="linksConfigured">Хранилище привязок вообще подключено.</param>
    public static bool IsRequired(bool noTelegramBinding, bool linksConfigured) =>
        linksConfigured && !noTelegramBinding;
}
