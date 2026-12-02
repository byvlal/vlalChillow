using System.Reflection;
using StandChillow.LanServer.Net;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using StandChillow.LanServer.Net.Match.Host;
using Xunit;

namespace StandChillow.LanServer.Tests;

/// <summary>
/// DeathMatch/TDM против телефона-gold <c>probe-tdm-captures</c> (2026-12-01, C0=DeathMatch,
/// Favelas). Каждый тест проверяет реальный кадр: собираем пакет кодеком, разбираем обратно
/// тем же читателем, которым его читает хост, и сверяем форму с золотой пробой.
/// </summary>
public sealed class TdmPhaseWireTests
{
    /// <summary>
    /// Золото: C2=200 → <c>{Time≈now, Duration=3, FinalWinTeam, MvpPlayer, FinalPlayers, C2}</c>,
    /// C2=201 → <c>{Time, Duration=6, C2}</c>. Без <c>Duration</c> клиент рисует 00:00.
    /// <c>Time</c> — якорь «сейчас», а не дедлайн.
    /// </summary>
    [Fact]
    public void TdmPhaseBag_CarriesTimeAnchorAndDuration_BeforeC2()
    {
        var bag = GameMatchHost.DeathMatchPhaseBag(
            nowSec: 3418.711,
            duration: TimeSpan.FromSeconds(3),
            c2: MatchC2States.DeathMatchEnded);

        var (actorNr, props) = RoundTrip(bag);

        Assert.Equal(0, actorNr);
        Assert.Equal(
            new[] { MatchRoomPropKeys.Time, MatchRoomPropKeys.Duration, MatchRoomPropKeys.C2 },
            props.Select(p => p.Key).ToArray());
        Assert.Equal(LobbyVariantKind.Double, props[0].Value.Kind);
        Assert.Equal(3418.711, props[0].Value.Double, 3);
        Assert.Equal(LobbyVariantKind.Double, props[1].Value.Kind);
        Assert.Equal(3.0, props[1].Value.Double, 3);
        Assert.Equal(LobbyVariantKind.Byte, props[2].Value.Kind);
        Assert.Equal(MatchC2States.DeathMatchEnded, props[2].Value.Byte);
    }

    /// <summary>
    /// Золото: список актёров уходит в end-бэге C2=200 (bytes[4] на четырёх игроков),
    /// а C2=201 несёт только Time/Duration/C2. Раньше FinalPlayers был в 201.
    /// </summary>
    [Fact]
    public void TdmEndBag_CarriesFinalPlayers_AndFinalHudDoesNot()
    {
        var actors = new byte[] { 1, 2, 3, 4 };
        var end = GameMatchHost.DeathMatchPhaseBag(
            3418.711,
            TimeSpan.FromSeconds(3),
            MatchC2States.DeathMatchEnded,
            [
                (MatchRoomPropKeys.FinalWinTeam, LobbyVariant.FromProps(
                [
                    (MatchFinalWinTeamKeys.IsDraw, LobbyVariant.FromBool(false)),
                    (MatchFinalWinTeamKeys.IsGiveUp, LobbyVariant.FromBool(false)),
                    (MatchFinalWinTeamKeys.Team, LobbyVariant.FromByte(1)),
                ])),
                (MatchRoomPropKeys.MvpPlayer, LobbyVariant.FromByte(3)),
                (MatchRoomPropKeys.FinalPlayers, LobbyVariant.FromBytes(actors)),
            ]);
        var (_, endProps) = RoundTrip(end);
        Assert.Equal(
            new[]
            {
                MatchRoomPropKeys.Time,
                MatchRoomPropKeys.Duration,
                MatchRoomPropKeys.FinalWinTeam,
                MatchRoomPropKeys.MvpPlayer,
                MatchRoomPropKeys.FinalPlayers,
                MatchRoomPropKeys.C2,
            },
            endProps.Select(p => p.Key).ToArray());
        Assert.Equal(LobbyVariantKind.ByteArray, endProps[4].Value.Kind);
        Assert.Equal(actors, endProps[4].Value.Bytes);

        var (_, hudProps) = RoundTrip(GameMatchHost.DeathMatchPhaseBag(
            3421.734, TimeSpan.FromSeconds(6), MatchC2States.FinalHud));
        Assert.DoesNotContain(MatchRoomPropKeys.FinalPlayers, hudProps.Select(p => p.Key));
        Assert.Equal(6.0, hudProps.Single(p => p.Key == MatchRoomPropKeys.Duration).Value.Double, 3);
    }

    /// <summary>
    /// Золото TDM: пять сцена-менеджеров — helpers 1–3, RadarManager=4, ChatManager=5,
    /// без WeaponDropManager/GrenadeManager/BombManager. Длины кадров совпадают с пробой
    /// (29/38/40/28/27).
    /// </summary>
    [Fact]
    public void TdmBootstrap_IsPhoneGoldFiveManagers()
    {
        Assert.Equal(5, MatchSceneManagers.DeathMatchBootstrap.Length);
        Assert.Equal(4, MatchSceneManagers.DeathMatchRadarManagerObjectId);
        Assert.Equal(5, MatchSceneManagers.DeathMatchChatManagerObjectId);

        var expected = new (short Id, string Name, byte Fus, int Len)[]
        {
            (1, "GameRpcHelper", 0xF8, 29),
            (2, "NextLevelVoteRpcHelper", 0xF9, 38),
            (3, "WaitForNextGameRpcHelper", 0xFA, 40),
            (4, "RadarManager", 0xF7, 28),
            (5, "ChatManager", 0xFF, 27),
        };

        for (var i = 0; i < expected.Length; i++)
        {
            var entry = MatchSceneManagers.DeathMatchBootstrap[i];
            Assert.Equal(expected[i].Id, entry.Id);
            Assert.Equal(expected[i].Name, entry.Name);
            Assert.Equal(expected[i].Fus, entry.FusTag);

            var pkt = MatchCodec.BuildCreateWorldObject(
                9829, WorldObjectKind.SceneManager, entry.Id, entry.Name,
                entry.FusTag, ownerActorNr: null, trailingPayload: null);
            Assert.Equal(expected[i].Len, pkt.Length);
        }

        Assert.DoesNotContain(
            MatchSceneManagers.DeathMatchBootstrap,
            e => e.Name is "WeaponDropManager" or "GrenadeManager" or "BombManager");
    }

    /// <summary>
    /// В TDM чат живёт на id 5, а не на 7; id 4 — радар, его Rpc чатом быть не должен.
    /// В остальных режимах раскладка прежняя.
    /// </summary>
    [Fact]
    public void TdmChatManager_RidesIdFive_AndRadarIsNotChat()
    {
        Assert.True(MatchChatDelivery.IsChatRpc(
            MatchSceneManagers.DeathMatchChatManagerObjectId, deathMatch: true));
        Assert.True(MatchChatDelivery.IsStructuralRpc(
            MatchSceneManagers.DeathMatchChatManagerObjectId, deathMatch: true));

        Assert.False(MatchChatDelivery.IsChatRpc(
            MatchSceneManagers.DeathMatchRadarManagerObjectId, deathMatch: true));
        Assert.False(MatchChatDelivery.IsStructuralRpc(
            MatchSceneManagers.DeathMatchRadarManagerObjectId, deathMatch: true));

        // Без флага TDM id 5 — это GrenadeManager обычных режимов, а не чат.
        Assert.False(MatchChatDelivery.IsChatRpc(
            MatchSceneManagers.DeathMatchChatManagerObjectId));
        Assert.True(MatchChatDelivery.IsChatRpc(MatchSceneManagers.ChatManagerObjectId));
    }

    /// <summary>
    /// Досрочный конец TDM с сайта ставит общий MatchOver. Раньше TDM-цикл выходил
    /// на этой фазе, не вызывая общий обработчик, и комната висела до TTL (3 минуты).
    /// </summary>
    [Fact]
    public void TdmEarlyFinish_FiresLobbyReturn_InsteadOfWaitingForTtl()
    {
        using var host = new GameMatchHost("tdm-room-end", port: 0);
        var room = host.TryCreatePanelRoom(
            "room#1", "DeathMatch", "Favelas", displayNumber: 1, displayName: "test");
        Assert.NotNull(room);

        room!.Flow.Phase = MatchFlowPhase.MatchOver;
        room.Flow.PhaseEndsUtc = DateTime.UtcNow.AddSeconds(-1);
        room.Flow.LobbyReturnPending = true;

        var tick = typeof(GameMatchHost).GetMethod(
            "TickDeathMatchFlowRoom", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(tick);

        tick!.Invoke(host, new object[] { room });

        Assert.False(room.Flow.LobbyReturnPending);
    }

    private static (byte ActorNr, List<(string Key, LobbyVariant Value)> Props) RoundTrip(
        IReadOnlyList<(string Key, LobbyVariant Value)> props)
    {
        var pkt = MatchCodec.BuildSetProperties(3418711, actorNr: 0, props);
        Assert.True(MatchCodec.TryOpenBody(pkt, out _, out var opcode, out _, out var body));
        Assert.Equal(MatchOpcode.SetProperties, opcode);
        var r = new LobbyReader(body);
        var parsed = MatchCodec.ParseSetPropertiesBody(r);
        Assert.Equal(0, r.Remaining);
        return parsed;
    }
}
