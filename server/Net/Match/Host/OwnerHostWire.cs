using K4os.Compression.LZ4;
using StandChillow.LanServer.Net.Match;

namespace StandChillow.LanServer.Net.Match.Host;

/// <summary>
/// Wire-легенда владельца комнаты: на проводе владелец — актор 1 (хост), а внутри
/// комнаты сервер остаётся прежним актором 1. Меняются только байты actor в кадрах
/// этого пира; общие рассылки и внутренние номера не трогаются.
/// </summary>
internal static class OwnerHostWire
{
    private const int AnchorLength = 6;
    private const byte StateAnchorLead = 0x4B;

    /// <summary>RX от владельца: его actor 1 → внутренний номер владельца.</summary>
    internal static byte[] RewriteFromOwner(byte[] payload, byte ownerActorNr) =>
        Rewrite(payload, ownerActorNr, fromOwner: true) ?? payload;

    /// <summary>
    /// TX владельцу: внутренний номер владельца → actor 1; identity-свойства сервера
    /// (actor 1) ему не показываем — <c>null</c> значит «не отправлять».
    /// </summary>
    internal static byte[]? RewriteForOwner(byte[] payload, byte ownerActorNr) =>
        Rewrite(payload, ownerActorNr, fromOwner: false);

    /// <summary>Владелец комнаты из панели: только положительный OwnerId и совпавший аккаунт.</summary>
    internal static bool IsRoomOwner(int roomOwnerId, int accountId) =>
        roomOwnerId > 0 && accountId == roomOwnerId;

    /// <summary>Строка лога 150/151 для владельца: opcode и полное тело кадра в hex.</summary>
    internal static string DescribeBotRequest(MatchOpcode opcode, byte[] payload)
    {
        var logged = MatchCodec.TryOpenBody(payload, out _, out _, out _, out var body)
            ? body
            : payload;
        return $"[owner-bot] op={(byte)opcode}({MatchCodec.OpcodeName(opcode)}) " +
               $"len={logged.Length} hex={Convert.ToHexString(logged)}";
    }

    /// <summary>
    /// Список акторов для gap владельца: синтетический Server (actor 1) заменяется
    /// владельцем, его внутренняя запись пропускается, остальные номера не меняются.
    /// </summary>
    internal static List<(byte Nr, string Name, string UserId)> LegendActorsForOwner(
        IReadOnlyList<(byte Nr, string Name, string UserId)> roomActors,
        byte ownerActorNr,
        string fallbackName,
        string fallbackUserId)
    {
        if (ownerActorNr <= MatchHostActor.ActorNr)
            return roomActors.ToList();

        var ownerName = fallbackName;
        var ownerUserId = fallbackUserId;
        foreach (var actor in roomActors)
        {
            if (actor.Nr != ownerActorNr)
                continue;
            ownerName = actor.Name;
            ownerUserId = actor.UserId;
            break;
        }

        var result = new List<(byte Nr, string Name, string UserId)>(roomActors.Count);
        var ownerPlaced = false;
        foreach (var actor in roomActors)
        {
            if (actor.Nr == ownerActorNr)
                continue;
            if (actor.Nr == MatchHostActor.ActorNr)
            {
                result.Add((MatchHostActor.ActorNr, ownerName, ownerUserId));
                ownerPlaced = true;
                continue;
            }
            result.Add(actor);
        }
        if (!ownerPlaced)
            result.Insert(0, (MatchHostActor.ActorNr, ownerName, ownerUserId));
        return result;
    }

    private static byte[]? Rewrite(byte[] payload, byte ownerActorNr, bool fromOwner)
    {
        if (ownerActorNr <= MatchHostActor.ActorNr)
            return payload;
        if (!MatchCodec.TryParseEnvelope(
                payload, out var flags, out var opcode, out _, out var bodyOffset))
            return payload;
        if (!IsRewritable(opcode) || (flags & MatchFrameFlags.IsEncrypted) != 0)
            return payload;
        if ((flags & MatchFrameFlags.IsCompressed) != 0)
            return RewriteCompressed(payload, opcode, bodyOffset, ownerActorNr, fromOwner);
        return RewritePlain(payload, flags, opcode, bodyOffset, ownerActorNr, fromOwner);
    }

    private static bool IsRewritable(MatchOpcode opcode) => opcode is
        MatchOpcode.SetProperty
        or MatchOpcode.SetProperties
        or MatchOpcode.SetInternalProperty
        or MatchOpcode.CreateWorldObject
        or MatchOpcode.WorldObjectRpc
        or MatchOpcode.WorldObjectState
        or MatchOpcode.ActorJoinedEvent
        or MatchOpcode.ActorLeftEvent;

    private static byte[]? RewritePlain(
        byte[] payload,
        MatchFrameFlags flags,
        MatchOpcode opcode,
        int bodyOffset,
        byte ownerActorNr,
        bool fromOwner)
    {
        var bodyStart = bodyOffset + (MatchCodec.HasHostOperationPrefix(flags, opcode) ? 4 : 0);
        if (bodyStart >= payload.Length)
            return payload;
        var edits = new List<(int Offset, byte Value)>(2);
        if (!TryPlanEdits(
                opcode, payload.AsSpan(bodyStart), ownerActorNr, fromOwner,
                edits, out var drop))
            return payload;
        if (drop)
            return null;
        var copy = (byte[])payload.Clone();
        foreach (var (offset, value) in edits)
            copy[bodyStart + offset] = value;
        return copy;
    }

    private static byte[]? RewriteCompressed(
        byte[] payload,
        MatchOpcode opcode,
        int bodyOffset,
        byte ownerActorNr,
        bool fromOwner)
    {
        if (!MatchCodec.TryOpenBody(payload, out _, out _, out _, out var body))
            return payload;
        var edits = new List<(int Offset, byte Value)>(2);
        if (!TryPlanEdits(opcode, body, ownerActorNr, fromOwner, edits, out var drop))
            return payload;
        if (drop)
            return null;

        foreach (var (offset, value) in edits)
            body[offset] = value;
        var compressed = new byte[LZ4Codec.MaximumOutputSize(body.Length)];
        var written = LZ4Codec.Encode(
            body, 0, body.Length, compressed, 0, compressed.Length, LZ4Level.L00_FAST);
        if (written <= 0)
            return payload;

        var headerLength = bodyOffset + 4;
        var result = new byte[headerLength + written];
        Buffer.BlockCopy(payload, 0, result, 0, headerLength);
        Buffer.BlockCopy(compressed, 0, result, headerLength, written);
        return result;
    }

    private static bool TryPlanEdits(
        MatchOpcode opcode,
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        List<(int Offset, byte Value)> edits,
        out bool drop)
    {
        drop = false;
        if (opcode is MatchOpcode.ActorJoinedEvent or MatchOpcode.ActorLeftEvent)
            return TryPlanActorEventEdits(opcode, body, ownerActorNr, fromOwner, edits);

        int offset = 0;
        byte value = 0;
        bool planned;
        if (opcode is MatchOpcode.SetProperty
            or MatchOpcode.SetProperties
            or MatchOpcode.SetInternalProperty)
        {
            planned = TryPlanActorPropEdit(
                body, ownerActorNr, fromOwner, out offset, out value, out drop);
        }
        else if (opcode == MatchOpcode.CreateWorldObject)
        {
            planned = TryPlanCreateObjectEdit(
                body, ownerActorNr, fromOwner, out offset, out value);
        }
        else if (opcode == MatchOpcode.WorldObjectRpc)
        {
            planned = TryPlanRpcEdit(
                body, ownerActorNr, fromOwner, out offset, out value);
        }
        else if (opcode == MatchOpcode.WorldObjectState)
        {
            planned = TryPlanStateEdit(
                body, ownerActorNr, fromOwner, out offset, out value);
        }
        else
        {
            return false;
        }

        if (!planned)
            return false;
        if (!drop)
            edits.Add((offset, value));
        return true;
    }

    private static bool TryPlanActorPropEdit(
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        out int offset,
        out byte value,
        out bool drop)
    {
        offset = 0;
        value = 0;
        drop = false;
        if (body.Length < 1)
            return false;
        var actor = body[0];
        if (fromOwner)
        {
            if (actor != MatchHostActor.ActorNr)
                return false;
            value = ownerActorNr;
            return true;
        }
        if (actor == MatchHostActor.ActorNr)
        {
            drop = true;
            return true;
        }
        if (actor != ownerActorNr)
            return false;
        value = MatchHostActor.ActorNr;
        return true;
    }

    private static bool TryPlanCreateObjectEdit(
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        out int offset,
        out byte value)
    {
        offset = 2;
        value = 0;
        if (body.Length < 3 || body[1] == 0)
            return false;
        var owner = body[2];
        if (fromOwner)
        {
            if (owner != MatchHostActor.ActorNr)
                return false;
            value = ownerActorNr;
            return true;
        }
        if (owner != ownerActorNr)
            return false;
        value = MatchHostActor.ActorNr;
        return true;
    }

    private static bool TryPlanRpcEdit(
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        out int offset,
        out byte value)
    {
        offset = 2;
        value = 0;
        if (body.Length < 3)
            return false;
        var rpcId = body[2];
        if (fromOwner)
        {
            if (rpcId != MatchHostActor.ActorNr)
                return false;
            value = ownerActorNr;
            return true;
        }
        if (rpcId != ownerActorNr)
            return false;
        value = MatchHostActor.ActorNr;
        return true;
    }

    private static bool TryPlanStateEdit(
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        out int offset,
        out byte value)
    {
        offset = 0;
        value = 0;
        var target = fromOwner ? (byte)MatchHostActor.ActorNr : ownerActorNr;
        for (var i = 0; i + AnchorLength <= body.Length; i++)
        {
            if (body[i] != StateAnchorLead
                || body[i + 1] != target
                || body[i + 2] != 0x01
                || body[i + 3] != 0xF1
                || body[i + 4] != 0xAA
                || body[i + 5] != 0x03)
                continue;
            offset = i + 1;
            value = fromOwner ? ownerActorNr : (byte)MatchHostActor.ActorNr;
            return true;
        }
        return false;
    }

    /// <summary>
    /// ActorJoined/LeftEvent: первый байт — актор события. У ActorLeftEvent есть ещё
    /// необязательный байт нового мастера (issue #53): его тоже переводим в систему id
    /// получателя, иначе владелец-легенда получит внутренний номер вместо своего actor 1.
    /// </summary>
    private static bool TryPlanActorEventEdits(
        MatchOpcode opcode,
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        List<(int Offset, byte Value)> edits)
    {
        if (body.Length < 1)
            return false;
        var before = edits.Count;
        MapActorEdit(0, body[0], ownerActorNr, fromOwner, edits);

        // Только у ActorLeftEvent после актора идёт nullable-bool + nullable-byte нового
        // мастера; в ActorJoinedEvent дальше лежат поля gak, их трогать нельзя.
        if (opcode == MatchOpcode.ActorLeftEvent)
        {
            var pos = 1;
            if (pos < body.Length)
                pos += body[pos] != 0 ? 2 : 1;
            if (pos + 1 < body.Length && body[pos] != 0)
                MapActorEdit(pos + 1, body[pos + 1], ownerActorNr, fromOwner, edits);
        }
        return edits.Count > before;
    }

    private static void MapActorEdit(
        int offset,
        byte actor,
        byte ownerActorNr,
        bool fromOwner,
        List<(int Offset, byte Value)> edits)
    {
        if (fromOwner)
        {
            if (actor == MatchHostActor.ActorNr)
                edits.Add((offset, ownerActorNr));
            return;
        }
        if (actor == ownerActorNr)
            edits.Add((offset, MatchHostActor.ActorNr));
    }
}
