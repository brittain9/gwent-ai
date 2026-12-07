using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using GwentAI.Learn;
using GwentAI.Practice;
using GwentAI.Search;
using GwentAI.Sim;
using GwentCore;
using GwentGameplay;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RedLogger;

namespace GwentHost.V2
{
    public sealed class V2EncodedObs
    {
        public int EntityCount;
        public int ActionCount;
        public int PrivHandCount;
        public int SourceTemplateId;

        public readonly long[] EntityIds = new long[V2Encoder.MaxEntities];
        public readonly long[] EntityZones = new long[V2Encoder.MaxEntities];
        public readonly float[] EntityFeats = new float[V2Encoder.MaxEntities * V2Encoder.EntityFeatDim];
        public readonly float[] Globals = new float[V2Encoder.GlobalFeatDim];
        public readonly long[] ActionCardIds = new long[V2Encoder.MaxActions];
        public readonly long[] ActionLeftIds = new long[V2Encoder.MaxActions];
        public readonly long[] ActionRightIds = new long[V2Encoder.MaxActions];
        public readonly long[] ActionKinds = new long[V2Encoder.MaxActions];
        public readonly float[] ActionFeats = new float[V2Encoder.MaxActions * V2Encoder.ActionFeatDim];
        public readonly long[] PrivHandIds = new long[V2Encoder.MaxPrivHand];
        public readonly float[] PrivHandFeats = new float[V2Encoder.MaxPrivHand * V2Encoder.PrivHandFeatDim];
        public readonly float[] PrivFeats = new float[V2Encoder.PrivFeatDim];

        public void Clear()
        {
            int ec = Math.Min(EntityCount, V2Encoder.MaxEntities);
            int ac = Math.Min(ActionCount, V2Encoder.MaxActions);
            int phc = Math.Min(PrivHandCount, V2Encoder.MaxPrivHand);
            if (ec > 0)
            {
                Array.Clear(EntityIds, 0, ec);
                Array.Clear(EntityZones, 0, ec);
                Array.Clear(EntityFeats, 0, ec * V2Encoder.EntityFeatDim);
            }
            Array.Clear(Globals, 0, Globals.Length);
            if (ac > 0)
            {
                Array.Clear(ActionCardIds, 0, ac);
                Array.Clear(ActionLeftIds, 0, ac);
                Array.Clear(ActionRightIds, 0, ac);
                Array.Clear(ActionKinds, 0, ac);
                Array.Clear(ActionFeats, 0, ac * V2Encoder.ActionFeatDim);
            }
            if (phc > 0)
            {
                Array.Clear(PrivHandIds, 0, phc);
                Array.Clear(PrivHandFeats, 0, phc * V2Encoder.PrivHandFeatDim);
            }
            Array.Clear(PrivFeats, 0, PrivFeats.Length);
            EntityCount = 0;
            ActionCount = 0;
            PrivHandCount = 0;
            SourceTemplateId = 0;
        }

        public void ClearAll()
        {
            Array.Clear(EntityIds, 0, EntityIds.Length);
            Array.Clear(EntityZones, 0, EntityZones.Length);
            Array.Clear(EntityFeats, 0, EntityFeats.Length);
            Array.Clear(Globals, 0, Globals.Length);
            Array.Clear(ActionCardIds, 0, ActionCardIds.Length);
            Array.Clear(ActionLeftIds, 0, ActionLeftIds.Length);
            Array.Clear(ActionRightIds, 0, ActionRightIds.Length);
            Array.Clear(ActionKinds, 0, ActionKinds.Length);
            Array.Clear(ActionFeats, 0, ActionFeats.Length);
            Array.Clear(PrivHandIds, 0, PrivHandIds.Length);
            Array.Clear(PrivHandFeats, 0, PrivHandFeats.Length);
            Array.Clear(PrivFeats, 0, PrivFeats.Length);
            EntityCount = 0;
            ActionCount = 0;
            PrivHandCount = 0;
            SourceTemplateId = 0;
        }
    }

    public sealed class V2EncoderScratch
    {
        public readonly EncodedState State = new EncodedState();
        internal readonly List<Card>[] RowCards =
        {
            new List<Card>(9), new List<Card>(9), new List<Card>(9),
            new List<Card>(9), new List<Card>(9), new List<Card>(9),
        };
        internal readonly Location[] RowLocs = new Location[6];
        internal readonly int[] RowScores = new int[6];
        internal readonly int[] RowTokens = new int[6];
        internal readonly int[] RowMaxVis = new int[6];
        internal readonly int[] RowMinVis = new int[6];
        internal readonly Dictionary<int, int> OppSeenBronzes = new Dictionary<int, int>(16);
        internal readonly List<(Card Card, int Rank)> OwnDeckBuffer = new List<(Card, int)>(40);
        internal readonly List<(int Seq, int Zone, int Vocab, float EvKind, float LocVal, float SeatSign)> PrimaryHist =
            new List<(int, int, int, float, float, float)>(V2Encoder.MaxHistory);
        internal readonly List<(int Seq, int Zone, int Vocab, float EvKind, float LocVal, float SeatSign)> AuxHist =
            new List<(int, int, int, float, float, float)>(V2Encoder.MaxHistory - 32);
    }

    /// <summary>
    /// Clean-room C# twin of `encode_state_snapshot` (`engine-py/src/v2.rs`), reading only
    /// public GwentGameplay APIs on the player's own client assemblies.
    /// </summary>
    public static class V2Encoder
    {
        public const int MaxEntities = 192;
        public const int EntityFeatDim = 44;
        public const int GlobalFeatDim = 176;
        public const int MaxActions = 96;
        public const int ActionFeatDim = 56;
        public const int MaxPrivHand = 16;
        public const int PrivHandFeatDim = 12;
        public const int PrivFeatDim = 24;
        public const int MaxHistory = 48;
        private const int CardTokenFeatureCount = 13;

        private static readonly FieldInfo s_MulliganBlacklist =
            AccessTools.Field(typeof(RequestMulliganAction), "m_BlacklistedTemplates");

        private const int HazardMask =
            (int)ELocationToken.Frost | (int)ELocationToken.Fog | (int)ELocationToken.Rain
            | (int)ELocationToken.Fire | (int)ELocationToken.Drought | (int)ELocationToken.RaghNarRoog
            | (int)ELocationToken.SkelligeStorm | (int)ELocationToken.PitfallTrap | (int)ELocationToken.DragonsDream
            | (int)ELocationToken.BloodMoon | (int)ELocationToken.FireSP;

        private const int BoonMask = (int)ELocationToken.GoldenFroth | (int)ELocationToken.Moonlight;

        private static bool SkipCard(Card c) => c == null || c.IsInExecutionStack || c.IsWaitingToDie;

        private static bool IsPublicLoc(ELocation loc)
        {
            return loc == ELocation.Melee || loc == ELocation.Ranged || loc == ELocation.Siege
                || loc == ELocation.Graveyard || loc == ELocation.Void;
        }

        private static void FillStaticMeta(V2Catalog catalog, int vocab, float[] feats, int baseOff)
        {
            if (catalog.TryGetMeta(vocab, out StaticCardMeta m))
            {
                feats[baseOff + 21] = m.Tier == ECardTier.Bronze ? 1f : 0f;
                feats[baseOff + 22] = m.Tier == ECardTier.Silver ? 1f : 0f;
                feats[baseOff + 23] = m.Tier == ECardTier.Gold ? 1f : 0f;
                feats[baseOff + 24] = m.Tier == ECardTier.Leader ? 1f : 0f;
                feats[baseOff + 25] = m.IsUnit ? 1f : 0f;
                feats[baseOff + 26] = m.IsDisloyal ? 1f : 0f;
            }
        }

        private static void NormalizeGlobals(int[] raw, float[] dst)
        {
            for (int i = 0; i < StateEncoder.GlobalCount; i++)
            {
                float v = raw[i];
                if (i >= 3 && i <= 4) dst[i] = v / 2f;
                else if (i >= 9 && i <= 16) dst[i] = v / 50f;
                else if (i >= 17 && i <= 22) dst[i] = v / 15f;
                else if (i == 26) dst[i] = v / 20f;
                else if (i >= 117 && i <= 122) dst[i] = v / 20f;
                else if (i == 123) dst[i] = v / 50f;
                else dst[i] = v;
            }
        }

        private static readonly Comparison<(Card Card, int Rank)> s_OwnDeckCompare = CompareOwnDeckEntries;

        private static int CompareOwnDeckEntries((Card Card, int Rank) left, (Card Card, int Rank) right)
        {
            Card a = left.Card;
            Card b = right.Card;
            int cmp = a.Template.Id.CompareTo(b.Template.Id);
            if (cmp != 0) return cmp;
            int ra = left.Rank < 0 ? int.MaxValue : left.Rank;
            int rb = right.Rank < 0 ? int.MaxValue : right.Rank;
            cmp = ra.CompareTo(rb);
            if (cmp != 0) return cmp;
            CardPower pa = a.Data.Power;
            CardPower pb = b.Data.Power;
            cmp = pa.CurrentPower.CompareTo(pb.CurrentPower);
            if (cmp != 0) return cmp;
            cmp = pa.BasePower.CompareTo(pb.BasePower);
            if (cmp != 0) return cmp;
            cmp = pa.PermanentPower.CompareTo(pb.PermanentPower);
            if (cmp != 0) return cmp;
            cmp = pa.CurrentArmor.CompareTo(pb.CurrentArmor);
            if (cmp != 0) return cmp;
            int ta = Math.Max(-1, a.Data.Timer.Value);
            int tb = Math.Max(-1, b.Data.Timer.Value);
            cmp = ta.CompareTo(tb);
            if (cmp != 0) return cmp;
            const int mask = (1 << CardTokenFeatureCount) - 1;
            return ((int)a.Data.Tokens.Tokens & mask).CompareTo((int)b.Data.Tokens.Tokens & mask);
        }

        public static (bool CiriNovaOk, bool ShupeOk) ComputeOwnDeckFlags(V2Catalog catalog, BattleDeck deck) =>
            OwnDeckConstructionFlags(catalog, deck?.Cards);

        private static (bool CiriNovaOk, bool ShupeOk) OwnDeckConstructionFlags(V2Catalog catalog, IList<CardDefinition> cards)
        {
            var allCounts = new Dictionary<int, int>();
            var bronzeCounts = new Dictionary<int, int>();
            if (cards != null)
            {
                for (int i = 0; i < cards.Count; i++)
                {
                    int tpl = cards[i].TemplateId;
                    allCounts[tpl] = allCounts.TryGetValue(tpl, out int c) ? c + 1 : 1;
                    if (catalog.TryGetTemplate(tpl, out CardTemplate t) && t.Tier == ECardTier.Bronze)
                    {
                        bronzeCounts[tpl] = bronzeCounts.TryGetValue(tpl, out int bc) ? bc + 1 : 1;
                    }
                }
            }
            bool shupeOk = allCounts.Count > 0;
            if (shupeOk)
            {
                foreach (int cnt in allCounts.Values)
                {
                    if (cnt > 1) { shupeOk = false; break; }
                }
            }
            bool ciriNovaOk = bronzeCounts.Count > 0;
            if (ciriNovaOk)
            {
                foreach (int cnt in bronzeCounts.Values)
                {
                    if (cnt != 2) { ciriNovaOk = false; break; }
                }
            }
            return (ciriNovaOk, shupeOk);
        }

        public static V2EncodedObs Encode(
            V2Catalog catalog,
            GameController game,
            EPlayerId seat,
            ARequestAction request,
            List<GameAction> legal,
            V2Tracker tracker,
            bool isArena,
            int stepInTurn,
            Card selectedCard,
            bool includePriv,
            EncodedState scratchState = null,
            BattleDeck[] overrideInitialDecks = null)
        {
            var obs = new V2EncodedObs();
            EncodeInto(obs, catalog, game, seat, request, legal, tracker, isArena, stepInTurn, selectedCard,
                includePriv, scratch: null, scratchState: scratchState, overrideInitialDecks: overrideInitialDecks,
                cachedOwnDeckFlags: null);
            return obs;
        }

        public static void EncodeInto(
            V2EncodedObs obs,
            V2Catalog catalog,
            GameController game,
            EPlayerId seat,
            ARequestAction request,
            List<GameAction> legal,
            V2Tracker tracker,
            bool isArena,
            int stepInTurn,
            Card selectedCard,
            bool includePriv,
            V2EncoderScratch scratch = null,
            EncodedState scratchState = null,
            BattleDeck[] overrideInitialDecks = null,
            (bool CiriNovaOk, bool ShupeOk)? cachedOwnDeckFlags = null)
        {
            if (obs.EntityCount != 0 || obs.ActionCount != 0 || obs.PrivHandCount != 0 || obs.SourceTemplateId != 0)
            {
                obs.Clear();
            }
            if (game == null || request == null)
            {
                obs.EntityCount = 1;
                obs.ActionCount = 1;
                return;
            }

            scratch ??= new V2EncoderScratch();
            EPlayerId opp = game.PlayerManager.GetOpponentPlayerId(seat);
            int seatIdx = seat.ToIndex();
            int oppIdx = opp.ToIndex();
            Dictionary<ushort, int> mem = tracker.Remembered[seatIdx];
            Dictionary<ushort, (int Curr, int Base)> pmem = tracker.RememberedPower[seatIdx];

            // 1. Base 124 globals via StateEncoder.Encode (exact match with Rust read::encode).
            EncodedState enc = scratchState ?? scratch.State;
            StateEncoder.Encode(game, seat, mem, false, enc, false);
            NormalizeGlobals(enc.Globals, obs.Globals);

            // Extended request context globals[124..140].
            int reqKind = OptionEncoder.RequestKind(request);
            if (reqKind >= 0 && reqKind < 5)
            {
                obs.Globals[124 + reqKind] = 1f;
            }

            ushort requesterId = 0;
            int minC = 0, maxC = 0, selC = 0, numMull = 0, blacklistC = 0, aiHint = 0;
            HashSet<int> mullBlacklist = null;

            switch (request)
            {
                case RequestPlayCardAction play:
                    requesterId = play.RequesterId;
                    maxC = 1;
                    break;
                case RequestMulliganAction mull:
                    maxC = mull.NumMulligans;
                    numMull = mull.NumMulligans;
                    mullBlacklist = s_MulliganBlacklist?.GetValue(mull) as HashSet<int>;
                    blacklistC = mullBlacklist != null ? mullBlacklist.Count : 0;
                    break;
                case RequestCardTargetsAction ct:
                    requesterId = ct.RequesterId;
                    minC = ct.MinTargets;
                    maxC = ct.MaxTargets;
                    selC = ct.SelectedTargets != null ? ct.SelectedTargets.Count : 0;
                    aiHint = ct.AIHintId;
                    break;
                case RequestLocationTargetsAction lt:
                    requesterId = lt.RequesterId;
                    minC = lt.MinTargets;
                    maxC = lt.MaxTargets;
                    selC = lt.SelectedTargets != null ? lt.SelectedTargets.Count : 0;
                    aiHint = lt.AIHintId;
                    break;
                case RequestCardChoicesAction ch:
                    requesterId = ch.RequesterId;
                    minC = ch.MinChoices;
                    maxC = ch.MaxChoices;
                    selC = ch.SelectedChoices != null ? ch.SelectedChoices.Count : 0;
                    aiHint = ch.AIHintId;
                    break;
            }

            Card sourceCard = selectedCard ?? (requesterId != 0 ? game.CardManager.GetCard(requesterId) : null);
            int sourceTemplateVocab = 0;
            int sourcePower = 0;
            if (sourceCard != null && (sourceCard.Position.PlayerId == seat || sourceCard.IsVisibleTo(seat)))
            {
                sourceTemplateVocab = catalog.ToVocab(sourceCard.Template.Id);
                sourcePower = sourceCard.Power;
            }
            obs.SourceTemplateId = sourceTemplateVocab;

            int stepsTaken = (selectedCard != null ? 1 : 0) + selC;
            obs.Globals[129] = stepsTaken / 5f;
            obs.Globals[130] = legal.Count / 32f;
            obs.Globals[131] = minC / 5f;
            obs.Globals[132] = maxC / 5f;
            obs.Globals[133] = selC / 5f;
            obs.Globals[134] = numMull / 3f;
            obs.Globals[135] = blacklistC / 3f;
            obs.Globals[136] = isArena ? 1f : 0f;
            obs.Globals[137] = tracker.TurnId / 30f;
            obs.Globals[138] = stepInTurn / 5f;
            obs.Globals[139] = aiHint / 10f;

            // Precompute visible board row geometry.
            BoardManager board = game.CardManager.BoardManager;
            BoardSide ownSide = board.BoardSides[seatIdx];
            BoardSide oppSide = board.BoardSides[oppIdx];
            Location[] rowLocs = scratch.RowLocs;
            rowLocs[0] = ownSide.Melee;
            rowLocs[1] = ownSide.Ranged;
            rowLocs[2] = ownSide.Siege;
            rowLocs[3] = oppSide.Melee;
            rowLocs[4] = oppSide.Ranged;
            rowLocs[5] = oppSide.Siege;

            List<Card>[] rowCards = scratch.RowCards;
            int[] rowScores = scratch.RowScores;
            int[] rowTokens = scratch.RowTokens;
            int[] rowMaxVis = scratch.RowMaxVis;
            int[] rowMinVis = scratch.RowMinVis;
            int globalMaxVis = 0;
            int ownResilientPower = 0;
            int oppResilientPower = 0;

            for (int r = 0; r < 6; r++)
            {
                Location loc = rowLocs[r];
                rowScores[r] = loc.GetScore();
                rowTokens[r] = (int)loc.Token;
                List<Card> list = rowCards[r];
                list.Clear();
                int rmax = 0;
                int rmin = int.MaxValue;
                List<Card> locCards = loc.Cards;
                for (int ci = 0; ci < locCards.Count; ci++)
                {
                    Card c = locCards[ci];
                    if (SkipCard(c)) continue;
                    list.Add(c);
                    if (c.IsVisibleTo(seat))
                    {
                        int pw = c.Power;
                        if (pw > rmax) rmax = pw;
                        if (pw < rmin) rmin = pw;
                        if (pw > globalMaxVis) globalMaxVis = pw;
                        if ((c.Data.Tokens.Tokens & ECardToken.Resilience) != 0)
                        {
                            if (r < 3) ownResilientPower += pw;
                            else oppResilientPower += pw;
                        }
                    }
                }
                rowMaxVis[r] = rmax;
                rowMinVis[r] = rmin == int.MaxValue ? 0 : rmin;
            }

            int ownGmaxTies = 0, oppGmaxTies = 0;
            if (globalMaxVis > 0)
            {
                for (int r = 0; r < 6; r++)
                {
                    foreach (Card c in rowCards[r])
                    {
                        if (c.IsVisibleTo(seat) && c.Power == globalMaxVis)
                        {
                            if (r < 3) ownGmaxTies++;
                            else oppGmaxTies++;
                        }
                    }
                }
            }

            // Grandmaster tactical globals[140..160].
            float ownHandCnt = enc.Globals[17];
            float oppHandCnt = enc.Globals[18];
            float ownLeaderAvail = enc.Globals[23];
            float oppLeaderAvail = enc.Globals[24];
            int ownCrowns = enc.Globals[3];
            int oppCrowns = enc.Globals[4];
            int roundIdx = game.RoundManager.CurrentRoundIndex;

            float ownHandPower = 0f, ownHandGolds = 0f, ownHandSilvers = 0f;
            foreach (Card c in ownSide.Hand.Cards)
            {
                if (SkipCard(c)) continue;
                ownHandPower += c.Power;
                if (c.Template.Tier == ECardTier.Gold) ownHandGolds += 1f;
                else if (c.Template.Tier == ECardTier.Silver) ownHandSilvers += 1f;
            }
            float ownDeckGolds = 0f, ownDeckSilvers = 0f;
            foreach (Card c in ownSide.Deck.Cards)
            {
                if (SkipCard(c)) continue;
                if (c.Template.Tier == ECardTier.Gold) ownDeckGolds += 1f;
                else if (c.Template.Tier == ECardTier.Silver) ownDeckSilvers += 1f;
            }

            obs.Globals[140] = (ownHandCnt - oppHandCnt) / 10f;
            obs.Globals[141] = ((ownHandCnt + ownLeaderAvail) - (oppHandCnt + oppLeaderAvail)) / 10f;
            obs.Globals[142] = globalMaxVis / 25f;
            obs.Globals[143] = ownGmaxTies / 5f;
            obs.Globals[144] = oppGmaxTies / 5f;
            for (int r = 0; r < 6; r++) obs.Globals[145 + r] = rowCards[r].Count / 9f;
            obs.Globals[151] = ownResilientPower / 20f;
            obs.Globals[152] = oppResilientPower / 20f;
            obs.Globals[153] = ownDeckGolds / 4f;
            obs.Globals[154] = ownDeckSilvers / 6f;
            obs.Globals[155] = ownHandPower / 100f;
            obs.Globals[156] = ownHandGolds / 4f;
            obs.Globals[157] = ownHandSilvers / 6f;
            obs.Globals[158] = oppCrowns >= 1 ? 1f : 0f;
            obs.Globals[159] = (ownCrowns >= 1 && roundIdx == 1) ? 1f : 0f;

            // Extended mechanics globals[160..176].
            BattleDeck ownStartDeck = overrideInitialDecks != null
                ? overrideInitialDecks[seatIdx]
                : game.GameInstance.Settings.GetPlayerSettings(seat).Deck;
            BattleDeck oppStartDeck = overrideInitialDecks != null
                ? overrideInitialDecks[oppIdx]
                : game.GameInstance.Settings.GetPlayerSettings(opp).Deck;
            int ownStartSize = ownStartDeck?.Cards != null ? ownStartDeck.Cards.Count : 25;
            int oppStartSize = oppStartDeck?.Cards != null ? oppStartDeck.Cards.Count : 25;
            var (ownCiriNovaOk, ownShupeOk) = cachedOwnDeckFlags ?? OwnDeckConstructionFlags(catalog, ownStartDeck?.Cards);
            IReadOnlyList<ushort> ownKnownTop = tracker.OwnKnownTop[seatIdx].Count > 0
                ? tracker.ActiveOwnTop(game, seat)
                : Array.Empty<ushort>();

            Dictionary<int, int> oppSeenBronzes = scratch.OppSeenBronzes;
            oppSeenBronzes.Clear();
            int oppSpentGolds = 0, oppSpentSilvers = 0;
            void ScanOppPublicLocation(Location loc)
            {
                List<Card> cards = loc.Cards;
                for (int ci = 0; ci < cards.Count; ci++)
                {
                    Card c = cards[ci];
                    if (SkipCard(c)) continue;
                    int tpl;
                    if (c.IsVisibleTo(seat)) tpl = c.Template.Id;
                    else if (mem != null && mem.TryGetValue(c.Id, out int rem)) tpl = rem;
                    else continue;

                    if (catalog.TryGetTemplate(tpl, out CardTemplate t)
                        && t.Availability == EAvailability.BaseSet && (int)t.Kind == 1 && t.Tier != ECardTier.Leader)
                    {
                        if (t.Tier == ECardTier.Gold) oppSpentGolds++;
                        else if (t.Tier == ECardTier.Silver) oppSpentSilvers++;
                        else if (t.Tier == ECardTier.Bronze)
                        {
                            oppSeenBronzes[tpl] = oppSeenBronzes.TryGetValue(tpl, out int bc) ? bc + 1 : 1;
                        }
                    }
                }
            }
            ScanOppPublicLocation(oppSide.Melee);
            ScanOppPublicLocation(oppSide.Ranged);
            ScanOppPublicLocation(oppSide.Siege);
            ScanOppPublicLocation(oppSide.Graveyard);
            ScanOppPublicLocation(oppSide.Void);
            ScanOppPublicLocation(oppSide.Hand);
            bool oppHasDupBronze = false;
            bool oppHasTripleBronze = false;
            foreach (int cnt in oppSeenBronzes.Values)
            {
                if (cnt >= 2) oppHasDupBronze = true;
                if (cnt >= 3) { oppHasTripleBronze = true; break; }
            }

            PublicBuffSummary oppPub = tracker.GetPublicBuffSummary(game, seat, mem, opp);
            PublicBuffSummary ownPub = tracker.GetPublicBuffSummary(game, seat, mem, seat);
            float oppHandbuffEst = oppPub.HawkerSupport * 3 + oppPub.DragoonTicks + oppPub.MahakamHorn * 3
                + oppPub.Foltest * (int)oppHandCnt + oppPub.DennisCranmer * 3;
            float oppDeckbuffEst = oppPub.Foltest * 8 + oppPub.Dandelion * 6 + oppPub.SkellenTopPending * 5
                + oppPub.DennisCranmer * 4 + oppPub.ClanVeteran * 4 + oppPub.Consumes * 2;

            obs.Globals[160] = oppStartSize / 25f;
            obs.Globals[161] = ownStartSize / 25f;
            obs.Globals[162] = oppHasDupBronze ? 1f : 0f;
            obs.Globals[163] = oppHasTripleBronze ? 1f : 0f;
            obs.Globals[164] = ownCiriNovaOk ? 1f : 0f;
            obs.Globals[165] = ownShupeOk ? 1f : 0f;
            obs.Globals[166] = Math.Clamp(oppHandbuffEst / 15f, 0f, 2.5f);
            obs.Globals[167] = Math.Clamp(oppDeckbuffEst / 15f, 0f, 2.5f);
            obs.Globals[168] = oppPub.Consumes / 10f;
            obs.Globals[169] = ownPub.Consumes / 10f;
            obs.Globals[170] = oppPub.EnemyDestroys / 10f;
            obs.Globals[171] = ownPub.EnemyDestroys / 10f;
            obs.Globals[172] = oppPub.SkellenTopPending / 2f;
            obs.Globals[173] = ownKnownTop.Count / 3f;
            obs.Globals[174] = oppSpentGolds / 4f;
            obs.Globals[175] = oppSpentSilvers / 6f;

            // 2. Fair Entities across the 15 persistent zones (0..12 + Void 16..17).
            int eCount = 0;
            const int maxBoardEntities = MaxEntities - MaxHistory;

            int PushEntity(int zone, Card card, int knownTpl, int pos, bool hidden, int boardRow)
            {
                if (eCount >= maxBoardEntities) return -1;
                int idx = eCount++;
                int vocab = hidden ? 0 : catalog.ToVocab(knownTpl);
                obs.EntityIds[idx] = vocab;
                obs.EntityZones[idx] = zone;
                int off = idx * EntityFeatDim;
                float[] f = obs.EntityFeats;
                f[off + 7] = pos / 9f;
                if (boardRow >= 0)
                {
                    int rlen = rowCards[boardRow].Count;
                    f[off + 28] = pos == 0 ? 1f : 0f;
                    f[off + 29] = (rlen > 0 && pos == rlen - 1) ? 1f : 0f;
                    f[off + 30] = Math.Max(0, rlen - 1 - pos) / 9f;
                    f[off + 31] = pos < 3 ? 1f : 0f;
                    f[off + 37] = (rowTokens[boardRow] & HazardMask) != 0 ? 1f : 0f;
                    f[off + 38] = (rowTokens[boardRow] & BoonMask) != 0 ? 1f : 0f;
                    f[off + 39] = rowScores[boardRow] >= 25 ? 1f : 0f;
                }
                if (hidden)
                {
                    f[off + 27] = 1f;
                    return idx;
                }
                if (card != null)
                {
                    CardPower p = card.Data.Power;
                    f[off + 0] = p.CurrentPower / 20f;
                    f[off + 1] = p.BasePower / 20f;
                    f[off + 2] = p.PermanentPower / 20f;
                    f[off + 3] = (p.CurrentPower - p.BasePower) / 20f;
                    f[off + 4] = p.CurrentArmor / 10f;
                    int tv = card.Data.Timer.Value;
                    if (tv >= 0)
                    {
                        f[off + 5] = (tv + 1) / 5f;
                        f[off + 6] = 1f;
                    }
                    int tok = (int)card.Data.Tokens.Tokens;
                    for (int bit = 0; bit < CardTokenFeatureCount; bit++)
                    {
                        f[off + 8 + bit] = ((tok >> bit) & 1) != 0 ? 1f : 0f;
                    }
                    f[off + 35] = p.CurrentPower > p.BasePower ? 1f : 0f;
                    f[off + 36] = p.CurrentPower < p.BasePower ? 1f : 0f;
                    if (boardRow >= 0)
                    {
                        int pw = p.CurrentPower;
                        f[off + 32] = (rowMaxVis[boardRow] > 0 && pw == rowMaxVis[boardRow]) ? 1f : 0f;
                        f[off + 33] = (rowMinVis[boardRow] > 0 && pw == rowMinVis[boardRow]) ? 1f : 0f;
                        f[off + 34] = (globalMaxVis > 0 && pw == globalMaxVis) ? 1f : 0f;
                    }
                }
                FillStaticMeta(catalog, vocab, f, off);
                return idx;
            }

            // Zone 0: OWN_HAND.
            foreach (Card c in ownSide.Hand.Cards)
            {
                if (!SkipCard(c)) PushEntity(0, c, c.Template.Id, 0, false, -1);
            }
            // Zone 1: OWN_DECK. Order same-template copies by known top rank and encoded
            // card state. Rust sorts by template alone and can emit a different tie order.
            List<(Card Card, int Rank)> ownDeckSorted = scratch.OwnDeckBuffer;
            ownDeckSorted.Clear();
            List<Card> ownDeckCards = ownSide.Deck.Cards;
            for (int ci = 0; ci < ownDeckCards.Count; ci++)
            {
                Card c = ownDeckCards[ci];
                if (SkipCard(c)) continue;
                int rank = -1;
                for (int ri = 0; ri < ownKnownTop.Count; ri++)
                {
                    if (ownKnownTop[ri] == c.Id) { rank = ri; break; }
                }
                ownDeckSorted.Add((c, rank));
            }
            ownDeckSorted.Sort(s_OwnDeckCompare);
            for (int di = 0; di < ownDeckSorted.Count; di++)
            {
                var (c, rank) = ownDeckSorted[di];
                int tpl = c.Template.Id;
                int idx = PushEntity(1, c, tpl, 0, false, -1);
                if (idx >= 0)
                {
                    int off = idx * EntityFeatDim;
                    if (rank >= 0)
                    {
                        obs.EntityFeats[off + 40] = 1f;
                        obs.EntityFeats[off + 43] = Math.Max(0, 3 - rank) / 3f;
                    }
                    if (mullBlacklist != null && mullBlacklist.Contains(tpl))
                    {
                        obs.EntityFeats[off + 41] = 1f;
                    }
                }
            }
            // Zones 2..3: OWN_GRAVEYARD, OPPONENT_GRAVEYARD.
            for (int zi = 0; zi < 2; zi++)
            {
                List<Card> gyCards = (zi == 0 ? ownSide.Graveyard : oppSide.Graveyard).Cards;
                for (int ci = 0; ci < gyCards.Count; ci++)
                {
                    Card c = gyCards[ci];
                    if (SkipCard(c)) continue;
                    if (c.IsVisibleTo(seat)) PushEntity(2 + zi, c, c.Template.Id, 0, false, -1);
                    else PushEntity(2 + zi, null, 0, 0, true, -1);
                }
            }
            // Zones 4..9: 6 board rows.
            for (int r = 0; r < 6; r++)
            {
                List<Card> rc = rowCards[r];
                for (int pos = 0; pos < rc.Count; pos++)
                {
                    Card c = rc[pos];
                    if (c.IsVisibleTo(seat)) PushEntity(4 + r, c, c.Template.Id, pos, false, r);
                    else PushEntity(4 + r, null, 0, pos, true, r);
                }
            }
            // Zone 10: OPPONENT_KNOWN_HAND (visible or remembered only).
            List<Card> oppHandCards = oppSide.Hand.Cards;
            for (int ci = 0; ci < oppHandCards.Count; ci++)
            {
                Card c = oppHandCards[ci];
                if (SkipCard(c)) continue;
                if (c.IsVisibleTo(seat))
                {
                    PushEntity(10, c, c.Template.Id, 0, false, -1);
                }
                else if (mem != null && mem.TryGetValue(c.Id, out int remTpl))
                {
                    int idx = PushEntity(10, null, remTpl, 0, false, -1);
                    if (idx >= 0)
                    {
                        int off = idx * EntityFeatDim;
                        obs.EntityFeats[off + 42] = 1f;
                        if (pmem != null && pmem.TryGetValue(c.Id, out var lp))
                        {
                            obs.EntityFeats[off + 0] = lp.Curr / 20f;
                            obs.EntityFeats[off + 1] = lp.Base / 20f;
                            obs.EntityFeats[off + 3] = (lp.Curr - lp.Base) / 20f;
                            obs.EntityFeats[off + 35] = lp.Curr > lp.Base ? 1f : 0f;
                            obs.EntityFeats[off + 36] = lp.Curr < lp.Base ? 1f : 0f;
                        }
                    }
                }
            }
            // Zones 11..12: OWN_LEADER, OPPONENT_LEADER (playable).
            for (int zi = 0; zi < 2; zi++)
            {
                List<Card> leaderCards = (zi == 0 ? ownSide.Leader : oppSide.Leader).Cards;
                for (int ci = 0; ci < leaderCards.Count; ci++)
                {
                    Card c = leaderCards[ci];
                    if (!SkipCard(c) && c.Data.CanBePlayed)
                    {
                        PushEntity(11 + zi, c, c.Template.Id, 0, false, -1);
                        break;
                    }
                }
            }
            // Zones 16..17: OWN_VOID, OPPONENT_VOID.
            for (int zi = 0; zi < 2; zi++)
            {
                List<Card> voidCards = (zi == 0 ? ownSide.Void : oppSide.Void).Cards;
                for (int ci = 0; ci < voidCards.Count; ci++)
                {
                    Card c = voidCards[ci];
                    if (SkipCard(c)) continue;
                    if (c.IsVisibleTo(seat)) PushEntity(16 + zi, c, c.Template.Id, 0, false, -1);
                    else if (mem != null && mem.TryGetValue(c.Id, out int remTpl)) PushEntity(16 + zi, null, remTpl, 0, false, -1);
                }
            }

            // 3. Split public BattleHistory tokens (zones 13..15, 32 primary + 16 aux).
            int FairCardVocab(Card card)
            {
                if (card == null) return 0;
                Card live = game.CardManager.GetCard(card.Id);
                if (live != null && live.IsVisibleTo(seat))
                {
                    return catalog.ToVocab(live.Template.Id);
                }
                if (mem != null && mem.TryGetValue(card.Id, out int remTpl))
                {
                    return catalog.ToVocab(remTpl);
                }
                return 0;
            }

            const int maxPrimaryHist = 32;
            const int maxAuxHist = MaxHistory - maxPrimaryHist;
            var primaryHist = scratch.PrimaryHist;
            var auxHist = scratch.AuxHist;
            primaryHist.Clear();
            auxHist.Clear();
            List<AHistoryEntry> entries = game.BattleHistory.Entries;
            for (int seq = entries.Count - 1; seq >= 0; seq--)
            {
                if (primaryHist.Count >= maxPrimaryHist && auxHist.Count >= maxAuxHist) break;
                AHistoryEntry entry = entries[seq];
                if (entry is CardPlayedHistoryEntry played && primaryHist.Count < maxPrimaryHist)
                {
                    bool isOwn = played.PlayerID == seat;
                    int vocab = FairCardVocab(played.OriginalCard);
                    int zone = isOwn ? 13 : 14;
                    float locCode = OptionEncoder.Location(played.To.Location) / 7f;
                    primaryHist.Add((seq, zone, vocab, 1f, locCode, isOwn ? 1f : -1f));
                }
                else if (entry is PlayerPassedHistoryEntry passed && passed.Passed && primaryHist.Count < maxPrimaryHist)
                {
                    bool isOwn = passed.PlayerID == seat;
                    primaryHist.Add((seq, 15, 0, 2f, 0f, isOwn ? 1f : -1f));
                }
                else if (entry is RoundStartedHistoryEntry rs && primaryHist.Count < maxPrimaryHist)
                {
                    primaryHist.Add((seq, 15, 0, 3f, rs.RoundID / 3f, 0f));
                }
                else if (entry is CardSpawnedHistoryEntry spawn && auxHist.Count < maxAuxHist && IsPublicLoc(spawn.Position.Location))
                {
                    int vocab = FairCardVocab(spawn.Spawned);
                    if (vocab != 0)
                    {
                        bool isOwn = spawn.Position.PlayerId == seat;
                        auxHist.Add((seq, isOwn ? 13 : 14, vocab, 4f, OptionEncoder.Location(spawn.Position.Location) / 7f, isOwn ? 1f : -1f));
                    }
                }
                else if (entry is CardMovedHistoryEntry moved && auxHist.Count < maxAuxHist
                    && (moved.To.Location == ELocation.Graveyard || moved.To.Location == ELocation.Void))
                {
                    int vocab = FairCardVocab(moved.Card);
                    if (vocab != 0)
                    {
                        bool isOwn = moved.To.PlayerId == seat;
                        auxHist.Add((seq, isOwn ? 13 : 14, vocab, 5f, OptionEncoder.Location(moved.To.Location) / 7f, isOwn ? 1f : -1f));
                    }
                }
            }
            primaryHist.AddRange(auxHist);
            primaryHist.Sort((a, b) => a.Seq.CompareTo(b.Seq));
            int hLen = primaryHist.Count;
            for (int age = 0; age < hLen; age++)
            {
                if (eCount >= MaxEntities) break;
                var h = primaryHist[age];
                int idx = eCount++;
                obs.EntityIds[idx] = h.Vocab;
                obs.EntityZones[idx] = h.Zone;
                int off = idx * EntityFeatDim;
                obs.EntityFeats[off + 0] = h.EvKind / 5f;
                obs.EntityFeats[off + 1] = h.LocVal;
                obs.EntityFeats[off + 2] = h.SeatSign;
                obs.EntityFeats[off + 7] = (age + 1f) / Math.Max(1, hLen);
                if (h.Vocab != 0)
                {
                    FillStaticMeta(catalog, h.Vocab, obs.EntityFeats, off);
                }
            }
            obs.EntityCount = Math.Max(1, eCount);

            // 4. Unified Legal Action Tokens with left/right placement neighbors.
            int RowIdxOf(EPlayerId sideId, ELocation loc)
            {
                int b = sideId == seat ? 0 : sideId == opp ? 3 : -1;
                if (b < 0) return -1;
                return loc switch
                {
                    ELocation.Melee => b + 0,
                    ELocation.Ranged => b + 1,
                    ELocation.Siege => b + 2,
                    _ => -1,
                };
            }

            (int Id, float Pw, float Pres) NeighborInfo(int rIdx, int slot)
            {
                if (slot >= 0 && slot < rowCards[rIdx].Count)
                {
                    Card nc = rowCards[rIdx][slot];
                    if (nc.IsVisibleTo(seat))
                    {
                        return (catalog.ToVocab(nc.Template.Id), nc.Power / 20f, 1f);
                    }
                    return (0, 0f, 1f);
                }
                return (0, 0f, 0f);
            }

            int aCount = Math.Min(legal.Count, MaxActions);
            for (int i = 0; i < aCount; i++)
            {
                GameAction a = legal[i];
                obs.ActionKinds[i] = (int)a.Kind;
                int tpl = 0, power = 0, basePower = 0, armor = 0, timerVal = -1, tokensBits = 0;
                int targetRow = -1, targetPos = -1;
                bool isOwnLeaderPlay = false;

                if (!a.Hidden && a.Card != null)
                {
                    Card c = a.Card;
                    tpl = c.Template.Id;
                    power = c.Power;
                    basePower = c.Data.Power.BasePower;
                    armor = c.Armor;
                    timerVal = c.Data.Timer.Value;
                    tokensBits = (int)c.Data.Tokens.Tokens;
                    if (a.Kind != OptionKind.Choice)
                    {
                        if (c.Position.PlayerId == seat && c.Position.Location == ELocation.Leader)
                        {
                            isOwnLeaderPlay = true;
                        }
                        int rIdx = RowIdxOf(c.Position.PlayerId, c.Position.Location);
                        if (rIdx >= 0)
                        {
                            List<Card> rc = rowCards[rIdx];
                            for (int pos = 0; pos < rc.Count; pos++)
                            {
                                if (rc[pos].Id == c.Id)
                                {
                                    targetRow = rIdx;
                                    targetPos = pos;
                                    break;
                                }
                            }
                        }
                    }
                }
                obs.ActionCardIds[i] = a.Hidden ? 0 : catalog.ToVocab(tpl);

                int off = i * ActionFeatDim;
                float[] af = obs.ActionFeats;
                af[off + 0] = power / 20f;
                af[off + 1] = armor / 10f;
                int sideCode = a.Side == 0 ? 0 : a.Side == seat ? 1 : 2;
                af[off + 2 + sideCode] = 1f;
                int locCode = OptionEncoder.Location(a.Location);
                af[off + 5 + Math.Min(7, locCode)] = 1f;
                af[off + 13] = a.Index / 9f;
                af[off + 14] = a.Hidden ? 1f : 0f;

                af[off + 20] = basePower / 20f;
                af[off + 21] = (power - basePower) / 20f;
                af[off + 22] = power > basePower ? 1f : 0f;
                af[off + 23] = power < basePower ? 1f : 0f;
                if (timerVal >= 0)
                {
                    af[off + 24] = (timerVal + 1) / 5f;
                    af[off + 25] = 1f;
                }
                af[off + 26] = (tokensBits & (int)ECardToken.Lock) != 0 ? 1f : 0f;
                af[off + 27] = (tokensBits & (int)ECardToken.Resilience) != 0 ? 1f : 0f;
                af[off + 28] = (tokensBits & (int)ECardToken.Disloyal) != 0 ? 1f : 0f;
                af[off + 29] = (tokensBits & (int)ECardToken.Doomed) != 0 ? 1f : 0f;

                int activeRow = RowIdxOf(a.Side, a.Location);
                if (activeRow < 0) activeRow = targetRow;
                if (activeRow >= 0)
                {
                    int rlen = rowCards[activeRow].Count;
                    int tok = rowTokens[activeRow];
                    af[off + 15] = (tok & HazardMask) != 0 ? 1f : 0f;
                    af[off + 16] = (tok & BoonMask) != 0 ? 1f : 0f;
                    af[off + 17] = rowScores[activeRow] / 50f;
                    af[off + 18] = rlen / 9f;
                    for (int bit = 0; bit < 12; bit++)
                    {
                        af[off + 40 + bit] = ((tok >> bit) & 1) != 0 ? 1f : 0f;
                    }

                    int leftSlot, rightSlot, slotPos, projScore;
                    bool isRightEdge;
                    if (targetRow >= 0)
                    {
                        leftSlot = targetPos - 1;
                        rightSlot = targetPos + 1 < rlen ? targetPos + 1 : -1;
                        slotPos = targetPos;
                        isRightEdge = rlen > 0 && targetPos + 1 == rlen;
                        projScore = rowScores[activeRow];
                    }
                    else
                    {
                        int ins = Math.Min(Math.Max(0, a.Index), rlen);
                        leftSlot = ins - 1;
                        rightSlot = ins < rlen ? ins : -1;
                        slotPos = ins;
                        isRightEdge = ins >= rlen;
                        projScore = rowScores[activeRow] + sourcePower;
                    }

                    var (lId, lPw, lPres) = NeighborInfo(activeRow, leftSlot);
                    var (rId, rPw, rPres) = NeighborInfo(activeRow, rightSlot);
                    obs.ActionLeftIds[i] = lId;
                    obs.ActionRightIds[i] = rId;
                    af[off + 30] = lPw;
                    af[off + 31] = rPw;
                    af[off + 32] = lPres;
                    af[off + 33] = rPres;
                    af[off + 34] = slotPos == 0 ? 1f : 0f;
                    af[off + 35] = isRightEdge ? 1f : 0f;
                    af[off + 36] = slotPos < 3 ? 1f : 0f;
                    af[off + 37] = rowMaxVis[activeRow] / 20f;
                    af[off + 38] = rowMinVis[activeRow] / 20f;
                    af[off + 39] = projScore >= 25 ? 1f : 0f;

                    if (targetRow >= 0 && !a.Hidden && power > 0)
                    {
                        af[off + 52] = (globalMaxVis > 0 && power == globalMaxVis) ? 1f : 0f;
                        af[off + 53] = (rowMaxVis[activeRow] > 0 && power == rowMaxVis[activeRow]) ? 1f : 0f;
                        af[off + 54] = (rowMinVis[activeRow] > 0 && power == rowMinVis[activeRow]) ? 1f : 0f;
                    }
                }
                af[off + 19] = (a.Kind == OptionKind.Pass || a.Kind == OptionKind.Keep || a.Kind == OptionKind.Done) ? 1f : 0f;
                af[off + 55] = isOwnLeaderPlay ? 1f : 0f;
            }
            obs.ActionCount = Math.Max(1, aCount);

            // 5. Privileged Dual-Hand Critic features (ONLY on fair sampled belief worlds!).
            if (includePriv)
            {
                int pHandCount = 0;
                float oppHandPower = 0f, oppHandGolds = 0f, oppHandSilvers = 0f, oppHandBronzes = 0f;
                float oppHiddenHandBuffSum = 0f, oppHiddenHandBuffMax = 0f;

                foreach (Card c in oppSide.Hand.Cards)
                {
                    if (SkipCard(c)) continue;
                    CardTemplate tpl = c.Template;
                    int vocab = catalog.ToVocab(tpl.Id);
                    catalog.TryGetMeta(vocab, out StaticCardMeta meta);
                    if (!c.IsVisibleTo(seat))
                    {
                        float delta = c.Data.Power.CurrentPower - tpl.Power;
                        oppHiddenHandBuffSum += delta;
                        if (delta > oppHiddenHandBuffMax) oppHiddenHandBuffMax = delta;
                    }
                    oppHandPower += c.Power;
                    if (meta.Tier == ECardTier.Gold) oppHandGolds += 1f;
                    else if (meta.Tier == ECardTier.Silver) oppHandSilvers += 1f;
                    else if (meta.Tier == ECardTier.Bronze) oppHandBronzes += 1f;

                    if (pHandCount < MaxPrivHand)
                    {
                        obs.PrivHandIds[pHandCount] = vocab;
                        int po = pHandCount * PrivHandFeatDim;
                        CardPower p = c.Data.Power;
                        obs.PrivHandFeats[po + 0] = p.CurrentPower / 20f;
                        obs.PrivHandFeats[po + 1] = p.BasePower / 20f;
                        obs.PrivHandFeats[po + 2] = p.CurrentArmor / 10f;
                        obs.PrivHandFeats[po + 3] = c.Data.Timer.Value >= 0 ? (c.Data.Timer.Value + 1) / 5f : 0f;
                        obs.PrivHandFeats[po + 4] = meta.Tier == ECardTier.Bronze ? 1f : 0f;
                        obs.PrivHandFeats[po + 5] = meta.Tier == ECardTier.Silver ? 1f : 0f;
                        obs.PrivHandFeats[po + 6] = meta.Tier == ECardTier.Gold ? 1f : 0f;
                        obs.PrivHandFeats[po + 7] = meta.Tier == ECardTier.Leader ? 1f : 0f;
                        obs.PrivHandFeats[po + 8] = meta.IsUnit ? 1f : 0f;
                        obs.PrivHandFeats[po + 9] = meta.IsDisloyal ? 1f : 0f;
                        obs.PrivHandFeats[po + 10] = c.IsVisibleTo(seat) ? 1f : 0f;
                        obs.PrivHandFeats[po + 11] = c.Data.Tokens.Tokens != 0 ? 1f : 0f;
                        pHandCount++;
                    }
                }
                obs.PrivHandCount = pHandCount;

                float deckTotal = 0f, deckGolds = 0f, deckSilvers = 0f, deckBronzes = 0f;
                float deckPowerSum = 0f, deckPowerMax = 0f, deckSpecials = 0f, deckDisloyals = 0f, deckAmbushes = 0f, deckUnits = 0f;
                float oppHiddenDeckBuffSum = 0f, oppHiddenDeckBuffMax = 0f;

                foreach (Card c in oppSide.Deck.Cards)
                {
                    if (SkipCard(c)) continue;
                    CardTemplate tpl = c.Template;
                    int vocab = catalog.ToVocab(tpl.Id);
                    catalog.TryGetMeta(vocab, out StaticCardMeta meta);
                    if (!c.IsVisibleTo(seat))
                    {
                        float delta = c.Data.Power.CurrentPower - tpl.Power;
                        oppHiddenDeckBuffSum += delta;
                        if (delta > oppHiddenDeckBuffMax) oppHiddenDeckBuffMax = delta;
                    }
                    deckTotal += 1f;
                    float pw = c.Power;
                    deckPowerSum += pw;
                    if (pw > deckPowerMax) deckPowerMax = pw;
                    if (meta.Tier == ECardTier.Gold) deckGolds += 1f;
                    else if (meta.Tier == ECardTier.Silver) deckSilvers += 1f;
                    else if (meta.Tier == ECardTier.Bronze) deckBronzes += 1f;
                    if (meta.IsUnit) deckUnits += 1f; else deckSpecials += 1f;
                    if (meta.IsDisloyal) deckDisloyals += 1f;
                    if (meta.IsAmbush) deckAmbushes += 1f;
                }

                float oppHiddenBoardPower = 0f, oppHiddenBoardCount = 0f;
                for (int r = 3; r < 6; r++)
                {
                    foreach (Card c in rowCards[r])
                    {
                        if (!c.IsVisibleTo(seat))
                        {
                            oppHiddenBoardPower += c.Power;
                            oppHiddenBoardCount += 1f;
                        }
                    }
                }

                obs.PrivFeats[0] = deckTotal / 25f;
                obs.PrivFeats[1] = deckGolds / 4f;
                obs.PrivFeats[2] = deckSilvers / 6f;
                obs.PrivFeats[3] = deckBronzes / 15f;
                obs.PrivFeats[4] = deckTotal > 0f ? (deckPowerSum / deckTotal) / 15f : 0f;
                obs.PrivFeats[5] = deckPowerMax / 20f;
                obs.PrivFeats[6] = deckSpecials / 10f;
                obs.PrivFeats[7] = deckDisloyals / 3f;
                obs.PrivFeats[8] = deckAmbushes / 3f;
                obs.PrivFeats[9] = deckUnits / 20f;
                obs.PrivFeats[10] = pHandCount / 10f;
                obs.PrivFeats[11] = oppHandPower / 100f;
                obs.PrivFeats[12] = oppHandGolds / 4f;
                obs.PrivFeats[13] = oppHandSilvers / 6f;
                obs.PrivFeats[14] = oppHandBronzes / 10f;
                obs.PrivFeats[15] = pHandCount > 0 ? (oppHandPower / pHandCount) / 15f : 0f;
                obs.PrivFeats[16] = oppHiddenBoardPower / 20f;
                obs.PrivFeats[17] = oppHiddenBoardCount / 3f;
                obs.PrivFeats[18] = (ownHandPower - oppHandPower) / 50f;
                obs.PrivFeats[19] = deckPowerSum / 200f;
                obs.PrivFeats[20] = Math.Clamp(oppHiddenHandBuffSum / 20f, -1f, 2.5f);
                obs.PrivFeats[21] = Math.Clamp(oppHiddenHandBuffMax / 20f, -1f, 2.0f);
                obs.PrivFeats[22] = Math.Clamp(oppHiddenDeckBuffSum / 30f, -1f, 2.5f);
                obs.PrivFeats[23] = Math.Clamp(oppHiddenDeckBuffMax / 20f, -1f, 2.0f);
            }

        }

        public static V2BatchInputs PackBatch(IList<V2EncodedObs> items)
        {
            var batch = new V2BatchInputs();
            PackBatchInto(batch, items, items.Count, includePriv: true);
            return batch;
        }

        public static void PackBatchInto(V2BatchInputs batch, IList<V2EncodedObs> items, int count, bool includePriv = true)
        {
            int maxE = 1, maxA = 1, maxPh = 1;
            for (int i = 0; i < count; i++)
            {
                V2EncodedObs o = items[i];
                if (o.EntityCount > maxE) maxE = o.EntityCount;
                if (o.ActionCount > maxA) maxA = o.ActionCount;
                if (includePriv && o.PrivHandCount > maxPh) maxPh = o.PrivHandCount;
            }
            batch.EnsureCapacity(count, maxE, maxA, maxPh);
            batch.BatchSize = count;
            batch.MaxEntities = maxE;
            batch.MaxActions = maxA;
            batch.MaxPrivHand = maxPh;

            for (int i = 0; i < count; i++)
            {
                V2EncodedObs o = items[i];
                int ec = o.EntityCount;
                int ac = o.ActionCount;
                int phc = includePriv ? o.PrivHandCount : 0;

                batch.EntityCount[i] = ec;
                batch.SourceTemplateId[i] = o.SourceTemplateId;
                batch.ActionCount[i] = ac;
                batch.PrivHandCount[i] = phc;

                int eOff = i * maxE;
                Array.Copy(o.EntityIds, 0, batch.EntityIds, eOff, ec);
                Array.Copy(o.EntityZones, 0, batch.EntityZones, eOff, ec);
                Array.Copy(o.EntityFeats, 0, batch.EntityFeats, eOff * EntityFeatDim, ec * EntityFeatDim);
                if (ec < maxE)
                {
                    int padE = maxE - ec;
                    Array.Clear(batch.EntityIds, eOff + ec, padE);
                    Array.Clear(batch.EntityZones, eOff + ec, padE);
                    Array.Clear(batch.EntityFeats, (eOff + ec) * EntityFeatDim, padE * EntityFeatDim);
                }

                Array.Copy(o.Globals, 0, batch.Globals, i * GlobalFeatDim, GlobalFeatDim);

                int aOff = i * maxA;
                Array.Copy(o.ActionCardIds, 0, batch.ActionCardIds, aOff, ac);
                Array.Copy(o.ActionLeftIds, 0, batch.ActionLeftIds, aOff, ac);
                Array.Copy(o.ActionRightIds, 0, batch.ActionRightIds, aOff, ac);
                Array.Copy(o.ActionKinds, 0, batch.ActionKinds, aOff, ac);
                Array.Copy(o.ActionFeats, 0, batch.ActionFeats, aOff * ActionFeatDim, ac * ActionFeatDim);
                if (ac < maxA)
                {
                    int padA = maxA - ac;
                    Array.Clear(batch.ActionCardIds, aOff + ac, padA);
                    Array.Clear(batch.ActionLeftIds, aOff + ac, padA);
                    Array.Clear(batch.ActionRightIds, aOff + ac, padA);
                    Array.Clear(batch.ActionKinds, aOff + ac, padA);
                    Array.Clear(batch.ActionFeats, (aOff + ac) * ActionFeatDim, padA * ActionFeatDim);
                }

                int phOff = i * maxPh;
                if (phc > 0)
                {
                    Array.Copy(o.PrivHandIds, 0, batch.PrivHandIds, phOff, phc);
                    Array.Copy(o.PrivHandFeats, 0, batch.PrivHandFeats, phOff * PrivHandFeatDim, phc * PrivHandFeatDim);
                }
                if (phc < maxPh)
                {
                    int padPh = maxPh - phc;
                    Array.Clear(batch.PrivHandIds, phOff + phc, padPh);
                    Array.Clear(batch.PrivHandFeats, (phOff + phc) * PrivHandFeatDim, padPh * PrivHandFeatDim);
                }
                if (includePriv)
                {
                    Array.Copy(o.PrivFeats, 0, batch.PrivFeats, i * PrivFeatDim, PrivFeatDim);
                }
                else
                {
                    Array.Clear(batch.PrivFeats, i * PrivFeatDim, PrivFeatDim);
                }
            }
        }
    }
}
