using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using Xunit;

namespace StandChillow.LanServer.Tests;

public sealed class Match21WireTests
{
    [Fact]
    public void ToClient21_RoomInitReady_MatchesLiveFrame()
    {
        var canonical = MatchCodec.BuildRoomInitReady();
        var wire = Match21Wire.ToClient21(canonical);

        Assert.Equal(new byte[] { 0x08, 0x0F, 0x01, 0x00, 0x00, 0x00 }, wire);
    }

    [Fact]
    public void ToClient21_JoinRoomResponse_InsertsZeroFieldAndMapsFound()
    {
        var canonical = MatchCodec.BuildJoinRoomResponse(
            JoinRoomResult.Found, 0x0005200F, actorNr: 2, debugMessage: "Dedik");
        var wire = Match21Wire.ToClient21(canonical);

        Assert.Equal(canonical.Length + 4, wire.Length);
        Assert.Equal(0x0C, wire[0]);
        Assert.Equal((byte)MatchOpcode.JoinRoomResponse, wire[1]);
        Assert.Equal(new byte[] { 0x0F, 0x20, 0x05, 0x00 }, wire[2..6]);
        Assert.Equal(new byte[4], wire[6..10]);
        Assert.Equal(1, wire[10]);
        Assert.Equal(canonical[7..], wire[11..]);
    }

    [Theory]
    [InlineData(JoinRoomResult.Found, 1)]
    [InlineData(JoinRoomResult.RoomIsFull, 2)]
    [InlineData(JoinRoomResult.RoomNotFound, 8)]
    [InlineData(JoinRoomResult.InvalidCreateOptions, 10)]
    public void ToClient21_JoinRoomResponse_MapsResult(JoinRoomResult result, byte expected)
    {
        var canonical = MatchCodec.BuildJoinRoomResponse(result, 1234);
        var wire = Match21Wire.ToClient21(canonical);

        Assert.Equal(expected, wire[10]);
    }

    [Theory]
    [InlineData(MatchOpcode.ActorJoinedEvent)]
    [InlineData(MatchOpcode.ActorLeftEvent)]
    [InlineData(MatchOpcode.SetProperties)]
    [InlineData(MatchOpcode.SetProperty)]
    [InlineData(MatchOpcode.SetInternalProperty)]
    [InlineData(MatchOpcode.CreateWorldObject)]
    [InlineData(MatchOpcode.DestroyWorldObject)]
    [InlineData(MatchOpcode.ReCreateSceneManager)]
    [InlineData(MatchOpcode.WorldObjectRpc)]
    public void ToClient21_HostOperation_InsertsOneAfterLegacyPrefix(MatchOpcode opcode)
    {
        var canonical = new byte[]
        {
            0x04, (byte)opcode, 0x01, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0xAA, 0xBB,
        };
        var wire = Match21Wire.ToClient21(canonical);

        Assert.Equal(canonical.Length + 4, wire.Length);
        Assert.Equal(0x0C, wire[0]);
        Assert.Equal((byte)opcode, wire[1]);
        Assert.Equal(canonical[2..10], wire[2..10]);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 }, wire[10..14]);
        Assert.Equal(canonical[10..], wire[14..]);
    }

    [Theory]
    [InlineData((byte)MatchOpcode.WorldObjectState)]
    [InlineData((byte)MatchOpcode.CustomEvent)]
    [InlineData((byte)103)]
    public void ToClient21_NonTimeFrame_InsertsOneAfterOpcode(byte opcode)
    {
        var canonical = new byte[] { 0x00, opcode, 0x81, 0x00, 0x01, 0x02 };
        var wire = Match21Wire.ToClient21(canonical);

        Assert.Equal(0x08, wire[0]);
        Assert.Equal(opcode, wire[1]);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 }, wire[2..6]);
        Assert.Equal(canonical[2..], wire[6..]);
    }

    [Fact]
    public void ToClient21_CompressedFrame_InsertsBeforeCompressedBody()
    {
        var canonical = new byte[] { 0x02, 0x65, 0x10, 0x00, 0x00, 0x00, 0xAA, 0xBB };
        var wire = Match21Wire.ToClient21(canonical);

        Assert.Equal(0x0A, wire[0]);
        Assert.Equal(0x65, wire[1]);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 }, wire[2..6]);
        Assert.Equal(canonical[2..], wire[6..]);
    }

    [Fact]
    public void ToClient21_HandshakeAndServerTimeResponses_StayUnchanged()
    {
        var handshake = Match21Handshake.BuildHandshake21Response(HandshakeResult.Success, 10070);
        var serverTime = MatchCodec.BuildFetchServerTimeResponse(10070);

        Assert.Equal(handshake, Match21Wire.ToClient21(handshake));
        Assert.Equal(serverTime, Match21Wire.ToClient21(serverTime));
    }

    [Fact]
    public void ToClient21_Already21_ReturnsSameFrame()
    {
        var wire = Match21Wire.ToClient21(MatchCodec.BuildRoomInitReady());

        Assert.Same(wire, Match21Wire.ToClient21(wire));
    }

    [Fact]
    public void TryStripClientFrame_SetProperty_RestoresCanonical207()
    {
        var canonical = MatchCodec.BuildClientSetProperty(
            3, MatchRoomPropKeys.Team, LobbyVariant.FromByte(2));
        var wire = WrapClientFrame(canonical);

        Assert.True(Match21Wire.TryStripClientFrame(wire, out var stripped));
        Assert.Equal(canonical, stripped);
    }

    [Fact]
    public void TryStripClientFrame_HostOperation_RestoresCanonical207()
    {
        var canonical = MatchCodec.BuildSetProperty(
            4321, 2, "team", LobbyVariant.FromByte(1));
        var wire = Match21Wire.ToClient21(canonical);
        Assert.Equal(0x0C, wire[0]);

        Assert.True(Match21Wire.TryStripClientFrame(wire, out var stripped));
        Assert.Equal(canonical, stripped);
    }

    [Fact]
    public void TryStripClientFrame_JoinRoomResponse_RestoresResultAndCanonical207()
    {
        var canonical = MatchCodec.BuildJoinRoomResponse(
            JoinRoomResult.Found, 0x0005200F, actorNr: 2, debugMessage: "Dedik");
        var wire = Match21Wire.ToClient21(canonical);
        Assert.Equal(1, wire[10]);

        Assert.True(Match21Wire.TryStripClientFrame(wire, out var stripped));
        Assert.Equal(canonical, stripped);
    }

    [Fact]
    public void TryStripClientFrame_RoomInitReady_StripsLiveFrame()
    {
        var wire = new byte[] { 0x08, 0x0F, 0x01, 0x00, 0x00, 0x00 };

        Assert.True(Match21Wire.TryStripClientFrame(wire, out var stripped));
        Assert.Equal(new byte[] { 0x00, 0x0F }, stripped);
    }

    [Fact]
    public void TryStripClientFrame_CompressedFrame_RestoresCanonical207()
    {
        var canonical = new byte[] { 0x02, 0x65, 0x10, 0x00, 0x00, 0x00, 0xAA, 0xBB };
        var wire = Match21Wire.ToClient21(canonical);

        Assert.True(Match21Wire.TryStripClientFrame(wire, out var stripped));
        Assert.Equal(canonical, stripped);
    }

    [Fact]
    public void TryStripClientFrame_Canonical207_ReportsNoChange()
    {
        var canonical = MatchCodec.BuildSetProperty(
            4321, 2, "team", LobbyVariant.FromByte(1));

        Assert.False(Match21Wire.TryStripClientFrame(canonical, out var stripped));
        Assert.Same(canonical, stripped);
    }

    [Fact]
    public void TryStripClientFrame_ShortOrFlagless_ReportsNoChange()
    {
        var shortFrame = new byte[] { 0x08, 0x0F };
        var flagless = new byte[] { 0x00, 0x0F };

        Assert.False(Match21Wire.TryStripClientFrame(shortFrame, out var first));
        Assert.Same(shortFrame, first);
        Assert.False(Match21Wire.TryStripClientFrame(flagless, out var second));
        Assert.Same(flagless, second);
    }

    private static byte[] WrapClientFrame(byte[] canonical)
    {
        var wire = new byte[canonical.Length + 4];
        wire[0] = (byte)(canonical[0] | Match21Wire.FrameFlag);
        wire[1] = canonical[1];
        wire[2] = 0x01;
        Buffer.BlockCopy(canonical, 2, wire, 6, canonical.Length - 2);
        return wire;
    }
}
