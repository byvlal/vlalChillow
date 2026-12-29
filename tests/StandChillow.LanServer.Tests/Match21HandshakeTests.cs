using System.Text;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using Xunit;

namespace StandChillow.LanServer.Tests;

public sealed class Match21HandshakeTests
{
    private const string Token =
        "CLB143C7D41FAE30EB14F49B1678E3933C9_dac2313f130647fcb10c980fe6136cdc";

    private static byte[] BuildLive21Request(string token)
    {
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var w = new LobbyWriter();
        w.WriteByte(0);
        w.WriteByte((byte)MatchOpcode.FetchServerTimeRequest);
        w.WriteInt16(unchecked((short)Match21Handshake.ProtocolVersion21));
        w.WriteString(MatchAuth.AppId);
        w.WriteString("");
        w.WriteInt16(checked((short)tokenBytes.Length));
        w.WriteBytes(tokenBytes);
        return w.ToArray();
    }

    [Fact]
    public void Handshake21_DecodesTheLiveRequestLayout()
    {
        var packet = BuildLive21Request(Token);
        Assert.Equal(100, packet.Length);
        Assert.True(MatchCodec.TryOpenBody(
            packet, out _, out var opcode, out _, out var body));
        Assert.Equal(MatchOpcode.FetchServerTimeRequest, opcode);
        Assert.True(Match21Handshake.IsRequestBody(packet, 2));

        var reader = new LobbyReader(body);
        var request = Match21Handshake.ParseRequestBody(reader);

        Assert.Equal(Match21Handshake.ProtocolVersion21, request.ProtocolVersion);
        Assert.Equal(MatchAuth.AppId, request.AppId);
        Assert.Equal("", request.UserId);
        Assert.Equal(Token, request.AuthToken);
        Assert.Equal(0, reader.Remaining);
        Assert.Equal(HandshakeResult.Success, Match21Handshake.EvaluateRequest(request, false));
    }

    [Fact]
    public void BuildRequest_ProducesLive21Layout()
    {
        var packet = Match21Handshake.BuildRequest(MatchAuth.AppId, "probe-user");

        Assert.Equal(100, packet.Length);
        Assert.True(Match21Handshake.IsRequestBody(packet, 2));
        Assert.True(MatchCodec.TryOpenBody(packet, out _, out var opcode, out _, out var body));
        Assert.Equal(MatchOpcode.FetchServerTimeRequest, opcode);
        var request = Match21Handshake.ParseRequestBody(new LobbyReader(body));
        Assert.Equal(Match21Handshake.ProtocolVersion21, request.ProtocolVersion);
        Assert.Equal(MatchAuth.AppId, request.AppId);
        Assert.Equal("", request.UserId);
        Assert.Equal(68, request.AuthToken.Length);
    }

    [Fact]
    public void Handshake21_DoesNotClaim207Request()
    {
        var packet207 = MatchCodec.BuildHandshake207Request(MatchAuth.AppId, "", Token);
        Assert.False(Match21Handshake.IsRequestBody(packet207, 2));
    }

    [Fact]
    public void Handshake21Response_MatchesTheLive21HostWireLayout()
    {
        var response = Match21Handshake.BuildHandshake21Response(HandshakeResult.Success, 1623814);

        Assert.Equal(
            new byte[] { 4, 3, 6, 199, 24, 0, 0, 0, 0, 0, 0, 1 },
            response);
        Assert.True(MatchCodec.TryOpenBody(
            response, out _, out var opcode, out var serverTime, out var body));
        Assert.Equal(MatchOpcode.FetchServerTimeResponse, opcode);
        Assert.Equal(1623814, serverTime);
        Assert.Equal(
            HandshakeResult.Success,
            MatchCodec.ParseHandshakeResponseBody(new LobbyReader(body)));
    }

    [Fact]
    public void Handshake21RejectsNegativeTokenLength()
    {
        var w = new LobbyWriter();
        w.WriteInt16(unchecked((short)Match21Handshake.ProtocolVersion21));
        w.WriteString(MatchAuth.AppId);
        w.WriteString("");
        w.WriteInt16(-1);

        var reader = new LobbyReader(w.ToArray());
        var ex = Assert.Throws<InvalidDataException>(
            () => Match21Handshake.ParseRequestBody(reader));
        Assert.Contains("Bad 2.1 auth token length", ex.Message);
    }

    [Fact]
    public void Handshake21RejectsTruncatedToken()
    {
        var w = new LobbyWriter();
        w.WriteInt16(unchecked((short)Match21Handshake.ProtocolVersion21));
        w.WriteString(MatchAuth.AppId);
        w.WriteString("");
        w.WriteInt16(68);
        w.WriteBytes(Encoding.UTF8.GetBytes("CLBshort"));

        var reader = new LobbyReader(w.ToArray());
        var ex = Assert.Throws<InvalidDataException>(
            () => Match21Handshake.ParseRequestBody(reader));
        Assert.Contains("Bad byte length 68", ex.Message);
    }

    [Fact]
    public void Handshake21Evaluation_RejectsInvalidRequests()
    {
        var valid = new Handshake21RequestBody
        {
            ProtocolVersion = Match21Handshake.ProtocolVersion21,
            AppId = MatchAuth.AppId,
            UserId = "",
            AuthToken = Token,
        };

        Assert.Equal(HandshakeResult.Success, Match21Handshake.EvaluateRequest(valid, false));
        Assert.Equal(HandshakeResult.AlreadyAuthenticated, Match21Handshake.EvaluateRequest(valid, true));
        Assert.Equal(
            HandshakeResult.InvalidAppId,
            Match21Handshake.EvaluateRequest(valid with { AppId = "other.App" }, false));
        Assert.Equal(
            HandshakeResult.InvalidUserId,
            Match21Handshake.EvaluateRequest(valid with { AuthToken = "" }, false));
        Assert.Equal(
            HandshakeResult.InvalidProtocolVersion,
            Match21Handshake.EvaluateRequest(valid with { ProtocolVersion = 977 }, false));
    }
}
