using System;
using System.Collections.Generic;
using GwentAI.Native;
using GwentAI.Sim;
using GwentGameplay;

namespace GwentAI.Search
{
    // The rollout policy on a native state (GWENT_NATIVE=1): Rollout.cs line
    // for line, the cards read from st_playable, st_positions and st_view.
    public partial class Rollout
    {
        private readonly List<int> m_NativePool = new List<int>();

        // The style generator's state, which the native play-out takes over
        // and hands back (GwRng).
        public bool StyleSeeded => m_StyleRandom != null;

        public ulong StyleState
        {
            get { return m_StyleRandom.State; }
        }

        public void SetStyle(bool seeded, ulong state)
        {
            m_StyleRandom = seeded ? new SplitMix64(state) : null;
        }

        public GameAction Decide(NState state, EPlayerId seat, NRequest request, ICollection<string> taken, List<GameAction> legal = null)
        {
            if (request.Type == ERequestType.PlayCard && taken.Count == 0)
            {
                return Play(state, seat, request);
            }
            legal = legal ?? state.Legal(request, taken, false, Observer);
            if (legal.Count == 0)
            {
                return null;
            }
            if (request.Type == ERequestType.Mulligan)
            {
                return legal.Find(action => action.Key == "keep");
            }
            List<GameAction> picks = legal.FindAll(action => action.Key != "done");
            if (picks.Count == 0)
            {
                return legal[0];
            }
            if (Aim && picks.Count > 1)
            {
                picks = Aimed(state, seat, request, picks);
            }
            bool aims = OpponentStyle && OpponentAnswers && seat != Observer;
            if ((ThreatAware > 0 || aims) && picks.Count > 1 && Answer(state, seat, request, picks, aims) is GameAction answer)
            {
                return answer;
            }
            if (Mast != null)
            {
                throw new NotSupportedException($"{NativeEngine.Variable}=1: the native rollout has no MAST yet");
            }
            if (UsesPolicy(state) && picks.Count > 1)
            {
                Policy.Begin();
                foreach (GameAction pick in picks)
                {
                    Policy.Add(state, request, pick, seat);
                }
                return picks[Sample(state, seat, request, taken.Count)];
            }
            return picks[m_Random.Next(picks.Count)];
        }

        // Rollout.UsesPolicy on a native state: the policy acts from round PolicyFromRound (an index, 0: every round).
        private bool UsesPolicy(NState state)
        {
            return Policy != null && (PolicyFromRound <= 0 || state.Header.RoundIndex >= PolicyFromRound);
        }

        // Rollout.Sample / Draw: an index drawn from the policy's softmax over the options added, from the mover's own view
        // (the observer's memory of opponent cards only in the observer's view).
        private int Sample(NState state, EPlayerId seat, NRequest request, int taken)
        {
            long start = PhaseClock.Start();
            double[] scores = Policy.Evaluate(state, seat, seat == Observer ? Remembered : null, request, taken, Folded);
            double[] probabilities = Policy.Probabilities(scores, Temperature);
            double u = m_Random.NextDouble();
            int last = Policy.Count - 1;
            int index = last;
            for (int i = 0; i < last; i++)
            {
                u -= probabilities[i];
                if (u < 0)
                {
                    index = i;
                    break;
                }
            }
            PhaseClock.Stop(Phase.RolloutPolicy, start);
            return index;
        }

        // Rollout.PolicyPlay: a play sampled from the policy over pass and the playable cards; the position is uniform
        // among the card's.
        private GameAction PolicyPlay(NState state, EPlayerId seat, NRequest request, List<int> cards, bool canPass)
        {
            NView view = state.View(seat);
            Policy.Begin();
            if (canPass)
            {
                Policy.AddEncoded(OptionKind.Pass, false, 0, 0, 0, 0, 0, 0, false, seat);
            }
            List<int> pool = new List<int>();
            List<CardPosition> positions = new List<CardPosition>();
            foreach (int card in cards)
            {
                Positions(state, seat, card, positions);
                if (positions.Count > 0)
                {
                    pool.Add(card);
                    GwCard registered = view.Card(card);
                    Policy.AddEncoded(OptionKind.Card, true, registered.TemplateId, registered.Power, registered.Armor, 0, 0, 0, false, seat);
                }
            }
            if (pool.Count == 0)
            {
                return Pass(seat);
            }
            int index = Policy.Count > 1 ? Sample(state, seat, request, 0) : 0;
            if (canPass)
            {
                if (index == 0)
                {
                    return Pass(seat);
                }
                index--;
            }
            int chosen = pool[index];
            Positions(state, seat, chosen, positions);
            CardPosition position = positions[m_Random.Next(positions.Count)];
            return PlayOf(seat, chosen, position);
        }

        private GameAction Play(NState state, EPlayerId seat, NRequest request)
        {
            long playable = PhaseClock.Start();
            List<int> cards = state.Playable(request, out bool canPass);
            PhaseClock.Stop(Phase.RolloutPlayable, playable);
            NativeSeat player = NativeSeat.Of(state, seat);
            if (canPass && cards.Count > 0 && MatchPoint.PassWins(player.Score - player.OpponentScore, player.Crowns, player.RoundIndex, player.OpponentPassed,
                    ArmedFaceDown && Ismcts.OpponentFaceDown(state, seat)))
            {
                return Pass(seat);
            }
            if (UsesPolicy(state))
            {
                return PolicyPlay(state, seat, request, cards, canPass);
            }
            NView view = state.View(seat);
            if (OpponentStyle && seat != Observer && !player.OpponentPassed)
            {
                return StylePlay(state, view, player, cards, canPass);
            }
            if (canPass && cards.Count > 0 && ShouldPass(player))
            {
                return Pass(seat);
            }
            bool deciding = KeepPremium < 0 ? player.Crowns >= 1 || player.OpponentCrowns >= 1 : player.OpponentCrowns >= 1;
            if (ThreatAware > 0 && !player.OpponentPassed && Threatened(state, player.Opponent) && m_Random.NextDouble() < ThreatAware)
            {
                List<int> answers = cards.FindAll(card => Answers(view.Card(card).TemplateId));
                while (answers.Count > 0)
                {
                    int index = m_Random.Next(answers.Count);
                    Positions(state, seat, answers[index], m_Positions);
                    if (m_Positions.Count > 0)
                    {
                        CardPosition position = m_Positions[m_Random.Next(m_Positions.Count)];
                        return PlayOf(seat, answers[index], position);
                    }
                    answers.RemoveAt(index);
                }
            }
            List<int> pool = deciding ? cards : cards.FindAll(card => !Premium(view.Card(card).TemplateId));
            if (pool.Count == 0)
            {
                if (KeepPremium >= 0 && canPass && m_Random.NextDouble() < KeepPremium)
                {
                    return Pass(seat);
                }
                pool = cards;
            }
            List<CardPosition> positions = new List<CardPosition>();
            while (pool.Count > 0)
            {
                int index = player.OpponentPassed ? Chase(view, pool, player.OpponentScore - player.Score) : m_Random.Next(pool.Count);
                int card = pool[index];
                Positions(state, seat, card, positions);
                if (positions.Count > 0)
                {
                    CardPosition position = positions[m_Random.Next(positions.Count)];
                    return PlayOf(seat, card, position);
                }
                pool.RemoveAt(index);
            }
            return Pass(seat);
        }

        private static GameAction Pass(EPlayerId seat)
        {
            return new GameAction { Key = Actions.PassKey, Move = new Move { Player = seat, Kind = EMoveKind.Pass }, Kind = OptionKind.Pass };
        }

        private static GameAction PlayOf(EPlayerId seat, int card, CardPosition position)
        {
            return new GameAction { Move = new Move { Player = seat, Kind = EMoveKind.Play, CardId = (ushort)card, Position = position } };
        }

        private GameAction StylePlay(NState state, NView view, NativeSeat player, List<int> cards, bool canPass)
        {
            if (cards.Count == 0)
            {
                return Pass(player.Id);
            }
            Search.OpponentStyle.Fit style = Search.OpponentStyle.Select(SelfPlayStyle);
            if (canPass)
            {
                NView theirView = state.View(player.Opponent);
                int theirs = theirView.CountIn(player.Opponent, ELocation.Hand) + theirView.CountIn(player.Opponent, ELocation.Leader, onlyPlayable: true);
                double chance = style.PassChance(player, cards.Count, theirs);
                if (chance > 0 && StyleRandom.NextDouble() < chance)
                {
                    return Pass(player.Id);
                }
            }
            List<int> pool = new List<int>(cards);
            List<double> weights = new List<double>(pool.Count);
            bool threatened = OpponentAnswers && Threatened(state, player.Opponent);
            double total = 0;
            foreach (int card in pool)
            {
                weights.Add(style.PlayWeight(view.Card(card).TemplateId, player, cards.Count, OpponentAnswers, threatened));
                total += weights[weights.Count - 1];
            }
            List<CardPosition> positions = new List<CardPosition>();
            while (pool.Count > 0)
            {
                double pick = StyleRandom.NextDouble() * total;
                int index = pool.Count - 1;
                for (int i = 0; i < pool.Count - 1; i++)
                {
                    pick -= weights[i];
                    if (pick < 0)
                    {
                        index = i;
                        break;
                    }
                }
                Positions(state, player.Id, pool[index], positions);
                if (positions.Count > 0)
                {
                    CardPosition position = positions[StyleRandom.Next(positions.Count)];
                    return PlayOf(player.Id, pool[index], position);
                }
                total -= weights[index];
                pool.RemoveAt(index);
                weights.RemoveAt(index);
            }
            return Pass(player.Id);
        }

        private static List<GameAction> Aimed(NState state, EPlayerId seat, NRequest request, List<GameAction> picks)
        {
            int polarity = CardRoles.Polarity(NativeCards.SourceTemplate(state, request, seat));
            if (polarity == 0)
            {
                return picks;
            }
            EPlayerId side = polarity > 0 ? seat : NativeSeat.OpponentOf(seat);
            List<GameAction> aimed = picks.FindAll(pick => (pick.Kind == OptionKind.Target || pick.Kind == OptionKind.Row) && pick.Side == side);
            return aimed.Count > 0 ? aimed : picks;
        }

        private static bool Answers(int template)
        {
            return CardRoles.Has(template, "removal") || CardRoles.Has(template, "weather");
        }

        // Board(owner): the tallest settled unit and each row's score.
        private static unsafe void Board(NState state, EPlayerId owner, out int tallest, out int[] rows)
        {
            NView view = state.View(owner);
            GwPlayer player = view.Player(owner);
            ELocation[] locations = { ELocation.Melee, ELocation.Ranged, ELocation.Siege };
            tallest = 0;
            rows = new int[3];
            for (int r = 0; r < 3; r++)
            {
                rows[r] = player.RowScore[r];
                foreach (int id in view.Zone(owner, locations[r]))
                {
                    GwCard card = view.Card(id);
                    if (NView.Settled(card) && card.Power > tallest)
                    {
                        tallest = card.Power;
                    }
                }
            }
        }

        public static bool Threatened(NState state, EPlayerId opponent)
        {
            Board(state, opponent, out int tallest, out int[] rows);
            return tallest >= ThreatUnit || rows[0] >= ThreatRow || rows[1] >= ThreatRow || rows[2] >= ThreatRow;
        }

        private GameAction Answer(NState state, EPlayerId seat, NRequest request, List<GameAction> picks, bool always)
        {
            int source = NativeCards.SourceTemplate(state, request, seat);
            if (source == 0 || !(CardRoles.Has(source, "removal") || CardRoles.Has(source, "weather")))
            {
                return null;
            }
            EPlayerId opponent = NativeSeat.OpponentOf(seat);
            GameAction best = null;
            int bestValue = int.MinValue;
            int[] rows = null;
            foreach (GameAction pick in picks)
            {
                int value;
                int card = (pick as NativeStep)?.CardId ?? 0;
                if (pick.Kind == OptionKind.Target && card != 0 && pick.Side == opponent)
                {
                    value = state.View(seat).Card(card).Power;
                }
                else if (pick.Kind == OptionKind.Row && pick.Side == opponent)
                {
                    if (rows == null)
                    {
                        Board(state, opponent, out int _, out rows);
                    }
                    value = pick.Location == ELocation.Melee ? rows[0] : pick.Location == ELocation.Ranged ? rows[1] : pick.Location == ELocation.Siege ? rows[2] : int.MinValue;
                }
                else
                {
                    continue;
                }
                if (value > bestValue)
                {
                    bestValue = value;
                    best = pick;
                }
            }
            return best != null && (always || m_Random.NextDouble() < ThreatAware) ? best : null;
        }

        private static void Positions(NState state, EPlayerId seat, int card, List<CardPosition> positions)
        {
            long start = PhaseClock.Start();
            state.Positions(seat, card, positions);
            PhaseClock.Stop(Phase.RolloutPositions, start);
        }

        private static bool Premium(int template)
        {
            ECardTier tier = NativeTemplates.Tier(template);
            return tier == ECardTier.Gold || tier == ECardTier.Leader;
        }

        private static int Chase(NView view, List<int> pool, int deficit)
        {
            int best = -1;
            for (int i = 0; i < pool.Count; i++)
            {
                int power = view.Card(pool[i]).Power;
                if (best < 0)
                {
                    best = i;
                    continue;
                }
                int current = view.Card(pool[best]).Power;
                bool takesLead = power > deficit;
                bool currentTakesLead = current > deficit;
                if (takesLead ? !currentTakesLead || power < current : !currentTakesLead && power > current)
                {
                    best = i;
                }
            }
            return best;
        }

        private bool ShouldPass(NativeSeat player)
        {
            int lead = player.Score - player.OpponentScore;
            bool mustWin = player.OpponentCrowns >= 1;
            if (player.Crowns == 1 && player.OpponentCrowns == 0 && player.Score == 0 && player.OpponentScore == 0 &&
                m_Random.NextDouble() < DryPass)
            {
                return true;
            }
            if (player.OpponentPassed)
            {
                bool tieWins = lead == 0 && player.Crowns > player.OpponentCrowns;
                return lead > 0 || tieWins || (!mustWin && -lead > ChaseLimit);
            }
            return lead > 0 && !mustWin && m_Random.NextDouble() < PassWhenAhead;
        }
    }
}
