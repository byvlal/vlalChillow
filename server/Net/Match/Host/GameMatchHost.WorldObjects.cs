using System.Buffers.Binary;
using System.Net;
using LiteNetLib;
using StandChillow.LanServer.Diagnostics;
using StandChillow.LanServer.Lan;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using StandChillow.LanServer.Net.Match.Host;
using StandChillow.LanServer.Net.Match.Kernel;

namespace StandChillow.LanServer.Net;

public sealed partial class GameMatchHost
{
    /// <summary>
    /// Joiner CreateWorldObject (Entity pawn): phone allocates its own netId (capture len=59
    /// used id=257, name=Tr_Tr, fusTag=101) — host must echo HasServerTime, then rpc=1 + state
    /// like phone post-create. SceneManager creates from clients stay ignored.
    /// </summary>
    private void HandleCreateWorldObject(NetPeer peer, MatchFrameFlags flags, byte[] raw)
    {
        if (Diag.LogVerbose)
            DumpCapture("match_rx_CreateWorldObject", raw);
        try
        {
            if (!MatchCodec.TryOpenBody(raw, out _, out _, out _, out var bodyBytes))
            {
                Console.WriteLine("[match-host] CreateWorldObject — could not open body");
                return;
            }

            var parsed = MatchCodec.ParseCreateWorldObjectBody(new LobbyReader(bodyBytes));
            Console.WriteLine(
                $"[match-host] CreateWorldObject kind={parsed.Kind} id={parsed.ObjectId} " +
                $"owner={parsed.OwnerActorNr?.ToString() ?? "-"} name='{parsed.TypeName}' " +
                $"fusTag={parsed.FusTag} trailLen={parsed.Trailing.Length}");

            if (!_peers.TryGetValue(peer, out var st) || st.Room is null)
                return;
            var room = st.Room;

            // Scene managers are host-authored only (bootstrap catalog ids 1–8).
            if (parsed.Kind == WorldObjectKind.SceneManager
                || IsBootstrapSceneManagerName(parsed.TypeName))
            {
                Console.WriteLine(
                    $"[match-host] ignore CreateWorldObject name='{parsed.TypeName}' " +
                    "(scene managers are host-authored)");
                return;
            }

            // Non-pawn Entity (weapon drops / planted bomb / etc.): relay + track for round cleanup.
            if (parsed.Kind != WorldObjectKind.Entity
                || parsed.TypeName is not (
                    MatchSceneManagers.PlayerPawnNameTr or MatchSceneManagers.PlayerPawnNameCt))
            {
                HandleTrackedRoundEntityCreate(peer, room, parsed);
                return;
            }

            // Pawn CWO trailing = client-authored spawn pose (44B) + a length-prefixed loadout tag
            // (character/skin — e.g. "AgentCTLincoln" in a 59B Ct trailing; empty string for a
            // default 45B trailing). The OWNER authors its own pawn, so we RELAY the trailing
            // VERBATIM. The old code rebuilt a canonical 45B pose via BuildPawnSpawnPayload, which
            // silently dropped everything past the pose block — so any buy-menu weapon / character
            // pick was lost and the pawn spawned with the host's default ("random") loadout
            // (TDM free-buy bug). Only synthesize a Sandstone pose when the client trailing is too
            // short to even read a pose (never observed for a real pawn spawn).
            byte[] trailing;
            float px, py, pz;
            if (MatchCodec.TryParsePawnSpawnTrailing(
                    parsed.Trailing, out px, out py, out pz,
                    out _, out _, out _, out _))
            {
                trailing = parsed.Trailing; // verbatim — preserves buy/loadout/character tag
                var loadoutTag = MatchCodec.TryReadPawnLoadoutTag(parsed.Trailing, out var tag)
                    ? tag
                    : null;
                Console.WriteLine(
                    $"[tdm-buy] pawn CWO owner={parsed.OwnerActorNr?.ToString() ?? "-"} " +
                    $"name='{parsed.TypeName}' trailLen={parsed.Trailing.Length} " +
                    (string.IsNullOrEmpty(loadoutTag)
                        ? "loadout=default (no tag) — relayed verbatim (was rebuilt→dropped before)"
                        : $"loadout='{loadoutTag}' — relayed verbatim (client buy/character honored)"));
            }
            else
            {
                var team = parsed.TypeName == MatchSceneManagers.PlayerPawnNameCt
                    ? MatchTeam.Ct
                    : MatchTeam.Tr;
                trailing = MatchCodec.BuildSandstonePawnSpawnPayload(team);
                var p = team == MatchTeam.Ct
                    ? MatchSceneManagers.PawnSpawn.SandstonePosCt
                    : MatchSceneManagers.PawnSpawn.SandstonePosTr;
                px = p.X;
                py = p.Y;
                pz = p.Z;
                Console.WriteLine(
                    $"[match-host] pawn trailing len={parsed.Trailing.Length} < 45 — " +
                    "using Sandstone pose (cannot preserve loadout tag)");
            }

            var owner = parsed.OwnerActorNr ?? st.ActorNr;
            List<short> staleIds;
            var clearedDead = false;
            lock (_roomGate)
            {
                // Respawn without Destroy (or race): prior living pawns for this owner become
                // radar/occlusion ghosts through walls if peers never get Destroy.
                staleIds = room.LivingPawns
                    .Where(kv => kv.Value.OwnerActorNr == owner && kv.Key != parsed.ObjectId)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var oldId in staleIds)
                    room.LivingPawns.Remove(oldId);

                room.SpawnedPawns.Add(owner);
                // OBSERVE before relay: the player's own body is the spawn proof. It cancels the
                // combat-death grace and clears both the round death and the carried-dead mark,
                // so the fighter counts alive for wipe / bomber picks (authority, not invent).
                room.Flow.PendingCombatDestroy.Remove(owner);
                clearedDead = MatchFlowRules.NoteSpawn(room.Flow, owner);
                // death is a cumulative match counter. Per-round alive state is tracked by
                // MatchFlowState.DeadActors / CarriedDeadActors and cleared by this CWO.
                room.LivingPawns[parsed.ObjectId] = new MatchLivingPawn
                {
                    ObjectId = parsed.ObjectId,
                    OwnerActorNr = owner,
                    TypeName = parsed.TypeName,
                    FusTag = parsed.FusTag,
                    TrailingPayload = trailing,
                    PosX = px,
                    PosY = py,
                    PosZ = pz,
                };
                // Issue #40: the returning client already created this replacement locally.
                // If it reuses an old body's id, that id is no longer pending cleanup.
                if (owner == st.ActorNr)
                    st.PendingWorldCleanupIds.Remove(parsed.ObjectId);
            }

            if (clearedDead)
            {
                Console.WriteLine(
                    $"[observe] pawn CWO respawn owner={owner} id={parsed.ObjectId} " +
                    "(DeadActors cleared — alive for wipe)");
            }

            // Heal peers before new CWO: TX Destroy for stale ids (phone order Destroy→Create).
            if (staleIds.Count > 0)
            {
                Console.WriteLine(
                    $"[match-host] LivingPawns replace owner={owner} stale ids=" +
                    $"[{string.Join(",", staleIds)}] → TX Destroy then id={parsed.ObjectId}");
                foreach (var oldId in staleIds)
                {
                    var destroyPkt = MatchCodec.BuildDestroyWorldObject(NextServerTime(), oldId);
                    var nD = BroadcastInitReadyExcept(
                        room, peer, destroyPkt, tag: "match_tx_DestroyWorldObject");
                    Console.WriteLine(
                        $"[match-host] TX relay DestroyWorldObject id={oldId} → peers={nD} " +
                        "(stale-pawn heal)");
                }
            }

            var echo = MatchCodec.BuildCreateWorldObject(
                NextServerTime(),
                parsed.Kind,
                parsed.ObjectId,
                parsed.TypeName,
                parsed.FusTag,
                ownerActorNr: owner,
                trailingPayload: trailing);
            // INIT-ready peers only: late joiners still loading get this pawn via snapshot
            // at their own C2 unlock — avoids double CWO (live broadcast + snapshot) ghost.
            // Exclude sender: owner already created locally; echo back doubles entities.
            var nEcho = BroadcastInitReadyExcept(room, peer, echo, tag: "match_tx_CreateWorldObject");
            Console.WriteLine(
                $"[match-host] TX relay CreateWorldObject id={parsed.ObjectId} " +
                $"pawn='{parsed.TypeName}' owner={owner} " +
                $"→ peers={nEcho} len={echo.Length}");

            // Phone after CWO: WorldObjectRpc rpc=1 gaa=AllCachedViaServer(4) field=2 + spawn tail.
            var stime = NextServerTime();
            var rpc1 = MatchCodec.BuildWorldObjectRpc(
                stime,
                parsed.ObjectId,
                rpcId: 1,
                gaaTarget: 4,
                field: 2,
                timeValue: stime / 1000.0,
                payload: MatchCodec.BuildPawnRpcSpawnTailPayload());
            var nRpc = BroadcastInitReady(room, rpc1, tag: "match_tx_WorldObjectRpc");
            Console.WriteLine(
                $"[match-host] TX relay WorldObjectRpc rpc=1 id={parsed.ObjectId} → peers={nRpc}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[match-host] CreateWorldObject handle failed: {FormatException(ex)}");
        }
    }

    /// <summary>
    /// Вернуть автору его же ChatManager-кадр: клиент рисует сообщение только после
    /// серверного эха. Форма кадра не меняется; меняется лишь адресат (только sender).
    /// </summary>
    /// <remarks>
    /// Отметка времени — новая, как у обычного релея: кадр пересобирается сервером, а не
    /// пересылается байт-в-байт (иначе это была бы ретрансляция чужого пакета).
    /// </remarks>
    private void EchoCommandToAuthor(
        NetPeer peer, MatchCodec.ParsedWorldObjectRpc parsed, string chatText, byte actorNr)
    {
        var echo = MatchCodec.BuildWorldObjectRpc(
            NextServerTime(),
            parsed.ObjectId,
            parsed.RpcId,
            parsed.GaaTarget,
            parsed.Field,
            parsed.TimeValue,
            parsed.Payload.Length > 0 ? parsed.Payload : null);
        var sent = SendCritical(peer, echo);
        Console.WriteLine(
            $"[cmd] echo → author actor={actorNr} sent={sent} text='{chatText}'");
    }

    private void HandleWorldObjectRpc(NetPeer peer, MatchFrameFlags flags, byte[] raw, bool logRpc = true)
    {
        if (logRpc && Diag.LogVerbose)
            DumpCapture("match_rx_WorldObjectRpc", raw);
        try
        {
            if (!MatchCodec.TryOpenBody(raw, out _, out _, out _, out var bodyBytes))
            {
                Console.WriteLine("[match-host] WorldObjectRpc — could not open body");
                return;
            }

            var parsed = MatchCodec.ParseWorldObjectRpcBody(new LobbyReader(bodyBytes));
            if (logRpc && Diag.LogVerbose)
                Console.WriteLine(
                    $"[match-host] WorldObjectRpc id={parsed.ObjectId} rpc={parsed.RpcId} " +
                    $"gaa={parsed.GaaTarget} field={parsed.Field} payloadLen={parsed.Payload.Length}");

            if (!_peers.TryGetValue(peer, out var st) || st.Room is null)
                return;

            var dropRelay = false;
            // Issue #53: взрыв гранаты принимает и релеит критично только мастер комнаты.
            var isGrenadeExplodeRpc = false;
            // Чат с разметкой пересобирается: остальной кадр остаётся клиентским.
            byte[]? chatPayloadOverride = null;

            // ChatManager mid-match text: length-prefixed UTF-8 payload (captures
            // 20260723_030750_1117 / 20260723_030756_1126). Lobby OpChat never sees these —
            // execute slash commands (/set start, …) via host callback when present.
            // Slash: do NOT fan-out the command text to other peers (private Server feedback).
            if (MatchChatDelivery.IsChatRpc(
                    parsed.ObjectId, IsDuelRoom(st.Room), IsDeathMatchRoom(st.Room))
                && TryDecodeChatManagerText(parsed.Payload, out var chatText))
            {
                var chatActorName = ResolveActorName(st.Room, st.ActorNr);
                Console.WriteLine(
                    $"[match-host] ChatManager text actor={st.ActorNr}" +
                    (chatActorName.Length > 0 ? $" ({chatActorName})" : "") +
                    // Байт «rpc» в теле — номер актора, который вызвал Rpc (капчи: у пешек он
                    // совпадает с owner, у RadarManager field=7 ходит 1..4 по числу игроков).
                    // В журнале видно, тем ли актором подписался клиент.
                    $" wire-author={parsed.RpcId} gaa={parsed.GaaTarget} field={parsed.Field}" +
                    $": {chatText}");

                // Обычный чат катки живёт только на 7777 — сервер и дашборд его раньше
                // не видели (в консоли была строка, но в панели чата пусто).
                // Команды сюда не отдаём: это не сообщения, их не должно быть в дашборде.
                if (!CommandAccessPolicy.IsCommandText(chatText))
                {
                    // Клиент рисует чат как rich text: «<color=red>» в сообщении перекрасил
                    // бы весь чат катки. Чистим текст и, если он изменился, подменяем
                    // payload — автор, gaa и field остаются из клиентского кадра.
                    var clean = NickPolicy.CleanChat(chatText);
                    if (clean.Length == 0)
                    {
                        Console.WriteLine(
                            "[match-host] ChatManager text — одна разметка, не релеим");
                        return;
                    }

                    if (!string.Equals(clean, chatText, StringComparison.Ordinal))
                    {
                        chatPayloadOverride = MatchCodec.BuildChatManagerTextPayload(clean);
                        Console.WriteLine(
                            $"[match-host] ChatManager text очищен: '{chatText}' → '{clean}'");
                        chatText = clean;
                    }

                    try { OnMatchChatText?.Invoke(chatActorName, chatText); }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[match-host] ChatManager text sink failed: {ex.Message}");
                    }
                }

                if (CommandAccessPolicy.IsCommandText(chatText))
                {
                    Console.WriteLine(
                        $"[cmd] RX channel=match actor={st.ActorNr} nick='{chatActorName}' " +
                        $"field={parsed.Field} cmd='{chatText}'");

                    // Сначала эхо самому автору: команда должна появиться в чате раньше
                    // ответа сервера. Тот же кадр, что сервер обычно ретранслирует, но
                    // только sender — новых полей/опкодов нет. При gaa All/Others/AllCached
                    // клиент уже выполнил rpc локально (та же политика, что у релея), и
                    // второе эхо показало бы команду дважды.
                    if (!WorldObjectRpcRelayPolicy.ExcludesSender(parsed.GaaTarget))
                        EchoCommandToAuthor(peer, parsed, chatText, st.ActorNr);

                    // Ник важнее IP: матч-пир и лобби-пир — два разных сокета (7777/7778),
                    // поэтому резолв только по IP регулярно терял игрока, и команда
                    // молча умирала. Имя актора уже лежит в комнате — берём его.
                    //
                    // Берём st.ActorNr, а не parsed.RpcId: байт «rpc» клиент заполняет сам, и
                    // /chattest доказывает, что кадр подписывается чужим актором. Команда
                    // исполняется от имени отправителя — иначе админ-права проверялись бы по
                    // нику того, кого кто-то «назначил» автором кадра.
                    try { OnMatchChatSlashCommand?.Invoke(chatActorName, peer.Address, chatText); }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[match-host] ChatManager slash handler failed: {ex.Message}");
                    }

                    // Дальше observe/relay не идём: команда не игровое событие, а
                    // повторная ретрансляция показала бы её всем или дважды автору.
                    return;
                }
            }

            // Observe-then-forward (MATCH_ARCHITECTURE): sync decode + authority update BEFORE
            // relay. Never Task.Delay; never relay-only blind for bomb/combat. Peer↔peer
            // exceptSender still updates DeadActors / fuse / wipe same tick. [observe] logs
            // only on decisive events (plant/defuse/explode) — damage attribution logs inside
            // NoteDeathMatchDamage on accept/ignore, not every hit here.
            var alliesRoom = IsAlliesRoom(st.Room);
            // Allies gold plant = field=3; field=1 near C2=22/31 is round-start reset (relay only).
            // Ranked/Escalation carry plant = field=1/2.
            var isAlliesPlantField = alliesRoom
                && parsed.Field == MatchFlowTestParams.BombManagerFieldEscalationAutoPlant;
            var isRankedPlantField = !alliesRoom
                && parsed.Field is MatchFlowTestParams.BombManagerFieldPlantNyo
                    or MatchFlowTestParams.BombManagerFieldPlantNyu;
            if (parsed.ObjectId == MatchFlowTestParams.BombManagerObjectId
                && (isAlliesPlantField || isRankedPlantField))
            {
                // Issue #33: no plant decision is made here. The bomb is a carried entity — the
                // bomber can drop it, death drops it, another attacker picks it up — so the rule
                // lives in MatchPlantPolicy and is asked exactly once, inside TryEnterBombPlanted.
                // This block only reacts to the verdict (relay pose for a reset/equip, drop for a
                // plant that must not reach peers, keep the exceptSender relay on accept).
                var payloadCopy = parsed.Payload.Length > 0
                    ? (byte[])parsed.Payload.Clone()
                    : null;
                var decision = TryEnterBombPlanted(
                    st.Room,
                    sourceField: (byte)parsed.Field,
                    plantPayload: payloadCopy,
                    plantTimeValue: parsed.TimeValue,
                    rpcId: parsed.RpcId,
                    gaaTarget: parsed.GaaTarget,
                    planterActorNr: st.ActorNr,
                    planterPeer: peer);
                if (!decision.Accepted)
                {
                    dropRelay = !decision.RelayPoseOnly;
                    Console.WriteLine(
                        $"[observe] BombManager plant field={parsed.Field} from actor={st.ActorNr} " +
                        $"{(decision.RelayPoseOnly ? "not a plant (reset/equip) — pose relay only" : "dropped — no relay")}");
                }
                else if (alliesRoom)
                {
                    // The fan-out above is the whole delivery: the planter applied the plant
                    // locally and every other INIT-ready peer got the rebuilt Rpc exactly once.
                    // Relaying the planter's original packet on top of that is a second plant on
                    // the wire — the phone answers «Invalid bomber» (latest-2.log, round 2).
                    // Issue #40: if this accepted plant is also the packet that proves the
                    // planter's world, the post-gate snapshot must not sync the plant back to him.
                    st.SuppressPlantSyncOnce = true;
                    var nReady = CountInitReadyPeers(st.Room);
                    Console.WriteLine(
                        $"[observe] {AlliesFamilyLogTag(st.Room)} plant fan-out peers={decision.FanOutPeers} " +
                        $"initReady={nReady} plantUtc={st.Room.Flow.BombPlantedUtc:O} — original Rpc not " +
                        "relayed (fan-out is the single delivery)");
                    dropRelay = MatchBombRpcDelivery.SuppressOriginalRelay(
                        alliesFamily: true, plantAccepted: true);
                }
            }
            else if (alliesRoom
                     && parsed.ObjectId == MatchFlowTestParams.BombManagerObjectId
                     && parsed.Field is MatchFlowTestParams.BombManagerFieldPlantNyo
                         or MatchFlowTestParams.BombManagerFieldPlantNyu)
            {
                // Gold field=1 near C2=22/31 = round-start reset — relay only, never C2=40.
                Console.WriteLine(
                    $"[observe] Allies BombManager field={parsed.Field} " +
                    $"from actor={st.ActorNr} (reset/equip — relay only, not plant)");
            }
            else if (parsed.ObjectId == MatchFlowTestParams.BombManagerObjectId
                     && parsed.Field == MatchFlowTestParams.BombManagerFieldNzu)
            {
                Console.WriteLine(
                    $"[observe] BombManager field=6 nzu from actor={st.ActorNr} " +
                    $"payloadLen={parsed.Payload.Length} (defuse/explode — apply before relay)");
                HandleBombManagerNzu(st.Room, parsed.Payload, senderActorNr: st.ActorNr);
            }
            else if (parsed.ObjectId == MatchFlowTestParams.BombManagerObjectId
                     && parsed.Field == MatchFlowTestParams.BombManagerFieldNzg)
            {
                Console.WriteLine(
                    $"[observe] BombManager field=5 nzg from actor={st.ActorNr} " +
                    $"(logged only, payloadLen={parsed.Payload.Length})");
            }
            else if (parsed.Field == DeathMatchFlowParams.PawnDamageRpcField
                     && parsed.ObjectId != MatchFlowTestParams.BombManagerObjectId)
            {
                // Attribution only for living fighter pawns — exclude WeaponDropManager (id=4)
                // and other scene managers that also use field=5.
                // Every mode relays field=5 unconditionally: WeaponDropManager carries the
                // weapon pickup on the same field, so dropping "non-pawn" RPCs left the
                // dropped gun on the ground for everyone else (Duel desync). Duel only
                // differs in the attribution call (NoteDuelPawnDamage).
                bool isLivingPawn;
                bool duelRoom;
                lock (_roomGate)
                {
                    isLivingPawn = st.Room.LivingPawns.ContainsKey(parsed.ObjectId);
                    duelRoom = IsDuelRoom(st.Room);
                }

                if (duelRoom)
                {
                    // 2v2 parity: field=5 is always relayed (WeaponDropManager id=4 carries
                    // the pickup); only damage attribution is pawn-gated.
                    if (!DuelPawnDamageRelay.Relays(isLivingPawn))
                        dropRelay = true;
                    if (DuelPawnDamageRelay.AttributesDamage(isLivingPawn))
                        NoteDuelPawnDamage(
                            st.Room,
                            attackerActorNr: st.ActorNr,
                            victimPawnId: parsed.ObjectId,
                            damagePayload: parsed.Payload);
                }
                else if (isLivingPawn)
                {
                    NoteDeathMatchDamage(
                        st.Room,
                        attackerActorNr: st.ActorNr,
                        victimPawnId: parsed.ObjectId,
                        damagePayload: parsed.Payload);
                }
            }
            else if (MatchGrenadeWire.IsExplodeRpc(parsed.ObjectId, parsed.Field))
            {
                // Issue #53: field=2 (explode) считает и присылает мастер-клиент комнаты.
                // Чужой взрыв — шум/чит, релей не пускаем. Свой (от текущего мастера)
                // уходит ниже критичным путём, только INIT-ready и кроме отправителя.
                byte masterActorNr;
                lock (_roomGate)
                    masterActorNr = st.Room.MasterActorNr;
                if (!MatchGrenadeWire.AcceptsExplode(st.ActorNr, masterActorNr))
                {
                    Console.WriteLine(
                        $"[grenade] field=2 от actor={st.ActorNr} отклонён: мастер={masterActorNr}");
                    dropRelay = true;
                }
                else
                {
                    isGrenadeExplodeRpc = true;
                    Console.WriteLine(
                        $"[grenade] field=2 от мастера actor={st.ActorNr} — критичный релей");
                }
            }

            if (dropRelay)
                return;

            // Echo with HasServerTime (client TX is flags=None).
            // gaa AllCached(2) / Others(1) / All(0): client already executeImmediate — do NOT
            // echo back to sender (WeaponDropManager field 4/5 ping-pong flood,
            // run-20260722_102505). gaa *ViaServer(3/4): client waits for host — include sender.
            // ChatManager (id=7): always fan-out to every other INIT-ready peer (never drop a
            // team side). ViaServer includes sender; Others excludes only the speaker.
            var stime = NextServerTime();
            var outPayload = chatPayloadOverride ?? parsed.Payload;
            var echo = MatchCodec.BuildWorldObjectRpc(
                stime,
                parsed.ObjectId,
                parsed.RpcId,
                parsed.GaaTarget,
                parsed.Field,
                parsed.TimeValue,
                outPayload.Length > 0 ? outPayload : null);
            // Взрыв гранаты всегда без отправителя: мастер применил его локально.
            NetPeer? exceptSender = isGrenadeExplodeRpc
                || WorldObjectRpcRelayPolicy.ExcludesSender(parsed.GaaTarget)
                ? peer
                : null;

            // BombManager Rpc carry plant / defuse / explode. Relaying them is structural: a
            // dropped defuse or explode Rpc leaves that peer in a live round that is already
            // over on everyone else (#33). ChatManager Rpc is structural for the same reason:
            // the client does not draw its own bubble, it waits for this echo — a drop here is
            // a message nobody ever sees (MatchChatDelivery). Everything else stays droppable.
            var isBombManagerRpc = parsed.ObjectId == MatchFlowTestParams.BombManagerObjectId;
            var duelRpcRoom = IsDuelRoom(st.Room);
            var tdmRpcRoom = IsDeathMatchRoom(st.Room);
            var isChatManagerRpc = MatchChatDelivery.IsChatRpc(
                parsed.ObjectId, duelRpcRoom, tdmRpcRoom);
            var n = isGrenadeExplodeRpc
                || MatchChatDelivery.IsStructuralRpc(parsed.ObjectId, duelRpcRoom, tdmRpcRoom)
                ? BroadcastInitReadyCritical(
                    st.Room, echo, tag: "match_tx_WorldObjectRpc", except: exceptSender)
                : BroadcastInitReadyExcept(
                    st.Room, exceptSender, echo, tag: "match_tx_WorldObjectRpc", capture: logRpc);
            if (logRpc)
            {
                var critical = isBombManagerRpc ? " critical=bomb"
                    : isChatManagerRpc ? " critical=chat"
                    : isGrenadeExplodeRpc ? " critical=grenade" : "";
                Console.WriteLine(
                    $"[match-host] TX relay WorldObjectRpc id={parsed.ObjectId} rpc={parsed.RpcId} " +
                    $"→ peers={n} exceptSender={(exceptSender is null ? "no(ViaServer)" : "yes")}{critical}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[match-host] WorldObjectRpc handle failed: {FormatException(ex)}");
        }
    }

    /// <summary>
    /// DestroyWorldObject (<c>fuo=201</c> / <c>fuu</c>): client body = i16 id (capture len=4).
    /// Must relay HasServerTime to other INIT-ready peers — without this, drops/shields/old
    /// pawns stack on peers (weapon multiply, eternal spawn shield, radar ghosts through walls).
    /// </summary>
    private void HandleDestroyWorldObject(NetPeer peer, MatchFrameFlags flags, byte[] raw)
    {
        if (Diag.LogVerbose)
            DumpCapture("match_rx_DestroyWorldObject", raw);
        try
        {
            if (!MatchCodec.TryOpenBody(raw, out _, out _, out _, out var bodyBytes))
            {
                Console.WriteLine("[match-host] DestroyWorldObject — could not open body");
                return;
            }

            var objectId = MatchCodec.ParseDestroyWorldObjectBody(new LobbyReader(bodyBytes));
            if (!_peers.TryGetValue(peer, out var st) || st.Room is null)
                return;
            var room = st.Room;

            // Issue #40: the client already destroyed this object locally; do not send it a
            // second cleanup Destroy for the same id when the world gate opens.
            lock (_roomGate)
                st.PendingWorldCleanupIds.Remove(objectId);

            // OBSERVE first: drop LivingPawns / track combat-death grace, then relay promptly.
            var removed = false;
            var removedTracked = false;
            byte? ownerNr = null;
            lock (_roomGate)
            {
                if (room.LivingPawns.TryGetValue(objectId, out var pawn))
                {
                    ownerNr = pawn.OwnerActorNr;
                    removed = room.LivingPawns.Remove(objectId);
                }
                removedTracked = room.TrackedRoundEntities.Remove(objectId);
            }

            if (ownerNr is { } owner)
            {
                Console.WriteLine(
                    $"[observe] DestroyWorldObject id={objectId} owner={owner} " +
                    "(LivingPawn remove → combat-death grace before relay)");
                NotePawnDestroyed(room, owner);
            }

            var echo = MatchCodec.BuildDestroyWorldObject(NextServerTime(), objectId);
            var n = BroadcastInitReadyExcept(room, peer, echo, tag: "match_tx_DestroyWorldObject");
            var unreg = removed ? "LivingPawn" : removedTracked ? "TrackedRoundEntity" : "none";
            Console.WriteLine(
                $"[match-host] TX relay DestroyWorldObject id={objectId} → peers={n} " +
                $"unregistered={unreg}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[match-host] DestroyWorldObject handle failed: {FormatException(ex)}");
        }
    }

    /// <summary>
    /// LiteNetLib latency tick → actor prop <c>ping</c> = <see cref="NetPeer.RoundTripTime"/>.
    /// Same key/type as client SetProperty ping (int); value is server-measured.
    /// </summary>
    private void OnPeerLatencyUpdate(NetPeer peer, int latency)
    {
        if (!_peers.TryGetValue(peer, out var st) || st.Room is null || st.ActorNr == 0)
            return;
        if (!st.BootstrapSent)
            return;

        var rtt = Math.Max(0, peer.RoundTripTime);
        var room = st.Room;
        var actorNr = st.ActorNr;
        lock (_roomGate)
        {
            if (room.ActorProps.TryGetValue((actorNr, MatchRoomPropKeys.Ping), out var prev)
                && prev.Kind == LobbyVariantKind.Int
                && prev.Int == rtt)
                return;
            room.ActorProps[(actorNr, MatchRoomPropKeys.Ping)] = LobbyVariant.FromInt(rtt);
        }

        var pkt = MatchCodec.BuildSetProperty(
            NextServerTime(), actorNr, MatchRoomPropKeys.Ping, LobbyVariant.FromInt(rtt));
        BroadcastRoom(room, pkt, tag: "match_tx_SetProperty");
        if (Diag.LogVerbose)
            Console.WriteLine(
                $"[match-host] ping from RTT actor={actorNr} rtt={rtt}ms (LNL latency={latency})");
    }

    private void HandleWorldObjectStateRelay(NetPeer peer, byte[] raw)
    {
        // Owner fat State after CWO — relay as-is (flags=None) to other INIT-ready peers.
        // Prefer this over host-invented thin standing ticks (phone does relay, not invent).
        // Pose/State is not combat authority: alive/HP lethality comes from death/kills props
        // + LivingPawns (see observe-then-forward). Mark OwnerSendsState only — no invent HP.
        if (!_peers.TryGetValue(peer, out var st) || st.Room is null)
            return;

        // Capture RX — this is the packet the phones flood and the host previously never
        // dumped, which made captures look like clients "went silent" after their CWO.
        // Rate-capped: State floods ~10Hz/pawn; first N + every Kth keeps the join phase
        // (where stumbles happen) while not flooding the disk for minutes on end.
        if (Diag.LogVerbose)
        {
            var rxCount = Interlocked.Increment(ref _stateRelayRxCaptures);
            if (rxCount <= StateRelayCaptureFirst || rxCount % StateRelayCaptureEveryK == 0)
                DumpCapture($"match_rx_{st.ActorNr:D3}_WorldObjectState", raw);
        }

        short? objectId = null;
        if (raw.Length >= 4
            && MatchCodec.TryParseEnvelope(raw, out _, out var op, out _, out var bodyOffset)
            && op == MatchOpcode.WorldObjectState
            && raw.Length >= bodyOffset + 2)
        {
            objectId = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(bodyOffset, 2));
            lock (_roomGate)
            {
                if (st.Room.LivingPawns.TryGetValue(objectId.Value, out var pawn))
                    pawn.OwnerSendsState = true;
            }
        }

        // Межверсионный интероп: до якоря позы 2.1 и 2.07 совпадают, а хвост снаряжения
        // сериализован по-разному (docs/PROTOCOL_STATE.md §6) — наивная замена тегов даёт
        // 0/676 валидных кадров. Своему поколению уходит ровно тот же массив (passthrough,
        // байт-в-байт), чужому — пересобранный хвост, один раз на поколение. Кадр, который
        // не разложился РОВНО до конца, чужому не отправляем: его клиент ждёт свой трейлер.
        var senderIs21 = st.IsClient21;
        byte[]? payloadFor21 = null;
        byte[]? payloadFor207 = null;
        var tried21 = false;
        var tried207 = false;
        var fallbacksBefore = StateInterop.FallbackTrailCount;
        var skipsBefore = Volatile.Read(ref _stateInteropSkips);

        byte[]? PayloadFor(MatchPeerState recipient)
        {
            if (recipient.IsClient21 == senderIs21)
                return raw;
            if (recipient.IsClient21)
            {
                if (!tried21)
                {
                    tried21 = true;
                    if (StateInterop.TryTranslate(raw, senderIs21, toClient21: true, out var buf))
                        payloadFor21 = buf;
                    else
                        Interlocked.Increment(ref _stateInteropSkips);
                }
                return payloadFor21;
            }

            if (!tried207)
            {
                tried207 = true;
                if (StateInterop.TryTranslate(raw, senderIs21, toClient21: false, out var buf))
                    payloadFor207 = buf;
                else
                    Interlocked.Increment(ref _stateInteropSkips);
            }
            return payloadFor207;
        }

        var n = BroadcastInitReadyUnreliableExcept(st.Room, peer, PayloadFor);

        var interopFallback = StateInterop.FallbackTrailCount - fallbacksBefore;
        if (interopFallback > 0)
        {
            var total = Interlocked.Add(ref _stateInteropFallbacks, (int)interopFallback);
            if (total <= StateLogFirst || total % StateLogEveryK == 0)
                Console.WriteLine(
                    $"[match-host] State interop: no paired trail shape id={objectId?.ToString() ?? "?"} " +
                    $"sender21={senderIs21} → canonical empty; total={total}");
        }
        var interopSkips = Volatile.Read(ref _stateInteropSkips) - skipsBefore;
        if (interopSkips > 0)
        {
            var total = Volatile.Read(ref _stateInteropSkips);
            if (total <= StateLogFirst || total % StateLogEveryK == 0)
                Console.WriteLine(
                    "[match-host] State interop: tail did not parse — frame dropped for foreign " +
                    $"peers total={total}");
        }

        // Capture relay TX — what the host forwards to the other peers. Without this the
        // other client's capture has no host-side view of the relayed State stream.
        if (Diag.LogVerbose)
        {
            var txCount = Interlocked.Increment(ref _stateRelayTxCaptures);
            if (txCount <= StateRelayCaptureFirst || txCount % StateRelayCaptureEveryK == 0)
                DumpCapture($"match_tx_{st.ActorNr:D3}_WorldObjectState_relay", raw);
        }
        var logged = Interlocked.Increment(ref _stateRelayLogged);
        if (logged <= StateLogFirst || logged % StateLogEveryK == 0)
        {
            Console.WriteLine(
                $"[match-host] TX relay WorldObjectState id={objectId?.ToString() ?? "?"} " +
                $"len={raw.Length} → peers={n}");
        }
    }

    private void TickLivingPawnStates()
    {
        List<(MatchRoom Room, MatchLivingPawn Pawn)> snapshot;
        lock (_roomGate)
        {
            // Skip pawns whose owner already streams fat State — relay handles those.
            snapshot = _roomsByPassword.Values
                .SelectMany(r => r.LivingPawns.Values
                    .Where(p => !p.OwnerSendsState)
                    .Select(p => (r, p)))
                .ToList();
            if (snapshot.Count == 0)
                return;
            foreach (var (_, pawn) in snapshot)
            {
                pawn.Seq++;
                pawn.TickTime += 0.05f;
            }
        }

        // Issue #24: do NOT fabricate WorldObjectState for pawns whose owner has not streamed
        // yet. Gold phone hosts only ever forward the owner's own State record; the host-authored
        // "standing" record has a zeroed mid-body avatar block, which the 2.07 client parses as
        // an out-of-range `weaponType` (WeaponrySnapshot) and logs an ArgumentException on every
        // spawn of another player. A pawn with no owner State simply keeps its CreateWorldObject
        // pose on other clients — the same as a phone host before the first owner tick.
        foreach (var (_, pawn) in snapshot)
        {
            if (pawn.Seq == 1 || pawn.Seq % 40 == 0)
            {
                Console.WriteLine(
                    $"[match-host] SKIP host WorldObjectState id={pawn.ObjectId} " +
                    $"seq={pawn.Seq} (owner has not streamed State yet — relay-only per #24; " +
                    "fabricated State carries no real weaponType)");
            }
        }
    }

    private static bool IsBootstrapSceneManagerName(string typeName)
    {
        foreach (var e in MatchSceneManagers.Bootstrap)
        {
            if (string.Equals(e.Name, typeName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Relay + track a non-pawn Entity CreateWorldObject (drops / planted bomb entities).
    /// Destroyed on RoundEnd / PreStart via <see cref="DestroyTrackedRoundEntities"/>.
    /// </summary>
    private void HandleTrackedRoundEntityCreate(
        NetPeer peer, MatchRoom room, MatchCodec.ParsedCreateWorldObject parsed)
    {
        var echo = MatchCodec.BuildCreateWorldObject(
            NextServerTime(),
            parsed.Kind,
            parsed.ObjectId,
            parsed.TypeName,
            parsed.FusTag,
            ownerActorNr: parsed.OwnerActorNr,
            trailingPayload: parsed.Trailing);
        lock (_roomGate)
            room.TrackedRoundEntities[parsed.ObjectId] = new TrackedRoundEntity(parsed);
        var n = BroadcastInitReadyExcept(room, peer, echo, tag: "match_tx_CreateWorldObject");
        Console.WriteLine(
            $"[match-host] TX relay CreateWorldObject id={parsed.ObjectId} " +
            $"entity='{parsed.TypeName}' (tracked round) → peers={n} len={echo.Length}");
    }

    /// <summary>
    /// Phone-host clears leftover drops / planted entities between rounds. Dedicated host
    /// DestroyWorldObject's every tracked non-scene Entity id (not LivingPawns, not scene
    /// managers). BombManager scene id=8 is never destroyed — BombPlanted=false +
    /// BombPlantedUtc cleared + PendingBombPlant=false + fresh bomberId on PreStart;
    /// plant Rpc is evidence-only during RoundLive (no deferred invent). PlantedBombController is local
    /// (cleared by relayed field=6 nzu / client phase respawn) — no evidenced BombManager
    /// reset Rpc to invent.
    /// </summary>
    private void DestroyTrackedRoundEntities(MatchRoom room, string reason)
    {
        List<(short Id, string Name)> toDestroy;
        lock (_roomGate)
        {
            toDestroy = room.TrackedRoundEntities
                .Select(kv => (kv.Key, kv.Value.TypeName))
                .ToList();
            room.TrackedRoundEntities.Clear();
        }

        if (toDestroy.Count == 0)
        {
            Console.WriteLine(
                $"[match-flow] bomb/round cleanup — no tracked entities reason={reason}");
            return;
        }

        var destroyed = 0;
        foreach (var (id, name) in toDestroy)
        {
            // Never Destroy bootstrap scene managers if somehow tracked.
            if (id >= 1 && id <= 8)
                continue;
            var destroyPkt = MatchCodec.BuildDestroyWorldObject(NextServerTime(), id);
            var n = BroadcastInitReady(room, destroyPkt, tag: "match_tx_DestroyWorldObject");
            destroyed++;
            Console.WriteLine(
                $"[match-flow] round cleanup destroy id={id} name='{name}' " +
                $"→ peers={n} reason={reason}");
        }
        Console.WriteLine(
            $"[match-flow] bomb/round cleanup done destroyed={destroyed}/{toDestroy.Count} " +
            $"reason={reason}");
    }

    /// <summary>
    /// ChatManager Rpc payload: single length byte + UTF-8 text (live Dedik captures
    /// <c>payloadLen=9</c> «херь», <c>payloadLen=10</c> «ну да»). Lives in
    /// <see cref="MatchCodec.TryParseChatManagerText"/> so the same rule is used by the host
    /// when it <b>sends</b> chat and covered by tests; never invents text from opaque bytes.
    /// </summary>
    private static bool TryDecodeChatManagerText(ReadOnlySpan<byte> payload, out string text) =>
        MatchCodec.TryParseChatManagerText(payload, out text);

    /// <summary>
    /// Ник актора из ростера комнаты. Пустая строка, если комната про него не знает —
    /// тогда вызывающий сам решает, чем резолвить игрока дальше.
    /// </summary>
    private string ResolveActorName(MatchRoom? room, byte actorNr)
    {
        if (room is null)
            return string.Empty;

        lock (_roomGate)
        {
            foreach (var (nr, name, _) in room.Actors)
            {
                if (nr != actorNr)
                    continue;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                return name;
            }
        }

        return string.Empty;
    }

}
