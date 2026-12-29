using StandChillow.LanServer.Net;
using StandChillow.LanServer.Net.Match;
using StandChillow.LanServer.Net.Match.Host;
using StandChillow.LanServer.Net.Lobby;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Issue #53: выбор мастера комнаты для гранат (первый живой вошедший человек по порядку
/// входа; уход мастера — сразу следующему; реконнект/рематч/пустая комната) и провод
/// начального мастера (trailing byte gap) и live-смены (optional byte ActorLeftEvent)
/// для 2.1/2.07 и владельца-легенды actor 1.
/// </summary>
public sealed class MatchMasterTests
{
    [Fact]
    public void FirstLiveActor_UsesEntryOrder_SkipsGhosts_NotMinActor()
    {
        var room = NewRoom((5, "First"), (3, "Second"), (7, "Ghost"));
        var peers = new List<MatchPeerState>
        {
            Peer(room, 5),
            Peer(room, 3),
        };

        Assert.Equal((byte)5, MatchMaster.FirstLiveActor(room, peers));
        Assert.Equal((byte)5, MatchMaster.EnsureMaster(room, peers));

        peers.Add(Peer(room, 3));
        Assert.Equal((byte)5, MatchMaster.EnsureMaster(room, peers));
    }

    [Fact]
    public void MasterLeaves_NextLiveByEntryOrder_GetsMasterImmediately()
    {
        var room = NewRoom((5, "First"), (3, "Second"));
        var peers = new List<MatchPeerState> { Peer(room, 5), Peer(room, 3) };
        Assert.Equal((byte)5, MatchMaster.EnsureMaster(room, peers));

        room.Actors.RemoveAll(a => a.Nr == 5);
        peers.RemoveAll(p => p.ActorNr == 5);

        Assert.Equal((byte)3, MatchMaster.OnActorRemoved(room, 5, peers));
        Assert.Equal((byte)3, room.MasterActorNr);
    }

    [Fact]
    public void NonMasterLeaves_MasterDoesNotChange()
    {
        var room = NewRoom((2, "Master"), (3, "Guest"));
        var peers = new List<MatchPeerState> { Peer(room, 2), Peer(room, 3) };
        Assert.Equal((byte)2, MatchMaster.EnsureMaster(room, peers));

        room.Actors.RemoveAll(a => a.Nr == 3);
        peers.RemoveAll(p => p.ActorNr == 3);

        Assert.Null(MatchMaster.OnActorRemoved(room, 3, peers));
        Assert.Equal((byte)2, room.MasterActorNr);
    }

    [Fact]
    public void MasterLeaves_GhostIsSkipped_NextLiveGetsMaster()
    {
        var room = NewRoom((2, "Master"), (3, "Ghost"), (4, "Live"));
        var peers = new List<MatchPeerState> { Peer(room, 2), Peer(room, 4) };
        Assert.Equal((byte)2, MatchMaster.EnsureMaster(room, peers));

        room.Actors.RemoveAll(a => a.Nr == 2);
        peers.RemoveAll(p => p.ActorNr == 2);

        Assert.Equal((byte)4, MatchMaster.OnActorRemoved(room, 2, peers));
    }

    [Fact]
    public void EmptyRoom_HasNoMaster_AndNextJoinBecomesMaster()
    {
        var room = NewRoom();
        var peers = new List<MatchPeerState>();
        Assert.Equal((byte)0, MatchMaster.EnsureMaster(room, peers));

        room.Actors.Add((9, "New", "uid-9"));
        var newPeer = Peer(room, 9);
        peers.Add(newPeer);
        Assert.Equal((byte)9, MatchMaster.EnsureMaster(room, peers));
    }

    [Fact]
    public void ReconnectSameActor_KeepsMaster()
    {
        var room = NewRoom((2, "Master"), (3, "Guest"));
        var oldMaster = Peer(room, 2);
        var guest = Peer(room, 3);
        var peers = new List<MatchPeerState> { oldMaster, guest };
        Assert.Equal((byte)2, MatchMaster.EnsureMaster(room, peers));

        var newMasterState = new MatchPeerState { UserId = "new-uid", IdentityKey = "key" };
        MatchReconnect.Adopt(room, newMasterState, oldMaster, actorNr: 2);
        peers.Remove(oldMaster);
        peers.Add(newMasterState);

        Assert.Equal((byte)2, MatchMaster.EnsureMaster(room, peers));
        Assert.Equal((byte)2, room.MasterActorNr);
    }

    [Fact]
    public void RematchFreshRoom_StartsWithoutMaster()
    {
        var oldRoom = NewRoom((2, "OldMaster"));
        var oldPeers = new List<MatchPeerState> { Peer(oldRoom, 2) };
        Assert.Equal((byte)2, MatchMaster.EnsureMaster(oldRoom, oldPeers));

        var freshRoom = NewRoom((4, "Fresh"));
        var freshPeers = new List<MatchPeerState> { Peer(freshRoom, 4) };
        Assert.Equal((byte)0, freshRoom.MasterActorNr);
        Assert.Equal((byte)4, MatchMaster.EnsureMaster(freshRoom, freshPeers));
    }

    [Theory]
    [InlineData(true, 2, 2, 1)]
    [InlineData(true, 2, 3, 3)]
    [InlineData(false, 2, 2, 2)]
    [InlineData(false, 3, 2, 2)]
    public void WireActorForPeer_MapsOwnerLegendSelfToActor1(
        bool recipientIsOwnerLegend, byte recipientActor, byte masterActor, byte expectedWire)
    {
        var recipient = new MatchPeerState
        {
            ActorNr = recipientActor,
            IsHostLegend = recipientIsOwnerLegend,
        };
        Assert.Equal(expectedWire, MatchMaster.WireActorForPeer(recipient, masterActor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JoinRoomResponseGap_TrailingByteIsMasterWireActor_For207And21(bool client21)
    {
        var canonical = BuildJoinResponse(wireMaster: 3);
        Assert.Equal((byte)3, canonical[^2]);

        var wire = client21 ? Match21Wire.ToClient21(canonical) : canonical;
        Assert.Equal((byte)3, wire[^2]);
        if (client21)
        {
            Assert.Equal(0x0C, wire[0]);
            Assert.Equal(1, wire[10]); // Found 0→1 в 2.1-обрамлении
        }
    }

    [Fact]
    public void OwnerLegendAsMaster_ReceivesActor1AsTrailingByte_OthersInternal()
    {
        var ownerRecipient = new MatchPeerState { ActorNr = 2, IsHostLegend = true };
        var guestRecipient = new MatchPeerState { ActorNr = 3 };
        const byte masterActor = 2;

        var ownerWire = MatchMaster.WireActorForPeer(ownerRecipient, masterActor);
        var guestWire = MatchMaster.WireActorForPeer(guestRecipient, masterActor);

        Assert.Equal((byte)1, ownerWire);
        Assert.Equal((byte)2, guestWire);
        Assert.Equal((byte)1, BuildJoinResponse(ownerWire)[^2]);
        Assert.Equal((byte)2, BuildJoinResponse(guestWire)[^2]);
    }

    [Fact]
    public void ActorLeftEvent_OptionalNewMaster_IsPerPeerIncludingOwnerLegendAnd21()
    {
        const byte oldActor = 2;
        const byte newMasterInternal = 4;
        var canonical = MatchMaster.BuildActorLeftEvent(1234, oldActor, newMasterInternal);

        var ownerLegend = new MatchPeerState { ActorNr = newMasterInternal, IsHostLegend = true };
        var guest = new MatchPeerState { ActorNr = 3 };

        var owner207 = OwnerHostWire.RewriteForOwner(canonical, ownerLegend.ActorNr);
        Assert.NotNull(owner207);
        Assert.Equal((oldActor, (byte?)1), ParseActorLeft(owner207!));
        Assert.Equal((oldActor, (byte?)4), ParseActorLeft(canonical));

        var owner21 = Match21Wire.ToClient21(owner207!);
        Assert.True(Match21Wire.TryStripClientFrame(owner21, out var strippedOwner));
        Assert.Equal((oldActor, (byte?)1), ParseActorLeft(strippedOwner));

        var guest21 = Match21Wire.ToClient21(canonical);
        Assert.True(Match21Wire.TryStripClientFrame(guest21, out var strippedGuest));
        Assert.Equal((oldActor, (byte?)4), ParseActorLeft(strippedGuest));

        // Не-мастер ушёл — optional byte нового мастера отсутствует.
        var nonMasterLeft = MatchMaster.BuildActorLeftEvent(1234, guest.ActorNr, null);
        Assert.Equal((guest.ActorNr, (byte?)null), ParseActorLeft(nonMasterLeft));
    }

    [Fact]
    public void ActorLeftEvent_WithoutNewMaster_HasNoOptionalByte()
    {
        var frame = MatchMaster.BuildActorLeftEvent(99, 2, null);
        Assert.Equal(((byte)2, (byte?)null), ParseActorLeft(frame));
    }

    [Fact]
    public void ActorLeftEvent_WithOptionalBool_StillFindsNewMaster()
    {
        var frame = MatchCodec.BuildActorLeftEvent(
            123, actorNr: 2, optionalBool: true, optionalByte: 4);

        var rewritten = OwnerHostWire.RewriteForOwner(frame, ownerActorNr: 4);

        Assert.NotNull(rewritten);
        Assert.Equal(((byte)2, (byte?)1), ParseActorLeft(rewritten!));
    }

    [Fact]
    public void ActorLeftEvent_OptionalNewMaster_WireLayout_HasPresenceAndValue()
    {
        var frame = MatchMaster.BuildActorLeftEvent(123, 2, 4);
        Assert.True(MatchCodec.TryOpenBody(frame, out _, out _, out _, out var body));

        Assert.Equal(new byte[] { 2, 0, 1, 4 }, body);
    }

    [Fact]
    public void ActorJoinedEvent_DoesNotRewriteLaterPayloadBytes()
    {
        var joined = MatchCodec.BuildActorJoinedEvent(123, new MatchGapActor
        {
            ActorNr = 1,
            Name = "A\u0002B",
            UserId = "uid\u0002x",
            Props = null,
            Flag = false,
        });
        var originalBody = BodyOf(joined);

        var rewritten = OwnerHostWire.RewriteFromOwner(joined, ownerActorNr: 2);

        Assert.NotNull(rewritten);
        Assert.NotSame(joined, rewritten);
        var rewrittenBody = BodyOf(rewritten!);
        Assert.Equal((byte)2, rewrittenBody[0]);
        Assert.Equal(originalBody[1..], rewrittenBody[1..]);
    }

    private static byte[] BodyOf(byte[] frame)
    {
        Assert.True(MatchCodec.TryOpenBody(frame, out _, out _, out _, out var body));
        return body;
    }

    private static MatchRoom NewRoom(params (byte Nr, string Name)[] humans)
    {
        var room = new MatchRoom
        {
            PasswordKey = "room#1",
            RoomId = "lobby",
            IsPanelRoom = true,
            OwnerId = 42,
        };
        room.Actors.Add((MatchHostActor.ActorNr, MatchHostActor.Name, ServerIdentity.Uid));
        foreach (var (nr, name) in humans)
            room.Actors.Add((nr, name, $"uid-{nr}"));
        return room;
    }

    private static MatchPeerState Peer(MatchRoom room, byte actorNr) => new()
    {
        Room = room,
        ActorNr = actorNr,
        RosterName = $"p{actorNr}",
        IsClient21 = true,
    };

    private static byte[] BuildJoinResponse(byte wireMaster)
    {
        var gap = new MatchGapRoom
        {
            RoomName = "Dedik",
            Open = true,
            MaxActorsHint = 4,
            RoomProps = Array.Empty<(string, LobbyVariant)>(),
            Actors = new[]
            {
                new MatchGapActor { ActorNr = 1, Name = "Owner", UserId = "uid-2" },
                new MatchGapActor { ActorNr = 3, Name = "Guest", UserId = "uid-3" },
            },
            TrailingByte = wireMaster,
        };
        return MatchCodec.BuildJoinRoomResponse(
            JoinRoomResult.Found, 1234, actorNr: 1, debugMessage: "Dedik", gap: gap);
    }

    private static (byte Actor, byte? NewMaster) ParseActorLeft(byte[] frame)
    {
        Assert.True(MatchCodec.TryParseEnvelope(
            frame, out var flags, out var opcode, out _, out var bodyOffset));
        Assert.Equal(MatchOpcode.ActorLeftEvent, opcode);
        var bodyStart = bodyOffset
            + (MatchCodec.HasHostOperationPrefix(flags, opcode) ? 4 : 0);
        var body = frame.AsSpan(bodyStart);
        var actor = body[0];
        var pos = 1;
        pos += body[pos] != 0 ? 2 : 1;
        byte? newMaster = null;
        if (body[pos] != 0)
            newMaster = body[pos + 1];
        return (actor, newMaster);
    }
}
