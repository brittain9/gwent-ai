using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // DealModes (GWENT_AI_DEAL): the default is the roster; surprise draws a
    // faction evenly, then a deck within it.
    public class DealModesTests
    {
        [Fact]
        public void WithoutTheVariableTheRosterDeals()
        {
            Assert.Equal(DealMode.Roster, DealModes.Parse(null));
            Assert.Equal(DealMode.Roster, DealModes.Parse(""));
            Assert.Equal(DealMode.Roster, DealModes.Parse("roster"));
            Assert.Equal("", DealModes.Describe(DealMode.Roster));
        }

        [Fact]
        public void TheNamesParseAndAnUnknownOneIsRefused()
        {
            Assert.Equal(DealMode.Mirror, DealModes.Parse(" Mirror "));
            Assert.Equal(DealMode.Surprise, DealModes.Parse("SURPRISE"));
            ArgumentException refused = Assert.Throws<ArgumentException>(() => DealModes.Parse("random"));
            Assert.Contains("roster, mirror, surprise", refused.Message);
            Assert.NotEqual("", DealModes.Describe(DealMode.Mirror));
            Assert.NotEqual("", DealModes.Describe(DealMode.Surprise));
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
