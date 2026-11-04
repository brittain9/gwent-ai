using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // The Practice opponent's look (Profiles, issue #29): name, avatar,
    // border, title, level and rank drawn from the game's seed, styled by the
    // emote persona. The ids are synthetic: the real catalogue is read from
    // the client at runtime.
    public class ProfilesTests
    {
        private const ulong DefaultBorder = 399;
        private const ulong DefaultTitle = 299;
        private const int Seeds = 10000;

        private static readonly ulong[] Avatars = Enumerable.Range(400, 30).Select(id => (ulong)id).ToArray();
        private static readonly ulong[] Borders = Enumerable.Range(300, 40).Select(id => (ulong)id).Concat(new[] { DefaultBorder }).ToArray();
        private static readonly ulong[] Titles = Enumerable.Range(200, 40).Select(id => (ulong)id).Concat(new[] { DefaultTitle }).ToArray();
        private static readonly ulong[] Showy = { 300, 301, 302, 303, 304, 305, 306, 307 };

        private static Profiles.Catalog Catalog()
        {
            return new Profiles.Catalog(Avatars, Borders, Titles, Showy, DefaultBorder, DefaultTitle);
        }

        private static Profiles.Look Draw(int seed, Emotes.Persona persona, Profiles.Catalog catalog = null)
        {
            return Profiles.Draw(seed, catalog ?? Catalog(), persona, 30, 5, 10);
        }

        private static IEnumerable<Profiles.Look> Many(Emotes.Persona persona)
        {
            Profiles.Catalog catalog = Catalog();
            return Enumerable.Range(0, Seeds).Select(seed => Draw(seed, persona, catalog));
        }

        private static Emotes.Persona[] Personas => (Emotes.Persona[])Enum.GetValues(typeof(Emotes.Persona));

        [Fact]
        public void TheSameSeedAndCatalogueGiveTheSameLook()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                for (int seed = 0; seed < 200; seed++)
                {
                    Assert.Equal(Draw(seed, persona).Record(), Draw(seed, persona).Record());
                }
            }
        }

        [Fact]
        public void CatalogueOrderDoesNotMatter()
        {
            Random shuffle = new Random(7);
            Profiles.Catalog shuffled = new Profiles.Catalog(
                Avatars.OrderBy(_ => shuffle.Next()).ToArray(),
                Borders.OrderBy(_ => shuffle.Next()).ToArray(),
                Titles.OrderBy(_ => shuffle.Next()).ToArray(),
                Showy.OrderBy(_ => shuffle.Next()).ToArray(),
                DefaultBorder, DefaultTitle);
            for (int seed = 0; seed < 500; seed++)
            {
                Assert.Equal(Draw(seed, Emotes.Persona.Sporting).Record(), Draw(seed, Emotes.Persona.Sporting, shuffled).Record());
            }
        }

        [Fact]
        public void SeedsGiveDifferentLooks()
        {
            int distinct = Enumerable.Range(0, 100).Select(seed => Draw(seed, Emotes.Persona.Silent).AvatarId).Distinct().Count();
            Assert.True(distinct > 20, $"{distinct} avatars over 100 seeds");
        }

        // The look must never share a random stream with the emotes (or the
        // game, or the search): its own salt.
        [Fact]
        public void TheStreamHasItsOwnSalt()
        {
            Assert.NotEqual(0x656D6F7465735F31UL, Profiles.Salt);
        }

        // At every emote rate: chatty draws only the personas that talk.
        [Fact]
        public void ThePersonaForASeedIsTheEmotesPersona()
        {
            foreach (double rate in new[] { Emotes.QuietRate, 1, Emotes.ChattyRate })
            {
                for (int seed = 0; seed < 2000; seed++)
                {
                    Assert.Equal(new Emotes(seed, null, rate).Kind, Emotes.PersonaFor(seed, rate));
                }
            }
        }

        [Fact]
        public void EveryIdComesFromTheCatalogue()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                foreach (Profiles.Look look in Many(persona).Take(2000))
                {
                    Assert.Contains(look.AvatarId, Avatars);
                    Assert.Contains(look.BorderId, Borders);
                    Assert.Contains(look.TitleId, Titles);
                }
            }
        }

        [Fact]
        public void NamesAreSafeHandles()
        {
            Regex handle = new Regex("^[A-Za-z0-9_-]{4,16}$");
            string[] forbidden = { "gog", "cdpr", "projekt", "gwent", "official", "admin", "mod", "staff", "support" };
            foreach (Emotes.Persona persona in Personas)
            {
                foreach (Profiles.Look look in Many(persona))
                {
                    Assert.Matches(handle, look.Name);
                    string lower = look.Name.ToLowerInvariant();
                    Assert.DoesNotContain(forbidden, token => lower.Contains(token));
                }
            }
        }

        [Fact]
        public void NamesRarelyRepeat()
        {
            Profiles.Catalog catalog = Catalog();
            int distinct = Enumerable.Range(0, Seeds)
                .Select(seed => Profiles.Draw(seed, catalog, Emotes.PersonaFor(seed, 1), 30, 5, 10).Name)
                .Distinct().Count();
            Assert.True(distinct >= 0.95 * Seeds, $"{distinct} distinct names over {Seeds} seeds");
        }

        [Fact]
        public void TheDefaultBorderAndTitleAppearAtTheirShares()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                List<Profiles.Look> looks = Many(persona).ToList();
                double borders = looks.Count(look => look.BorderId == DefaultBorder) / (double)Seeds;
                double titles = looks.Count(look => look.TitleId == DefaultTitle) / (double)Seeds;
                Assert.InRange(borders, Profiles.DefaultBorderShare(persona) - 0.02, Profiles.DefaultBorderShare(persona) + 0.02);
                Assert.InRange(titles, Profiles.DefaultTitleShare(persona) - 0.02, Profiles.DefaultTitleShare(persona) + 0.02);
            }
        }

        // Among the borders that are not the default, the showy ones at the
        // persona's share.
        [Fact]
        public void ShowyBordersAppearAtThePersonasShare()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                List<Profiles.Look> dressed = Many(persona).Where(look => look.BorderId != DefaultBorder).ToList();
                double showy = dressed.Count(look => Showy.Contains(look.BorderId)) / (double)dressed.Count;
                Assert.InRange(showy, Profiles.ShowyShare(persona) - 0.03, Profiles.ShowyShare(persona) + 0.03);
            }
            Assert.True(Profiles.ShowyShare(Emotes.Persona.Showman) > Profiles.ShowyShare(Emotes.Persona.QuietPro));
            Assert.True(Profiles.DefaultBorderShare(Emotes.Persona.Silent) > Profiles.DefaultBorderShare(Emotes.Persona.Toxic));
        }

        // Without a showy flag (the client could not tell), every border that
        // is not the default is drawn.
        [Fact]
        public void WithoutShowyBordersEveryBorderIsDrawn()
        {
            Profiles.Catalog plain = new Profiles.Catalog(Avatars, Borders, Titles, new ulong[0], DefaultBorder, DefaultTitle);
            HashSet<ulong> seen = new HashSet<ulong>(Enumerable.Range(0, Seeds).Select(seed => Draw(seed, Emotes.Persona.Showman, plain).BorderId));
            Assert.Equal(Borders.Length, seen.Count);
        }

        // Showy decorations (xX...Xx) belong to the showman and the toxic;
        // the silent use short handles.
        [Fact]
        public void PersonasStyleTheirNames()
        {
            foreach (Emotes.Persona persona in Personas)
            {
                int decorated = Many(persona).Count(look => look.Name.StartsWith("xX"));
                if (persona == Emotes.Persona.Showman || persona == Emotes.Persona.Toxic)
                {
                    Assert.True(decorated > Seeds / 10, $"{persona}: {decorated} decorated names");
                }
                else
                {
                    Assert.Equal(0, decorated);
                }
            }
            double silent = Many(Emotes.Persona.Silent).Average(look => look.Name.Length);
            double quiet = Many(Emotes.Persona.QuietPro).Average(look => look.Name.Length);
            Assert.True(silent + 2 < quiet, $"silent {silent:F1}, quiet pro {quiet:F1} characters on average");
        }

        [Fact]
        public void LevelStaysInTheClientsRange()
        {
            Profiles.Catalog catalog = Catalog();
            foreach (int human in new[] { -3, 0, 1, 50, 100, 500 })
            {
                for (int seed = 0; seed < 2000; seed++)
                {
                    Assert.InRange(Profiles.Draw(seed, catalog, Emotes.Persona.Sporting, human, 5, 10).Level, 1, 100);
                }
            }
        }

        // A human at either end of the range does not make the AI's level
        // pile up there.
        [Fact]
        public void LevelDoesNotPileUpAtTheEnds()
        {
            Profiles.Catalog catalog = Catalog();
            foreach (int human in new[] { 1, 100 })
            {
                int same = Enumerable.Range(0, Seeds).Count(seed => Profiles.Draw(seed, catalog, Emotes.Persona.Sporting, human, 5, 10).Level == human);
                Assert.True(same < Seeds / 10, $"human level {human}: {same} of {Seeds} AIs at the same level");
            }
        }

        [Fact]
        public void RankIsNearTheHumansAndInRange()
        {
            Profiles.Catalog catalog = Catalog();
            for (int seed = 0; seed < 2000; seed++)
            {
                Assert.InRange(Profiles.Draw(seed, catalog, Emotes.Persona.Sporting, 30, 5, 10).Rank, 4, 6);
                Assert.InRange(Profiles.Draw(seed, catalog, Emotes.Persona.Sporting, 30, 0, 10).Rank, 0, 1);
                Assert.InRange(Profiles.Draw(seed, catalog, Emotes.Persona.Sporting, 30, 10, 10).Rank, 9, 10);
                Assert.InRange(Profiles.Draw(seed, catalog, Emotes.Persona.Sporting, 30, 50, 10).Rank, 0, 10);
            }
            HashSet<int> ranks = new HashSet<int>(Enumerable.Range(0, 2000).Select(seed => Profiles.Draw(seed, catalog, Emotes.Persona.Sporting, 30, 5, 10).Rank));
            Assert.Equal(new HashSet<int> { 4, 5, 6 }, ranks);
        }

        // Without a season the human has rank -1 and shows no rank icon; so
        // does the AI.
        [Fact]
        public void WithoutARankTheAiHasNone()
        {
            Profiles.Catalog catalog = Catalog();
            for (int seed = 0; seed < 500; seed++)
            {
                Assert.Equal(-1, Profiles.Draw(seed, catalog, Emotes.Persona.Toxic, 30, -1, 10).Rank);
                Assert.Equal(-1, Profiles.Draw(seed, catalog, Emotes.Persona.Toxic, 30, 5, -1).Rank);
            }
        }

        [Fact]
        public void TheRecordHoldsTheWholeLook()
        {
            Profiles.Look look = Draw(42, Emotes.Persona.Showman);
            Dictionary<string, object> record = look.Record();
            Assert.Equal(look.Name, record["name"]);
            Assert.Equal(look.AvatarId, record["avatar"]);
            Assert.Equal(look.BorderId, record["border"]);
            Assert.Equal(look.TitleId, record["title"]);
            Assert.Equal(look.Level, record["level"]);
            Assert.Equal(look.Rank, record["rank"]);
        }
    }
}
