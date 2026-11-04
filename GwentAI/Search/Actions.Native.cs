using System.Collections.Generic;
using GwentAI.Native;
using GwentGameplay;

namespace GwentAI.Search
{
    // The pass rules of Actions on a native state (GWENT_NATIVE=1).
    public static partial class Actions
    {
        public static void RemoveEarlyPass(List<GameAction> legal, NState state, EPlayerId seat, SearchSettings settings, bool atRoot = true)
        {
            if (legal.Count > 1 && legal.Exists(action => action.Key == PassKey) && PassForbidden(state, seat, settings, atRoot))
            {
                legal.RemoveAll(action => action.Key == PassKey);
            }
        }

        public static bool PassForbidden(NState state, EPlayerId seat, SearchSettings settings, bool atRoot = true)
        {
            PassRuleSet rules = new PassRuleSet
            {
                NoEarlyPass = settings.NoEarlyPass,
                EarlyPassHand = settings.EarlyPassHand,
                EarlyPassMargin = settings.EarlyPassMargin,
                NoResign = settings.NoResign,
                RootOnly = settings.PassRulesAtRoot,
            };
            return PassRules.Forbidden(new NativePassPosition(state, seat), rules, atRoot);
        }

        // SeatPassPosition on a native state; the card counts are read only
        // when a rule asks for them.
        private struct NativePassPosition : IPassPosition
        {
            private readonly NState m_State;
            private readonly NativeSeat m_Seat;

            public NativePassPosition(NState state, EPlayerId seat)
            {
                m_State = state;
                m_Seat = NativeSeat.Of(state, seat);
            }

            public int RoundIndex { get { return m_Seat.RoundIndex; } }
            public bool Resigns { get { return Actions.Resigns(m_Seat); } }
            public bool OpponentPassed { get { return m_Seat.OpponentPassed; } }
            public int Lead { get { return m_Seat.Score - m_Seat.OpponentScore; } }
            public int HandCount { get { return m_State.View(m_Seat.Id).CountIn(m_Seat.Id, ELocation.Hand); } }
            public bool BeforeFirstPlay { get { return Actions.BeforeFirstPlay(m_State, m_Seat.Id); } }
        }

        public static bool BeforeFirstPlay(NState state, EPlayerId seat)
        {
            return state.Header.RoundIndex == 0 && state.View(seat).CountIn(seat, ELocation.Active | ELocation.Graveyard) == 0;
        }

        public static bool Resigns(NativeSeat seat)
        {
            return seat.OpponentCrowns >= 1 &&
                   (seat.Score < seat.OpponentScore || (seat.Score == seat.OpponentScore && seat.Crowns < seat.OpponentCrowns));
        }
    }
}
