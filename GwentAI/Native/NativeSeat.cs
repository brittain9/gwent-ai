using System;
using System.Collections.Generic;
using GwentGameplay;

namespace GwentAI.Native
{
    // What the decision code reads of one seat of a native state, as the
    // managed code reads it of a Player: scores, crowns, passes and the
    // card counts of GetCardsInLocation (cards in the execution stack or
    // waiting to die left out).
    public struct NativeSeat
    {
        public EPlayerId Id;
        public EPlayerId Opponent;
        public int RoundIndex;
        public EPlayerId CurrentPlayer;
        public int Score, OpponentScore;
        public int Crowns, OpponentCrowns;
        public bool Passed, OpponentPassed;
        public EFactionId Faction, OpponentFaction;

        public static NativeSeat Of(NState state, EPlayerId seat)
        {
            GwView header = state.Header;
            GwPlayer own = seat == EPlayerId.P1 ? header.P1 : header.P2;
            GwPlayer other = seat == EPlayerId.P1 ? header.P2 : header.P1;
            return new NativeSeat
            {
                Id = seat,
                Opponent = seat == EPlayerId.P1 ? EPlayerId.P2 : EPlayerId.P1,
                RoundIndex = header.RoundIndex,
                CurrentPlayer = (EPlayerId)header.CurrentPlayer,
                Score = own.Score,
                OpponentScore = other.Score,
                Crowns = own.Crowns,
                OpponentCrowns = other.Crowns,
                Passed = own.Passed != 0,
                OpponentPassed = other.Passed != 0,
                Faction = (EFactionId)own.Faction,
                OpponentFaction = (EFactionId)other.Faction,
            };
        }

        public static EPlayerId OpponentOf(EPlayerId seat)
        {
            return seat == EPlayerId.P1 ? EPlayerId.P2 : EPlayerId.P1;
        }
    }

    // The client's card templates as the native engine holds them
    // (tpl_table), read once a process.
    public static class NativeTemplates
    {
        private static Dictionary<int, GwTemplate> s_Templates;
        private static readonly object s_Lock = new object();

        public static GwTemplate Of(int id)
        {
            Dictionary<int, GwTemplate> templates = s_Templates ?? Load();
            if (!templates.TryGetValue(id, out GwTemplate template))
            {
                throw new ArgumentException($"No card template {id} in the native engine's data");
            }
            return template;
        }

        public static IEnumerable<int> Ids()
        {
            return (s_Templates ?? Load()).Keys;
        }

        public static ECardTier Tier(int id)
        {
            return (ECardTier)Of(id).Tier;
        }

        private static unsafe Dictionary<int, GwTemplate> Load()
        {
            lock (s_Lock)
            {
                if (s_Templates != null)
                {
                    return s_Templates;
                }
                IntPtr eng = NativeEngine.Eng;
                GwTemplate[] all = new GwTemplate[4096];
                int count;
                while (true)
                {
                    fixed (GwTemplate* output = all)
                    {
                        count = NativeEngine.Check(NativeEngine.tpl_table(eng, output, all.Length), "tpl_table");
                    }
                    if (count <= all.Length)
                    {
                        break;
                    }
                    all = new GwTemplate[count];
                }
                Dictionary<int, GwTemplate> templates = new Dictionary<int, GwTemplate>(count);
                for (int i = 0; i < count; i++)
                {
                    templates[all[i].Id] = all[i];
                }
                s_Templates = templates;
                return templates;
            }
        }
    }
}
