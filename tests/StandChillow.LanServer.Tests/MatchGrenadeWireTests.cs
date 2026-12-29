using StandChillow.LanServer.Net;
using StandChillow.LanServer.Net.Match.Host;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// Issue #53: взрыв гранаты (<c>GrenadeManager field=2</c>) авторит мастер-клиент комнаты.
/// Сервер принимает и релеит его только от текущего мастера, критичным путём (без дропа
/// под бэкпрешером) и кроме отправителя; чужой field=2 игнорируется. Серверного
/// авто-взрыва и баллистики в коде больше нет — дублей быть не может.
/// </summary>
public sealed class MatchGrenadeWireTests
{
    [Fact]
    public void IsExplodeRpc_MatchesOnlyGrenadeManagerExplodeField()
    {
        Assert.True(MatchGrenadeWire.IsExplodeRpc(
            MatchGrenadeWire.GrenadeManagerObjectId, MatchGrenadeWire.ExplodeField));
        Assert.False(MatchGrenadeWire.IsExplodeRpc(
            MatchGrenadeWire.GrenadeManagerObjectId, MatchGrenadeWire.ThrowField));
        Assert.False(MatchGrenadeWire.IsExplodeRpc(4, MatchGrenadeWire.ExplodeField));
    }

    [Theory]
    [InlineData((byte)2, (byte)2, true)]   // мастер прислал
    [InlineData((byte)3, (byte)2, false)]  // не мастер — игнор
    [InlineData((byte)2, (byte)0, false)]  // мастера нет — игнор
    [InlineData((byte)0, (byte)2, false)]  // actor 0 не бывает отправителем
    public void AcceptsExplode_OnlyFromCurrentMaster(
        byte senderActorNr, byte masterActorNr, bool expected)
    {
        Assert.Equal(expected, MatchGrenadeWire.AcceptsExplode(senderActorNr, masterActorNr));
    }

    [Fact]
    public void Handler_DropsForeignExplode_AndRoutesMasterExplodeCritically()
    {
        var worldObjects = File.ReadAllText(Path.Combine(
            ServerSourceRoot(), "Net", "Match", "Host", "GameMatchHost.WorldObjects.cs"));

        Assert.Contains("MatchGrenadeWire.AcceptsExplode(st.ActorNr, masterActorNr)", worldObjects,
            StringComparison.Ordinal);
        Assert.Contains("dropRelay = true;", worldObjects, StringComparison.Ordinal);
        Assert.Contains("isGrenadeExplodeRpc", worldObjects, StringComparison.Ordinal);
        Assert.Contains("BroadcastInitReadyCritical(", worldObjects, StringComparison.Ordinal);
        Assert.Matches(
            @"isGrenadeExplodeRpc\s*\n\s*\|\|\s*MatchChatDelivery\.IsStructuralRpc",
            worldObjects.Replace("\r\n", "\n"));
    }

    [Fact]
    public void ExplodeFrame_ParsesAsGrenadeExplode_AndAcceptsOnlyCurrentMaster()
    {
        var frame = MatchCodec.BuildWorldObjectRpc(
            serverTime: 100,
            objectId: MatchGrenadeWire.GrenadeManagerObjectId,
            rpcId: 2,
            gaaTarget: 2,
            field: MatchGrenadeWire.ExplodeField,
            timeValue: 1.5,
            payload: new byte[] { 1, 2, 3 });

        Assert.True(MatchCodec.TryOpenBody(
            frame, out _, out var opcode, out _, out var body));
        Assert.Equal(MatchOpcode.WorldObjectRpc, opcode);

        var parsed = MatchCodec.ParseWorldObjectRpcBody(new LobbyReader(body));
        Assert.True(MatchGrenadeWire.IsExplodeRpc(parsed.ObjectId, parsed.Field));
        Assert.True(MatchGrenadeWire.AcceptsExplode(parsed.RpcId, masterActorNr: 2));
        Assert.False(MatchGrenadeWire.AcceptsExplode(parsed.RpcId, masterActorNr: 3));
        Assert.False(MatchGrenadeWire.AcceptsExplode(parsed.RpcId, masterActorNr: 0));
    }

    [Fact]
    public void ServerAutoExplode_IsRemoved()
    {
        var serverRoot = ServerSourceRoot();
        var sources = Directory.EnumerateFiles(serverRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText)
            .Aggregate((left, right) => left + "\n" + right);

        Assert.DoesNotContain("ScheduleGrenadeExplode", sources, StringComparison.Ordinal);
        Assert.DoesNotContain("TickGrenadeFusesRoom", sources, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingGrenades", sources, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingGrenade", sources, StringComparison.Ordinal);
        Assert.DoesNotContain("MatchGrenadeBallistics", sources, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(
            serverRoot, "Net", "Match", "Host", "GameMatchHost.Grenades.cs")));
    }

    [Fact]
    public void GrenadeThrowRelay_IsUnchanged_AndStillExcludesSenderByGaaPolicy()
    {
        // field=1 (бросок) идёт обычной веткой релея; gaa=4 AllViaServer — эхо и отправителю.
        Assert.False(WorldObjectRpcRelayPolicy.ExcludesSender(4));
        Assert.False(MatchGrenadeWire.IsExplodeRpc(
            MatchGrenadeWire.GrenadeManagerObjectId, MatchGrenadeWire.ThrowField));
    }

    private static string ServerSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "server")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "server");
    }
}
