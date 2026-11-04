using System;
using System.Collections.Generic;
using GwentAI.Native;

namespace GwentAI.Search
{
    // What the native play-out takes from the host once an engine
    // (gw_playout_tables): which templates are removal or weather and which
    // way their targets lean (CardRoles), and the two fitted style sets
    // (OpponentStyle). The C# tables are the single source.
    public static class PlayoutTables
    {
        public const int Removal = 1, Weather = 2, Helps = 4, Hurts = 8;

        public static unsafe void Send(IntPtr eng)
        {
            List<int> roles = new List<int>();
            foreach (int template in NativeTemplates.Ids())
            {
                int bits = 0;
                if (CardRoles.Has(template, "removal"))
                {
                    bits |= Removal;
                }
                if (CardRoles.Has(template, "weather"))
                {
                    bits |= Weather;
                }
                int polarity = CardRoles.Polarity(template);
                bits |= polarity > 0 ? Helps : polarity < 0 ? Hurts : 0;
                if (bits != 0)
                {
                    roles.Add(template);
                    roles.Add(bits);
                }
            }
            double[] human = OpponentStyle.Select(false).Export();
            double[] self = OpponentStyle.Select(true).Export();
            double[] fits = new double[human.Length + self.Length];
            human.CopyTo(fits, 0);
            self.CopyTo(fits, human.Length);
            int[] pairs = roles.ToArray();
            fixed (int* roleWords = pairs)
            fixed (double* fitWords = fits)
            {
                NativeEngine.Check(NativeEngine.gw_playout_tables(eng, roleWords, pairs.Length / 2, fitWords, fits.Length), "gw_playout_tables");
            }
        }
    }
}
