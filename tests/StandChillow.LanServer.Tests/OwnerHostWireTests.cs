using System.Buffers.Binary;
using K4os.Compression.LZ4;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using StandChillow.LanServer.Net.Match.Host;
using Xunit;

namespace StandChillow.LanServer.Tests;

public sealed class OwnerHostWireTests
{
    [Fact]
    public void OwnerSetPropertyActor1_IsRewrittenToInternalNumber_AndEchoedBackAs1()
    {
        var fromOwner = MatchCodec.BuildClientSetProperty(
            actorNr: 1, MatchRoomPropKeys.Team, LobbyVariant.FromByte((byte)MatchTeam.Tr));

        var rx = OwnerHostWire.RewriteFromOwner(fromOwner, ownerActorNr: 2);
        var parsedRx = ParseSetProperty(rx);
        Assert.Equal((byte)2, parsedRx.Actor);
        Assert.Equal(MatchRoomPropKeys.Team, parsedRx.Key);
        // Исходный массив не мутируется: другим пирам уходит их собственный кадр из состояния комнаты.
        Assert.Equal(1, ParseSetProperty(fromOwner).Actor);

        var tx = OwnerHostWire.RewriteForOwner(
            MatchCodec.BuildSetProperty(100, 2, MatchRoomPropKeys.Team, LobbyVariant.FromByte((byte)MatchTeam.Tr)),
            ownerActorNr: 2);
        Assert.NotNull(tx);
        Assert.Equal(1, ParseSetProperty(tx!).Actor);

        var other = MatchCodec.BuildSetProperty(
            100, 3, MatchRoomPropKeys.Team, LobbyVariant.FromByte((byte)MatchTeam.Tr));
        Assert.Same(other, OwnerHostWire.RewriteForOwner(other, ownerActorNr: 2));
    }

    [Fact]
    public void ServerIdentityProperties_AreDroppedForOwnerOnly()
    {
        var uid = MatchCodec.BuildSetProperty(
            100, 1, MatchRoomPropKeys.Uid, LobbyVariant.FromString("Server"));
        var nick = MatchCodec.BuildSetInternalProperty(
            100, 1, MatchCodec.InternalPropNick, LobbyVariant.FromString("Server"));
        var bag = MatchCodec.BuildSetProperties(
            100, 1, [(MatchRoomPropKeys.Team, LobbyVariant.FromByte((byte)MatchTeam.Spectator))]);

        Assert.Null(OwnerHostWire.RewriteForOwner(uid, ownerActorNr: 2));
        Assert.Null(OwnerHostWire.RewriteForOwner(nick, ownerActorNr: 2));
        Assert.Null(OwnerHostWire.RewriteForOwner(bag, ownerActorNr: 2));

        var roomProps = MatchCodec.BuildSetProperties(
            100, 0, [(MatchRoomPropKeys.C2, LobbyVariant.FromByte(10))]);
        Assert.Same(roomProps, OwnerHostWire.RewriteForOwner(roomProps, ownerActorNr: 2));
    }

    [Fact]
    public void WorldObjectActorFields_AreAliasedOnlyForOwner()
    {
        var cwo = MatchCodec.BuildCreateWorldObject(
            100, WorldObjectKind.Entity, 129, "Tr_Tr", 101, ownerActorNr: 2);
        var txCwo = OwnerHostWire.RewriteForOwner(cwo, ownerActorNr: 2);
        Assert.NotNull(txCwo);
        Assert.Equal(1, ParseCwoOwner(txCwo!));

        var clientCwo = MatchCodec.BuildClientCreateWorldObject(
            WorldObjectKind.Entity, 129, "Tr_Tr", 101, ownerActorNr: 1);
        Assert.Equal(2, ParseCwoOwner(OwnerHostWire.RewriteFromOwner(clientCwo, ownerActorNr: 2)));

        var rpc = MatchCodec.BuildWorldObjectRpc(
            100, 129, rpcId: 2, gaaTarget: 4, field: 2, timeValue: 1.0);
        var txRpc = OwnerHostWire.RewriteForOwner(rpc, ownerActorNr: 2);
        Assert.NotNull(txRpc);
        Assert.Equal(1, ParseRpcActor(txRpc!));

        var spawnTail = MatchCodec.BuildWorldObjectRpc(
            100, 129, rpcId: 1, gaaTarget: 4, field: 2, timeValue: 1.0);
        Assert.Same(spawnTail, OwnerHostWire.RewriteForOwner(spawnTail, ownerActorNr: 2));

        var clientRpc = ToClientFrame(MatchCodec.BuildWorldObjectRpc(
            100, 129, rpcId: 1, gaaTarget: 4, field: 2, timeValue: 1.0));
        Assert.Equal(2, ParseRpcActor(OwnerHostWire.RewriteFromOwner(clientRpc, ownerActorNr: 2)));
    }

    [Fact]
    public void CompressedOwnerFrame_IsDecodedRewrittenAndReencoded()
    {
        var plain = MatchCodec.BuildClientSetProperty(
            1, MatchRoomPropKeys.Uid, LobbyVariant.FromString("Offline"));
        Assert.True(MatchCodec.TryOpenBody(plain, out _, out _, out _, out var body));
        var compressed = new byte[LZ4Codec.MaximumOutputSize(body.Length)];
        var written = LZ4Codec.Encode(
            body, 0, body.Length, compressed, 0, compressed.Length, LZ4Level.L00_FAST);
        Assert.True(written > 0);

        var frame = new byte[2 + 4 + written];
        frame[0] = (byte)MatchFrameFlags.IsCompressed;
        frame[1] = (byte)MatchOpcode.SetProperty;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2, 4), body.Length);
        Buffer.BlockCopy(compressed, 0, frame, 6, written);

        var rx = OwnerHostWire.RewriteFromOwner(frame, ownerActorNr: 2);
        Assert.NotSame(frame, rx);
        var parsed = ParseSetProperty(rx);
        Assert.Equal((byte)2, parsed.Actor);
        Assert.Equal(MatchRoomPropKeys.Uid, parsed.Key);
        Assert.Equal("Offline", parsed.Value.String);
    }

    [Fact]
    public void StateAnchor_UsesOwnerAlias_AndSurvivesStateInteropTranslation()
    {
        var raw = LoadStateFixture("21_full18_f32b0.bin");
        var anchor = FindAnchor(raw, actor: 2);
        Assert.True(anchor > 0);
        raw[anchor + 1] = 1; // владелец на проводе подписан actor 1

        var rx = OwnerHostWire.RewriteFromOwner(raw, ownerActorNr: 2);
        Assert.Equal(2, rx[anchor + 1]);
        Assert.True(StateInterop.TryTranslate(rx, fromClient21: true, toClient21: false, out var translated));
        var translatedAnchor = FindAnchor(translated, actor: 2);
        Assert.True(translatedAnchor > 0);

        var tx = OwnerHostWire.RewriteForOwner(translated, ownerActorNr: 2);
        Assert.NotNull(tx);
        Assert.Equal(1, tx![translatedAnchor + 1]);
    }

    [Fact]
    public void LegendActors_ReplaceServerSlotWithOwner_KeepOtherNumbers()
    {
        var roomActors = new List<(byte Nr, string Name, string UserId)>
        {
            (1, "Server", "Server"),
            (2, "Owner", "uid-owner"),
            (3, "Other", "uid-other"),
        };

        var legend = OwnerHostWire.LegendActorsForOwner(roomActors, 2, "fallback", "fallback-uid");

        Assert.Equal(
            new (byte Nr, string Name, string UserId)[]
            {
                (1, "Owner", "uid-owner"),
                (3, "Other", "uid-other"),
            },
            legend);
        Assert.Equal(3, roomActors.Count);
        Assert.Equal("Server", roomActors[0].Name);

        var unchanged = OwnerHostWire.LegendActorsForOwner(roomActors, 1, "fallback", "fallback-uid");
        Assert.Equal(roomActors, unchanged);
    }

    [Fact]
    public void HostLegend_IsIndependentOfClientVersion()
    {
        var owner21 = new MatchPeerState { IsHostLegend = true, ActorNr = 2, IsClient21 = true };
        var owner207 = new MatchPeerState { IsHostLegend = true, ActorNr = 2, IsClient21 = false };
        var guest = new MatchPeerState { ActorNr = 3, IsClient21 = true };
        var serverSlot = new MatchPeerState { IsHostLegend = true, ActorNr = 1 };

        Assert.True(owner21.IsOwnerLegend);
        Assert.True(owner207.IsOwnerLegend);
        Assert.False(guest.IsOwnerLegend);
        Assert.False(serverSlot.IsOwnerLegend);
    }

    [Fact]
    public void RoomOwner_RequiresPositiveOwnerAndMatchingAccount()
    {
        Assert.True(OwnerHostWire.IsRoomOwner(42, 42));
        Assert.False(OwnerHostWire.IsRoomOwner(42, 43));
        Assert.False(OwnerHostWire.IsRoomOwner(0, 0));
        Assert.False(OwnerHostWire.IsRoomOwner(0, 42));
    }

    [Fact]
    public void Reconnect_ClearsOwnerLegendOnOldSocket()
    {
        var room = new MatchRoom
        {
            PasswordKey = "room#1",
            RoomId = "lobby",
            IsPanelRoom = true,
            OwnerId = 42,
        };
        var oldState = new MatchPeerState
        {
            Room = room,
            ActorNr = 2,
            IsHostLegend = true,
            UserId = "old-uid",
        };
        var newState = new MatchPeerState { UserId = "new-uid", IdentityKey = "key" };

        MatchReconnect.Adopt(room, newState, oldState, actorNr: 2);

        Assert.False(oldState.IsHostLegend);
        Assert.Equal((byte)0, oldState.ActorNr);
        Assert.Null(oldState.Room);
        Assert.Equal((byte)2, newState.ActorNr);
        Assert.Same(room, newState.Room);
    }

    [Fact]
    public void StateRewrite_OnlyTouchesOwnersAnchor()
    {
        static byte[] Frame(params byte[] actorBytes)
        {
            var body = new byte[actorBytes.Length * 6];
            for (var i = 0; i < actorBytes.Length; i++)
            {
                var at = i * 6;
                body[at] = 0x4B;
                body[at + 1] = actorBytes[i];
                body[at + 2] = 0x01;
                body[at + 3] = 0xF1;
                body[at + 4] = 0xAA;
                body[at + 5] = 0x03;
            }
            var frame = new byte[2 + body.Length];
            frame[1] = (byte)MatchOpcode.WorldObjectState;
            Buffer.BlockCopy(body, 0, frame, 2, body.Length);
            return frame;
        }

        var tx = OwnerHostWire.RewriteForOwner(Frame(2, 3), ownerActorNr: 2);
        Assert.NotNull(tx);
        Assert.Equal(1, tx![2 + 1]);
        Assert.Equal(3, tx[2 + 6 + 1]);

        var rx = OwnerHostWire.RewriteFromOwner(Frame(1, 3), ownerActorNr: 2);
        Assert.Equal(2, rx[2 + 1]);
        Assert.Equal(3, rx[2 + 6 + 1]);
    }

    [Fact]
    public void BotRequestLog_ContainsOpcodeAndFullBodyHex()
    {
        var create = new byte[] { 0, 150, 0xDE, 0xAD, 0xBE, 0xEF };
        Assert.Equal(
            "[owner-bot] op=150(CreateBotActorRequest) len=4 hex=DEADBEEF",
            OwnerHostWire.DescribeBotRequest(MatchOpcode.CreateBotActorRequest, create));

        var remove = new byte[] { 0, 151, 0x01, 0x02 };
        Assert.Equal(
            "[owner-bot] op=151(RemoveBotActorRequest) len=2 hex=0102",
            OwnerHostWire.DescribeBotRequest(MatchOpcode.RemoveBotActorRequest, remove));
    }

    private static (byte Actor, string Key, LobbyVariant Value) ParseSetProperty(byte[] frame)
    {
        Assert.True(MatchCodec.TryOpenBody(frame, out _, out var op, out _, out var body));
        Assert.Equal(MatchOpcode.SetProperty, op);
        var parsed = MatchCodec.ParseSetPropertyBody(new LobbyReader(body));
        return (parsed.ActorNr, parsed.Key, parsed.Value);
    }

    private static byte ParseCwoOwner(byte[] frame)
    {
        Assert.True(MatchCodec.TryOpenBody(frame, out _, out var op, out _, out var body));
        Assert.Equal(MatchOpcode.CreateWorldObject, op);
        var parsed = MatchCodec.ParseCreateWorldObjectBody(new LobbyReader(body));
        Assert.NotNull(parsed.OwnerActorNr);
        return parsed.OwnerActorNr!.Value;
    }

    private static byte ParseRpcActor(byte[] frame)
    {
        Assert.True(MatchCodec.TryOpenBody(frame, out _, out var op, out _, out var body));
        Assert.Equal(MatchOpcode.WorldObjectRpc, op);
        return MatchCodec.ParseWorldObjectRpcBody(new LobbyReader(body)).RpcId;
    }

    private static byte[] ToClientFrame(byte[] hostFrame)
    {
        Assert.True(MatchCodec.TryOpenBody(hostFrame, out _, out var op, out _, out var body));
        var frame = new byte[2 + body.Length];
        frame[0] = (byte)MatchFrameFlags.None;
        frame[1] = (byte)op;
        Buffer.BlockCopy(body, 0, frame, 2, body.Length);
        return frame;
    }

    private static int FindAnchor(ReadOnlySpan<byte> raw, byte actor)
    {
        for (var i = 0; i + 6 <= raw.Length; i++)
        {
            if (raw[i] == 0x4B
                && raw[i + 1] == actor
                && raw[i + 2] == 0x01
                && raw[i + 3] == 0xF1
                && raw[i + 4] == 0xAA
                && raw[i + 5] == 0x03)
                return i;
        }
        return -1;
    }

    private static byte[] LoadStateFixture(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "server")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(
            dir!.FullName, "tests", "StandChillow.LanServer.Tests", "fixtures", "state-interop", file);
        Assert.True(File.Exists(path), $"fixture missing: {path}");
        return File.ReadAllBytes(path);
    }
}
