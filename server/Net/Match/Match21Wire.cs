using System.Buffers.Binary;

namespace StandChillow.LanServer.Net.Match;

/// <summary>
/// Обрамление 2.1 Alpha 3: флаг 0x08 и лишний Int32 после заголовка/префикса.
/// Кадры 2.07 через этот класс не проходят.
/// </summary>
public static class Match21Wire
{
    public const byte FrameFlag = 0x08;
    private const int LivePrefixValue = 1;

    /// <summary>Кадр клиента 2.1 → канонический кадр 2.07; false, если флага 0x08 нет.</summary>
    public static bool TryStripClientFrame(byte[] payload, out byte[] canonical)
    {
        canonical = payload;
        if (payload.Length < 6 || (payload[0] & FrameFlag) == 0)
            return false;

        var flags = (MatchFrameFlags)(payload[0] & ~FrameFlag);
        var opcode = (MatchOpcode)payload[1];
        var fieldOffset = 2;
        if ((flags & MatchFrameFlags.HasServerTime) != 0)
        {
            fieldOffset += 4;
            if (MatchCodec.HasHostOperationPrefix(flags, opcode))
                fieldOffset += 4;
        }
        if (payload.Length < fieldOffset + 4)
            return false;

        canonical = new byte[payload.Length - 4];
        Buffer.BlockCopy(payload, 0, canonical, 0, fieldOffset);
        canonical[0] = (byte)flags;
        var tailLength = payload.Length - fieldOffset - 4;
        if (tailLength > 0)
            Buffer.BlockCopy(payload, fieldOffset + 4, canonical, fieldOffset, tailLength);
        if (opcode == MatchOpcode.JoinRoomResponse)
        {
            var resultOffset = (flags & MatchFrameFlags.HasServerTime) != 0 ? 6 : 2;
            if (canonical.Length > resultOffset)
                canonical[resultOffset] = UnmapJoinRoomResult(canonical[resultOffset]);
        }
        return true;
    }

    /// <summary>Канонический кадр хоста 2.07 → провод 2.1; ответы handshake/времени без изменений.</summary>
    public static byte[] ToClient21(byte[] payload)
    {
        if (payload.Length < 2 || (payload[0] & FrameFlag) != 0)
            return payload;

        var flags = (MatchFrameFlags)payload[0];
        var opcode = (MatchOpcode)payload[1];
        if (opcode is MatchOpcode.HandshakeResponse or MatchOpcode.FetchServerTimeResponse)
            return payload;

        if (MatchCodec.HasHostOperationPrefix(flags, opcode))
            return InsertField(payload, offset: 10, LivePrefixValue, flags);

        if ((flags & MatchFrameFlags.HasServerTime) != 0)
        {
            var wire = InsertField(payload, offset: 6, value: 0, flags);
            if (opcode == MatchOpcode.JoinRoomResponse && wire.Length > 10)
                wire[10] = MapJoinRoomResult(wire[10]);
            return wire;
        }

        return InsertField(payload, offset: 2, LivePrefixValue, flags);
    }

    private static byte[] InsertField(byte[] payload, int offset, int value, MatchFrameFlags flags)
    {
        if (payload.Length < offset)
            return payload;
        var wire = new byte[payload.Length + 4];
        Buffer.BlockCopy(payload, 0, wire, 0, offset);
        wire[0] = (byte)(flags | (MatchFrameFlags)FrameFlag);
        BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(offset, 4), value);
        var tailLength = payload.Length - offset;
        if (tailLength > 0)
            Buffer.BlockCopy(payload, offset, wire, offset + 4, tailLength);
        return wire;
    }

    private static byte MapJoinRoomResult(byte canonicalResult) =>
        canonicalResult == byte.MaxValue ? canonicalResult : (byte)(canonicalResult + 1);

    private static byte UnmapJoinRoomResult(byte clientResult) =>
        clientResult == byte.MinValue ? clientResult : (byte)(clientResult - 1);
}
