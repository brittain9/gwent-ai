using System;
using System.Collections.Generic;
using GwentAI.Native;
using GwentAI.Search;
using GwentGameplay;

namespace GwentAI.Learn
{
    // The policy net's inputs from a native state (GWENT_NATIVE=1): the same
    // integers OptionEncoder and StateEncoder write from the client's game.
    public sealed partial class PolicyNet
    {
        // Add(GameAction, mover) for a native step: the option's card is read
        // from the state (a registered card from st_view, a choice's shown copy
        // from st_request_info), as GameAction.Card would hold it.
        public void Add(NState state, NRequest request, GameAction action, EPlayerId mover)
        {
            NativeStep step = action as NativeStep;
            int card = step?.CardId ?? 0;
            bool hasCard = false;
            int template = 0, power = 0, armor = 0;
            if (card != 0)
            {
                hasCard = true;
                if (action.Kind == OptionKind.Choice)
                {
                    GwChoiceCard choice = NativeCards.Choice(state, request, mover, card);
                    template = choice.TemplateId;
                    power = choice.Power;
                    armor = choice.Armor;
                }
                else
                {
                    GwCard registered = state.View(mover).Card(card);
                    template = registered.TemplateId;
                    power = registered.Power;
                    armor = registered.Armor;
                }
            }
            AddEncoded(action.Kind, hasCard, template, power, armor, action.Side, action.Location, action.Index, action.Hidden, mover);
        }

        // Add(kind, card, ...) with the card as its template, power and armor.
        public void AddEncoded(OptionKind kind, bool hasCard, int template, int power, int armor, EPlayerId side, ELocation location, int index, bool hidden,
                               EPlayerId mover)
        {
            int at = m_OptionCount * OptionEncoder.OptionFields;
            if (at + OptionEncoder.OptionFields > m_Options.Length)
            {
                int[] grown = new int[m_Options.Length * 2];
                Array.Copy(m_Options, grown, m_Options.Length);
                m_Options = grown;
                m_Scores = new double[m_Scores.Length * 2];
                m_Probs = new double[m_Probs.Length * 2];
            }
            int[] into = m_Options;
            into[at] = (int)kind;
            into[at + 1] = hasCard ? template : 0;
            into[at + 2] = hasCard ? power : 0;
            into[at + 3] = hasCard ? armor : 0;
            into[at + 4] = side == 0 ? 0 : side == mover ? 1 : 2;
            into[at + 5] = OptionEncoder.Location(location);
            into[at + 6] = index;
            into[at + 7] = hidden ? 1 : 0;
            m_OptionCount++;
        }

        // Evaluate on a native state.
        public double[] Evaluate(NState state, EPlayerId mover, IDictionary<ushort, int> remembered, NRequest request, int taken, bool folded = false)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            state.Encode(mover, remembered, false, false, m_State);
            m_Context[0] = RequestKind(request.Type);
            m_Context[1] = NativeCards.SourceTemplate(state, request, mover);
            m_Context[2] = taken;
            m_Context[3] = m_OptionCount;
            PhaseClock.Stop(Phase.PolicyEncode, start);
            long scoring = PhaseClock.Start();
            double[] scores = folded ? FoldedScores(m_State, m_Context, m_Options, m_OptionCount, mover.ToIndex())
                                     : Scores(m_State, m_Context, m_Options, m_OptionCount);
            PhaseClock.Stop(Phase.PolicyScore, scoring);
            Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
            Calls++;
            QueryObserver?.Invoke(this, scores, remembered != null);
            return scores;
        }

        // OptionEncoder.RequestKind by type.
        private static int RequestKind(ERequestType type)
        {
            switch (type)
            {
                case ERequestType.PlayCard: return 0;
                case ERequestType.Mulligan: return 1;
                case ERequestType.TargetCards: return 2;
                case ERequestType.TargetLocations: return 3;
                case ERequestType.Choice: return 4;
                default: return 0;
            }
        }
    }

    // Value nets on a native state.
    public sealed partial class ValueNet : INativeRoundEvaluator
    {
        public double WinProbability(NState game, EPlayerId seat, IDictionary<ushort, int> remembered)
        {
            if (TurnStart)
            {
                throw new InvalidOperationException($"Value net {Name} scores turn starts (mode 2), not round starts");
            }
            NativeSeat player = NativeSeat.Of(game, seat);
            int mine = player.Crowns;
            int theirs = player.OpponentCrowns;
            if (mine >= 2 || theirs >= 2)
            {
                return mine == theirs ? 0.5 : mine > theirs ? 1 : 0;
            }
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            game.Encode(seat, remembered, true, FullState, m_State);
            double p = Evaluate(m_State)[0];
            Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
            Calls++;
            return p;
        }
    }
}
