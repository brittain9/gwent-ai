using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // Today's emotes, pinned: a scripted game over many seeds and the three
    // rates gives the same personas and the same taunts, field for field. A
    // personality must leave this default untouched (Personality is null
    // without GWENT_AI_PERSONALITY), so this hash may change only with a
    // deliberate change to the nine personas.
    public class EmotesGoldenTests
    {
        // A game the AI sees: values that swing both ways, passes, golds,
        // weak plays, a slow human and three rounds.
        private static IEnumerable<Emotes.Moment> Script()
        {
            double[] values = { 0.5, 0.7, 0.4, 0.9, 0.1, 0.55, 0.3, 0.86, 0.12, 0.6, 0.2, 0.95, 0.5, 0.33 };
            for (int i = 0; i < 24; i++)
            {
                int round = i < 8 ? 1 : i < 16 ? 2 : 3;
                double value = values[i % values.Length];
                yield return new Emotes.Moment
                {
                    Round = round,
                    RoundsFinished = round - 1,
                    LastRoundMargin = round == 2 ? -4 : round == 3 ? 18 : 0,
                    HumanPassed = i % 8 == 6 || i % 8 == 7,
                    Value = i % 5 == 4 ? (double?)null : value,
                    Expected = i % 5 == 4 ? (double?)null : value,
                    Playing = i % 8 != 7,
                    GoldPlay = i % 6 == 3,
                    HumanSeconds = i % 7 == 2 ? 41 : 6,
                    Muted = false,
                };
            }
        }

        public static string Transcript(double rate, int seeds)
        {
            StringBuilder text = new StringBuilder();
            for (int seed = 0; seed < seeds; seed++)
            {
                Emotes emotes = new Emotes(seed, null, rate);
                text.Append(seed).Append(' ').Append(emotes.Kind).Append(' ').Append(emotes.Cap).Append(' ')
                    .Append(Emotes.PersonaFor(seed, rate)).Append(':');
                foreach (Emotes.Moment moment in Script())
                {
                    emotes.Decide(moment);
                }
                emotes.Ended(seed % 2 == 0, seed % 2 == 1, 3, muted: false);
                foreach (Emotes.Taunt taunt in emotes.Sent)
                {
                    text.Append($" {taunt.Decision}/{taunt.Round}/{taunt.Category}/{taunt.Trigger}/{taunt.Reading}/{taunt.Late}");
                }
                text.Append('\n');
            }
            return text.ToString();
        }

        public static string Hash(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 24);
            }
        }

        [Theory]
        [InlineData(0.5, "3771ACD8D16C7B7A2965F7D3")]
        [InlineData(1.0, "16EB2C2D8A0803E65C3D8164")]
        [InlineData(2.0, "E2B3C2A8C6DC74DC62572684")]
        public void TodaysEmotesAreUnchanged(double rate, string expected)
        {
            string text = Transcript(rate, 400);
            // Many seeds talk at all, so the script reaches the rules.
            Assert.True(text.Split('\n').Count(line => line.Contains('/')) > 50);
            Assert.Equal(expected, Hash(text));
        }
    }
}
