using StandChillow.LanServer.Net.Match;
using Xunit;

namespace StandChillow.LanServer.Tests;

public sealed class Match21JoinRoomTests
{
    [Fact]
    public void ParsesLive21JoinRoomRequest()
    {
        var packet = new byte[]
        {
            0x08, 0x0A, 0x01, 0x00, 0x00, 0x00,
            0x08, 0xD0, 0xB2, 0xD0, 0xBB, 0xD0, 0xB0, 0xD0, 0xBB,
            0x00, 0x05, 0x44, 0x65, 0x64, 0x69, 0x6B, 0x00,
        };

        Assert.True(MatchCodec.TryParseEnvelope(
            packet, out var flags, out var opcode, out _, out var bodyOffset));
        Assert.Equal((MatchFrameFlags)Match21JoinRoom.RequestFrameFlag, flags);
        Assert.Equal(MatchOpcode.JoinRoomRequest, opcode);

        var reader = new StandChillow.LanServer.Net.Lobby.LobbyReader(
            packet.AsSpan(bodyOffset));
        var req = Match21JoinRoom.ParseRequestBody(reader);

        Assert.Equal("влал", req.Room);
        Assert.Equal(JoinRoomMode.JoinOnly, req.Mode);
        Assert.Equal("Dedik", req.Password);
        Assert.False(req.HasCreateOptions);
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void BuildsLive21JoinRoomRequest()
    {
        var packet = Match21JoinRoom.BuildRequest("влал", JoinRoomMode.JoinOnly, "Dedik");
        Assert.Equal(
            "080a0100000008d0b2d0bbd0b0d0bb0005446564696b00",
            Convert.ToHexString(packet).ToLowerInvariant());
    }
}
