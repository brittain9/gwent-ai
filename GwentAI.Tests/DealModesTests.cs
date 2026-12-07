using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // DealModes (GWENT_AI_DEAL): 6-mode deck strength filter with Meta default,
    // backwards-compatible legacy aliases ("roster" -> Meta, "surprise" -> All),
    // and uniform faction-first draw (Surprise).
    public class DealModesTests
    {
        [Fact]
        public void WithoutTheVariableOrLegacyRosterMetaDeals()
        {
            Assert.Equal(DealMode.Meta, DealModes.Parse(null));
            Assert.Equal(DealMode.Meta, DealModes.Parse(""));
            Assert.Equal(DealMode.Meta, DealModes.Parse("meta"));
            Assert.Equal(DealMode.Meta, DealModes.Parse("roster"));
            Assert.Equal("meta", DealModes.Name(DealMode.Meta));
            Assert.Equal("", DealModes.Describe(DealMode.Meta));
        }

        [Fact]
        public void AllSixModesAndLegacyAliasesParseAndUnknownIsRefused()
        {
            Assert.Equal(DealMode.UltraMeta, DealModes.Parse(" Ultra-Meta "));
            Assert.Equal(DealMode.Meta, DealModes.Parse(" META "));
            Assert.Equal(DealMode.Meta, DealModes.Parse("ROSTER"));
            Assert.Equal(DealMode.MetaVariants, DealModes.Parse("meta-variants"));
            Assert.Equal(DealMode.OffMeta, DealModes.Parse("off-meta"));
            Assert.Equal(DealMode.All, DealModes.Parse("all"));
            Assert.Equal(DealMode.All, DealModes.Parse("SURPRISE"));
            Assert.Equal(DealMode.Mirror, DealModes.Parse(" Mirror "));

            Assert.Equal("ultra-meta", DealModes.Name(DealMode.UltraMeta));
            Assert.Equal("meta", DealModes.Name(DealMode.Meta));
            Assert.Equal("meta-variants", DealModes.Name(DealMode.MetaVariants));
            Assert.Equal("off-meta", DealModes.Name(DealMode.OffMeta));
            Assert.Equal("all", DealModes.Name(DealMode.All));
            Assert.Equal("mirror", DealModes.Name(DealMode.Mirror));

            ArgumentException refused = Assert.Throws<ArgumentException>(() => DealModes.Parse("random"));
            Assert.Contains("ultra-meta, meta, meta-variants, off-meta, all, mirror", refused.Message);

            Assert.NotEqual("", DealModes.Describe(DealMode.UltraMeta));
            Assert.NotEqual("", DealModes.Describe(DealMode.MetaVariants));
            Assert.NotEqual("", DealModes.Describe(DealMode.OffMeta));
            Assert.NotEqual("", DealModes.Describe(DealMode.All));
            Assert.NotEqual("", DealModes.Describe(DealMode.Mirror));
        }

        // A faction with one deck comes up as often as a faction with many.
        [Fact]
        public void SurpriseDrawsTheFactionEvenly()
        {
            List<string> factions = Enumerable.Repeat("Monster", 12).Concat(new[] { "Scoiatael" }).Concat(Enumerable.Repeat("Nilfgaard", 5)).ToList();
            Random random = new Random(1);
            Dictionary<string, int> counts = new Dictionary<string, int>();
            int[] decks = new int[factions.Count];
            const int Draws = 9000;
            for (int i = 0; i < Draws; i++)
            {
                int index = DealModes.Surprise(factions, random);
                counts[factions[index]] = counts.TryGetValue(factions[index], out int n) ? n + 1 : 1;
                decks[index]++;
            }
            foreach (string faction in new[] { "Monster", "Scoiatael", "Nilfgaard" })
            {
                Assert.InRange(counts[faction] / (double)Draws, 1 / 3.0 - 0.03, 1 / 3.0 + 0.03);
            }
            // Within a faction, every deck is dealt.
            Assert.All(decks, count => Assert.True(count > 0));
        }

        // No roster deck: no surprise deck, and the client's Practice deck plays.
        [Fact]
        public void SurpriseFromNoDeckIsNone()
        {
            Assert.Equal(-1, DealModes.Surprise(new List<string>(), new Random(1)));
        }
    }
}
