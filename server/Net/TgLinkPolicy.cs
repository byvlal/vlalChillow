namespace StandChillow.LanServer.Net;

/// <summary>
/// Нужна ли привязка Telegram. Один ответ на два входа — лобби и сайт.
/// </summary>
/// <remarks>
/// <para>
/// Привязка обязательна <b>всегда</b>, кроме тестового сервера с
/// <c>test.noTelegramBinding</c>. Хранилище привязок, смерть бота и админский ник
/// больше не выключают требование: раньше отсутствие <c>TgLinks</c> молча открывало
/// игру всем, и это было главной дырой.
/// </para>
/// <para>
/// Если хранилище не подключено, человек всё равно попадает в теневой лобби — просто
/// с текстом «привязка не настроена, сообщи админу», а не с кодом сайта.
/// </para>
/// </remarks>
internal static class TgLinkPolicy
{
    /// <param name="noTelegramBinding">
    /// <c>test.noTelegramBinding</c>: игра и сайт работают без привязки.
    /// </param>
    public static bool IsRequired(bool noTelegramBinding) => !noTelegramBinding;
}
