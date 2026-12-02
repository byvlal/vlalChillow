using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using StandChillow.LanServer.Net.Match.Host;

namespace StandChillow.LanServer.Net;

/// <summary>
/// DeathMatch / TDM flow (C0=<c>DeathMatch</c>) — phone gold <c>/tmp/tdm-probe.log</c>:
/// WaitingPlayers(10) → [phone C2=11 PreWarmup skipped] → WarmUp(21, ~3s) →
/// Live(30, 5min; kills bump room TrScore/CtScore) → End(200) → FinalHud(201) →
/// Teardown(255). Single continuous round — NO C2=22 / prep / bomb / round-wipe
/// (Defuse / Ranked2v2 loop stays in <c>Modes/Ranked2v2/</c>).
/// </summary>
public sealed partial class GameMatchHost
{
    private const string DeathMatchModeId = "DeathMatch";

    /// <summary>True when this room's <c>C0</c> (or current lobby selection) is DeathMatch.</summary>
    private bool IsDeathMatchRoom(MatchRoom room)
    {
        lock (_roomGate)
        {
            if (room.ActorProps.TryGetValue((0, MatchRoomPropKeys.C0), out var v)
                && v.Kind == LobbyVariantKind.String
                && v.String is not null)
                return string.Equals(v.String, DeathMatchModeId, StringComparison.Ordinal);
            return string.Equals(_matchGameModeId, DeathMatchModeId, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// RadarManager scene id for this room: TDM gold bootstrap puts it on <b>4</b>, every other
    /// mode on <see cref="MatchSceneManagers.RadarManagerObjectId"/> (6). The master death
    /// refresh and the client's own radar RPCs must agree on the same object id.
    /// </summary>
    private short SceneRadarObjectId(MatchRoom room) =>
        IsDeathMatchRoom(room)
            ? MatchSceneManagers.DeathMatchRadarManagerObjectId
            : MatchSceneManagers.RadarManagerObjectId;

    /// <summary>ChatManager scene id for this room: TDM <b>5</b>, Duel <b>6</b>, else <b>7</b>.</summary>
    private short SceneChatObjectId(MatchRoom room)
    {
        if (IsDuelRoom(room))
            return MatchSceneManagers.DuelChatManagerObjectId;
        return IsDeathMatchRoom(room)
            ? MatchSceneManagers.DeathMatchChatManagerObjectId
            : MatchSceneManagers.ChatManagerObjectId;
    }

    /// <summary>
    /// TDM phase bag in the phone-gold shape: <c>Time</c> (anchor, server seconds),
    /// <c>Duration</c> (phase length, seconds), extra props, then <c>C2</c> last.
    /// </summary>
    /// <remarks>
    /// Gold <c>probe-tdm-captures</c> (2026-12-01): C2=11 <c>{Time 3075.631, Duration 40, C2}</c>,
    /// C2=200 <c>{Time, Duration 3, FinalWinTeam, MvpPlayer, FinalPlayers, C2}</c>,
    /// C2=201 <c>{Time, Duration 6, C2}</c>. <c>Time</c> is a fresh anchor (≈now), not a deadline,
    /// and the 2.07 client uses <c>Duration</c> for its countdown — without it the timer reads
    /// 00:00 (Duel/Allies already carried it; TDM was the only mode missing it).
    /// </remarks>
    internal static List<(string Key, LobbyVariant Value)> DeathMatchPhaseBag(
        double nowSec,
        TimeSpan duration,
        byte c2,
        IReadOnlyList<(string Key, LobbyVariant Value)>? extra = null)
    {
        var bag = new List<(string Key, LobbyVariant Value)>(4 + (extra?.Count ?? 0))
        {
            (MatchRoomPropKeys.Time, LobbyVariant.FromDouble(nowSec)),
            (MatchRoomPropKeys.Duration, LobbyVariant.FromDouble(duration.TotalSeconds)),
        };
        if (extra is not null)
            bag.AddRange(extra);
        bag.Add((MatchRoomPropKeys.C2, LobbyVariant.FromByte(c2)));
        return bag;
    }

    /// <summary>
    /// DeathMatch phase machine — branched away from <c>TickMatchFlowRoom</c> when C0=DeathMatch.
    /// </summary>
    private void TickDeathMatchFlowRoom(MatchRoom room)
    {
        MatchFlowPhase phase;
        DateTime ends;
        lock (_roomGate)
        {
            phase = room.Flow.Phase;
            ends = room.Flow.PhaseEndsUtc;

            if (phase == MatchFlowPhase.WaitingPlayers)
            {
                if (!BothFightingTeamsPresent(room))
                    return;
                if (!MatchHostSettings.IsStartArmed(room))
                    return;
            }
            else if (phase == MatchFlowPhase.MatchOver)
            {
                // Досрочный конец с сайта ставит общий MatchOver и LobbyReturnPending,
                // но у TDM свой цикл: без этой ветки комната ждала TTL (3 минуты),
                // номер не освобождался и новую катку нельзя было создать.
                // Естественный конец TDM сюда не попадает с LobbyReturnPending —
                // он уже сам планирует закрытие после C2=255.
                TryFireMatchOverLobbyReturn(room, ends);
                return;
            }
            else if (DateTime.UtcNow < ends)
                return;
        }

        switch (phase)
        {
            case MatchFlowPhase.WaitingPlayers:
                EnterDeathMatchWarmup(room);
                break;
            case MatchFlowPhase.DeathMatchWarmup:
                EnterDeathMatchLive(room);
                break;
            case MatchFlowPhase.DeathMatchLive:
                EnterDeathMatchEnd(room, reason: "time");
                break;
            case MatchFlowPhase.DeathMatchEnded:
                EnterDeathMatchFinalHud(room);
                break;
            case MatchFlowPhase.DeathMatchFinalHud:
                EnterDeathMatchTeardown(room);
                break;
            // Ranked2v2 phases must never appear here (branch guards on C0) — ignore if they do.
        }
    }

    /// <summary>
    /// C2=21 WarmUp — DeathmatchController <c>_startingDuration</c>. Phone gold RX#2192
    /// {Time, C2=21} → Live ≈3.1s later (not 30s). Resets team room scores + death flags
    /// (per-player kills/assists/score resets are client-driven).
    /// </summary>
    private void EnterDeathMatchWarmup(MatchRoom room)
    {
        var nowSec = ServerTimeSeconds();
        var dur = DeathMatchFlowParams.Warmup;
        lock (_roomGate)
        {
            room.Flow.Phase = MatchFlowPhase.DeathMatchWarmup;
            room.Flow.PhaseEndsUtc = DateTime.UtcNow + dur;
            room.Flow.RoundIndex = 0;
            room.Flow.ScoreTr = 0;
            room.Flow.ScoreCt = 0;
            room.Flow.BombPlanted = false;
            room.Flow.PendingEndReason = null;
            room.Flow.PendingWinner = MatchTeam.None;
            room.Flow.DeadActors.Clear();
            room.Flow.PendingCombatDestroy.Clear();
            room.LastCombatDamage.Clear();
            room.LastAuthoredDeath.Clear();
        }

        MatchHostSettings.DisarmStart(room);

        BroadcastRoomProps(room,
            DeathMatchPhaseBag(nowSec, dur, MatchC2States.WarmUp),
            reason: "tdm WarmUp");
        ClearFighterDeathFlags(room);
        Console.WriteLine(
            $"[match-host] tdm-flow: WarmUp C2={MatchC2States.WarmUp} " +
            $"dur={dur.TotalSeconds:0}s src=_startingDuration/phone-gold≈3s " +
            "(skip C2=11 PreWarmup; no C2=22 on TDM; scores reset)");
        PostServerDebugChat("WarmUp");
    }

    /// <summary>
    /// C2=30 continuous TDM live — <c>_deathMatchDuration</c>, phone gold RX#2383→end ≈300s.
    /// Each combat death bumps the killer team's room <c>TrScore</c>/<c>CtScore</c>
    /// (see <see cref="NoteDeathMatchKill"/>). No round-end / wipe.
    /// </summary>
    private void EnterDeathMatchLive(MatchRoom room)
    {
        var nowSec = ServerTimeSeconds();
        var dur = DeathMatchFlowParams.MatchDuration;
        lock (_roomGate)
        {
            room.Flow.Phase = MatchFlowPhase.DeathMatchLive;
            room.Flow.PhaseEndsUtc = DateTime.UtcNow + dur;
            room.Flow.ScoreTr = 0;
            room.Flow.ScoreCt = 0;
            room.Flow.PendingEndReason = null;
            room.Flow.DeadActors.Clear();
            room.Flow.PendingCombatDestroy.Clear();
            room.LastCombatDamage.Clear();
            room.LastAuthoredDeath.Clear();
        }

        BroadcastRoomProps(room,
            DeathMatchPhaseBag(nowSec, dur, MatchC2States.DeathMatchLive),
            reason: "tdm Live");
        Console.WriteLine(
            $"[match-host] tdm-flow: Live C2={MatchC2States.DeathMatchLive} " +
            $"dur={dur.TotalMinutes:0}min src=_deathMatchDuration/phone-gold≈300s " +
            "(kills → room TrScore/CtScore; most kills wins at time)");
        PostServerDebugChat("Live · TDM");
    }

    /// <summary>
    /// A combat death during TDM live — bump the OPPOSING (killer) team's room score.
    /// Phone gold: Tr victim Destroy/death=1 → host <c>SetProperty actor=0 CtScore++</c>
    /// (RX#3787). Killer <c>kills</c>/<c>fair_kills</c>/<c>score</c> are client-owned props the
    /// host already relays; the host owns only the flat team room score. Never ends the match here.
    /// </summary>
    private void NoteDeathMatchKill(MatchRoom room, byte victimActorNr)
    {
        string scoreKey;
        int scoreVal;
        int scoreTr, scoreCt;
        MatchTeam victimTeam;
        lock (_roomGate)
        {
            if (room.Flow.Phase != MatchFlowPhase.DeathMatchLive)
                return;
            victimTeam = GetActorTeam(room, victimActorNr);
            if (victimTeam is not (MatchTeam.Tr or MatchTeam.Ct))
                return;

            if (victimTeam == MatchTeam.Tr)
            {
                room.Flow.ScoreCt++;
                scoreKey = MatchRoomPropKeys.CtScore;
                scoreVal = room.Flow.ScoreCt;
            }
            else
            {
                room.Flow.ScoreTr++;
                scoreKey = MatchRoomPropKeys.TrScore;
                scoreVal = room.Flow.ScoreTr;
            }
            room.ActorProps[(0, scoreKey)] = LobbyVariant.FromInt(scoreVal);
            scoreTr = room.Flow.ScoreTr;
            scoreCt = room.Flow.ScoreCt;
        }

        var pkt = MatchCodec.BuildSetProperty(
            NextServerTime(), actorNr: 0, scoreKey, LobbyVariant.FromInt(scoreVal));
        BroadcastRoom(room, pkt, tag: "match_tx_SetProperty");
        Console.WriteLine(
            $"[match-host] tdm-flow: kill victim={victimActorNr}/{victimTeam} → {scoreKey}={scoreVal} " +
            $"(TrScore={scoreTr} CtScore={scoreCt}; respawn awaits new CreateWorldObject)");
    }

    /// <summary>
    /// C2=200 end bag — phone gold RX#18692 {Time, FinalWinTeam{isDraw,isGiveUp,team},
    /// MvpPlayer, FinalPlayers, C2=200}. <c>FinalPlayers</c> (ByteArray) layout is undecoded so it
    /// is <b>omitted</b> (never faked — see README). Winner = team with more kills; draw if equal.
    /// </summary>
    private void EnterDeathMatchEnd(MatchRoom room, string reason)
    {
        int scoreTr, scoreCt;
        bool isDraw;
        byte winnerTeam;
        byte mvpNr;
        byte[] finalPlayers;
        lock (_roomGate)
        {
            if (room.Flow.Phase is MatchFlowPhase.DeathMatchEnded
                or MatchFlowPhase.DeathMatchFinalHud
                or MatchFlowPhase.MatchOver)
                return;

            scoreTr = room.Flow.ScoreTr;
            scoreCt = room.Flow.ScoreCt;
            isDraw = scoreTr == scoreCt;
            winnerTeam = isDraw
                ? (byte)MatchTeam.None
                : scoreTr > scoreCt ? (byte)MatchTeam.Tr : (byte)MatchTeam.Ct;
            mvpNr = PickDeathMatchMvp(room);
            // Gold FinalPlayers = the actor numbers of the players in the match (probe
            // TDM capture: bytes[4] for actors 1..4 at C2=200, not at C2=201). The dedicated
            // host actor is a spectator — never let it into the results table.
            finalPlayers = room.Actors
                .Where(a => a.Nr != MatchHostActor.ActorNr)
                .Where(a => GetActorTeam(room, a.Nr) is MatchTeam.Tr or MatchTeam.Ct)
                .Select(a => a.Nr)
                .OrderBy(n => n)
                .ToArray();

            room.Flow.Phase = MatchFlowPhase.DeathMatchEnded;
            room.Flow.PhaseEndsUtc = DateTime.UtcNow + DeathMatchFlowParams.EndBagHold;
        }

        var nowSec = ServerTimeSeconds();
        var hold = DeathMatchFlowParams.EndBagHold;
        var finalWinTeam = new List<(string Key, LobbyVariant Value)>
        {
            (MatchFinalWinTeamKeys.IsDraw, LobbyVariant.FromBool(isDraw)),
            (MatchFinalWinTeamKeys.IsGiveUp, LobbyVariant.FromBool(false)),
            (MatchFinalWinTeamKeys.Team, LobbyVariant.FromByte(winnerTeam)),
        };
        BroadcastRoomProps(room,
            DeathMatchPhaseBag(nowSec, hold, MatchC2States.DeathMatchEnded,
            [
                (MatchRoomPropKeys.FinalWinTeam, LobbyVariant.FromProps(finalWinTeam)),
                (MatchRoomPropKeys.MvpPlayer, LobbyVariant.FromByte(mvpNr)),
                (MatchRoomPropKeys.FinalPlayers, LobbyVariant.FromBytes(finalPlayers)),
            ]),
            reason: $"tdm End ({reason})");
        Console.WriteLine(
            $"[match-host] tdm-flow: End C2={MatchC2States.DeathMatchEnded} reason={reason} " +
            $"TrScore={scoreTr} CtScore={scoreCt} isDraw={isDraw} winnerTeam={winnerTeam} " +
            $"mvpPlayer={mvpNr} finalPlayers=[{string.Join(" ", finalPlayers)}] " +
            $"dur={hold.TotalSeconds:0}s src=phone-gold probe-tdm-captures");

        var winner = (MatchTeam)winnerTeam;
        var winSide = isDraw ? "DRAW" : winner == MatchTeam.Tr ? "ATTACK (T)" : "DEFENSE (CT)";
        var mvpName = mvpNr != 0 ? ResolveActorName(mvpNr) : null;
        Dashboard.DashboardHub.PostRoundResult(
            $"MATCH OVER: {winSide}  ·  T {scoreTr} : {scoreCt} CT",
            winner, mvpNr, mvpName, isFinal: true);

        // История: TDM тоже сыгранная катка, пишем до финального HUD.
        RecordMatchHistory(room, $"tdm-end {reason}");
    }

    /// <summary>
    /// C2=201 FinalHud — phone TDM gold bag is <c>{Time, Duration=6, C2}</c>; <c>FinalPlayers</c>
    /// already arrived in the C2=200 end bag (moving it here left the 200 bag incomplete and put
    /// a key in 201 that gold never sends there).
    /// </summary>
    private void EnterDeathMatchFinalHud(MatchRoom room)
    {
        var pause = DeathMatchFlowParams.FinalHudPause;
        lock (_roomGate)
        {
            room.Flow.Phase = MatchFlowPhase.DeathMatchFinalHud;
            room.Flow.PhaseEndsUtc = DateTime.UtcNow + pause;
        }

        var nowSec = ServerTimeSeconds();
        BroadcastRoomProps(room,
            DeathMatchPhaseBag(nowSec, pause, MatchC2States.FinalHud),
            reason: "tdm FinalHud");
        Console.WriteLine(
            $"[match-host] tdm-flow: FinalHud C2={MatchC2States.FinalHud} " +
            $"dur={pause.TotalSeconds:0}s src=phone-gold probe-tdm-captures (match WIN/LOSE)");
    }

    /// <summary>C2=255 teardown — phone gold RX#18889 {C2=255} then disconnect. Terminal.</summary>
    /// <remarks>
    /// После <c>C2=255</c> комнату надо закрыть, а не «поставить MatchOver и забыть».
    /// Раньше здесь фаза просто переводилась в терминальную, и комната оставалась в
    /// хосте навсегда: номер не освобождался, пиры висели на 7777 в комнате, которой
    /// для них уже нет. Золотой захват заканчивается разрывом — повторяем.
    /// </remarks>
    private void EnterDeathMatchTeardown(MatchRoom room)
    {
        lock (_roomGate)
        {
            room.Flow.Phase = MatchFlowPhase.MatchOver;
            room.Flow.PhaseEndsUtc = DateTime.MaxValue;
        }

        BroadcastRoomProps(room,
        [
            (MatchRoomPropKeys.C2, LobbyVariant.FromByte(MatchC2States.MatchTeardown)),
        ]);
        Console.WriteLine(
            $"[match-host] tdm-flow: Teardown C2={MatchC2States.MatchTeardown} (match over) — " +
            $"закрываю комнату '{room.PasswordKey}'");

        // C2=255 должен реально уйти в сокет до разрыва, иначе клиент увидит
        // только закрытие соединения. Ждём в отложенной задаче, не держа тик.
        var closingKey = room.PasswordKey;
        _ = Task.Delay(TeardownFlushDelay).ContinueWith(_ =>
        {
            // Ровно эта комната, остальные не тронуты.
            try
            {
                if (!TryCloseRoom(closingKey))
                    Console.WriteLine(
                        $"[match-host] tdm-flow: комната '{closingKey}' уже закрыта");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[match-host] tdm-flow: закрыть комнату: {ex.Message}");
            }
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// TDM MVP = actor with the most <c>kills</c> across both teams (client-owned counter;
    /// fallback <c>fair_kills</c> then <c>score</c>). Tie → lowest actor nr. 0 when no fighters.
    /// </summary>
    private static byte PickDeathMatchMvp(MatchRoom room)
    {
        byte best = 0;
        var bestKills = -1;
        foreach (var ((actor, key), value) in room.ActorProps)
        {
            if (key != MatchRoomPropKeys.Team || actor == MatchHostActor.ActorNr)
                continue;
            if (value.Kind != LobbyVariantKind.Byte)
                continue;
            if ((MatchTeam)value.Byte is not (MatchTeam.Tr or MatchTeam.Ct))
                continue;

            var kills = ReadActorIntProp(room, actor, MatchRoomPropKeys.Kills);
            if (kills < 0)
                kills = ReadActorIntProp(room, actor, MatchRoomPropKeys.FairKills);
            if (kills < 0)
                kills = ReadActorIntProp(room, actor, MatchRoomPropKeys.Score2);
            if (kills < 0)
                kills = 0;

            if (kills > bestKills || (kills == bestKills && (best == 0 || actor < best)))
            {
                bestKills = kills;
                best = actor;
            }
        }
        return best;
    }
}
