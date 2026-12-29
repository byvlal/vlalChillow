namespace StandChillow.LanServer.Net.Match.Host;

/// <summary>
/// Issue #53: мастер-клиент комнаты для гранат. В отличие от <see cref="MatchRoom.OwnerId"/>
/// (владелец комнаты из панели, нужен только для легенды actor 1), мастер — первый живой
/// вошедший человек по порядку <see cref="MatchRoom.Actors"/>. Его клиент считает взрывы и
/// присылает <c>GrenadeManager field=2</c>; остальное (раунды, таймеры, счёт, смерти) — сервер.
/// </summary>
internal static class MatchMaster
{
    /// <summary>У актора есть живой сокет в этой комнате (призрак без пира — не живой).</summary>
    public static bool IsLiveActor(MatchRoom room, byte actorNr, IEnumerable<MatchPeerState> peers)
    {
        if (actorNr <= MatchHostActor.ActorNr)
            return false;
        foreach (var st in peers)
        {
            if (ReferenceEquals(st.Room, room) && st.ActorNr == actorNr)
                return true;
        }
        return false;
    }

    /// <summary>Первый живой человек по порядку входа; 0 — живых людей нет.</summary>
    public static byte FirstLiveActor(MatchRoom room, IEnumerable<MatchPeerState> peers)
    {
        foreach (var actor in room.Actors)
        {
            if (IsLiveActor(room, actor.Nr, peers))
                return actor.Nr;
        }
        return 0;
    }

    /// <summary>
    /// Вход/реконнект: живого мастера не меняем (реконнект того же актора его сохраняет);
    /// если мастера нет или он остался призраком — выбрать первого живого по порядку входа.
    /// </summary>
    public static byte EnsureMaster(
        MatchRoom room, IEnumerable<MatchPeerState> peers, string? reason = null)
    {
        if (room.MasterActorNr != 0 && IsLiveActor(room, room.MasterActorNr, peers))
            return room.MasterActorNr;

        var previous = room.MasterActorNr;
        room.MasterActorNr = FirstLiveActor(room, peers);
        if (room.MasterActorNr != 0)
        {
            var from = previous == 0 ? "0" : FormatActor(room, previous);
            Console.WriteLine(
                $"[master] назначен {FormatActor(room, room.MasterActorNr)} " +
                $"(было {from}) reason={reason ?? "join"}");
        }
        else if (previous != 0)
        {
            Console.WriteLine(
                $"[master] сброшен {FormatActor(room, previous)} → 0 (живых не осталось) " +
                $"reason={reason ?? "join"}");
        }
        return room.MasterActorNr;
    }

    /// <summary>
    /// Актор удалён из комнаты. Если ушёл мастер — мгновенно передать следующему живому
    /// по порядку входа; если ушёл не мастер — мастера не менять.
    /// </summary>
    /// <returns>Внутренний actor nr нового мастера, если мастер сменился и он есть; иначе null.</returns>
    public static byte? OnActorRemoved(
        MatchRoom room, byte removedActorNr, IEnumerable<MatchPeerState> peers,
        string? removedName = null, string? reason = null)
    {
        if (room.MasterActorNr != removedActorNr)
            return null;

        var next = FirstLiveActor(room, peers);
        room.MasterActorNr = next;
        var left = FormatActor(room, removedActorNr, removedName);
        var why = reason ?? "leave";
        if (next != 0)
        {
            Console.WriteLine(
                $"[master] смена: {left} → {FormatActor(room, next)} reason={why}");
        }
        else
        {
            Console.WriteLine(
                $"[master] смена: {left} → 0 (живых не осталось) reason={why}");
        }
        return next != 0 ? next : null;
    }

    private static string FormatActor(MatchRoom room, byte actorNr, string? fallbackName = null)
    {
        var name = fallbackName;
        if (string.IsNullOrEmpty(name))
            name = room.Actors.FirstOrDefault(actor => actor.Nr == actorNr).Name;
        if (string.IsNullOrEmpty(name))
            return $"actor={actorNr}";
        return $"actor={actorNr} '{name}'";
    }

    /// <summary>
    /// Wire-id мастера в системе акторов этого получателя: владелец-легенда видит себя
    /// актором 1 (<see cref="OwnerHostWire"/>), остальные — внутренним номером мастера.
    /// </summary>
    public static byte WireActorForPeer(MatchPeerState? recipient, byte masterActorNr)
    {
        if (masterActorNr == 0)
            return 0;
        if (recipient is { IsOwnerLegend: true } && recipient.ActorNr == masterActorNr)
            return MatchHostActor.ActorNr;
        return masterActorNr;
    }

    /// <summary>Канонический ActorLeftEvent с необязательным байтом нового мастера.</summary>
    public static byte[] BuildActorLeftEvent(int serverTime, byte actorNr, byte? newMasterActorNr) =>
        MatchCodec.BuildActorLeftEvent(serverTime, actorNr, optionalByte: newMasterActorNr);
}
