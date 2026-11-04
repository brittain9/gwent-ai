using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;

namespace GwentAI.Practice
{
    // The Practice opponent's look, like a person's (issue #29): a name,
    // avatar, border, title, level and rank, drawn per game from its seed and
    // styled by the emote persona (a showman wears a showy border and an
    // xX...Xx name, a quiet player a plain one). The names are handles made
    // from our own word lists, never anyone's real name.
    //
    // This class decides only: it reads plain ids (Catalog), which the
    // client glue (PracticeProfiles) reads from the client at runtime, so its
    // rules are tested without the client (GwentAI.Tests/ProfilesTests). The
    // draws come from a SplitMix64 stream of their own, salted off the game's
    // seed: never the game's, the search's or the emotes' streams. The look
    // is presentation only, so the AI's decisions are the same with it on
    // and off.
    public static class Profiles
    {
        // GWENT_AI_PROFILES=1 turns the look on; any other value, or none,
        // leaves the stock Practice opponent.
        public const string Variable = "GWENT_AI_PROFILES";

        public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

        public const ulong Salt = 0x70726F66696C6531UL;

        public const int MinLevel = 1;
        public const int MaxLevel = 100;
        // A level this near the human's with this chance; otherwise a draw
        // over the whole range that favours low levels, as most players are.
        public const double NearLevelChance = 0.5;
        public const int NearLevel = 15;

        // The ids the client offers, sorted so their order there does not
        // change the draw. Showy borders are a subset of Borders; the
        // defaults are the plain border and title a player starts with.
        public sealed class Catalog
        {
            public readonly ulong[] Avatars;
            public readonly ulong[] DefaultBorders;
            public readonly ulong[] ShowyBorders;
            public readonly ulong[] PlainBorders;
            public readonly ulong[] DefaultTitles;
            public readonly ulong[] OtherTitles;

            public Catalog(IEnumerable<ulong> avatars, IEnumerable<ulong> borders, IEnumerable<ulong> titles, IEnumerable<ulong> showy,
                           ulong defaultBorder, ulong defaultTitle)
            {
                HashSet<ulong> flashy = new HashSet<ulong>(showy);
                ulong[] allBorders = Sorted(borders);
                ulong[] allTitles = Sorted(titles);
                Avatars = Sorted(avatars);
                DefaultBorders = allBorders.Where(id => id == defaultBorder).ToArray();
                ShowyBorders = allBorders.Where(id => id != defaultBorder && flashy.Contains(id)).ToArray();
                PlainBorders = allBorders.Where(id => id != defaultBorder && !flashy.Contains(id)).ToArray();
                DefaultTitles = allTitles.Where(id => id == defaultTitle).ToArray();
                OtherTitles = allTitles.Where(id => id != defaultTitle).ToArray();
            }

            private static ulong[] Sorted(IEnumerable<ulong> ids)
            {
                return ids.Distinct().OrderBy(id => id).ToArray();
            }
        }

        // One game's look. Rank -1 shows no rank.
        public sealed class Look
        {
            public string Name;
            public ulong AvatarId;
            public ulong BorderId;
            public ulong TitleId;
            public int Level;
            public int Rank;

            // The game record's "opponent" entry.
            public Dictionary<string, object> Record()
            {
                return new Dictionary<string, object>
                {
                    ["name"] = Name,
                    ["avatar"] = AvatarId,
                    ["border"] = BorderId,
                    ["title"] = TitleId,
                    ["level"] = Level,
                    ["rank"] = Rank,
                };
            }
        }

        private enum Pattern
        {
            // QuietOtter, QuietOtter7
            Camel,
            // otter1987, BraveFalcon42
            Digits,
            // quiet_otter
            Snake,
            // Qu13tOtt3r
            Leet,
            // Wren, moss42
            Short,
            // SoggyNoodle, NotAPotato
            Jokey,
            // GrimViper, viper_666
            Edgy,
            // xXGrimViperXx
            Decorated,
        }

        private sealed class Style
        {
            // By Pattern.
            public double[] Patterns;
            // The default border, and the showy share of the other borders.
            public double DefaultBorder;
            public double Showy;
            public double DefaultTitle;
        }

        // By Emotes.Persona, chosen by hand.
        private static readonly Style[] Styles =
        {
            //                                 Camel Digits Snake Leet Short Jokey Edgy Decorated
            new Style { Patterns = new[] { 0.10, 0.15, 0.05, 0.00, 0.70, 0.00, 0.00, 0.00 }, DefaultBorder = 0.50, Showy = 0.10, DefaultTitle = 0.60 }, // silent
            new Style { Patterns = new[] { 0.45, 0.20, 0.25, 0.00, 0.10, 0.00, 0.00, 0.00 }, DefaultBorder = 0.40, Showy = 0.10, DefaultTitle = 0.50 }, // quiet pro
            new Style { Patterns = new[] { 0.40, 0.25, 0.20, 0.00, 0.05, 0.10, 0.00, 0.00 }, DefaultBorder = 0.30, Showy = 0.20, DefaultTitle = 0.35 }, // sporting
            new Style { Patterns = new[] { 0.25, 0.20, 0.20, 0.15, 0.05, 0.15, 0.00, 0.00 }, DefaultBorder = 0.30, Showy = 0.20, DefaultTitle = 0.35 }, // sarcastic
            new Style { Patterns = new[] { 0.15, 0.10, 0.10, 0.00, 0.00, 0.65, 0.00, 0.00 }, DefaultBorder = 0.35, Showy = 0.15, DefaultTitle = 0.35 }, // self-deprecating
            new Style { Patterns = new[] { 0.25, 0.35, 0.10, 0.15, 0.05, 0.00, 0.10, 0.00 }, DefaultBorder = 0.30, Showy = 0.20, DefaultTitle = 0.40 }, // tilter
            new Style { Patterns = new[] { 0.25, 0.10, 0.00, 0.15, 0.00, 0.00, 0.10, 0.40 }, DefaultBorder = 0.05, Showy = 0.80, DefaultTitle = 0.10 }, // showman
            new Style { Patterns = new[] { 0.30, 0.20, 0.10, 0.20, 0.00, 0.00, 0.20, 0.00 }, DefaultBorder = 0.20, Showy = 0.40, DefaultTitle = 0.30 }, // bluffer
            new Style { Patterns = new[] { 0.10, 0.15, 0.00, 0.20, 0.00, 0.00, 0.30, 0.25 }, DefaultBorder = 0.10, Showy = 0.70, DefaultTitle = 0.20 }, // toxic
        };

        public static double DefaultBorderShare(Emotes.Persona persona) => Styles[(int)persona].DefaultBorder;

        public static double ShowyShare(Emotes.Persona persona) => Styles[(int)persona].Showy;

        public static double DefaultTitleShare(Emotes.Persona persona) => Styles[(int)persona].DefaultTitle;

        // The look for a game. humanLevel and humanRank are the human's own;
        // maxRank is the highest rank the client shows (-1: none this season).
        public static Look Draw(int seed, Catalog catalog, Emotes.Persona persona, int humanLevel, int humanRank, int maxRank)
        {
            SplitMix64 random = new SplitMix64(((ulong)(uint)seed << 32) ^ Salt);
            Style style = Styles[(int)persona];
            Look look = new Look { AvatarId = Pick(random, catalog.Avatars) };
            ulong[] dressed = Choose(random, style.Showy, catalog.ShowyBorders, catalog.PlainBorders);
            look.BorderId = Pick(random, Choose(random, style.DefaultBorder, catalog.DefaultBorders, dressed));
            look.TitleId = Pick(random, Choose(random, style.DefaultTitle, catalog.DefaultTitles, catalog.OtherTitles));
            look.Level = Level(random, humanLevel);
            int step = random.Next(3) - 1;
            look.Rank = humanRank < 0 || maxRank < 0 ? -1 : Math.Max(0, Math.Min(maxRank, humanRank + step));
            look.Name = Name(random, style);
            return look;
        }

        // `chosen` with the given chance, else `rest`; either one when the
        // other is empty.
        private static ulong[] Choose(SplitMix64 random, double chance, ulong[] chosen, ulong[] rest)
        {
            return Chance(random, chance) && chosen.Length > 0 || rest.Length == 0 ? chosen : rest;
        }

        // 0 from an empty list.
        private static ulong Pick(SplitMix64 random, ulong[] ids)
        {
            int index = random.Next(int.MaxValue);
            return ids.Length == 0 ? 0 : ids[index % ids.Length];
        }

        // Near the human's level: an offset inside the range, so a human at
        // either end does not pile the AI's level up there.
        private static int Level(SplitMix64 random, int humanLevel)
        {
            int human = Math.Max(MinLevel, Math.Min(MaxLevel, humanLevel));
            int lowest = Math.Max(-NearLevel, MinLevel - human);
            int highest = Math.Min(NearLevel, MaxLevel - human);
            bool near = random.NextDouble() < NearLevelChance;
            int offset = lowest + random.Next(highest - lowest + 1);
            double low = random.NextDouble();
            return near ? human + offset : Math.Min(MaxLevel, MinLevel + (int)(low * low * (MaxLevel - MinLevel + 1)));
        }

        // ---- Names ----

        private const int MinName = 4;
        private const int MaxName = 16;
        // Never in a name: nothing that reads as staff, the publisher or the game.
        private static readonly string[] Forbidden = { "gog", "cdpr", "projekt", "gwent", "official", "admin", "mod", "staff", "support" };

        private static readonly string[] Adjectives =
        {
            "Quiet", "Brave", "Calm", "Swift", "Bright", "Gentle", "Lucky", "Clever", "Golden", "Silver",
            "Rusty", "Misty", "Sunny", "Stormy", "Frosty", "Wild", "Bold", "Steady", "Humble", "Noble",
            "Sleepy", "Hidden", "Little", "Grand", "Happy", "Mellow", "Rapid", "Silent", "Cosmic", "Lunar",
            "Solar", "Arctic", "Velvet", "Crimson", "Amber", "Azure", "Cobalt", "Scarlet", "Emerald", "Ivory",
            "Copper", "Dusty", "Lazy", "Merry", "Proud", "Shy", "Sly", "Witty", "Zesty", "Plain",
            "Royal", "Patient", "Polite", "Curious", "Fuzzy", "Spicy", "Salty", "Sweet", "Tiny", "Mighty",
            "Green", "Blue", "Red", "Grey", "Black", "White", "Purple", "Orange", "Teal", "Olive",
        };

        private static readonly string[] Nouns =
        {
            "Otter", "Badger", "Heron", "Falcon", "Fox", "Lynx", "Panda", "Koala", "Moose", "Bison",
            "Walrus", "Puffin", "Penguin", "Gecko", "Iguana", "Turtle", "Beaver", "Rabbit", "Hare", "Owl",
            "Hawk", "Sparrow", "Finch", "Robin", "Wren", "Crane", "Tiger", "Lion", "Jaguar", "Cougar",
            "Yak", "Llama", "Camel", "Hedgehog", "Squirrel", "Raccoon", "Ferret", "Seal", "Dolphin", "Whale",
            "Octopus", "Squid", "Crab", "Lobster", "Salmon", "Trout", "Lantern", "Anchor", "Compass", "Kettle",
            "Teapot", "Candle", "Pebble", "Boulder", "Comet", "Rocket", "Pencil", "Marble", "Button", "Feather",
            "Acorn", "Pine", "Maple", "Cedar", "Willow", "Thistle", "Clover", "River", "Harbor", "Meadow",
            "Canyon", "Glacier", "Ember", "Thunder", "Breeze", "Pixel", "Gadget", "Biscuit", "Waffle", "Pretzel",
            "Cactus", "Banjo", "Cello", "Tuba", "Piano", "Moss", "Fern", "Reed", "Kite", "Cove",
            "Dune", "Ash", "Elk", "Newt", "Toad", "Lark", "Swan", "Bear", "Deer", "Mink",
        };

        private static readonly string[] JokeyAdjectives =
        {
            "Clumsy", "Soggy", "Wobbly", "Awkward", "Confused", "Average", "Mediocre", "Hopeless", "Tired", "Silly",
            "Grumpy", "Dizzy", "Lost", "Unlucky", "Decent", "Okayish", "Sneezy", "Lukewarm", "Chunky", "Bumbling",
            "Fumbling", "Snoozy", "NotA", "Barely", "Mostly", "Probably", "Retired", "Casual", "Forgetful", "Sleepy",
        };

        private static readonly string[] JokeyNouns =
        {
            "Potato", "Noodle", "Toaster", "Pancake", "Sock", "Spoon", "Muffin", "Pickle", "Turnip", "Dumpling",
            "Goose", "Pigeon", "Sloth", "Walrus", "Penguin", "Waffle", "Teapot", "Biscuit", "Nugget", "Donut",
            "Llama", "Duckling", "Burrito", "Bagel", "Crouton", "Pudding", "Sandwich", "Hamster", "Platypus", "Croissant",
        };

        private static readonly string[] EdgyAdjectives =
        {
            "Savage", "Grim", "Feral", "Ruthless", "Vicious", "Brutal", "Wicked", "Dark", "Toxic", "Rabid",
            "Deadly", "Frozen", "Iron", "Steel", "Hollow", "Cursed", "Rogue", "Lethal", "Sinister", "Cold",
        };

        private static readonly string[] EdgyNouns =
        {
            "Reaper", "Viper", "Wolf", "Raven", "Fang", "Claw", "Blade", "Storm", "Phantom", "Havoc",
            "Chaos", "Fury", "Venom", "Talon", "Spike", "Shade", "Rage", "Doom", "Skull", "Slayer",
        };

        // The short words, for short handles.
        private static readonly string[] ShortWords = Nouns.Concat(Adjectives).Where(word => word.Length <= 5).ToArray();

        private static string Name(SplitMix64 random, Style style)
        {
            for (;;)
            {
                string name = Compose(random, (Pattern)Weighted(random, style.Patterns));
                if (Valid(name))
                {
                    return name;
                }
            }
        }

        private static bool Valid(string name)
        {
            if (name.Length < MinName || name.Length > MaxName)
            {
                return false;
            }
            string lower = name.ToLowerInvariant();
            return !Forbidden.Any(token => lower.Contains(token));
        }

        private static string Compose(SplitMix64 random, Pattern pattern)
        {
            switch (pattern)
            {
                case Pattern.Camel:
                    return Word(random, Adjectives) + Word(random, Nouns) + (Chance(random, 0.5) ? Digits(random, 1, 2) : "");
                case Pattern.Digits:
                    string core = Chance(random, 0.5) ? Word(random, Nouns) : Word(random, Adjectives) + Word(random, Nouns);
                    return (Chance(random, 0.5) ? core.ToLowerInvariant() : core) + Digits(random, 2, 4);
                case Pattern.Snake:
                    return (Word(random, Adjectives) + "_" + Word(random, Nouns)).ToLowerInvariant() + (Chance(random, 0.5) ? Digits(random, 1, 2) : "");
                case Pattern.Leet:
                    return Leet(random, Chance(random, 0.5) ? Word(random, Adjectives) + Word(random, Nouns) : Word(random, EdgyAdjectives) + Word(random, EdgyNouns));
                case Pattern.Short:
                    string word = Word(random, ShortWords);
                    string digits = Chance(random, 0.05) ? "" : Digits(random, 2, 3);
                    return (Chance(random, 0.5) ? word.ToLowerInvariant() : word) + digits;
                case Pattern.Jokey:
                    return Word(random, JokeyAdjectives) + Word(random, JokeyNouns) + (Chance(random, 0.5) ? Digits(random, 1, 2) : "");
                case Pattern.Edgy:
                    return Chance(random, 0.5)
                        ? Word(random, EdgyAdjectives) + Word(random, EdgyNouns) + (Chance(random, 0.5) ? Digits(random, 1, 2) : "")
                        : Word(random, EdgyNouns).ToLowerInvariant() + "_" + Digits(random, 2, 3);
                default:
                    string inner = (Chance(random, 0.5) ? Word(random, EdgyNouns) : Word(random, EdgyAdjectives) + Word(random, EdgyNouns))
                        + (Chance(random, 0.5) ? Digits(random, 2, 2) : "");
                    return Chance(random, 0.3) ? "xX_" + inner + "_Xx" : "xX" + inner + "Xx";
            }
        }

        // Light leetspeak: some vowels become digits.
        private static string Leet(SplitMix64 random, string word)
        {
            char[] letters = word.ToCharArray();
            for (int i = 0; i < letters.Length; i++)
            {
                char swap = char.ToLowerInvariant(letters[i]) switch { 'a' => '4', 'e' => '3', 'i' => '1', 'o' => '0', _ => letters[i] };
                if (swap != letters[i] && Chance(random, 0.6))
                {
                    letters[i] = swap;
                }
            }
            return new string(letters);
        }

        private static string Word(SplitMix64 random, string[] words)
        {
            return words[random.Next(words.Length)];
        }

        private static string Digits(SplitMix64 random, int min, int max)
        {
            int count = min + random.Next(max - min + 1);
            char[] digits = new char[count];
            for (int i = 0; i < count; i++)
            {
                digits[i] = (char)('0' + random.Next(10));
            }
            return new string(digits);
        }

        private static bool Chance(SplitMix64 random, double chance)
        {
            return random.NextDouble() < chance;
        }

        private static int Weighted(SplitMix64 random, double[] weights)
        {
            double draw = random.NextDouble() * weights.Sum();
            for (int i = 0; i < weights.Length - 1; i++)
            {
                draw -= weights[i];
                if (draw < 0)
                {
                    return i;
                }
            }
            return weights.Length - 1;
        }
    }
}
