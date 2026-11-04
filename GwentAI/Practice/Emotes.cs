using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;

namespace GwentAI.Practice
{
    // The Practice opponent's taunts, like a person's (issues #15 and #28). A
    // taunt's meaning comes from the moment it is sent, not from its words:
    // "Well played" after your great play is sporting, after your blunder it
    // is sarcastic. Each game draws a persona from its seed. A persona is a
    // table of (moment, line, chance, reading): which line it sends at which
    // moment, and how that line reads there. Its signature cells come first,
    // so one or two taunts tell you who you face. Some personas turn over a
    // game (the arc). Chances are small and a taunt can land one decision
    // late, so even a chatty opponent is not predictable.
    //
    // This class decides only: it reads plain numbers (Moment) and never the
    // client, so its rules are tested without it (GwentAI.Tests/EmotesTests).
    // PracticeAI reads the live game, asks Decide at each of the AI's play
    // decisions and Ended at the game's end, and shows what it returns. The
    // draws come from a SplitMix64 stream of their own, salted off the game's
    // seed: never the game's or the search's random streams, so the AI's
    // decisions are the same with emotes on and off.
    public sealed class Emotes
    {
        // GWENT_AI_EMOTES=1 turns emotes on; any other value, or none, leaves
        // Practice as it was.
        public const string Variable = "GWENT_AI_EMOTES";

        public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

        // GWENT_AI_EMOTE_RATE=quiet or chatty scales every persona's chances
        // and cap; anything else, or none, is the normal rate. Chatty also
        // means an opponent that talks: it draws only personas that taunt
        // during play, repeats lines and waits ChattyCooldown decisions
        // (the player 2026-10-18: chatty games drew the silent persona half the time).
        public const string RateVariable = "GWENT_AI_EMOTE_RATE";
        public const double QuietRate = 0.5;
        public const double ChattyRate = 2;

        public static double Rate => ParseRate(Environment.GetEnvironmentVariable(RateVariable));

        public static double ParseRate(string value)
        {
            string rate = value?.ToLowerInvariant();
            return rate == "quiet" ? QuietRate : rate == "chatty" ? ChattyRate : 1;
        }

        // At least this many of the AI's decisions without a taunt between two
        // taunts, so they never come in a row.
        public const int Cooldown = 3;
        public const int ChattyCooldown = 1;
        // A reactive taunt lands on time with this chance, else one decision
        // late: people react a little late. A late taunt dies if its round
        // ends or the persona's mood changes first.
        public const double OnTimeChance = 0.7;

        // The human's reply moved what the AI expects after its play (a win
        // chance in [0, 1]) this far since its previous play: a blunder (up)
        // or a great play (down). The AI cannot tell a great play from its own
        // misjudgement; the persona chooses the reading.
        public const double Swing = 0.15;
        // A round won or lost by at most this many points was close; won by
        // at least Blowout, it was a blowout.
        public const int Close = 5;
        public const int Blowout = 15;
        // The AI's value at or above FarAhead, or at or below FarBehind.
        public const double FarAhead = 0.85;
        public const double FarBehind = 0.15;
        // A play that is not a gold, at a value at or below this, is a weak
        // play: "Watch this" then is a bluff.
        public const double WeakValue = 0.35;
        // The human took this long on its turn: "Hurry up".
        public const double SlowSeconds = 30;

        // The tilter goes silent after this many taunts once it has turned.
        public const int TiltTaunts = 3;
        // The gloater talks this much more while winning (value at or above
        // Winning), and says nothing while losing (at or below Losing).
        public const double GloatBoost = 1.5;
        public const double Winning = 0.7;
        public const double Losing = 0.3;

        private const ulong Salt = 0x656D6F7465735F31UL;

        // In the order of the shares (Draw).
        public enum Persona
        {
            Silent,
            QuietPro,
            Sporting,
            Sarcastic,
            SelfDeprecating,
            Tilter,
            Showman,
            Bluffer,
            Toxic,
        }

        // What the AI can tell just happened.
        public enum Cue
        {
            RoundWon,
            RoundWonClose,
            RoundWonBlowout,
            RoundLost,
            RoundLostClose,
            // The human's reply raised the AI's value: a blunder, or a pass
            // that handed the AI the round.
            HumanBlunder,
            HelpfulPass,
            // The human's reply dropped it: a great play, or the AI's misjudgement.
            Outplayed,
            HumanSlow,
            // Before the AI's own play: a gold, or a weak play from behind.
            BigPlay,
            WeakPlay,
            Ahead,
            Behind,
            GameWon,
            GameLost,
        }

        // What the AI's seat sees at one of its play decisions, before its
        // play is applied.
        public sealed class Moment
        {
            // The round being played, from 1.
            public int Round;
            // Rounds finished so far, and the AI's score minus the human's in
            // the latest of them.
            public int RoundsFinished;
            public int LastRoundMargin;
            public bool HumanPassed;
            // The search's value of the position for the AI, in [0, 1], and of
            // the play it chose (what it expects after the play); null when
            // this decision was not searched.
            public double? Value;
            public double? Expected;
            // The AI plays a card (not a pass), and the card is a gold.
            public bool Playing;
            public bool GoldPlay;
            // How long the human took on the turn before this decision; null
            // when unknown.
            public double? HumanSeconds;
            // The human muted the opponent: say nothing and count nothing.
            public bool Muted;
        }

        // One taunt, as the game record keeps it.
        public sealed class Taunt
        {
            public int Decision;
            public int Round;
            public string Category;
            // The moment it answers, and how the persona means the line there.
            public string Trigger;
            public string Reading;
            // Sent one decision after its moment.
            public bool Late;
            // With a personality (Personality): what made it speak (decision,
            // reply or reaction), seconds from the game's start and from its
            // trigger, and seconds held past its due time (by a locked screen
            // or, with QuietWhileThinking, its own search); null without one.
            // Late keeps one meaning: a persona's taunt sent one decision late.
            public string Source;
            public double? Seconds;
            public double? Delay;
            public double? Held;
        }

        public enum Arc
        {
            Steady,
            // Friendly until it loses a round or falls far behind, then the
            // turned table, then silence.
            Tilts,
            // Talks more while winning, nothing while losing.
            Gloats,
        }

        // One cell of a table: at this moment, this line with this chance,
        // read this way.
        public sealed class Cell
        {
            public Cue Cue;
            public string Line;
            public double Chance;
            public string Reading;
        }

        // A persona's table, or a personality's (Personality.Profile.Decisions).
        public sealed class Character
        {
            public string Name;
            public double Share;
            public int Cap;
            // Sends a line again in a game; otherwise each line once, except
            // at the game's end.
            public bool Repeats;
            public Arc Arc;
            public Cell[] Cells = new Cell[0];
            public Cell[] Turned = new Cell[0];
        }

        public static Cell C(Cue cue, string line, double chance, string reading)
        {
            return new Cell { Cue = cue, Line = line, Chance = chance, Reading = reading };
        }

        // "Preempt" is "Watch this": Preempt1, 2 and 3 in turn.
        private static readonly Character[] Characters =
        {
            // Most people never taunt (issue #15).
            new Character { Name = "silent", Share = 0.35 },
            // The common quiet player: one gg at the end, nothing else.
            new Character
            {
                Name = "quiet-pro", Share = 0.15, Cap = 1,
                Cells = new[]
                {
                    C(Cue.GameLost, "WellPlayed", 0.6, "sincere"),
                    C(Cue.GameWon, "WellPlayed", 0.4, "sincere"),
                },
            },
            // The most common talker: the sincere column only.
            new Character
            {
                Name = "sporting", Share = 0.15, Cap = 3,
                Cells = new[]
                {
                    C(Cue.Outplayed, "WellPlayed", 0.35, "sincere"),
                    C(Cue.RoundLost, "WellPlayed", 0.35, "sincere"),
                    C(Cue.HelpfulPass, "Thanks", 0.35, "sincere"),
                    C(Cue.RoundWonClose, "Relief", 0.25, "sincere"),
                    C(Cue.RoundLostClose, "Curses", 0.2, "sincere"),
                    C(Cue.GameLost, "WellPlayed", 0.7, "sincere"),
                    C(Cue.GameWon, "WellPlayed", 0.6, "sincere"),
                },
            },
            // Dry and sparing, so less common than the sincere talker.
            new Character
            {
                Name = "sarcastic", Share = 0.08, Cap = 2,
                Cells = new[]
                {
                    C(Cue.HumanBlunder, "Thanks", 0.3, "sarcastic"),
                    C(Cue.HumanBlunder, "WellPlayed", 0.3, "sarcastic"),
                    C(Cue.HumanBlunder, "Interesting", 0.2, "sarcastic"),
                    C(Cue.HelpfulPass, "Thanks", 0.3, "sarcastic"),
                    C(Cue.RoundWonBlowout, "Relief", 0.25, "sarcastic"),
                    C(Cue.GameWon, "Thanks", 0.3, "sarcastic"),
                },
            },
            // A gracious type that laughs at its own errors.
            new Character
            {
                Name = "self-deprecating", Share = 0.07, Cap = 3,
                Cells = new[]
                {
                    C(Cue.Outplayed, "Mistake", 0.35, "self-mocking"),
                    C(Cue.Outplayed, "Ridicule", 0.2, "self-mocking"),
                    C(Cue.RoundLost, "WellPlayed", 0.3, "sincere"),
                    C(Cue.HelpfulPass, "Thanks", 0.3, "sincere"),
                    C(Cue.RoundWonClose, "Relief", 0.3, "sincere"),
                    C(Cue.GameLost, "WellPlayed", 0.6, "sincere"),
                    C(Cue.GameWon, "WellPlayed", 0.4, "sincere"),
                },
            },
            // Tilt is common in card games, but it shows only in games the AI falls behind.
            new Character
            {
                Name = "tilter", Share = 0.07, Cap = 4, Repeats = true, Arc = Arc.Tilts,
                Cells = new[]
                {
                    C(Cue.Outplayed, "WellPlayed", 0.3, "sincere"),
                    C(Cue.HelpfulPass, "Thanks", 0.3, "sincere"),
                    C(Cue.RoundWonClose, "Relief", 0.3, "sincere"),
                    C(Cue.GameLost, "WellPlayed", 0.5, "sincere"),
                },
                Turned = new[]
                {
                    C(Cue.RoundLost, "Curses", 0.5, "tilted"),
                    C(Cue.Outplayed, "Curses", 0.4, "tilted"),
                    C(Cue.Behind, "Curses", 0.25, "tilted"),
                },
            },
            // Chatty, a few in a hundred (issue #15's one in ten chatty is shared with the toxic).
            new Character
            {
                Name = "showman", Share = 0.05, Cap = 5, Repeats = true,
                Cells = new[]
                {
                    C(Cue.BigPlay, "Preempt", 0.6, "showman"),
                    C(Cue.Ahead, "Threat", 0.1, "cocky"),
                    C(Cue.RoundWonClose, "Relief", 0.5, "sincere"),
                    C(Cue.GameLost, "WellPlayed", 0.4, "sincere"),
                },
            },
            // A rarer trick: confidence while losing.
            new Character
            {
                Name = "bluffer", Share = 0.04, Cap = 3,
                Cells = new[]
                {
                    C(Cue.Behind, "Threat", 0.25, "bluff"),
                    C(Cue.WeakPlay, "Preempt", 0.35, "bluff"),
                    C(Cue.BigPlay, "Preempt", 0.1, "showman"),
                    C(Cue.GameLost, "WellPlayed", 0.3, "sincere"),
                },
            },
            // Rare: people mute it, and it is the least fun to meet often.
            new Character
            {
                Name = "toxic", Share = 0.04, Cap = 5, Repeats = true, Arc = Arc.Gloats,
                Cells = new[]
                {
                    C(Cue.HumanBlunder, "Ridicule", 0.4, "toxic"),
                    C(Cue.HumanBlunder, "Mistake", 0.4, "blunt"),
                    C(Cue.HumanSlow, "Hurryup", 0.5, "impatient"),
                    C(Cue.Ahead, "Threat", 0.12, "bad manners"),
                    C(Cue.RoundWon, "WellPlayed", 0.3, "condescending"),
                    C(Cue.RoundWon, "Curses", 0.2, "mocking"),
                    C(Cue.GameWon, "Ridicule", 0.5, "toxic"),
                },
            },
        };

        public readonly Persona Kind;
        public readonly List<Taunt> Sent = new List<Taunt>();

        // It said gg at the game's end (its game-end "Well played"): the
        // good-game exchange then sends no second one.
        public bool SaidGoodGame => Sent.Any(taunt => taunt.Category == "WellPlayed"
                                                      && (taunt.Trigger == nameof(Cue.GameWon) || taunt.Trigger == nameof(Cue.GameLost)));
        private readonly Character m_Character;
        private readonly Func<double> m_Uniform;
        private readonly double m_Rate;
        private readonly HashSet<string> m_Used = new HashSet<string>();
        private int m_Decisions;
        private readonly int m_Cooldown;
        private readonly bool m_Repeats;
        // A personality's table: its taunts are never late, and hush (the
        // personality's shared limits) can close the voice. Both off for the
        // nine personas.
        private readonly bool m_OnTime;
        private readonly Func<bool> m_Hush;
        private int m_LastTaunt = -Cooldown - 1;
        private Taunt m_Held;
        private Cell m_HeldCell;
        private bool m_HeldTurned;
        private int m_Preempts;
        private bool m_Turned;
        private int m_TurnedTaunts;
        private int m_RoundsSeen;
        private int m_PassedRound;
        private double? m_LastValue;
        private double? m_Expected;
        private int m_ExpectedRound;

        public Emotes(int seed) : this(seed, null, Rate)
        {
        }

        // uniform replaces the stream's chance draws (tests force them); the
        // persona still comes from the seed. rate scales every chance and the cap.
        public Emotes(int seed, Func<double> uniform, double rate = 1)
        {
            SplitMix64 random = Stream(seed);
            Kind = Draw(random.NextDouble(), rate);
            m_Character = Characters[(int)Kind];
            m_Uniform = uniform ?? random.NextDouble;
            m_Rate = rate;
            bool chatty = rate > 1;
            m_Cooldown = chatty ? ChattyCooldown : Cooldown;
            m_Repeats = chatty || m_Character.Repeats;
        }

        // A personality's own table (Personality): `look` stands for it where
        // a persona is asked for (the look's style), its taunts are never one
        // decision late, and `hush` returning true keeps it quiet.
        public Emotes(int seed, Character character, Persona look, Func<double> uniform, Func<bool> hush)
        {
            Kind = look;
            m_Character = character;
            m_Uniform = uniform ?? Stream(seed).NextDouble;
            m_Rate = 1;
            m_Cooldown = Cooldown;
            m_Repeats = character.Repeats;
            m_OnTime = true;
            m_Hush = hush;
        }

        // The persona a game's seed draws at a rate: the first draw of its
        // emote stream, so other parts of the opponent (its look, Profiles)
        // can follow the persona with emotes off.
        public static Persona PersonaFor(int seed, double rate)
        {
            return Draw(Stream(seed).NextDouble(), rate);
        }

        private static SplitMix64 Stream(int seed)
        {
            return new SplitMix64(((ulong)(uint)seed << 32) ^ Salt);
        }

        public static double Share(Persona persona)
        {
            return Characters[(int)persona].Share;
        }

        // Above the normal rate only the personas that taunt during play (a cap
        // above one) are drawn, by their shares among themselves.
        public static Persona Draw(double uniform, double rate = 1)
        {
            Func<Character, double> weight = c => rate > 1 && c.Cap <= 1 ? 0 : c.Share;
            double total = Characters.Sum(weight);
            double start = 0;
            for (int i = 0; i < Characters.Length - 1; i++)
            {
                start += weight(Characters[i]) / total;
                if (uniform < start)
                {
                    return (Persona)i;
                }
            }
            return (Persona)(Characters.Length - 1);
        }

        // The persona's name in the game record.
        public string Name => m_Character.Name;

        public int Cap => (int)Math.Ceiling(m_Character.Cap * m_Rate);

        // The AI's play decisions seen so far.
        public int Decisions => m_Decisions;

        // The taunt for this play decision, or null.
        public Taunt Decide(Moment now)
        {
            int decision = ++m_Decisions;
            bool roundEnded = now.RoundsFinished > m_RoundsSeen;
            List<Cue> cues = Read(now);
            Taunt held = m_Held;
            m_Held = null;
            if (now.Muted)
            {
                return null;
            }
            // A late taunt answers a moment that has passed: only while its
            // round goes on and the persona is in the same mood.
            if (held != null && held.Round == now.Round && !roundEnded && m_HeldTurned == m_Turned && !Silenced(now.Value))
            {
                held.Decision = decision;
                return Send(held, m_HeldCell);
            }
            return Open(decision) ? Choose(decision, now.Round, cues, now.Value, mayBeLate: true) : null;
        }

        // The taunt at the game's end, or null: the game end counts as the
        // AI's next decision for the cap and the cooldown. A taunt still held
        // for a late send is dropped.
        public Taunt Ended(bool aiWon, bool aiLost, int round, bool muted)
        {
            int decision = m_Decisions + 1;
            m_Held = null;
            if (muted || !(aiWon || aiLost) || !Open(decision))
            {
                return null;
            }
            return Choose(decision, round, new List<Cue> { aiWon ? Cue.GameWon : Cue.GameLost }, m_LastValue, mayBeLate: false);
        }

        // The cues that hold at this decision; remembers what the next one needs.
        private List<Cue> Read(Moment now)
        {
            List<Cue> cues = new List<Cue>();
            if (now.RoundsFinished > m_RoundsSeen)
            {
                int margin = now.LastRoundMargin;
                if (margin > 0)
                {
                    cues.Add(Cue.RoundWon);
                    if (margin <= Close)
                    {
                        cues.Add(Cue.RoundWonClose);
                    }
                    else if (margin >= Blowout)
                    {
                        cues.Add(Cue.RoundWonBlowout);
                    }
                }
                else if (margin < 0)
                {
                    cues.Add(Cue.RoundLost);
                    if (-margin <= Close)
                    {
                        cues.Add(Cue.RoundLostClose);
                    }
                }
            }
            // After the human passed, the AI plays alone: only the pass itself
            // is a reply.
            bool newPass = now.HumanPassed && m_PassedRound != now.Round;
            bool replied = !now.HumanPassed || newPass;
            double? reply = replied && now.Expected.HasValue && m_Expected.HasValue && m_ExpectedRound == now.Round
                ? now.Expected - m_Expected : null;
            if (reply >= Swing)
            {
                cues.Add(newPass ? Cue.HelpfulPass : Cue.HumanBlunder);
            }
            else if (reply <= -Swing)
            {
                cues.Add(Cue.Outplayed);
            }
            if (now.HumanSeconds >= SlowSeconds)
            {
                cues.Add(Cue.HumanSlow);
            }
            if (now.Playing && now.GoldPlay)
            {
                cues.Add(Cue.BigPlay);
            }
            else if (now.Playing && now.Value <= WeakValue)
            {
                cues.Add(Cue.WeakPlay);
            }
            if (now.Value >= FarAhead)
            {
                cues.Add(Cue.Ahead);
            }
            else if (now.Value <= FarBehind)
            {
                cues.Add(Cue.Behind);
            }
            if (m_Character.Arc == Arc.Tilts && (cues.Contains(Cue.RoundLost) || cues.Contains(Cue.Behind)))
            {
                m_Turned = true;
            }
            m_RoundsSeen = now.RoundsFinished;
            if (now.HumanPassed)
            {
                m_PassedRound = now.Round;
            }
            m_LastValue = now.Value ?? m_LastValue;
            m_Expected = now.Expected;
            m_ExpectedRound = now.Round;
            return cues;
        }

        // The first cell of the persona's table, in its order, whose cue holds
        // and whose chance is taken.
        private Taunt Choose(int decision, int round, List<Cue> cues, double? value, bool mayBeLate)
        {
            Character character = m_Character;
            if (Silenced(value))
            {
                return null;
            }
            double boost = character.Arc == Arc.Gloats && value >= Winning ? GloatBoost : 1;
            foreach (Cell cell in m_Turned ? character.Turned : character.Cells)
            {
                bool atEnd = cell.Cue == Cue.GameWon || cell.Cue == Cue.GameLost;
                if (!cues.Contains(cell.Cue) || (!m_Repeats && !atEnd && m_Used.Contains(cell.Line))
                    || !Roll(cell.Chance * boost * m_Rate))
                {
                    continue;
                }
                Taunt taunt = new Taunt
                {
                    Decision = decision,
                    Round = round,
                    Category = cell.Line == "Preempt" ? "Preempt" + (1 + m_Preempts++ % 3) : cell.Line,
                    Trigger = cell.Cue.ToString(),
                    Reading = cell.Reading,
                };
                // An announcement comes before its play or not at all, and a
                // late "Hurry up" would wait out another of the human's turns.
                bool mayWait = cell.Cue != Cue.BigPlay && cell.Cue != Cue.WeakPlay && cell.Cue != Cue.HumanSlow;
                if (mayBeLate && mayWait && !m_OnTime && !Roll(OnTimeChance))
                {
                    taunt.Late = true;
                    m_Held = taunt;
                    m_HeldCell = cell;
                    m_HeldTurned = m_Turned;
                    return null;
                }
                return Send(taunt, cell);
            }
            return null;
        }

        // The gloater while losing, and the tilter once it has cursed enough.
        private bool Silenced(double? value)
        {
            return (m_Character.Arc == Arc.Gloats && value <= Losing) || (m_Turned && m_TurnedTaunts >= TiltTaunts);
        }

        private bool Open(int decision)
        {
            return Sent.Count < Cap && decision - m_LastTaunt > m_Cooldown && (m_Hush == null || !m_Hush());
        }

        private bool Roll(double chance)
        {
            return m_Uniform() < Math.Min(1, chance);
        }

        private Taunt Send(Taunt taunt, Cell cell)
        {
            m_Used.Add(cell.Line);
            if (m_Turned)
            {
                m_TurnedTaunts++;
            }
            m_LastTaunt = taunt.Decision;
            Sent.Add(taunt);
            return taunt;
        }
    }
}
