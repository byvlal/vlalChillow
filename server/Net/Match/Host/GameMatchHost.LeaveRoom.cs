using LiteNetLib;
using StandChillow.LanServer.Net.Match.Host;

namespace StandChillow.LanServer.Net;

public sealed partial class GameMatchHost
{
    /// <summary>
    /// LeaveRoomRequest (13): клиент сам выходит из комнаты. Точный формат тела не
    /// подтверждён capture и для решения не нужен — уход применяем к отправителю по его
    /// текущему стейту, как disconnect, но сразу, не дожидаясь 10-секундного таймаута:
    /// актор снимается, мастер мгновенно переходит следующему, остальные получают
    /// ActorLeftEvent с optional byte нового мастера.
    /// </summary>
    private void HandleLeaveRoomRequest(NetPeer peer, byte[] payload)
    {
        if (!_peers.TryGetValue(peer, out var st) || st.Room is not { } room || st.ActorNr == 0)
        {
            Console.WriteLine(
                $"[match-host] RX LeaveRoomRequest (13) from {peer.Address}:{peer.Port} " +
                $"len={payload.Length} — пир не в комнате, игнор");
            return;
        }

        var actorNr = st.ActorNr;
        var userId = st.UserId;
        var identityKey = st.IdentityKey;
        // Снимаем привязку к комнате до рассылки ActorLeftEvent: отправитель не должен
        // попасть в получатели и в выбор нового мастера, а его сокет остаётся живым.
        DetachPeerFromRoom(st);

        Console.WriteLine(
            $"[match-host] RX LeaveRoomRequest (13) from {peer.Address}:{peer.Port} " +
            $"len={payload.Length} actor={actorNr} — немедленный уход (без таймаута)");
        RemoveActorFromMatch(room, actorNr, userId, identityKey, reason: "LeaveRoomRequest");
    }

    private static void DetachPeerFromRoom(MatchPeerState st)
    {
        try { st.BootstrapTimeoutCts?.Cancel(); }
        catch { /* ignore */ }
        st.BootstrapTimeoutCts = null;
        st.Room = null;
        st.ActorNr = 0;
        st.RosterName = null;
        st.IsHostLegend = false;
        st.BootstrapPending = false;
        st.BootstrapSent = false;
        st.JoinerUidSeen = false;
        st.JoinerFromLobbySeen = false;
        st.JoinerAvatarSeen = false;
        st.JoinerPingSeen = false;
        st.IdentityAlreadyBootstrapped = false;
        st.PendingReconnectTeam = null;
        st.ReconnectIdentityTrusted = false;
        st.MatchStatsCarried = false;
        st.TeamAuthoredThisSession = false;
        st.WorldReady = true;
        st.WorldGateUntilTick = 0;
        st.PendingWorldCleanupIds.Clear();
        st.WorldSnapshotPending = false;
        st.WorldSnapshotDelivered = false;
        st.SuppressPlantSyncOnce = false;
    }
}
