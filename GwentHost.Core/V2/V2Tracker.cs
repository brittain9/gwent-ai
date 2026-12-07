using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using GwentAI.Search;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using HarmonyLib;

namespace GwentHost.V2
{
    public readonly struct StaticCardMeta
    {
        public readonly int TemplateId;
        public readonly int VocabId;
        public readonly ECardTier Tier;
        public readonly EFactionId Faction;
        public readonly bool IsUnit;
        public readonly bool IsDisloyal;
        public readonly bool IsAmbush;
        public readonly bool IsCollectible;
        public readonly int BasePower;

        public StaticCardMeta(int templateId, int vocabId, CardTemplate t)
        {
            TemplateId = templateId;
            VocabId = vocabId;
            Tier = t.Tier;
            Faction = t.FactionId;
            IsUnit = (t.Type & (ECardType.Unit | ECardType.UnitEvent)) != 0;
            IsDisloyal = (t.Tokens & ECardToken.Disloyal) != 0 || t.Placement.OpponentSide != 0;
            IsAmbush = t.IsAmbush;
            IsCollectible = t.Availability == EAvailability.BaseSet && (int)t.Kind == 1;
            BasePower = t.Power;
        }
    }

    /// <summary>
    /// Vocab and static card metadata table built directly at runtime from the player's
    /// own GameSharedData.SharedRuntimeTemplates (sorted ascending by TemplateId, matching
    /// v2.rs vocab indices 1..N with 0 = pad/hidden).
    /// </summary>
    public sealed class V2Catalog
    {
        public const int TplCiriNova = 201626;
        public const int TplShupe = 201627;
        public const int TplStefanSkellen = 162106;
        public const int TplFoltest = 200168;
        public const int TplDennisCranmer = 142201;
        public const int TplClanVeteran = 200046;
        public const int TplHawkerSupport = 142312;
        public const int TplVriheddDragoon = 142205;
        public const int TplDandelion = 122201;
        public const int TplMahakamHorn = 201653;
        public const int TplNekker = 132305;
        public const int TplBloodyBaron = 122101;
        public const int TplHattori = 200520;
        public const int TplBraenn = 142209;
        public const int TplElvenSwordmaster = 200535;
        public const int TplVriheddVanguard = 142309;
        public const int TplFarseer = 200136;
        public const int TplSheldonSkaggs = 142212;
        public const int TplTheGuardian = 162401;
        public const int CatDwarfBit = 47;
        public const int CatTuirseachBit = 29;

        public readonly int VocabSize;
        public readonly Dictionary<int, int> TemplateToVocab = new Dictionary<int, int>();
        public readonly int[] VocabToTemplate;
        public readonly StaticCardMeta[] MetaByVocab;
        public readonly Dictionary<int, CardTemplate> TemplatesById = new Dictionary<int, CardTemplate>();
        public readonly Dictionary<EFactionId, List<int>> CollectibleByFaction = new Dictionary<EFactionId, List<int>>();
        public readonly List<int> AllCollectible = new List<int>();
        public readonly int PlaceholderTemplateId;
        public readonly SpawnCardNode[] SpawnCardNodes;
        public readonly CardPowerAttackVar[] AttackVars;

        private static readonly AccessTools.FieldRef<SpawnCardNode, List<ushort>> s_SpawnedCardIds =
            AccessTools.FieldRefAccess<SpawnCardNode, List<ushort>>("m_SpawnedCardIds");

        public V2Catalog(GameSharedData shared)
        {
            int unknownId = CardDefinition.Unknown.TemplateId;
            int graveyardId = CardDefinition.Graveyard.TemplateId;
            var sorted = shared.SharedRuntimeTemplates
                .Where(kv => kv.Key > 0 && kv.Key != unknownId && kv.Key != graveyardId)
                .OrderBy(kv => kv.Key)
                .ToList();

            VocabSize = sorted.Count + 1;
            VocabToTemplate = new int[VocabSize];
            MetaByVocab = new StaticCardMeta[VocabSize];

            int placeholder = 0;
            for (int i = 0; i < sorted.Count; i++)
            {
                int tid = sorted[i].Key;
                CardTemplate t = sorted[i].Value.Template;
                int v = i + 1;
                TemplateToVocab[tid] = v;
                VocabToTemplate[v] = tid;
                TemplatesById[tid] = t;
                StaticCardMeta meta = new StaticCardMeta(tid, v, t);
                MetaByVocab[v] = meta;

                if (meta.IsCollectible && t.Tier != ECardTier.Leader)
                {
                    AllCollectible.Add(tid);
                    if (!CollectibleByFaction.TryGetValue(t.FactionId, out List<int> facList))
                    {
                        facList = new List<int>();
                        CollectibleByFaction[t.FactionId] = facList;
                    }
                    facList.Add(tid);
                }

                if (placeholder == 0 && t.Availability == EAvailability.BaseSet && t.Tier == ECardTier.Bronze
                    && !t.IsAmbush && (sorted[i].Value.Ability == null || sorted[i].Value.Ability.Nodes == null || sorted[i].Value.Ability.Nodes.Count == 0))
                {
                    placeholder = tid;
                }
            }
            if (placeholder == 0 && AllCollectible.Count > 0)
            {
                placeholder = AllCollectible[0];
            }
            PlaceholderTemplateId = placeholder;
            CollectSharedGraphState(shared, out SpawnCardNodes, out AttackVars);
        }

        private static void CollectSharedGraphState(GameSharedData shared, out SpawnCardNode[] spawnNodes, out CardPowerAttackVar[] attackVars)
        {
            var seenAbilities = new HashSet<AAbility>(ReferenceEqualityComparer.Instance);
            var seenSpawns = new HashSet<SpawnCardNode>(ReferenceEqualityComparer.Instance);
            var seenAttacks = new HashSet<CardPowerAttackVar>(ReferenceEqualityComparer.Instance);
            var attackFieldsByType = new Dictionary<Type, FieldInfo[]>();

            void InspectAbility(AAbility ability)
            {
                if (ability == null || !seenAbilities.Add(ability))
                {
                    return;
                }
                CollectVars(ability.TemporaryVariables?.Variables, seenAttacks);
                CollectVars(ability.PersistentVariables?.Variables, seenAttacks);
                if (ability.Nodes == null)
                {
                    return;
                }
                for (int i = 0; i < ability.Nodes.Count; i++)
                {
                    AAbilityNode node = ability.Nodes[i];
                    if (node == null)
                    {
                        continue;
                    }
                    if (node is SpawnCardNode spawnNode)
                    {
                        seenSpawns.Add(spawnNode);
                    }
                    FieldInfo[] fields = GetAttackVarFields(node.GetType(), attackFieldsByType);
                    for (int f = 0; f < fields.Length; f++)
                    {
                        if (fields[f].GetValue(node) is CardPowerAttackVar attackVar)
                        {
                            seenAttacks.Add(attackVar);
                        }
                    }
                }
            }

            foreach (RuntimeCardTemplate runtime in shared.SharedRuntimeTemplates.Values)
            {
                InspectAbility(runtime?.Ability);
            }
            if (shared.LocationTokenAbilities != null)
            {
                for (int i = 0; i < shared.LocationTokenAbilities.Length; i++)
                {
                    InspectAbility(shared.LocationTokenAbilities[i]);
                }
            }

            spawnNodes = seenSpawns.ToArray();
            attackVars = seenAttacks.ToArray();
        }

        private static void CollectVars(List<AVar> vars, HashSet<CardPowerAttackVar> dst)
        {
            if (vars == null) return;
            for (int i = 0; i < vars.Count; i++)
            {
                if (vars[i] is CardPowerAttackVar attackVar)
                {
                    dst.Add(attackVar);
                }
            }
        }

        private static FieldInfo[] GetAttackVarFields(Type type, Dictionary<Type, FieldInfo[]> cache)
        {
            if (cache.TryGetValue(type, out FieldInfo[] cached))
            {
                return cached;
            }
            List<FieldInfo> found = null;
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                FieldInfo[] declared = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                for (int i = 0; i < declared.Length; i++)
                {
                    if (typeof(CardPowerAttackVar).IsAssignableFrom(declared[i].FieldType))
                    {
                        (found ??= new List<FieldInfo>()).Add(declared[i]);
                    }
                }
            }
            FieldInfo[] result = found != null ? found.ToArray() : Array.Empty<FieldInfo>();
            cache[type] = result;
            return result;
        }

        internal List<(int NodeIndex, ushort[] Ids)> CaptureSpawnedCardIds()
        {
            List<(int NodeIndex, ushort[] Ids)> captured = null;
            for (int i = 0; i < SpawnCardNodes.Length; i++)
            {
                List<ushort> ids = s_SpawnedCardIds(SpawnCardNodes[i]);
                if (ids != null && ids.Count > 0)
                {
                    (captured ??= new List<(int, ushort[])>()).Add((i, ids.ToArray()));
                }
            }
            return captured;
        }

        internal void ClearSpawnedCardIds()
        {
            for (int i = 0; i < SpawnCardNodes.Length; i++)
            {
                s_SpawnedCardIds(SpawnCardNodes[i])?.Clear();
            }
        }

        internal void RestoreSpawnedCardIds(List<(int NodeIndex, ushort[] Ids)> saved)
        {
            ClearSpawnedCardIds();
            if (saved == null)
            {
                return;
            }
            for (int i = 0; i < saved.Count; i++)
            {
                var (nodeIndex, ids) = saved[i];
                if (nodeIndex >= 0 && nodeIndex < SpawnCardNodes.Length && ids != null && ids.Length > 0)
                {
                    List<ushort> dst = s_SpawnedCardIds(SpawnCardNodes[nodeIndex]);
                    if (dst != null)
                    {
                        for (int k = 0; k < ids.Length; k++)
                        {
                            dst.Add(ids[k]);
                        }
                    }
                }
            }
        }

        internal void ClearAttackVars()
        {
            for (int i = 0; i < AttackVars.Length; i++)
            {
                AttackVars[i].Reset();
            }
        }

        public int ToVocab(int templateId)
        {
            if (templateId <= 0)
            {
                return 0;
            }
            return TemplateToVocab.TryGetValue(templateId, out int v) ? v : 0;
        }

        public bool TryGetMeta(int vocabId, out StaticCardMeta meta)
        {
            if (vocabId > 0 && vocabId < MetaByVocab.Length)
            {
                meta = MetaByVocab[vocabId];
                return true;
            }
            meta = default;
            return false;
        }

        public bool TryGetTemplate(int templateId, out CardTemplate template)
        {
            return TemplatesById.TryGetValue(templateId, out template);
        }

        public bool HasCategoryBit(int templateId, int bit)
        {
            if (bit < 0 || !TemplatesById.TryGetValue(templateId, out CardTemplate t) || t?.Categories?.Value == null)
            {
                return false;
            }
            ulong[] words = t.Categories.Value.BitMasks;
            int wi = bit / 64;
            int bi = bit % 64;
            return words != null && wi < words.Length && ((words[wi] >> bi) & 1UL) != 0;
        }
    }

    public readonly struct BounceReset
    {
        public readonly ushort CardId;
        public readonly int TemplateId;
        public readonly int BasePower;
        public readonly bool ToOppZone;

        public BounceReset(ushort cardId, int templateId, int basePower, bool toOppZone)
        {
            CardId = cardId;
            TemplateId = templateId;
            BasePower = basePower;
            ToOppZone = toOppZone;
        }
    }

    public struct PublicBuffSummary
    {
        public int Foltest;
        public int DennisCranmer;
        public int ClanVeteran;
        public int HawkerSupport;
        public int Dandelion;
        public int MahakamHorn;
        public int DragoonTicks;
        public int Consumes;
        public int EnemyDestroys;
        public int SkellenTopPending;
    }

    /// <summary>
    /// Strictly-fair public event tracker matching Rust `PublicTracker` (`engine-py/src/v2.rs`).
    /// Never reads hidden opponent card templates.
    /// </summary>
    public sealed class V2Tracker
    {
        private const int MaxAutoAdvance = 64;
        private static readonly ConditionalWeakTable<GameController, V2Tracker> s_Active = new ConditionalWeakTable<GameController, V2Tracker>();
        private static bool s_HookInstalled;

        public readonly int[] Consumes = new int[2];
        public readonly int[] EnemyDestroys = new int[2];
        public readonly int[] DragoonTicks = new int[2];
        public readonly int[] SkellenTopPending = new int[2];
        public readonly List<ushort>[] OwnKnownTop = { new List<ushort>(), new List<ushort>() };
        public readonly List<ushort>[] PublicTopSpawns = { new List<ushort>(), new List<ushort>() };
        public readonly List<BounceReset>[] PendingBounceResets = { new List<BounceReset>(), new List<BounceReset>() };
        private readonly HashSet<ushort> m_TrackedTopSpawns = new HashSet<ushort>();
        private readonly List<(EPlayerId PlayerId, ushort CardId)> m_PlayedEntries = new List<(EPlayerId, ushort)>();
        private int m_SyncedHistoryIndex;
        private bool m_TrackReplayMoves;
        private int m_LastDecisionTurn = -1;
        private int m_DecisionStep;
        private int m_AutoSteps;
        public int TurnId { get; private set; }
        internal int StepInTurn => m_LastDecisionTurn == TurnId ? m_DecisionStep : 0;
        internal int SyncedHistoryIndex => m_SyncedHistoryIndex;

        public readonly Dictionary<ushort, int>[] Remembered = { new Dictionary<ushort, int>(), new Dictionary<ushort, int>() };
        public readonly Dictionary<ushort, (int Curr, int Base)>[] RememberedPower = { new Dictionary<ushort, (int, int)>(), new Dictionary<ushort, (int, int)>() };

        public static void EnsureHookInstalled(HarmonyLib.Harmony harmony)
        {
            if (s_HookInstalled)
            {
                return;
            }
            harmony.Patch(
                AccessTools.Method(typeof(ActionManager), nameof(ActionManager.ApplyAction)),
                prefix: new HarmonyMethod(typeof(V2Tracker), nameof(OnApplyActionPrefix)));
            s_HookInstalled = true;
        }

        public static void Attach(GameController game, V2Tracker tracker, bool trackReplayMoves = false)
        {
            tracker.m_TrackReplayMoves = trackReplayMoves;
            bool attached = s_Active.Remove(game);
            s_Active.Add(game, tracker);
            if (attached)
            {
                return;
            }
            game.EventManager.OnRoundStarted.CoreEvent.AddListener(_ =>
            {
                if (s_Active.TryGetValue(game, out V2Tracker active))
                {
                    active.TurnId++;
                }
            });
            game.EventManager.OnTurnStarted.CoreEvent.AddListener(nextPlayer =>
            {
                if (s_Active.TryGetValue(game, out V2Tracker active))
                {
                    active.TurnId++;
                    active.OnTurnStarted(game, nextPlayer);
                }
            });
        }

        internal void FinishReplay() => m_TrackReplayMoves = false;

        internal void BeginSimulationAdvance() => m_AutoSteps = 0;

        // A singleton is skipped by the model until the engine has made 64
        // consecutive automatic decisions. Each model decision then starts a new run.
        internal bool ObserveDecision(int legalCount)
        {
            if (legalCount == 0)
            {
                return false;
            }
            if (legalCount == 1 && m_AutoSteps < MaxAutoAdvance)
            {
                m_AutoSteps++;
                return false;
            }
            m_DecisionStep = m_LastDecisionTurn == TurnId ? m_DecisionStep + 1 : 0;
            m_LastDecisionTurn = TurnId;
            m_AutoSteps = 0;
            return true;
        }

        internal static List<GameAction> ModelLegal(ARequestAction request, Player player, Card selectedCard = null)
        {
            if (selectedCard != null && request is RequestPlayCardAction)
            {
                var positions = new List<CardPosition>();
                player.CurrentGameController.CardManager.BoardManager.GetAvailablePositions(positions, selectedCard);
                var actions = positions.Where(player.Restrictions.CanPlayOnPosition).Distinct()
                    .Select(position => new GameAction
                    {
                        Key = $"play {position.PlayerId} {position.Location} {position.Index}",
                        Kind = OptionKind.Play, Card = selectedCard, Side = position.PlayerId,
                        Location = position.Location, Index = position.Index,
                        Move = new Move { Kind = EMoveKind.Play, Player = player.Id, CardId = selectedCard.Id, Position = position },
                    }).ToList();
                if (actions.Count > 0)
                {
                    return actions;
                }
            }
            return Actions.Legal(request, player, Array.Empty<string>(), groupPlays: true);
        }

        public V2Tracker Clone()
        {
            V2Tracker c = new V2Tracker
            {
                TurnId = TurnId,
                m_LastDecisionTurn = m_LastDecisionTurn,
                m_DecisionStep = m_DecisionStep,
                m_AutoSteps = m_AutoSteps,
                m_SyncedHistoryIndex = m_SyncedHistoryIndex,
            };
            for (int i = 0; i < 2; i++)
            {
                c.Consumes[i] = Consumes[i];
                c.EnemyDestroys[i] = EnemyDestroys[i];
                c.DragoonTicks[i] = DragoonTicks[i];
                c.SkellenTopPending[i] = SkellenTopPending[i];
                c.OwnKnownTop[i].AddRange(OwnKnownTop[i]);
                c.PublicTopSpawns[i].AddRange(PublicTopSpawns[i]);
                c.PendingBounceResets[i].AddRange(PendingBounceResets[i]);
                foreach (var kv in Remembered[i]) c.Remembered[i][kv.Key] = kv.Value;
                foreach (var kv in RememberedPower[i]) c.RememberedPower[i][kv.Key] = kv.Value;
            }
            c.m_TrackedTopSpawns.UnionWith(m_TrackedTopSpawns);
            c.m_PlayedEntries.AddRange(m_PlayedEntries);
            return c;
        }

        private static void OnApplyActionPrefix(ActionManager __instance, AAction action)
        {
            if (__instance == null || action == null)
            {
                return;
            }
            GameController game = __instance.GameController;
            if (game != null && s_Active.TryGetValue(game, out V2Tracker tracker))
            {
                tracker.OnApplyBegin(game, action);
                if (tracker.m_TrackReplayMoves)
                {
                    tracker.ObserveReplayMove(game, action);
                }
            }
        }

        private void ObserveReplayMove(GameController game, AAction action)
        {
            Move move = Move.FromAction(action);
            if (move == null || move.Kind is EMoveKind.Untarget or EMoveKind.UntargetRow or EMoveKind.Unchoose)
            {
                return;
            }
            // Replay can queue a target or choice sequence inline. Each Ask sees
            // the previous Ask's result when the engine applies it.
            ARequestAction request = action is AAskChangeRequestAction change
                ? game.RequestManager.Get(change.RequestId)
                : Replay.OpenRequest(game, move.Player, move.Answers);
            if (request == null || request.Expired || request.PlayerId != move.Player || request.TargetPlayer != move.Player)
            {
                return;
            }
            Player player = game.PlayerManager.GetPlayer(move.Player);
            ObserveDecision(ModelLegal(request, player).Count);
            if (move.Kind == EMoveKind.Play && game.CardManager.GetCard(move.CardId) is Card played)
            {
                ObserveDecision(ModelLegal(request, player, played).Count);
            }
        }

        public void OnApplyBegin(GameController game, AAction action)
        {
            if (action is CardDestroyAttackAction destroy)
            {
                if (destroy.TargetIDs != null && destroy.TargetIDs.Count > 0
                    && destroy.AttackInfo != null && destroy.AttackInfo.RemovalType == ERemovalType.Consume)
                {
                    Card att = game.CardManager.GetCard(destroy.CardID);
                    if (att != null && (att.Position.PlayerId == EPlayerId.P1 || att.Position.PlayerId == EPlayerId.P2))
                    {
                        Consumes[att.Position.PlayerId.ToIndex()] += destroy.TargetIDs.Count;
                    }
                }
            }
            else if (action is CardBanishAttackAction banish)
            {
                if (banish.TargetIDs != null && banish.TargetIDs.Count > 0
                    && banish.AttackInfo != null && banish.AttackInfo.RemovalType == ERemovalType.Consume)
                {
                    Card att = game.CardManager.GetCard(banish.CardID);
                    if (att != null && (att.Position.PlayerId == EPlayerId.P1 || att.Position.PlayerId == EPlayerId.P2))
                    {
                        Consumes[att.Position.PlayerId.ToIndex()] += banish.TargetIDs.Count;
                    }
                }
            }
            else if (action is KillCardsAction kill && kill.CardIds != null)
            {
                for (int i = 0; i < kill.CardIds.Count; i++)
                {
                    Card c = game.CardManager.GetCard(kill.CardIds[i]);
                    if (c == null || c.IsInExecutionStack) continue;
                    ELocation loc = c.Position.Location;
                    if ((loc == ELocation.Melee || loc == ELocation.Ranged || loc == ELocation.Siege)
                        && (c.Position.PlayerId == EPlayerId.P1 || c.Position.PlayerId == EPlayerId.P2))
                    {
                        EPlayerId destroyer = game.PlayerManager.GetOpponentPlayerId(c.Position.PlayerId);
                        EnemyDestroys[destroyer.ToIndex()]++;
                    }
                }
            }
            else if (action is PlayCardAction play)
            {
                Card c = game.CardManager.GetCard(play.CardPlayedId);
                if (c != null && c.Template.Id == V2Catalog.TplStefanSkellen
                    && (play.PlayerId == EPlayerId.P1 || play.PlayerId == EPlayerId.P2))
                {
                    int idx = play.PlayerId.ToIndex();
                    SkellenTopPending[idx] = Math.Min(2, SkellenTopPending[idx] + 1);
                }
            }
            else if (action is ShuffleDeckAction or MulliganAction)
            {
                EPlayerId seat = action is ShuffleDeckAction shuffle ? shuffle.PlayerId : ((MulliganAction)action).PlayerId;
                if (seat != EPlayerId.P1 && seat != EPlayerId.P2) return;
                // A shuffle or a private mulligan insertion can invalidate the known top.
                // Record existing spawns so future history scans only track new ones.
                SyncFromHistory(game);
                int idx = seat.ToIndex();
                OwnKnownTop[idx].Clear();
                PublicTopSpawns[idx].Clear();
                SkellenTopPending[idx] = 0;
            }
            else if (action is MoveAction move && move.CardIds != null && move.ToPositions != null)
            {
                int n = Math.Min(move.CardIds.Count, move.ToPositions.Count);
                for (int i = 0; i < n; i++)
                {
                    ushort cid = move.CardIds[i];
                    CardPosition to = move.ToPositions[i];
                    Card card = game.CardManager.GetCard(cid);
                    // Visible board (IsActive) or Graveyard -> Hand/Deck bounce reset.
                    // Strictly fair: ONLY queue when card.IsVisibleTo(seat) is true so face-down
                    // Ambush bounces never touch RememberedPower via hidden cid.
                    if (card != null
                        && (to.Location == ELocation.Hand || to.Location == ELocation.Deck)
                        && (card.Position.IsActive || card.Position.Location == ELocation.Graveyard))
                    {
                        int tpl = card.Template.Id;
                        int basePower = card.Data.Power.BasePower;
                        if (card.IsVisibleTo(EPlayerId.P1))
                        {
                            PendingBounceResets[0].Add(new BounceReset(cid, tpl, basePower, to.PlayerId != EPlayerId.P1));
                        }
                        if (card.IsVisibleTo(EPlayerId.P2))
                        {
                            PendingBounceResets[1].Add(new BounceReset(cid, tpl, basePower, to.PlayerId != EPlayerId.P2));
                        }
                    }

                    if (to.Location == ELocation.Deck && (to.PlayerId == EPlayerId.P1 || to.PlayerId == EPlayerId.P2))
                    {
                        int idx = to.PlayerId.ToIndex();
                        bool sameDeckOrigin = card != null
                            && card.Position.Location == ELocation.Deck
                            && card.Position.PlayerId == to.PlayerId;
                        if (sameDeckOrigin && to.Index == 0)
                        {
                            // Deterministic own-Deck -> own-Deck[0] top placement (Ge'els / Stefan Skellen).
                            // Strictly fair: OwnKnownTop[idx] is ONLY read when idx == observer.
                            List<ushort> known = OwnKnownTop[idx];
                            known.Remove(cid);
                            known.Insert(0, cid);
                            if (known.Count > 4) known.RemoveRange(4, known.Count - 4);
                        }
                        else if (sameDeckOrigin && to.Index != CardPosition.RANDOM_INDEX)
                        {
                            // Own-Deck -> Own-Deck non-top move (e.g. Cantarella bottoming Deck[0]).
                            OwnKnownTop[idx].Remove(cid);
                            PublicTopSpawns[idx].Remove(cid);
                        }
                        else
                        {
                            // Non-Deck -> Deck insertion (Mulligan + 12 IntGetRandomNode shuffle-into-deck
                            // cards) or RANDOM_INDEX (-5, Saskia) invalidates top-of-deck certainty.
                            // Never pin to.Index == 0 here!
                            SyncFromHistory(game);
                            OwnKnownTop[idx].Clear();
                            PublicTopSpawns[idx].Clear();
                            SkellenTopPending[idx] = 0;
                        }
                    }
                    else if (card != null && card.Position.Location == ELocation.Deck && to.Location != ELocation.Deck
                        && (card.Position.PlayerId == EPlayerId.P1 || card.Position.PlayerId == EPlayerId.P2))
                    {
                        // Do NOT inspect hidden card.Position.Index == 0 to decrement SkellenTopPending
                        // (which would leak hidden opponent deck order on concealed Deck->Hand tutors).
                        // Public top draws are tracked by DrawAction(!Random) & DrawPlayerHandsAction.
                        int idx = card.Position.PlayerId.ToIndex();
                        OwnKnownTop[idx].Remove(cid);
                        PublicTopSpawns[idx].Remove(cid);
                    }
                }
            }
            else if (action is SpawnCardsAction spawn && spawn.SpawnRequests != null)
            {
                // Spawning into Deck at RANDOM_INDEX (e.g. Vernon Roche's Blue Stripes Commando)
                // invalidates top-of-deck certainty.
                for (int i = 0; i < spawn.SpawnRequests.Count; i++)
                {
                    CardPosition pos = spawn.SpawnRequests[i].Position;
                    if (pos.Location == ELocation.Deck && pos.Index == CardPosition.RANDOM_INDEX
                        && (pos.PlayerId == EPlayerId.P1 || pos.PlayerId == EPlayerId.P2))
                    {
                        SyncFromHistory(game);
                        int idx = pos.PlayerId.ToIndex();
                        OwnKnownTop[idx].Clear();
                        PublicTopSpawns[idx].Clear();
                        SkellenTopPending[idx] = 0;
                    }
                }
            }
            else if (action is DrawAction draw)
            {
                if ((draw.PlayerId == EPlayerId.P1 || draw.PlayerId == EPlayerId.P2) && !draw.Random)
                {
                    int idx = draw.PlayerId.ToIndex();
                    int drawn = Math.Max(1, draw.Count);
                    SkellenTopPending[idx] = Math.Max(0, SkellenTopPending[idx] - drawn);
                }
            }
            else if (action is DrawPlayerHandsAction)
            {
                SkellenTopPending[0] = 0;
                SkellenTopPending[1] = 0;
            }
        }

        public void OnTurnStarted(GameController game, EPlayerId nextPlayer)
        {
            if (nextPlayer != EPlayerId.P1 && nextPlayer != EPlayerId.P2) return;
            int roundIdx = game.RoundManager.CurrentRoundIndex;
            RoundInfo currentRound = (roundIdx >= 0 && roundIdx < game.RoundManager.Rounds.Length)
                ? game.RoundManager.Rounds[roundIdx]
                : null;
            if (currentRound == null || currentRound.TurnIndex <= 1) return;

            EPlayerId prev = game.PlayerManager.GetOpponentPlayerId(nextPlayer);
            int prevIdx = prev.ToIndex();
            BoardSide side = game.CardManager.BoardManager.BoardSides[prevIdx];
            if (side.Hand.Cards.Count == 0) return;

            int ticks = CountActiveDragoons(side.Melee, nextPlayer)
                      + CountActiveDragoons(side.Ranged, nextPlayer)
                      + CountActiveDragoons(side.Siege, nextPlayer);
            DragoonTicks[prevIdx] += ticks;
        }

        private static int CountActiveDragoons(Location row, EPlayerId nextPlayer)
        {
            int ticks = 0;
            List<Card> cards = row.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                Card c = cards[i];
                if (c == null || c.IsInExecutionStack || c.IsWaitingToDie) continue;
                if (c.IsVisibleTo(nextPlayer)
                    && c.Template.Id == V2Catalog.TplVriheddDragoon
                    && (c.Data.Tokens.Tokens & ECardToken.Lock) == 0)
                {
                    ticks++;
                }
            }
            return ticks;
        }

        public void ApplyBounceResets()
        {
            for (int idx = 0; idx < 2; idx++)
            {
                List<BounceReset> resets = PendingBounceResets[idx];
                if (resets.Count == 0) continue;
                Dictionary<ushort, int> mem = Remembered[idx];
                Dictionary<ushort, (int Curr, int Base)> pmem = RememberedPower[idx];
                for (int i = 0; i < resets.Count; i++)
                {
                    BounceReset r = resets[i];
                    if (mem.ContainsKey(r.CardId) || r.ToOppZone)
                    {
                        mem[r.CardId] = r.TemplateId;
                    }
                    if (pmem.ContainsKey(r.CardId) || r.ToOppZone)
                    {
                        pmem[r.CardId] = (r.BasePower, r.BasePower);
                    }
                }
                resets.Clear();
            }
        }

        public void UpdateRemembered(GameController game)
        {
            ApplyBounceResets();
            BoardManager board = game.CardManager.BoardManager;
            for (int si = 0; si < 2; si++)
            {
                EPlayerId observer = si == 0 ? EPlayerId.P1 : EPlayerId.P2;
                Dictionary<ushort, int> mem = Remembered[si];
                Dictionary<ushort, (int Curr, int Base)> pmem = RememberedPower[si];
                // Scan both sides (excluding observer's own Hand and Deck) so opponent spies on our
                // board and our spies on opponent's board are remembered if bounced or shuffled back.
                for (int sideIdx = 0; sideIdx < 2; sideIdx++)
                {
                    BoardSide side = board.BoardSides[sideIdx];
                    if (sideIdx != si)
                    {
                        ScanRememberedLocation(side.Hand, observer, mem, pmem);
                        ScanRememberedLocation(side.Deck, observer, mem, pmem);
                    }
                    ScanRememberedLocation(side.Melee, observer, mem, pmem);
                    ScanRememberedLocation(side.Ranged, observer, mem, pmem);
                    ScanRememberedLocation(side.Siege, observer, mem, pmem);
                    ScanRememberedLocation(side.Graveyard, observer, mem, pmem);
                    ScanRememberedLocation(side.Void, observer, mem, pmem);
                }
                foreach (KeyValuePair<ushort, int> shown in GwentAI.Search.Belief.Shown(game, observer))
                {
                    mem[shown.Key] = shown.Value;
                }
            }
        }

        private static void ScanRememberedLocation(Location loc, EPlayerId observer,
            Dictionary<ushort, int> mem, Dictionary<ushort, (int Curr, int Base)> pmem)
        {
            List<Card> cards = loc.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                Card c = cards[i];
                if (c == null || c.IsInExecutionStack || c.IsWaitingToDie) continue;
                if (c.IsVisibleTo(observer))
                {
                    mem[c.Id] = c.Template.Id;
                    pmem[c.Id] = (c.Data.Power.CurrentPower, c.Data.Power.BasePower);
                }
            }
        }

        private void AdvanceHistoryCursor(GameController game)
        {
            List<AHistoryEntry> entries = game.BattleHistory.Entries;
            int count = entries.Count;
            if (count < m_SyncedHistoryIndex)
            {
                m_SyncedHistoryIndex = 0;
                m_PlayedEntries.Clear();
                m_TrackedTopSpawns.Clear();
            }
            for (int i = m_SyncedHistoryIndex; i < count; i++)
            {
                AHistoryEntry entry = entries[i];
                if (entry is CardSpawnedHistoryEntry spawn
                    && spawn.Spawned != null && spawn.Spawner != null
                    && spawn.Position.Location == ELocation.Deck && spawn.Position.Index == 0
                    && (spawn.Position.PlayerId == EPlayerId.P1 || spawn.Position.PlayerId == EPlayerId.P2)
                    && spawn.Spawner.Template.Id == V2Catalog.TplTheGuardian
                    && m_TrackedTopSpawns.Add(spawn.Spawned.Id)
                    && spawn.Spawned.Position.Location == ELocation.Deck)
                {
                    int idx = spawn.Position.PlayerId.ToIndex();
                    if (!PublicTopSpawns[idx].Contains(spawn.Spawned.Id))
                    {
                        PublicTopSpawns[idx].Add(spawn.Spawned.Id);
                    }
                    if (!OwnKnownTop[idx].Contains(spawn.Spawned.Id))
                    {
                        OwnKnownTop[idx].Add(spawn.Spawned.Id);
                    }
                }
                else if (entry is CardPlayedHistoryEntry played && played.OriginalCard != null)
                {
                    m_PlayedEntries.Add((played.PlayerID, played.OriginalCard.Id));
                }
            }
            m_SyncedHistoryIndex = count;
        }

        public void SyncFromHistory(GameController game)
        {
            AdvanceHistoryCursor(game);

            BoardManager board = game.CardManager.BoardManager;
            for (int idx = 0; idx < 2; idx++)
            {
                List<Card> deckCards = board.BoardSides[idx].Deck.Cards;
                int winLen = Math.Min(4, deckCards.Count);
                List<ushort> known = OwnKnownTop[idx];
                for (int i = known.Count - 1; i >= 0; i--)
                {
                    ushort cid = known[i];
                    bool inWindow = false;
                    for (int k = 0; k < winLen; k++)
                    {
                        if (deckCards[k].Id == cid) { inWindow = true; break; }
                    }
                    if (!inWindow) known.RemoveAt(i);
                }
                List<ushort> pub = PublicTopSpawns[idx];
                for (int i = pub.Count - 1; i >= 0; i--)
                {
                    ushort cid = pub[i];
                    bool inDeck = false;
                    for (int k = 0; k < deckCards.Count; k++)
                    {
                        if (deckCards[k].Id == cid) { inDeck = true; break; }
                    }
                    if (!inDeck) pub.RemoveAt(i);
                }
            }
        }

        public List<ushort> ActiveOwnTop(GameController game, EPlayerId seat)
        {
            int idx = seat.ToIndex();
            List<Card> deckCards = game.CardManager.BoardManager.BoardSides[idx].Deck.Cards;
            var outList = new List<ushort>();
            int limit = Math.Min(4, deckCards.Count);
            for (int i = 0; i < limit; i++)
            {
                ushort cid = deckCards[i].Id;
                if (OwnKnownTop[idx].Contains(cid))
                {
                    outList.Add(cid);
                }
                else
                {
                    break;
                }
            }
            return outList;
        }

        public PublicBuffSummary GetPublicBuffSummary(GameController game, EPlayerId observer, Dictionary<ushort, int> mem, EPlayerId targetSeat)
        {
            AdvanceHistoryCursor(game);
            int idx = targetSeat.ToIndex();
            PublicBuffSummary s = new PublicBuffSummary
            {
                DragoonTicks = DragoonTicks[idx],
                Consumes = Consumes[idx],
                EnemyDestroys = EnemyDestroys[idx],
                SkellenTopPending = SkellenTopPending[idx],
            };
            CardManager cards = game.CardManager;
            for (int i = 0; i < m_PlayedEntries.Count; i++)
            {
                var (playerId, cardId) = m_PlayedEntries[i];
                if (playerId != targetSeat) continue;
                int tpl = 0;
                Card c = cards.GetCard(cardId);
                if (c != null && c.IsVisibleTo(observer))
                {
                    tpl = c.Template.Id;
                }
                else if (mem != null && mem.TryGetValue(cardId, out int remTpl))
                {
                    tpl = remTpl;
                }
                switch (tpl)
                {
                    case V2Catalog.TplFoltest: s.Foltest++; break;
                    case V2Catalog.TplDennisCranmer: s.DennisCranmer++; break;
                    case V2Catalog.TplClanVeteran: s.ClanVeteran++; break;
                    case V2Catalog.TplHawkerSupport: s.HawkerSupport++; break;
                    case V2Catalog.TplDandelion: s.Dandelion++; break;
                    case V2Catalog.TplMahakamHorn: s.MahakamHorn++; break;
                }
            }
            return s;
        }
    }
}
