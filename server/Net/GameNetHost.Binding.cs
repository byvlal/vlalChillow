using LiteNetLib;
using StandChillow.LanServer.Bans;
using StandChillow.LanServer.Config;
using StandChillow.LanServer.Dashboard;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Web;

namespace StandChillow.LanServer.Net;

/// <summary>
/// Telegram и IP как условие игры: без привязки — теневой лобби «привяжи», с нового
/// адреса — теневой лобби «подтверди в Telegram».
/// </summary>
/// <remarks>
/// <para>
/// Забаненный и человек без привязки видят одно и то же: обычный экран лобби, роспись из
/// одного Server, и ни одной команды, которая сработала бы. Разница только в тексте —
/// забаненному говорят про срок, тут про привязку и дают код для сайта.
/// </para>
/// <para>
/// Почему теневой, а не честный отказ: клиент игры на отказ <c>JoinFail</c> показывает
/// пустоту или ничего, и человек решает, что сервер сломан. Теневой вход даёт чат,
/// в котором можно объяснить, что делать.
/// </para>
/// <para>
/// Код теневого лобби — девять цифр и час жизни: шестизначный живёт полчаса и
/// пересоздаётся на каждом входе, а тут человек ходит «игра → сайт → бот → игра», и
/// код не должен меняться под ним на каждом переподключении.
/// </para>
/// </remarks>
public sealed partial class GameNetHost
{
    /// <summary>Пиры в теневом лобби: причина, по которой их держат.</summary>
    private readonly Dictionary<NetPeer, string> _unlinkedPeers = new();
    private readonly object _unlinkedGate = new();

    /// <summary>
    /// Привязки «игрок ↔ Telegram». <c>null</c> — хранилище не настроено. Это не
    /// разрешение играть: без привязки вход остаётся теневым, просто без кода сайта.
    /// </summary>
    public TgLinks? TgLinks { get; set; }

    /// <summary>
    /// Защита нового IP. <c>null</c> — проверка выключена (тесты без панели).
    /// </summary>
    public LoginGuard? LoginGuard { get; set; }

    /// <summary>Пир ждёт привязки или подтверждения: его чат и команды игнорируются.</summary>
    private bool IsUnlinkedPeer(NetPeer peer)
    {
        lock (_unlinkedGate)
            return _unlinkedPeers.ContainsKey(peer);
    }

    /// <summary>Пир отключился — запись не нужна.</summary>
    private void ForgetUnlinked(NetPeer peer)
    {
        lock (_unlinkedGate)
            _unlinkedPeers.Remove(peer);
    }

    /// <summary>
    /// Вход без привязки Telegram и вход с нового IP: оба дают теневой лобби.
    /// </summary>
    /// <returns><c>true</c> — пир уже обработан, дальше пускать не надо.</returns>
    private bool HandleUnlinkedJoin(NetPeer peer, JoinLobbyRequest req)
    {
        // Тестовая фича test.noTelegramBinding: привязка выключена — пускаем в игру.
        if (!TgLinkPolicy.IsRequired(_config.Test.NoTelegramBinding))
            return false;

        var name = ServerConfig.NormalizeNick(req.Profile.Name);
        if (name.Length == 0)
            return false;

        var links = TgLinks;
        var accounts = _accounts;
        var account = accounts?.GetOrCreate(name, DateTime.UtcNow);
        var ip = peer.Address.ToString();

        // Привязан и адрес уже подтверждён — обычный вход. Смерть бота этому не
        // мешает: доверенный адрес живёт на диске сервера, а не в Telegram.
        if (account is not null && links is not null && links.IsLinked(account.Id))
        {
            var guard = LoginGuard;
            if (guard is null || guard.IsTrusted(account.Id, ip))
                return false;

            return EnterShadowForIp(peer, req, account, ip);
        }

        // Дальше — только теневой вход. Хранилище привязок или аккаунтов может быть
        // не подключено: это ошибка конфигурации, а не повод пускать без Telegram.
        var code = account is not null && links is not null
            ? _siteCodes.IssueShadow(account.Id, account.Nick, DateTime.UtcNow)
            : null;

        if (!EnterShadow(peer, req, name))
            return true;

        if (account is not null)
            LoginGuard?.Record(account.Id, account.Nick, ip, "game", "no_tg");

        Console.WriteLine(
            $"[tg] теневой вход '{name}' {ip} — " +
            (links is null
                ? "хранилище привязок не подключено"
                : accounts is null
                    ? "хранилище аккаунтов не подключено"
                    : $"нет привязки, код {(code ?? "не выдан")}"));

        DashboardHub.PostChat(
            LobbySession.ServerPlayerName,
            $"[tg] {name} ({ip}) — без привязки Telegram",
            fromServer: true);

        // ReliableOrdered доставит строки по порядку, как и приветствие лобби.
        SendServerChatTo(peer, "для игры нужна привязка Telegram");
        if (links is null || accounts is null)
        {
            SendServerChatTo(peer, "на сервере не настроена привязка — сообщи админу");
            return true;
        }

        if (code is not null)
            SendServerChatTo(peer, $"код для сайта: {code} — живёт час и не меняется");
        SendServerChatTo(peer, "зайди на сайт, нажми «привязать» — откроется бот");
        SendServerChatTo(peer, "после привязки перезайди в игру");
        return true;
    }

    /// <summary>
    /// Привязанный аккаунт с нового адреса: заявка в Telegram и теневой лобби.
    /// </summary>
    private bool EnterShadowForIp(
        NetPeer peer, JoinLobbyRequest req, Account account, string ip)
    {
        var guard = LoginGuard!;
        var pending = guard.EnsurePending(account.Id, account.Nick, ip, "game");

        if (pending.Status == "denied")
        {
            guard.Record(account.Id, account.Nick, ip, "game", "denied");
            if (!EnterShadow(peer, req, account.Nick))
                return true;

            Console.WriteLine(
                $"[login] '{account.Nick}' (ID {account.Id}) {ip}: вход отклонён в Telegram");
            SendServerChatTo(peer, "вход с этого IP отклонён в Telegram");
            SendServerChatTo(peer, "если это был не ты — срочно проверь аккаунт и привязку");
            return true;
        }

        guard.Record(account.Id, account.Nick, ip, "game", "new_ip");
        if (!EnterShadow(peer, req, account.Nick))
            return true;

        Console.WriteLine(
            $"[login] новый IP '{account.Nick}' (ID {account.Id}) {ip} — " +
            $"заявка {pending.Token[..8]}…, ждёт подтверждения");

        DashboardHub.PostChat(
            LobbySession.ServerPlayerName,
            $"[login] {account.Nick} ({ip}) — новый IP, ждёт подтверждения",
            fromServer: true);

        SendServerChatTo(peer, "новый IP — нужен подтверждение в Telegram");
        SendServerChatTo(peer, "заявка уже у владельца привязанного Telegram");
        SendServerChatTo(peer, "нажми «Да» в боте и перезайди в игру");
        return true;
    }

    /// <summary>
    /// Теневой вход. Возвращает <c>true</c>, если пир действительно попал в теневой
    /// лобби; <c>false</c> — скрытый вход не удался, дальше пускать нельзя.
    /// </summary>
    private bool EnterShadow(NetPeer peer, JoinLobbyRequest req, string nick)
    {
        var result = _session.HandleShadowJoinRequest(peer, req);
        if (result.ResponseBytes is not null)
            Send(peer, result.ResponseBytes);

        if (!result.Success)
        {
            Console.WriteLine(
                $"[shadow] '{nick}': скрытый вход не удался: " +
                $"{result.FailReason} ({result.Detail})");
            return false;
        }

        lock (_unlinkedGate)
            _unlinkedPeers[peer] = nick;
        return true;
    }
}
