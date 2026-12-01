using LiteNetLib;
using StandChillow.LanServer.Config;
using StandChillow.LanServer.Dashboard;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Web;

namespace StandChillow.LanServer.Net;

/// <summary>
/// Привязка Telegram как условие игры: без неё — теневой лобби.
/// </summary>
/// <remarks>
/// <para>
/// Забаненный и человек без привязки видят одно и то же: обычный экран лобби, роспись из
/// одного Server, и ни одной команды, которая сработала бы. Разница только в тексте —
/// забаненному говорят про срок, а тут про привязку и дают код для сайта.
/// </para>
/// <para>
/// Почему теневой, а не честный отказ: клиент игры на отказ <c>JoinFail</c> показывает
/// пустоту или ничего, и человек решает, что сервер сломан. Теневой вход даёт чат, в
/// котором можно объяснить, что делать.
/// </para>
/// <para>
/// Код теневого лобби — девять цифр и час жизни: шестизначный живёт полчаса и
/// пересоздаётся на каждом входе, а тут человек ходит «игра → сайт → бот → игра», и
/// код не должен меняться под ним на каждом переподключении.
/// </para>
/// </remarks>
public sealed partial class GameNetHost
{
    /// <summary>Пиры в теневом лобби «привяжи Telegram».</summary>
    private readonly Dictionary<NetPeer, string> _unlinkedPeers = new();
    private readonly object _unlinkedGate = new();

    /// <summary>
    /// Привязки «игрок ↔ Telegram». <c>null</c> — проверка выключена (так живут тесты и
    /// сервер без панели): без неё игра работает как раньше.
    /// </summary>
    public TgLinks? TgLinks { get; set; }

    /// <summary>Пир ждёт привязки: его чат и команды игнорируются.</summary>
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
    /// Вход без привязки Telegram: теневой лобби, код для сайта и объяснение.
    /// </summary>
    /// <returns><c>true</c> — пир уже обработан, дальше пускать не надо.</returns>
    private bool HandleUnlinkedJoin(NetPeer peer, JoinLobbyRequest req)
    {
        // Тестовая фича test.noTelegramBinding: привязка выключена — пускаем в игру
        // как на сервере без бота. Лобби и сайт спрашивают одно и то же правило.
        if (!TgLinkPolicy.IsRequired(_config.Test.NoTelegramBinding, linksConfigured: TgLinks is not null))
            return false;

        var links = TgLinks;
        var accounts = _accounts;
        if (links is null || accounts is null)
            return false;

        var name = ServerConfig.NormalizeNick(req.Profile.Name);
        if (name.Length == 0)
            return false;

        // Админам и самому серверу привязка не нужна: они и так «свои».
        if (IsBanExemptNick(name))
            return false;

        // ID выдаётся здесь, а не на «настоящем» входе: без аккаунта у человека нет
        // номера, а привязка живёт по номеру. Ник тот же — обычный вход потом найдёт
        // ровно эту запись и номер не поменяется.
        var account = accounts.GetOrCreate(name, DateTime.UtcNow);
        if (account is null)
            return false;

        if (links.IsLinked(account.Id))
            return false;

        var code = _siteCodes.IssueShadow(account.Id, account.Nick, DateTime.UtcNow);

        var result = _session.HandleShadowJoinRequest(peer, req);
        if (result.ResponseBytes is not null)
            Send(peer, result.ResponseBytes);

        if (!result.Success)
        {
            Console.WriteLine(
                $"[tg] '{account.Nick}' без привязки, и скрытый вход не удался: " +
                $"{result.FailReason} ({result.Detail})");
            return true;
        }

        lock (_unlinkedGate)
            _unlinkedPeers[peer] = account.Nick;

        Console.WriteLine(
            $"[tg] теневой вход '{account.Nick}' (ID {account.Id}) {peer.Address} — " +
            $"нет привязки, код {(code ?? "не выдан")}");

        DashboardHub.PostChat(
            LobbySession.ServerPlayerName,
            $"[tg] {account.Nick} ({peer.Address}) — без привязки Telegram",
            fromServer: true);

        // ReliableOrdered доставит строки по порядку, как и приветствие лобби.
        SendServerChatTo(peer, "для игры нужна привязка Telegram");
        if (code is not null)
            SendServerChatTo(peer, $"код для сайта: {code} — живёт час и не меняется");
        SendServerChatTo(peer, "зайди на сайт, нажми «привязать» — откроется бот");
        SendServerChatTo(peer, "после привязки перезайди в игру");

        return true;
    }
}
