using System.Collections.Generic;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // IRoundEvaluator on a native state (GWENT_NATIVE=1).
    public interface INativeRoundEvaluator
    {
        double WinProbability(NState game, EPlayerId seat, IDictionary<ushort, int> remembered);
    }

    // Evaluator on a native state: the same features from st_view.
    public partial class Evaluator : INativeRoundEvaluator
    {
        public double WinProbability(NState game, EPlayerId seat)
        {
            NativeSeat player = NativeSeat.Of(game, seat);
            int mine = player.Crowns;
            int theirs = player.OpponentCrowns;
            if (mine >= 2 || theirs >= 2)
            {
                return mine == theirs ? 0.5 : mine > theirs ? 1 : 0;
            }
            double[] features = Features(game, seat);
            if (mine == theirs)
            {
                Model even = m_Models["11"];
                return Logistic(Dot(even.Weights, features) + CardSum(even, game, seat));
            }
            Model ahead = m_Models["10"];
            if (mine > theirs)
            {
                return Logistic(ahead.Bias + Dot(ahead.Weights, features) + CardSum(ahead, game, seat));
            }
            return 1 - Logistic(ahead.Bias - Dot(ahead.Weights, features) - CardSum(ahead, game, seat));
        }

        double INativeRoundEvaluator.WinProbability(NState game, EPlayerId seat, IDictionary<ushort, int> remembered)
        {
            return WinProbability(game, seat);
        }

        public static double[] Features(NState game, EPlayerId seat)
        {
            EPlayerId other = NativeSeat.OpponentOf(seat);
            double[] mine = Side(game, seat);
            double[] theirs = Side(game, other);
            double[] features = new double[Names.Length];
            for (int i = 0; i < features.Length; i++)
            {
                features[i] = mine[i] - theirs[i];
            }
            features[Names.Length - 1] = (EPlayerId)game.Header.CurrentPlayer == seat ? 1 : -1;
            return features;
        }

        private static double[] Side(NState game, EPlayerId id)
        {
            NView view = game.View(id);
            List<GwCard> hand = view.InLocation(id, ELocation.Hand);
            int golds = 0, silvers = 0, power = 0;
            foreach (GwCard card in hand)
            {
                ECardTier tier = NativeTemplates.Tier(card.TemplateId);
                golds += tier == ECardTier.Gold ? 1 : 0;
                silvers += tier == ECardTier.Silver ? 1 : 0;
                power += card.Power;
            }
            return new[]
            {
                hand.Count,
                golds,
                silvers,
                power / 10.0,
                view.Player(id).Score / 10.0,
                view.CountIn(id, ELocation.Leader, onlyPlayable: true),
                view.CountIn(id, ELocation.Deck) / 5.0,
                0,
            };
        }

        private static double CardSum(Model model, NState game, EPlayerId seat)
        {
            if (model.Cards == null)
            {
                return 0;
            }
            return HandValue(model.Cards, game, seat) - HandValue(model.Cards, game, NativeSeat.OpponentOf(seat));
        }

        internal static double HandValue(Dictionary<int, double> cards, NState game, EPlayerId player)
        {
            NView view = game.View(player);
            double sum = 0;
            foreach (GwCard card in view.InLocation(player, ELocation.Hand))
            {
                if (cards.TryGetValue(card.TemplateId, out double value))
                {
                    sum += value;
                }
            }
            foreach (GwCard card in view.InLocation(player, ELocation.Leader, onlyPlayable: true))
            {
                if (cards.TryGetValue(card.TemplateId, out double value))
                {
                    sum += value;
                }
            }
            return sum;
        }
    }

    public partial class RoundGateEvaluator : INativeRoundEvaluator
    {
        public double WinProbability(NState game, EPlayerId seat, IDictionary<ushort, int> remembered)
        {
            NativeSeat player = NativeSeat.Of(game, seat);
            bool net = RoundGate.UsesNet(player.RoundIndex, m_FromRound, player.Crowns, player.OpponentCrowns);
            IRoundEvaluator chosen = net ? m_Net : m_Linear;
            INativeRoundEvaluator native = chosen as INativeRoundEvaluator ??
                                           throw new System.NotSupportedException($"{NativeEngine.Variable}=1: the evaluator {chosen.GetType().Name} has no native reading yet");
            return native.WinProbability(game, seat, remembered);
        }
    }
}
