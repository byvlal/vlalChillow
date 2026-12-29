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
        if (!TryPlanEdit(
                opcode, payload.AsSpan(bodyStart), ownerActorNr, fromOwner,
                out var offset, out var value, out var drop))
            return payload;
        if (drop)
            return null;
        var copy = (byte[])payload.Clone();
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
        if (!TryPlanEdit(
                opcode, body, ownerActorNr, fromOwner,
                out var offset, out var value, out var drop))
            return payload;
        if (drop)
            return null;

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

    private static bool TryPlanEdit(
        MatchOpcode opcode,
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        out int offset,
        out byte value,
        out bool drop)
    {
        drop = false;
        switch (opcode)
        {
            case MatchOpcode.SetProperty:
            case MatchOpcode.SetProperties:
            case MatchOpcode.SetInternalProperty:
                return TryPlanActorPropEdit(body, ownerActorNr, fromOwner, out offset, out value, out drop);
            case MatchOpcode.CreateWorldObject:
                return TryPlanCreateObjectEdit(body, ownerActorNr, fromOwner, out offset, out value);
            case MatchOpcode.WorldObjectRpc:
                return TryPlanRpcEdit(body, ownerActorNr, fromOwner, out offset, out value);
            case MatchOpcode.WorldObjectState:
                return TryPlanStateEdit(body, ownerActorNr, fromOwner, out offset, out value);
            default:
                return TryPlanActorEventEdit(body, ownerActorNr, fromOwner, out offset, out value);
        }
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

    private static bool TryPlanActorEventEdit(
        ReadOnlySpan<byte> body,
        byte ownerActorNr,
        bool fromOwner,
        out int offset,
        out byte value)
    {
        offset = 0;
        value = 0;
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
        if (actor != ownerActorNr)
            return false;
        value = MatchHostActor.ActorNr;
        return true;
    }
}
