using System;
using System.Threading;
using LiteNetLib;
using StandChillow.LanServer.Net.Match;

namespace StandChillow.LanServer.Net.Match.Host;

/// <summary>Per-LiteNetLib-peer match session state (handshake + INIT gate).</summary>
internal sealed class MatchPeerState
{
    public bool Handshaken { get; set; }

    /// <summary>
    /// Матчевый свип уже нашёл активный бан и выкинул этого пира. Флаг не даёт
    /// повторять уведомление и кик каждый тик, пока сокет закрывается.
    /// </summary>
    public bool BannedForMatch { get; set; }
    /// <summary>Wire uid: 2.07 auth-токен без ведущей <c>C</c> (для legacy — userId).</summary>
    public string? UserId { get; set; }
    /// <summary>
    /// Issue #39: устойчивая часть токена (<see cref="MatchIdentity.StableKeyFrom207Token"/>).
    /// Полный <see cref="UserId"/> содержит гуид сессии и меняется при каждом переподключении,
    /// поэтому «тот же игрок» и память о команде ищутся по этому ключу.
    /// </summary>
    public string? IdentityKey { get; set; }

    /// <summary>
    /// Стабильный ключ 2.07-установки (<c>LB&lt;md5&gt;</c>) для device-бана. Пусто для
    /// legacy-handshake: там <see cref="IdentityKey"/> — это userId, а не устройство.
    /// </summary>
    public string? DeviceKey { get; set; }

    /// <summary>
    /// Account ID, выданный <c>AccountStore</c> при успешном JoinRoom. Уникален для
    /// человека, не зависит от ника и переживает реконнект. <c>0</c> — вход ещё не
    /// завершён или аккаунты отключены (тесты).
    /// </summary>
    public int AccountId { get; set; }

    public string? AppId { get; set; }
    public MatchRoom? Room { get; set; }
    public byte ActorNr { get; set; }
    public string? RosterName { get; set; }

    /// <summary>
    /// Пир вошёл клиентом 2.1 (узнаём по нику из лобби). Матч-канал — другой сокет,
    /// поэтому версию держим на пире и переводим карту только в его кадры.
    /// </summary>
    public bool IsClient21 { get; set; }

    /// <summary>Пир прошёл отдельный 2.1 handshake (protocol 8194).</summary>
    public bool Handshake21 { get; set; }

    /// <summary>
    /// Владелец комнаты (панель), которому сервер показывает его же актором 1 / хостом.
    /// Внутренние номера комнаты не меняются; подмена только на проводе у этого пира.
    /// </summary>
    public bool IsHostLegend { get; set; }

    /// <summary>
    /// Пир действительно владеет легендой: владелец комнаты и уже получил внутренний
    /// номер 2+ (реальный actor 1 остаётся за сервером).
    /// </summary>
    public bool IsOwnerLegend => IsHostLegend && ActorNr >= 2;

    /// <summary>
    /// After Found: wait for joiner early identity before host managers+C2.
    /// Gate: uid + from_lobby + (avatar | ping) — see MATCH_WORLD.md.
    /// </summary>
    public bool BootstrapPending { get; set; }
    /// <summary>True after managers×8 + C2=10 were TX'd to <b>this</b> peer.</summary>
    public bool BootstrapSent { get; set; }
    public bool JoinerUidSeen { get; set; }
    public bool JoinerFromLobbySeen { get; set; }
    public bool JoinerAvatarSeen { get; set; }
    public bool JoinerPingSeen { get; set; }
    /// <summary>
    /// Issue #28: the host already sent this peer's full identity block (uid → badgeId →
    /// verified → from_lobby → …). A rejoin that reuses the live <see cref="NetPeer"/> (same UDP
    /// session) does not repeat that batch, so the INIT gate must not wait for it again.
    /// </summary>
    /// <remarks>
    /// It must NOT make the gate pass on its own: <c>IsJoinerIdentityReady</c> still requires this
    /// join's own <c>uid</c>. Otherwise a fresh join carrying no identity would be treated as
    /// ready and get the world snapshot before the client knows which actor it is.
    /// </remarks>
    public bool IdentityAlreadyBootstrapped { get; set; }
    public CancellationTokenSource? BootstrapTimeoutCts { get; set; }

    /// <summary>
    /// Mid-match reconnect: host will re-force this fighting team after INIT (same path as
    /// inbound team SetProperty / <c>/set team</c>). Cleared after restore attempt or spectator fallback.
    /// </summary>
    public MatchTeam? PendingReconnectTeam { get; set; }

    /// <summary>
    /// Issue #39: this peer took over an actor that already existed in the room — the host
    /// proved who it is by the stable token key. The reconnecting client does not re-author
    /// the identity batch, so waiting for it left the player «pre-init» for 15 s (no world,
    /// no pawn, no team) until the soft timeout.
    /// </summary>
    public bool ReconnectIdentityTrusted { get; set; }

    /// <summary>
    /// This join inherited the player's match counters (kills/death/score/money) from the
    /// reconnect memory or from a taken-over actor. The fresh client starts at zero, so the
    /// host keeps the carried value when the client authors a lower cumulative counter.
    /// </summary>
    public bool MatchStatsCarried { get; set; }

    /// <summary>
    /// The client authored its own <c>team</c> prop after this join. A remembered reconnect
    /// team must not overwrite that fresh choice.
    /// </summary>
    public bool TeamAuthoredThisSession { get; set; }

    /// <summary>
    /// The peer's scene is up: it has sent at least one world-level packet since its bootstrap,
    /// or the hold window expired. See <see cref="MatchWorldGate"/>.
    /// </summary>
    public bool WorldReady { get; set; } = true;

    /// <summary>When <see cref="WorldReady"/> flips on even without proof (Environment.TickCount64).</summary>
    public long WorldGateUntilTick { get; set; }

    /// <summary>
    /// Issue #40: old pawn ids this reconnecting peer must still drop locally. The takeover
    /// Destroy fan-out only reaches peers that were already INIT-ready; the returning socket is
    /// not one of them yet, so its cleanup is queued until the world gate opens.
    /// </summary>
    public HashSet<short> PendingWorldCleanupIds { get; } = new();

    /// <summary>One aggregate world snapshot is owed to this peer after its scene is proven.</summary>
    public bool WorldSnapshotPending { get; set; }

    /// <summary>Latch: the owed aggregate snapshot was already claimed/delivered for this join.</summary>
    public bool WorldSnapshotDelivered { get; set; }

    /// <summary>
    /// Issue #40: this peer just authored the accepted plant Rpc that proved its world. The
    /// post-gate snapshot must not echo the same plant back to the planter (he applied it
    /// locally; the fan-out already excluded him).
    /// </summary>
    public bool SuppressPlantSyncOnce { get; set; }

    /// <summary>Close the gate for a joining peer and arm exactly one world snapshot.</summary>
    public void HoldWorldTraffic(int holdMs)
    {
        WorldReady = false;
        WorldGateUntilTick = Environment.TickCount64 + holdMs;
        WorldSnapshotPending = true;
        WorldSnapshotDelivered = false;
        SuppressPlantSyncOnce = false;
    }

    /// <summary>
    /// Ready for host bootstrap: this join's own <c>uid</c> is known, and the rest of the identity
    /// batch is either seen now or was already delivered to this peer earlier
    /// (<see cref="IdentityAlreadyBootstrapped"/> — see issue #28).
    /// </summary>
    public bool IsJoinerIdentityReady =>
        ReconnectIdentityTrusted
        || (JoinerUidSeen
            && (IdentityAlreadyBootstrapped
                || (JoinerFromLobbySeen && (JoinerAvatarSeen || JoinerPingSeen))));
}
