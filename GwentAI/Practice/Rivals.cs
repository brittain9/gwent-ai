using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;

namespace GwentAI.Practice
{
    // Recurring Practice opponents (the client integration): a roster of
    // rivals, each with an identity (a handle, a fixed look, a level), a deck
    // taste (a faction and the archetypes it likes) and a personality id. The
    // mod picks one per game before it deals the AI's deck, so the deck comes
    // from the rival's taste; RivalLedger keeps the local ladder against them.
    //
    // A rival owns its identity, its taste and its ladder; it only holds its
    // personality. The personality system (GWENT_AI_PERSONALITY's profiles:
    // polite, quiet, cocky, friendly) owns the emotes, replies, reactions and
    // pacing, so a rival never sets a persona or a pause itself.
    // Every rival plays the same search at Practice's clock: a rival changes
    // who the opponent looks like and which deck family it plays, never how
    // well it plays.
    //
    // This class decides only: it reads plain names and numbers, never the
    // client, so its rules are tested without it (GwentAI.Tests/RivalsTests).
    // The choice comes from a SplitMix64 stream of its own, salted off the
    // game's seed: never the deal's, the game's or the search's streams.
    // The handles are provisional (named by hand before a release).
    public static class Rivals
    {
        // GWENT_AI_RIVALS=1 turns rivals on; any other value, or none, leaves
        // Practice as it was. GWENT_AI_RIVALS_LEDGER names the ladder's file
        // as the client opens it (a settings file --rivals writes both).
        public const string Variable = "GWENT_AI_RIVALS";
        public const string LedgerVariable = "GWENT_AI_RIVALS_LEDGER";

        public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

        public const ulong Salt = 0x726976616C735F31UL;

        // The personality system's profile names (Personality.Names, the
        // GWENT_AI_PERSONALITY values); each rival holds one, the same in every game.
        public static string[] Personalities => Personality.Names;

        // A rival the human has not met yet weighs this much more in the
        // choice, so the roster unfolds in the first games.
        public const double NewRivalWeight = 3;

        // The rating each tier stands for on the human's scale. Every rival
        // plays today's Practice AI at Practice's clock ("practice"), whose
        // rating anchors the scale: a player who wins half the games against
        // it settles at 1600. It is a chosen anchor, not a measured Elo.
        // Tiers with other search settings add their rows here.
        public static readonly Dictionary<string, int> TierRatings = new Dictionary<string, int>
        {
            ["practice"] = 1600,
        };

        public sealed class Rival
        {
            public string Id;
            // The handle the client shows (4 to 16 of [A-Za-z0-9_-]).
            public string Name;
            // Who the rival is, in one line (the trophy page, the client integration).
            public string Who;
            // EFactionId's name, as the deck files spell it.
            public string Faction;
            // Words in the names of the decks it likes; it plays any deck of
            // its faction when none of these is open.
            public string[] Archetypes;
            // Its personality id (Personalities): who speaks for it in emotes
            // and pacing, and the style its look is drawn in (LookStyle).
            public string Personality;
            public int Level;
            public string Tier = "practice";

            public int Rating => TierRatings[Tier];

            public bool Plays(string faction)
            {
                return string.Equals(faction, Faction, StringComparison.Ordinal);
            }

            // A deck of its faction whose name holds one of its archetypes.
            public bool Prefers(string faction, string deckName)
            {
                return Plays(faction) && deckName != null && Archetypes.Any(word => deckName.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            // The seed of its look: the same avatar, border and title in every
            // game (Look), from its id alone.
            public int LookSeed => Fnv1a(Id);
        }

        // Ten rivals, two a faction; each taste matches at least one deck of
        // the tier 1-2 set (RivalsTests reads data/decks/roster).
        public static readonly Rival[] Roster =
        {
            new Rival
            {
                Id = "oxenfurt-bard", Name = "OxenfurtBard", Faction = "NorthernRealms",
                Who = "A lute-playing showman from the academy town; loves an audience, a Temerian army and a good laugh",
                Archetypes = new[] { "Temerian", "Knights", "Foltest 40" }, Personality = "friendly", Level = 41,
            },
            new Rival
            {
                Id = "novigrad-fixer", Name = "NovigradFixer", Faction = "NorthernRealms",
                Who = "A dockside fixer who trusts armour, siege engines and nobody, and tells you so",
                Archetypes = new[] { "Armor", "Machines", "Henselt", "Cursed", "Baron" }, Personality = "cocky", Level = 58,
            },
            new Rival
            {
                Id = "mahakam-mason", Name = "MahakamMason", Faction = "Scoiatael",
                Who = "A cheerful dwarf stonemason who plays for the beer and laughs at his own misplays",
                Archetypes = new[] { "Dwarf", "Brouver", "Gwent Open" }, Personality = "friendly", Level = 63,
            },
            new Rival
            {
                Id = "brokilon-archer", Name = "BrokilonArcher", Faction = "Scoiatael",
                Who = "A forest sentry who says little and never wastes a card",
                Archetypes = new[] { "Elf", "Eithn", "Spell", "Ambush" }, Personality = "quiet", Level = 77,
            },
            new Rival
            {
                Id = "kaer-morhen-old", Name = "KaerMorhenOld", Faction = "Monsters",
                Who = "An old monster slayer who knows every monster deck and says nothing",
                Archetypes = new[] { "Deathwish", "Moonlight", "Relict" }, Personality = "quiet", Level = 97,
            },
            new Rival
            {
                Id = "velen-ferryman", Name = "VelenFerryman", Faction = "Monsters",
                Who = "A ferryman of the Velen marshes, courteous to a fault, who knows what lives in the water",
                Archetypes = new[] { "Consume", "Nekker", "Eat", "Frost" }, Personality = "polite", Level = 99,
            },
            new Rival
            {
                Id = "ard-skellig-jarl", Name = "ArdSkelligJarl", Faction = "Skellige",
                Who = "A loud island jarl who boasts before every round and plays fast",
                Archetypes = new[] { "Axemen", "Boats", "Bear" }, Personality = "cocky", Level = 22,
            },
            new Rival
            {
                Id = "undvik-shieldmaid", Name = "UndvikShieldmaid", Faction = "Skellige",
                Who = "A shieldmaiden who plays hard and shakes your hand after",
                Archetypes = new[] { "Greatswords", "Veterans", "Control", "Shields" }, Personality = "polite", Level = 34,
            },
            new Rival
            {
                Id = "beauclair-host", Name = "BeauclairHost", Faction = "Nilfgaard",
                Who = "The gracious host of a Beauclair gwent tournament; alchemy and buffs, served politely",
                Archetypes = new[] { "Alchemy", "Handbuff", "Letho" }, Personality = "polite", Level = 50,
            },
            new Rival
            {
                Id = "mettina-lancer", Name = "MettinaLancer", Faction = "Nilfgaard",
                Who = "An imperial cavalry officer who plays the tournament lists fast and talks down to you",
                Archetypes = new[] { "Soldiers", "Tempo", "Gwent Open" }, Personality = "cocky", Level = 45,
            },
        };

        public static Rival Find(string id)
        {
            return Roster.FirstOrDefault(rival => rival.Id == id);
        }

        // The game's rival among those that can deal a deck now (open), or
        // null when none can. last: the previous game's rival, which plays
        // again only when no other can; met: the rivals already played, the
        // rest weigh NewRivalWeight. One draw of the rival stream.
        public static Rival Choose(int seed, IList<Rival> open, string last, ICollection<string> met)
        {
            List<Rival> pool = open.Where(rival => rival.Id != last).ToList();
            if (pool.Count == 0)
            {
                pool = open.ToList();
            }
            if (pool.Count == 0)
            {
                return null;
            }
            double[] weights = pool.Select(rival => met.Contains(rival.Id) ? 1 : NewRivalWeight).ToArray();
            double draw = Stream(seed).NextDouble() * weights.Sum();
            for (int i = 0; i < pool.Count - 1; i++)
            {
                draw -= weights[i];
                if (draw < 0)
                {
                    return pool[i];
                }
            }
            return pool[pool.Count - 1];
        }

        // The style a rival's look is drawn in: its personality's look style
        // (Personality.StyleFor), so its look and its manners agree.
        public static Emotes.Persona LookStyle(Rival rival)
        {
            return Personality.StyleFor(rival.Personality, rival.LookSeed, Emotes.Rate);
        }

        // Every rival's look, drawn together in roster order: the avatar,
        // border, title and rank its own seed draws in its look style (the
        // same in every game against the same catalogue; the rank near the
        // human's), with its handle and level. A rival whose seed draws an
        // avatar an earlier rival wears takes the next free one in the
        // catalogue's order, so no two rivals share an avatar while the
        // catalogue has one for each. Its own seed, not its personality's
        // set ids (Personality.Dress), picks the avatar, border and title:
        // they are the rival's identity, and two rivals with one personality
        // must not look alike.
        public static Dictionary<string, Profiles.Look> Looks(Profiles.Catalog catalog, int humanLevel, int humanRank, int maxRank)
        {
            Dictionary<string, Profiles.Look> looks = new Dictionary<string, Profiles.Look>();
            HashSet<ulong> worn = new HashSet<ulong>();
            foreach (Rival rival in Roster)
            {
                Profiles.Look look = Profiles.Draw(rival.LookSeed, catalog, LookStyle(rival), humanLevel, humanRank, maxRank);
                look.AvatarId = Free(catalog.Avatars, look.AvatarId, worn);
                worn.Add(look.AvatarId);
                look.Name = rival.Name;
                look.Level = rival.Level;
                looks[rival.Id] = look;
            }
            return looks;
        }

        // One rival's look (Looks).
        public static Profiles.Look Look(Rival rival, Profiles.Catalog catalog, int humanLevel, int humanRank, int maxRank)
        {
            return Looks(catalog, humanLevel, humanRank, maxRank)[rival.Id];
        }

        // The drawn avatar, else the next one in the catalogue no rival wears
        // yet; the drawn one when every avatar is worn.
        private static ulong Free(ulong[] avatars, ulong drawn, HashSet<ulong> worn)
        {
            int start = Array.IndexOf(avatars, drawn);
            for (int step = 0; start >= 0 && step < avatars.Length; step++)
            {
                ulong avatar = avatars[(start + step) % avatars.Length];
                if (!worn.Contains(avatar))
                {
                    return avatar;
                }
            }
            return drawn;
        }

        private static SplitMix64 Stream(int seed)
        {
            return new SplitMix64(((ulong)(uint)seed << 32) ^ Salt);
        }

        // FNV-1a over the id's characters: a seed that is the same on every
        // runtime (string.GetHashCode is not).
        private static int Fnv1a(string text)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in text)
                {
                    hash = (hash ^ c) * 16777619;
                }
                return (int)hash;
            }
        }
    }
}
