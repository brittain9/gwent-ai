using System;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // The opponent style's chances on a native seat (GWENT_NATIVE=1).
    public static partial class OpponentStyle
    {
        public sealed partial class Fit
        {
            // The 42 doubles gw_playout_tables takes: pass, play (3 x 3),
            // playAnswers (3 x 3), lastCards, lastCardsAnswers (the log weights
            // already exponentiated, as this class holds them), answerThreat,
            // answerCalm, holdGold (3), holdSilver (3).
            public double[] Export()
            {
                double[] words = new double[42];
                int at = 0;
                foreach (double v in m_Pass) { words[at++] = v; }
                foreach (double v in m_Play) { words[at++] = v; }
                foreach (double v in m_PlayAnswers) { words[at++] = v; }
                foreach (double v in m_LastCards) { words[at++] = v; }
                foreach (double v in m_LastCardsAnswers) { words[at++] = v; }
                words[at++] = m_AnswerThreat;
                words[at++] = m_AnswerCalm;
                foreach (double v in m_HoldGold) { words[at++] = v; }
                foreach (double v in m_HoldSilver) { words[at++] = v; }
                return words;
            }

            public double PassChance(NativeSeat player, int cards, int theirs)
            {
                int lead = player.Score - player.OpponentScore;
                bool mustWin = player.OpponentCrowns >= 1;
                if (mustWin && lead <= 0)
                {
                    return 0;
                }
                double won = player.Crowns == 1 && player.OpponentCrowns == 0 ? 1 : 0;
                double ahead = lead > 0 ? 1 : 0;
                double scaled = Math.Max(-4, Math.Min(4, lead / 10.0));
                double logit = m_Pass[0] + m_Pass[1] * won + m_Pass[2] * won * (player.Score == 0 ? 1 : 0) + m_Pass[3] * ahead +
                               m_Pass[4] * scaled + m_Pass[5] * Math.Max(-3, Math.Min(3, cards - theirs)) + m_Pass[6] * cards / 10.0 +
                               m_Pass[7] * won * ahead + m_Pass[8] * won * scaled + m_Pass[9] * (mustWin ? 1 : 0);
                return 1 / (1 + Math.Exp(-logit));
            }

            public double PlayWeight(int id, NativeSeat player, int cards, bool answers, bool threatened)
            {
                double answer = answers && (CardRoles.Has(id, "removal") || CardRoles.Has(id, "weather")) ? (threatened ? m_AnswerThreat : m_AnswerCalm) : 1;
                ECardTier cardTier = NativeTemplates.Tier(id);
                int tier = cardTier == ECardTier.Silver ? 0 : cardTier == ECardTier.Gold ? 1 : cardTier == ECardTier.Leader ? 2 : -1;
                if (tier < 0)
                {
                    return answer;
                }
                bool mustWin = player.OpponentCrowns >= 1;
                int context = mustWin ? 2 : player.Crowns >= 1 ? 1 : 0;
                double last = mustWin && cards <= 3 ? (answers ? m_LastCardsAnswers : m_LastCards)[tier] : 1;
                return answer * (answers ? m_PlayAnswers : m_Play)[context, tier] * last;
            }
        }
    }
}
