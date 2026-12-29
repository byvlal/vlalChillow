using System.Buffers.Binary;
using System.Text;
using StandChillow.LanServer.Net.Lobby;

namespace StandChillow.LanServer.Net.Match;

/// <summary>Decoded 2.1 extended handshake body (after envelope).</summary>
public readonly struct Handshake21RequestBody
{
    public ushort ProtocolVersion { get; init; }
    public string AppId { get; init; }
    public string UserId { get; init; }
    public string AuthToken { get; init; }
}

/// <summary>
/// 2.1 Alpha 3 extended handshake (opcode 2): UInt16 LE protocol 8194,
/// AppId string, empty userId string, Int16 token length + CLB token.
/// Отдельный код от 2.07: 2.07 использует varint 977 и не меняется.
/// </summary>
public static class Match21Handshake
{
    public const ushort ProtocolVersion21 = 8194;
    private const byte ResponseAuthMethodRawUserId = 2;

    /// <summary>True when body starts with 2.1 protocol 8194 (02 20 little-endian).</summary>
    public static bool IsRequestBody(byte[] payload, int bodyOffset)
    {
        if (bodyOffset < 0 || payload.Length - bodyOffset < 2)
            return false;
        return BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(bodyOffset, 2))
            == ProtocolVersion21;
    }

    public static Handshake21RequestBody ParseRequestBody(LobbyReader r)
    {
        var protocolVersion = unchecked((ushort)r.ReadInt16());
        var appId = r.ReadString();
        var userId = r.ReadString();
        var tokenLength = r.ReadInt16();
        if (tokenLength < 0)
            throw new InvalidDataException($"Bad 2.1 auth token length {tokenLength}");
        var authToken = Encoding.UTF8.GetString(r.ReadBytes(tokenLength));
        return new Handshake21RequestBody
        {
            ProtocolVersion = protocolVersion,
            AppId = appId,
            UserId = userId,
            AuthToken = authToken,
        };
    }

    public static HandshakeResult EvaluateRequest(Handshake21RequestBody request, bool alreadyAuthenticated)
    {
        if (!MatchAuth.IsAcceptedAppId(request.AppId))
            return HandshakeResult.InvalidAppId;
        if (string.IsNullOrWhiteSpace(request.AuthToken))
            return HandshakeResult.InvalidUserId;
        if (request.ProtocolVersion != ProtocolVersion21)
            return HandshakeResult.InvalidProtocolVersion;
        if (alreadyAuthenticated)
            return HandshakeResult.AlreadyAuthenticated;
        return HandshakeResult.Success;
    }

    /// <summary>Probe-only 2.1 handshake request builder (protocol 8194 as UInt16 LE).</summary>
    public static byte[] BuildRequest(string appId, string userId, string? authToken = null)
    {
        authToken ??= $"CLB{LobbyAuth.Md5Hex(userId)}_{Guid.NewGuid():N}";
        var tokenBytes = Encoding.UTF8.GetBytes(authToken);
        var w = new LobbyWriter();
        w.WriteByte(0);
        w.WriteByte((byte)MatchOpcode.FetchServerTimeRequest);
        w.WriteInt16(unchecked((short)ProtocolVersion21));
        w.WriteString(appId);
        w.WriteString("");
        w.WriteInt16(checked((short)tokenBytes.Length));
        w.WriteBytes(tokenBytes);
        return w.ToArray();
    }

    /// <summary>
    /// Host response observed from a live 2.1 host:
    /// HasServerTime + opcode 3 + serverTime i32 + result i32 + authMethod(2) + success bool.
    /// </summary>
    public static byte[] BuildHandshake21Response(HandshakeResult result, int serverTime)
    {
        var w = new LobbyWriter();
        w.WriteByte((byte)MatchFrameFlags.HasServerTime);
        w.WriteByte((byte)MatchOpcode.FetchServerTimeResponse);
        w.WriteInt32(serverTime);
        w.WriteInt32((int)result);
        w.WriteByte(ResponseAuthMethodRawUserId);
        w.WriteBool(result == HandshakeResult.Success);
        return w.ToArray();
    }
}
