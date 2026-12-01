using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using StandChillow.LanServer.Net.Match.Host;
using StandChillow.LanServer.Net.Match.Logic.Defuse;
using StandChillow.LanServer.Net.Match.Modes.Duel;

namespace StandChillow.LanServer.Net;

/// <summary>
/// Duel host flow (gold <c>MATCH_DUEL_PROBE.md</c>): C2=10 → C2=21 → per round
/// ReCreate×2 → C2=22 (5s freeze) → C2=31 combat → wipe → GameRpcHelper field=1 →
/// C2=101 WinTeam → 5s → next 22; first-to-8 → C2=201 FinalHud.
/// C2=11 (FFA prelude) is skipped, like 2v2. No BombManager / C2=40.
/// Every C2 bag carries <c>Duration</c> (2.07 client timer — issue #27).
/// Forced <c>current_loadout</c> from <c>DuelConfig</c> dump (<c>DuelLoadouts</c>);
/// round modifiers are disabled until the numeric wire id is confirmed.
/// </summary>
public sealed partial class GameMatchHost
{
    private bool IsDuelRoom(MatchRoom room)
    {
        if (MatchModeIds.IsDuel(_matchGameModeId))
            return true;
        lock (_roomGate)
        {
            return room.ActorProps.TryGetValue((0, MatchRoomPropKeys.C0), out var c0)
                && c0.Kind == LobbyVariantKind.String
                && MatchModeIds.IsDuel(c0.String);
        }
    }

    /// <summary>
    /// Duel phase machine — branched from <c>TickMatchFlowRoom</c> when C0=Duel.
    /// </summary>
    private void TickDuelFlowRoom(MatchRoom room)
    {
        MatchFlowPhase phase;
        DateTime ends;
        string? pendingReason;
        MatchTeam pendingWinner;
        lock (_roomGate)
        {
            phase = room.Flow.Phase;
            ends = room.Flow.PhaseEndsUtc;
            pendingReason = room.Flow.PendingEndReason;
            pendingWinner = room.Flow.PendingWinner;
            if (phase == MatchFlowPhase.WaitingPlayers)
            {
                if (!BothFightingTeamsPresent(room))
                    return;
                if (!MatchHostSettings.IsStartArmed(room))
                    return;
            }
        }

        if (phase == MatchFlowPhase.MatchOver)
        {
            TryFireMatchOverLobbyReturn(room, ends);
            return;
        }

        if (phase == MatchFlowPhase.DeathMatchFinalHud)
        {
            if (DateTime.UtcNow < ends)
                return;
            ArmDuelLobbyReturnAfterFinalHud(room);
            return;
        }

        // Combat wipe on C2=31 only (PurchasePhase). No bomb / plant path.
        if (MatchFlowRules.AllowsWipeCheck(phase))
        {
            if (pendingReason is not null)
            {
                EnterRoundEndPause(room, pendingWinner, pendingReason);
                return;
            }

            if (TryResolveWipeImmediate(room, bombPlanted: false))
                return;
        }

        // C2=31 has no host deadline: the client counts 60s down to 00:01 and freezes
        // there; the round ends only by a real wipe/death. Do not publish WinTeam on time.

        if (DateTime.UtcNow < ends)
            return;

        switch (phase)
        {
            case MatchFlowPhase.WaitingPlayers:
                // Duel skips C2=11 (FFA prelude): go straight to C2=21, like 2v2.
                EnterDuelWarmUp(room);
                break;
            case MatchFlowPhase.Warmup:
                EnterDuelPreStart(room);
                break;
            case MatchFlowPhase.WarmupWillFinish:
                if (TryExtendDuelFreezeForAwaitingSpawn(room))
                    break;
                EnterDuelCombat(room);
                break;
            case MatchFlowPhase.RoundEndPause:
                ContinueAfterRoundEndDuel(room);
                break;
        }
    }

    private void ContinueAfterRoundEndDuel(MatchRoom room)
    {
        int round;
        int scoreTr, scoreCt;
        lock (_roomGate)
        {
            round = room.Flow.RoundIndex;
            scoreTr = room.Flow.ScoreTr;
            scoreCt = room.Flow.ScoreCt;
        }

        if (MatchHostSettings.IsAlliesMatchOver(room, scoreTr, scoreCt))
        {
            EnterDuelFinalHud(room, scoreTr, scoreCt, round);
            return;
        }

        Console.WriteLine(
            $"[match-host] duel: next PreStart C2={MatchC2States.WarmupWillFinish} " +
            $"(round {round}→{round + 1}; skip WarmUp)");
        EnterDuelPreStart(room);
    }

    /// <summary>C2=21 WarmUp — 3s, then the first PreStart C2=22.</summary>
    private void EnterDuelWarmUp(MatchRoom room)
    {
        var dur = DuelFlowParams.WarmUp;
        var ends = DefuseTimer.ArmDeadline(dur);
        var nowSec = ServerTimeSeconds();
        lock (_roomGate)
        {
            room.Flow.Phase = MatchFlowPhase.Warmup;
            room.Flow.PhaseEndsUtc = ends;
            room.Flow.RoundIndex = 0;
            room.Flow.PendingEndReason = null;
            room.Flow.DeadActors.Clear();
            room.Flow.PendingCombatDestroy.Clear();
            // C2=11 used to reset these before WarmUp. Duel skips C2=11 now, so the
            // match-start reset lives here (also covers a rematch in the same room).
            room.Flow.RoundEndCommittedRound = 0;
            room.Flow.TeamsSwapped = false;
            room.Flow.ScoreTr = 0;
            room.Flow.ScoreCt = 0;
            room.Flow.CoLossesTr = 0;
            room.Flow.CoLossesCt = 0;
            ClearDuelRoundLoadoutState(room.Flow);
            room.Flow.DuelUsedRoundModifierIds.Clear();
            room.Flow.DuelLobbyLoadout = null;
        }
        MatchHostSettings.DisarmStart(room);
        BroadcastRoomProps(room,
        [
            (MatchRoomPropKeys.Time, LobbyVariant.FromDouble(nowSec)),
            (MatchRoomPropKeys.Duration, LobbyVariant.FromDouble(dur.TotalSeconds)),
            (MatchRoomPropKeys.C2, LobbyVariant.FromByte(MatchC2States.WarmUp)),
        ], reason: "Duel WarmUp C2=21");
        Console.WriteLine(
            $"[match-host] duel: WarmUp C2={MatchC2States.WarmUp} dur={dur.TotalSeconds:0}s " +
            "(R1 only; C2=11 skipped)");
        PostServerDebugChat("WarmUp");
    }

    private void BroadcastActorIntProp(MatchRoom room, byte actorNr, string key, int value)
    {
        var pkt = MatchCodec.BuildSetProperty(
            NextServerTime(), actorNr, key, LobbyVariant.FromInt(value));
        BroadcastRoom(room, pkt, tag: "match_tx_SetProperty");
    }

    /// <summary>
    /// C2=22 freeze — ReCreateSceneManager ×2, <c>Time == RoundStartTime ≈ now</c>,
    /// <c>Duration=5</c>, Round + loadout. Round modifiers are disabled
    /// (<see cref="DuelLoadouts.ModifiersEnabled"/>): every round sends
    /// <c>current_loadout</c> and <c>current_round_modifier_id=null</c>; the new client
    /// reads that key as Int32 and we have not confirmed the numeric encoding yet.
    /// </summary>
    private void EnterDuelPreStart(MatchRoom room)
    {
        int round;
        var dur = DuelFlowParams.Freeze;
        var ends = DefuseTimer.ArmDeadline(dur);
        DuelLoadouts.RoundPick pick;
        IReadOnlyList<string> usedMods;
        lock (_roomGate)
        {
            round = room.Flow.RoundIndex + 1;
            if (round < 1) round = 1;
            room.Flow.RoundIndex = round;
            room.Flow.Phase = MatchFlowPhase.WarmupWillFinish;
            room.Flow.PhaseEndsUtc = ends;
            room.Flow.PendingEndReason = null;
            room.Flow.PrepSpawnExtensionUsed = false;
            room.Flow.DeadActors.Clear();
            room.Flow.PendingCombatDestroy.Clear();
            room.LastCombatDamage.Clear();
            // death is cumulative across scored rounds; DeadActors is the round-local state.

            // p=1/3 per round (see DuelLoadouts.ModifierChancePerRound); OnlyGrenades gated off.
            pick = DuelLoadouts.RollRound(Random.Shared);
            ApplyDuelRoundPick(room.Flow, pick);
            usedMods = room.Flow.DuelUsedRoundModifierIds.ToArray();
        }

        BroadcastDuelReCreateSceneManagers(room);
        ResetDuelRoundKills(room);
        var nowSec = ServerTimeSeconds();
        var props = BuildDuelFreezeRoomProps(nowSec, dur.TotalSeconds, round, pick, usedMods);
        BroadcastRoomProps(room, props, reason: $"Duel freeze C2=22 round={round}");
        if (pick.HasModifier)
        {
            // Gold omits current_loadout on modifier bags — drop stale key from room snapshot.
            lock (_roomGate)
                room.ActorProps.Remove((0, MatchRoomPropKeys.CurrentLoadout));
        }

        // Do not reset the cumulative death statistic between scored rounds.
        DestroyTrackedRoundEntities(room, reason: "Duel freeze C2=22");

        var loadoutTag = pick.HasModifier
            ? $"mod={pick.Modifier!.WireId} (omit current_loadout; def loadout " +
              $"{pick.ActiveLoadout.Name} PW={pick.ActiveLoadout.PrimaryWeapon} " +
              $"SW={pick.ActiveLoadout.SecondaryWeapon})"
            : $"loadout={pick.ActiveLoadout.Name} PW={pick.ActiveLoadout.PrimaryWeapon} " +
              $"SW={pick.ActiveLoadout.SecondaryWeapon} " +
              $"slots=[{string.Join(",", pick.ActiveLoadout.OtherSlots)}]";
        Console.WriteLine(
            $"[match-host] duel: freeze C2={MatchC2States.WarmupWillFinish} " +
            $"Time=RST={nowSec:0.###} wall={dur.TotalSeconds:0}s → C2=31 combat " +
            $"(round={round}; {loadoutTag})");
        PostServerDebugChat(
            pick.HasModifier
                ? $"Заморозка · раунд {round} · {pick.Modifier!.WireId}"
                : $"Заморозка · раунд {round} · {pick.ActiveLoadout.Name}");
    }

    /// <summary>Apply rolled pick onto flow (modifier history + OnlyGrenades infinite-HE flag).</summary>
    private static void ApplyDuelRoundPick(MatchFlowState flow, DuelLoadouts.RoundPick pick)
    {
        flow.DuelActiveLoadout = pick.ActiveLoadout;
        if (pick.HasModifier && pick.Modifier is { } mod)
        {
            flow.DuelActiveModifierId = mod.WireId;
            if (!flow.DuelUsedRoundModifierIds.Contains(mod.WireId))
                flow.DuelUsedRoundModifierIds.Add(mod.WireId);
            flow.DuelInfiniteHeGrenades = mod.InfiniteHeGrenades;
        }
        else
        {
            flow.DuelActiveModifierId = null;
            flow.DuelInfiniteHeGrenades = false;
        }
    }

    private static void ClearDuelRoundLoadoutState(MatchFlowState flow)
    {
        flow.DuelActiveLoadout = null;
        flow.DuelActiveModifierId = null;
        flow.DuelInfiniteHeGrenades = false;
    }

    /// <summary>
    /// C2=22 bag keys: Time, Duration, Round, RoundStartTime, loadout/modifier, C2.
    /// With <see cref="DuelLoadouts.ModifiersEnabled"/> off no modifier is ever picked, so the
    /// bag always carries <c>current_loadout</c> + <c>current_round_modifier_id=null</c>.
    /// </summary>
    internal static List<(string Key, LobbyVariant Value)> BuildDuelFreezeRoomProps(
        double nowSec,
        double durationSec,
        int round,
        DuelLoadouts.RoundPick pick,
        IReadOnlyList<string> usedMods)
    {
        var props = new List<(string Key, LobbyVariant Value)>
        {
            (MatchRoomPropKeys.Time, LobbyVariant.FromDouble(nowSec)),
            (MatchRoomPropKeys.Duration, LobbyVariant.FromDouble(durationSec)),
            (MatchRoomPropKeys.Round, LobbyVariant.FromInt(round)),
            (MatchRoomPropKeys.RoundStartTime, LobbyVariant.FromDouble(nowSec)),
        };

        if (pick.HasModifier && pick.Modifier is { } mod)
        {
            props.Add((MatchRoomPropKeys.CurrentRoundModifierId, LobbyVariant.FromString(mod.WireId)));
            props.Add((MatchRoomPropKeys.UsedRoundModifierIds, LobbyVariant.FromStrings(usedMods)));
        }
        else
        {
            props.Add((MatchRoomPropKeys.CurrentLoadout, BuildDuelCurrentLoadoutVariant(pick.ActiveLoadout)));
            props.Add((MatchRoomPropKeys.CurrentRoundModifierId, LobbyVariant.Null()));
        }

        props.Add((MatchRoomPropKeys.C2, LobbyVariant.FromByte(MatchC2States.WarmupWillFinish)));
        return props;
    }

    /// <summary>
    /// Nested <c>current_loadout</c> — PrimaryWeapon/SecondaryWeapon Byte, OtherSlots ByteArray
    /// (probe gold; gpy ids from dump).
    /// </summary>
    internal static LobbyVariant BuildDuelCurrentLoadoutVariant(DuelLoadouts.Loadout loadout) =>
        LobbyVariant.FromProps(
        [
            (DuelLoadouts.LoadoutKeys.PrimaryWeapon, LobbyVariant.FromByte(loadout.PrimaryWeapon)),
            (DuelLoadouts.LoadoutKeys.SecondaryWeapon, LobbyVariant.FromByte(loadout.SecondaryWeapon)),
            (DuelLoadouts.LoadoutKeys.OtherSlots, LobbyVariant.FromBytes(loadout.OtherSlots)),
        ]);

    /// <summary>
    /// WaitingPlayers C2=10 bag extras — gold: random preset loadout + null modifier.
    /// Called from world bootstrap for Duel rooms.
    /// </summary>
    private List<(string Key, LobbyVariant Value)> BuildDuelWaitingPlayersRoomProps(MatchRoom room)
    {
        DuelLoadouts.Loadout loadout;
        lock (_roomGate)
        {
            if (room.Flow.DuelLobbyLoadout is not { } existing)
            {
                existing = DuelLoadouts.PickRandomPreset(Random.Shared);
                room.Flow.DuelLobbyLoadout = existing;
            }
            loadout = existing;
            room.Flow.DuelActiveLoadout = loadout;
            room.Flow.DuelActiveModifierId = null;
            room.Flow.DuelInfiniteHeGrenades = false;
        }

        return
        [
            (MatchRoomPropKeys.CurrentLoadout, BuildDuelCurrentLoadoutVariant(loadout)),
            (MatchRoomPropKeys.CurrentRoundModifierId, LobbyVariant.Null()),
            (MatchRoomPropKeys.C2, LobbyVariant.FromByte(MatchC2States.WaitingPlayers)),
        ];
    }

    private void ResetDuelRoundKills(MatchRoom room)
    {
        List<byte> fighters;
        lock (_roomGate)
        {
            fighters = room.Actors
                .Select(a => a.Nr)
                .Where(nr => nr != MatchHostActor.ActorNr)
                .Where(nr =>
                {
                    var t = GetActorTeam(room, nr);
                    return t is MatchTeam.Tr or MatchTeam.Ct;
                })
                .ToList();
            foreach (var nr in fighters)
                room.ActorProps[(nr, MatchRoomPropKeys.RoundKills)] = LobbyVariant.FromInt(0);
        }
        foreach (var nr in fighters)
            BroadcastActorIntProp(room, nr, MatchRoomPropKeys.RoundKills, 0);
    }

    /// <summary>
    /// C2=31 combat — bag: <c>Time ≈ now</c>, <c>Duration=60</c>, <c>C2</c>.
    /// No host deadline: the 2.07 client counts the minute down to 00:01 and freezes there;
    /// the round ends only by a real wipe/death (Duel has no bomb and the host cannot
    /// resolve "most HP wins" on timeout).
    /// </summary>
    private void EnterDuelCombat(MatchRoom room)
    {
        // DeadActors is event-driven (death prop + CWO); the cumulative death counter is not a
        // round state and must not be replayed into it.
        if (TryResolveWipeImmediate(room, bombPlanted: false))
            return;

        int round;
        var dur = DuelFlowParams.CombatDuration;
        lock (_roomGate)
        {
            round = room.Flow.RoundIndex;
            if (round < 1) round = 1;
            room.Flow.Phase = MatchFlowPhase.PurchasePhase;
            room.Flow.PhaseEndsUtc = DateTime.MaxValue;
            room.Flow.PendingEndReason = null;
            room.Flow.DeadActors.Clear();
            room.Flow.PendingCombatDestroy.Clear();
        }

        var nowSec = ServerTimeSeconds();
        BroadcastRoomProps(room,
        [
            (MatchRoomPropKeys.Time, LobbyVariant.FromDouble(nowSec)),
            (MatchRoomPropKeys.Duration, LobbyVariant.FromDouble(dur.TotalSeconds)),
            (MatchRoomPropKeys.C2, LobbyVariant.FromByte(MatchC2States.PurchasePhase)),
        ], reason: $"Duel combat C2=31 round={round}");
        Console.WriteLine(
            $"[match-host] duel: combat C2={MatchC2States.PurchasePhase} round={round} " +
            $"Time={nowSec:0.###} Duration={dur.TotalSeconds:0}s (no host deadline; " +
            "client freezes at 00:01, round ends only by wipe)");
        PostServerDebugChat($"Live · раунд {round} · C2=31");
    }

    /// <summary>
    /// Gold C2=201 FinalHud: Time, FinalPlayers (actor-nr bytes), FinalWinTeam, C2.
    /// Then brief hold → lobby return (dedicated rematch path).
    /// </summary>
    private void EnterDuelFinalHud(MatchRoom room, int scoreTr, int scoreCt, int round)
    {
        byte[] finalPlayers;
        byte winnerTeam;
        bool isDraw;
        var pause = DuelFlowParams.FinalHudPause;
        lock (_roomGate)
        {
            finalPlayers = room.Actors
                .Select(a => a.Nr)
                .OrderBy(n => n)
                .ToArray();
            isDraw = scoreTr == scoreCt;
            winnerTeam = isDraw
                ? (byte)MatchTeam.None
                : scoreTr > scoreCt ? (byte)MatchTeam.Tr : (byte)MatchTeam.Ct;
            room.Flow.Phase = MatchFlowPhase.DeathMatchFinalHud;
            room.Flow.PhaseEndsUtc = DateTime.UtcNow + pause;
            room.Flow.LobbyReturnPending = false;
        }

        var nowSec = ServerTimeSeconds();
        var finalWinTeam = new List<(string Key, LobbyVariant Value)>
        {
            (MatchFinalWinTeamKeys.IsDraw, LobbyVariant.FromBool(isDraw)),
            (MatchFinalWinTeamKeys.IsGiveUp, LobbyVariant.FromBool(false)),
            (MatchFinalWinTeamKeys.Team, LobbyVariant.FromByte(winnerTeam)),
        };
        BroadcastRoomProps(room,
        [
            (MatchRoomPropKeys.Time, LobbyVariant.FromDouble(nowSec)),
            (MatchRoomPropKeys.Duration, LobbyVariant.FromDouble(pause.TotalSeconds)),
            (MatchRoomPropKeys.FinalPlayers, LobbyVariant.FromBytes(finalPlayers)),
            (MatchRoomPropKeys.FinalWinTeam, LobbyVariant.FromProps(finalWinTeam)),
            (MatchRoomPropKeys.C2, LobbyVariant.FromByte(MatchC2States.FinalHud)),
        ], reason: $"Duel FinalHud Tr={scoreTr} Ct={scoreCt}");

        Console.WriteLine(
            $"[match-host] duel: FinalHud C2={MatchC2States.FinalHud} after round={round} " +
            $"Tr={scoreTr} Ct={scoreCt} winnerTeam={winnerTeam} " +
            $"FinalPlayers=[{string.Join(" ", finalPlayers.Select(b => b.ToString("X2")))}] " +
            $"hold={pause.TotalSeconds:0}s → lobby return");

        var winner = (MatchTeam)winnerTeam;
        var winSide = isDraw ? "DRAW" : winner == MatchTeam.Tr ? "ATTACK (T)" : "DEFENSE (CT)";
        Dashboard.DashboardHub.PostRoundResult(
            $"MATCH OVER: {winSide}  ·  T {scoreTr} : {scoreCt} CT",
            winner, mvpNr: 0, mvpName: null, isFinal: true);
        PostServerDebugChat($"Финал {scoreTr}:{scoreCt}");

        // История: у дуэли свой финальный HUD, общий бомбовый путь её не пишет.
        RecordMatchHistory(room, $"duel-final round={round}");
    }

    private void ArmDuelLobbyReturnAfterFinalHud(MatchRoom room)
    {
        lock (_roomGate)
        {
            room.Flow.Phase = MatchFlowPhase.MatchOver;
            room.Flow.PhaseEndsUtc = DateTime.UtcNow + MatchOverReturnToLobbyDelay;
            room.Flow.LobbyReturnPending = true;
        }
        Console.WriteLine(
            $"[match-host] duel: FinalHud done — lobby return in " +
            $"{MatchOverReturnToLobbyDelay.TotalSeconds:0}s");
    }

    /// <summary>
    /// ReCreateSceneManager ×2 — gold every C2=22. Ids = WeaponDrop(4) + Grenade(5)
    /// (Duel scene set has no BombManager / Radar to recreate).
    /// </summary>
    private void BroadcastDuelReCreateSceneManagers(MatchRoom room)
    {
        var stime = NextServerTime();
        foreach (var id in DuelFlowParams.RecreateSceneManagerIds)
        {
            var pkt = MatchCodec.BuildReCreateSceneManager(stime, id);
            var n = BroadcastInitReady(room, pkt, tag: "match_tx_ReCreateSceneManager");
            Console.WriteLine(
                $"[match-host] duel: ReCreateSceneManager id={id} → peers={n}");
        }
    }

    /// <summary>
    /// Gold round-end before C2=101: GameRpcHelper field=1, gaa=3, empty payload.
    /// </summary>
    private void BroadcastDuelGameRpcHelperRoundEnd(MatchRoom room)
    {
        var stime = NextServerTime();
        var pkt = MatchCodec.BuildWorldObjectRpc(
            stime,
            objectId: DuelFlowParams.GameRpcHelperObjectId,
            rpcId: 1,
            gaaTarget: 3,
            field: DuelFlowParams.GameRpcHelperFieldRoundEnd,
            timeValue: stime / 1000.0,
            payload: null);
        var n = BroadcastInitReady(room, pkt, tag: "match_tx_GameRpcHelper_roundEnd");
        Console.WriteLine(
            $"[match-host] duel: GameRpcHelper field={DuelFlowParams.GameRpcHelperFieldRoundEnd} " +
            $"(0-payload) → peers={n}");
    }

    /// <summary>
    /// C2=101 bag len≈119: Time, Duration (round-end pause), winner score only, WinTeam,
    /// C2 — no CoLosses. 2.07 client needs <c>Duration</c> here too (issue #27).
    /// </summary>
    internal static List<(string Key, LobbyVariant Value)> BuildDuelRoundEndRoomProps(
        double nowSec,
        MatchTeam winner,
        int scoreTr,
        int scoreCt,
        List<(string Key, LobbyVariant Value)> winTeamProps,
        double durationSec = 5.0)
    {
        var props = new List<(string Key, LobbyVariant Value)>
        {
            (MatchRoomPropKeys.Time, LobbyVariant.FromDouble(nowSec)),
            (MatchRoomPropKeys.Duration, LobbyVariant.FromDouble(durationSec)),
        };
        if (winner == MatchTeam.Tr)
            props.Add((MatchRoomPropKeys.TrScore, LobbyVariant.FromInt(scoreTr)));
        else
            props.Add((MatchRoomPropKeys.CtScore, LobbyVariant.FromInt(scoreCt)));

        props.Add((MatchRoomPropKeys.WinTeam, LobbyVariant.FromProps(winTeamProps)));
        props.Add((MatchRoomPropKeys.C2, LobbyVariant.FromByte(MatchC2States.MatchStarted)));
        return props;
    }

    /// <summary>
    /// Defer C2=31 once during C2=22 freeze if a fighter picked team but has not spawned.
    /// </summary>
    private bool TryExtendDuelFreezeForAwaitingSpawn(MatchRoom room)
    {
        if (!FightersAwaitingSpawn(room))
            return false;
        bool already;
        lock (_roomGate)
        {
            already = room.Flow.PrepSpawnExtensionUsed;
            if (already)
                return false;
            room.Flow.PrepSpawnExtensionUsed = true;
            room.Flow.PhaseEndsUtc = DefuseTimer.ArmDeadline(DuelFlowParams.Freeze);
        }
        Console.WriteLine(
            "[match-host] duel: freeze extended once — fighter awaiting spawn");
        return true;
    }
}
