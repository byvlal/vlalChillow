using StandChillow.LanServer.Net.Lobby;

namespace StandChillow.LanServer.Net.Match;

/// <summary>
/// 2.1 Alpha 3 JoinRoomRequest: flags 0x08 + four bytes before the usual body
/// (room string, mode, password, hasCreateOptions). Separate from 2.07.
/// </summary>
public static class Match21JoinRoom
{
    public const byte RequestFrameFlag = 0x08;

    /// <summary>2.1 Alpha 3 sends this int32 right after the opcode before the room body.</summary>
    public const int LivePrefixValue = 1;

    public static byte[] BuildRequest(
        string roomId,
        JoinRoomMode mode = JoinRoomMode.JoinOnly,
        string? password = null)
    {
        password ??= GameMatchHost.LanCreateRoomPasswordKey;
        var w = new LobbyWriter();
        w.WriteByte(RequestFrameFlag);
        w.WriteByte((byte)MatchOpcode.JoinRoomRequest);
        w.WriteInt32(LivePrefixValue);
        w.WriteString(roomId);
        w.WriteByte((byte)mode);
        w.WriteString(password);
        w.WriteBool(false);
        return w.ToArray();
    }

    public static JoinRoomRequestBody ParseRequestBody(LobbyReader r)
    {
        _ = r.ReadInt32();
        var room = r.ReadString();
        var mode = (JoinRoomMode)r.ReadByte();
        var password = r.ReadString();
        var hasCreateOptions = r.ReadBool();
        return new JoinRoomRequestBody
        {
            Room = room,
            Mode = mode,
            Password = password,
            HasCreateOptions = hasCreateOptions,
        };
    }
}
