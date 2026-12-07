using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;

namespace GwentAI.Practice
{
    // The Practice opponent's personality (the search design):
    // one profile that sets, together, which lines the AI says at its own
    // decisions (an Emotes table), how it answers the player's emotes, how it
    // reacts to board moments a person sees at once, how long it pauses
    // before its play shows, how often it may talk, and which look it wears.
    // Polite, quiet, cocky and friendly; "mixed" draws one per game from the
    // seed. Without GWENT_AI_PERSONALITY there is none, and Practice keeps
    // the nine seed-drawn personas (Emotes) and today's pause.
    //
    // This class decides only: it reads plain numbers and the real time of
    // each event in seconds, never the client, so its rules are tested
    // without it (GwentAI.Tests/PersonalityTests). PracticeEmotes feeds it the
    // live game's events and shows what it returns. Every draw comes from
    // SplitMix64 streams of its own, salted off the game's seed: the same seed
    // and the same events give the same emotes, delays and pauses. It changes
    // no card choice and no search budget.
    public sealed class Personality
    {
        // GWENT_AI_PERSONALITY=polite, quiet, cocky, friendly or mixed; any
        // other value, or none, leaves Practice as it was.
        public const string Variable = "GWENT_AI_PERSONALITY";
        public const string Mixed = "mixed";

        // Every profile draws its reply delays inside these bounds, and its
        // reactions inside the next: never instantly, never slowly.
        public const double ReplyMin = 0.8;
        public const double ReplyMax = 2.5;
        public const double ReactionMin = 1.0;
        public const double ReactionMax = 3.0;
        // A pending emote dies at the next move by either seat, and this long
        // after its trigger in any case.
        public const double Lapse = 20;
        // With QuietWhileThinking (off in every profile) the AI starts its
        // next search only after a pending emote that comes due within this
        // many seconds; the wait counts as part of its pause.
        public const double HoldMax = 3;
        // The client's limit on a human's emotes (TauntsTimerManager's code
        // defaults): after each one the next waits ClientGap plus ClientStep
        // for every recent one; the count drops by one every ClientDecay s.
        public const double ClientGap = 5;
        public const double ClientStep = 1;
        public const double ClientDecay = 30;
        // The same line twice in a row only this far apart (the decided
        // match's gg excepted).
        public const double RepeatSeconds = 45;
        // An emote the player sends this soon after the AI's reply gets no
        // answer: one round trip, never an emote war.
        public const double ExchangeSeconds = 6;
        // A shown emote this much after its due time was held (by its own
        // search or a screen where a person cannot emote).
        public const double HeldAfter = 0.25;
        // Board moments the glue reads: the AI's board lost this many points
        // in one of the player's turns (a burn: Scorch, Igni), or the turn
        // moved the score difference this far (a big play).
        public const int BurnPoints = 10;
        public const int SwingPoints = 15;
        // A searched play is open (a close call) when its search ran this
        // many times the settled stop (half the clock).
        public const double OpenFactor = 1.2;
        // The lines a player can open with in a set that has no greeting:
        // only these, sent before any card, are an opener (a taunt is not).
        // (Comment is left out: the client sends it about a selected card.)
        public static readonly string[] OpeningLines = { "WellPlayed", "Thanks", "Interesting" };

        // What the AI sees on the board, at once and without search.
        public enum Moment
        {
            MatchStart,
            RoundWonSpyWar,
            RoundWonBlowout,
            RoundWonClose,
            RoundWon,
            RoundLostClose,
            RoundLost,
            Burned,
            HumanSpy,
            HumanBigPlay,
            MatchLost,
            MatchWon,
        }

        // When a reply holds: always, while the AI is ahead, or once the
        // match is decided.
        public enum When
        {
            Any,
            Ahead,
            Decided,
        }

        // The kind of answer the pause shapes.
        public enum Pace
        {
            // A searched play.
            Play,
            // A play the search answered at once: one legal move, a pass to win.
            Instant,
            Mulligan,
            // Every other request (targets, choices): today's pause.
            Choice,
        }

        public sealed class Range
        {
            public readonly double Low;
            public readonly double High;

            public Range(double low, double high)
            {
                Low = low;
                High = high;
            }

            public double Draw(double uniform) => Low + (High - Low) * uniform;

            public double Mean => (Low + High) / 2;
        }

        // An answer to the player's emote: the line heard, the line said
        // (null: the same line), its chance and reading, and when it holds.
        public sealed class Reply
        {
            public string Heard;
            public string Say;
            public double Chance;
            public string Reading;
            public When When;
        }

        public sealed class Reaction
        {
            public Moment Moment;
            public string Say;
            public double Chance;
            public string Reading;
        }

        // The look a personality wears: one of Profiles' nine styles, and
        // ids the cosmetics lane may set (0: drawn as the style draws them).
        public sealed class Look
        {
            public Emotes.Persona Style;
            public ulong AvatarId;
            public ulong BorderId;
            public ulong TitleId;
        }

        public sealed class Profile
        {
            public string Name;
            public Look Look;
            // Emotes shown a game and a round, replies a game, and seconds
            // between two of its emotes, at least.
            public int GameCap;
            public int RoundCap;
            public int ReplyCap;
            public double Gap;
            public Range ReplyDelay;
            public Range ReactionDelay;
            // The extra pause after a settled and an open searched play, and
            // the whole pause of an instant answer.
            public Range SettledPause;
            public Range OpenPause;
            public Range InstantPause;
            // The answer to the player's first emote before any card, if any.
            public Reply Opener;
            public Reply[] Replies;
            public Reaction[] Reactions;
            // The lines tied to its own decisions (after the search, before
            // the play shows).
            public Emotes.Character Decisions;
            // On: no emote shows while its own search runs; a pending one
            // holds the next search's start (up to HoldMax, counted as pause)
            // and a reply due during a search shows just before the play.
            // Off in every profile (review 2026-10-31): an emote is a
            // main-thread event and the search runs in the workers, so one
            // shown mid-search costs the search nothing, while a hold adds
            // wait, the friction the player named on 2026-10-19.
            public bool QuietWhileThinking;

            // This profile with QuietWhileThinking set as given.
            public Profile With(bool quietWhileThinking)
            {
                Profile copy = (Profile)MemberwiseClone();
                copy.QuietWhileThinking = quietWhileThinking;
                return copy;
            }
        }

        private static Reply R(string heard, string say, double chance, string reading, When when = When.Any)
        {
            return new Reply { Heard = heard, Say = say, Chance = chance, Reading = reading, When = when };
        }

        private static Reaction On(Moment moment, string say, double chance, string reading)
        {
            return new Reaction { Moment = moment, Say = say, Chance = chance, Reading = reading };
        }

        private static Emotes.Character Table(string name, int cap, params Emotes.Cell[] cells)
        {
            return new Emotes.Character { Name = name, Cap = cap, Cells = cells };
        }

        // The memo's tables, row for row. "Preempt" is "Watch this".
        public static readonly Profile[] Profiles =
        {
            new Profile
            {
                Name = "polite",
                Look = new Look { Style = Emotes.Persona.Sporting },
                GameCap = 4, RoundCap = 2, ReplyCap = 2, Gap = 12,
                ReplyDelay = new Range(1.1, 2.2), ReactionDelay = new Range(1.4, 2.8),
                SettledPause = new Range(0.1, 0.7), OpenPause = new Range(0, 0.6), InstantPause = new Range(0.9, 1.8),
                Opener = R("Opener", null, 0.6, "in kind"),
                Replies = new[]
                {
                    R("WellPlayed", "WellPlayed", 0.7, "in kind"),
                },
                Reactions = new[]
                {
                    On(Moment.RoundWonClose, "Relief", 0.25, "sincere"),
                    On(Moment.RoundLost, "WellPlayed", 0.5, "sincere"),
                    On(Moment.Burned, "WellPlayed", 0.35, "sincere"),
                    On(Moment.HumanBigPlay, "WellPlayed", 0.3, "sincere"),
                    On(Moment.MatchLost, "WellPlayed", 0.9, "gg"),
                    On(Moment.MatchWon, "WellPlayed", 0.6, "gg"),
                },
                Decisions = Table("polite", 4,
                    Emotes.C(Emotes.Cue.Outplayed, "WellPlayed", 0.3, "sincere")),
            },
            new Profile
            {
                Name = "quiet",
                Look = new Look { Style = Emotes.Persona.QuietPro },
                GameCap = 2, RoundCap = 1, ReplyCap = 1, Gap = 25,
                ReplyDelay = new Range(1.4, 2.5), ReactionDelay = new Range(1.6, 3.0),
                SettledPause = new Range(0.2, 0.7), OpenPause = new Range(0.2, 0.7), InstantPause = new Range(1.0, 2.4),
                Replies = new[]
                {
                    R("WellPlayed", "WellPlayed", 0.5, "in kind", When.Decided),
                },
                Reactions = new[]
                {
                    On(Moment.Burned, "Curses", 0.15, "under the breath"),
                    On(Moment.MatchLost, "WellPlayed", 0.6, "gg"),
                    On(Moment.MatchWon, "WellPlayed", 0.3, "gg"),
                },
                Decisions = Table("quiet", 2),
            },
            new Profile
            {
                Name = "cocky",
                Look = new Look { Style = Emotes.Persona.Showman },
                GameCap = 6, RoundCap = 2, ReplyCap = 3, Gap = 7,
                ReplyDelay = new Range(0.8, 1.4), ReactionDelay = new Range(1.0, 1.8),
                SettledPause = new Range(0, 0.3), OpenPause = new Range(0, 0), InstantPause = new Range(0.4, 0.9),
                Opener = R("Opener", "Threat", 0.5, "cocky"),
                Replies = new[]
                {
                    R("WellPlayed", "Thanks", 0.6, "smug", When.Ahead),
                    R("Thanks", "Threat", 0.4, "cocky"),
                    R("Threat", "Threat", 0.6, "taunts back"),
                    R("Ridicule", "Ridicule", 0.5, "taunts back"),
                    R("Hurryup", "Preempt", 0.6, "showman"),
                    R("Preempt", "Threat", 0.5, "taunts back"),
                    R("Mistake", "Interesting", 0.4, "dismissive"),
                    R("Relief", "Ridicule", 0.3, "gloats", When.Ahead),
                },
                Reactions = new[]
                {
                    On(Moment.MatchStart, "Threat", 0.2, "cocky"),
                    On(Moment.RoundWonSpyWar, "Ridicule", 0.6, "gloats"),
                    On(Moment.RoundWonBlowout, "Ridicule", 0.5, "gloats"),
                    On(Moment.RoundWonClose, "Relief", 0.5, "cocky"),
                    On(Moment.RoundWon, "Threat", 0.35, "cocky"),
                    On(Moment.RoundLostClose, "Curses", 0.4, "sincere"),
                    On(Moment.Burned, "Curses", 0.5, "sincere"),
                    On(Moment.HumanSpy, "Thanks", 0.4, "smug"),
                    On(Moment.MatchLost, "WellPlayed", 0.3, "grudging"),
                    On(Moment.MatchWon, "Thanks", 0.5, "smug"),
                },
                Decisions = Table("cocky", 6,
                    Emotes.C(Emotes.Cue.BigPlay, "Preempt", 0.6, "showman"),
                    Emotes.C(Emotes.Cue.HumanBlunder, "Thanks", 0.25, "smug"),
                    Emotes.C(Emotes.Cue.Ahead, "Threat", 0.12, "cocky")),
            },
            new Profile
            {
                Name = "friendly",
                Look = new Look { Style = Emotes.Persona.SelfDeprecating },
                GameCap = 6, RoundCap = 2, ReplyCap = 3, Gap = 8,
                ReplyDelay = new Range(0.9, 1.9), ReactionDelay = new Range(1.1, 2.4),
                SettledPause = new Range(0, 0.6), OpenPause = new Range(0, 0.6), InstantPause = new Range(0.8, 1.8),
                Opener = R("Opener", null, 0.9, "in kind"),
                Replies = new[]
                {
                    R("WellPlayed", "Thanks", 0.8, "sincere"),
                    R("Thanks", "Mistake", 0.35, "self-mocking"),
                    R("Threat", "Interesting", 0.3, "playful"),
                    R("Ridicule", "Ridicule", 0.3, "laughs along"),
                    R("Preempt", "Interesting", 0.4, "curious"),
                    R("Interesting", "Interesting", 0.4, "curious"),
                },
                Reactions = new[]
                {
                    On(Moment.RoundWonSpyWar, "Relief", 0.4, "sincere"),
                    On(Moment.RoundWonClose, "Relief", 0.45, "sincere"),
                    On(Moment.RoundLostClose, "Curses", 0.3, "sincere"),
                    On(Moment.RoundLost, "WellPlayed", 0.45, "sincere"),
                    On(Moment.Burned, "Curses", 0.45, "sincere"),
                    On(Moment.HumanSpy, "Thanks", 0.3, "joking"),
                    On(Moment.HumanBigPlay, "WellPlayed", 0.3, "sincere"),
                    On(Moment.MatchLost, "WellPlayed", 0.9, "gg"),
                    On(Moment.MatchWon, "WellPlayed", 0.8, "gg"),
                },
                Decisions = Table("friendly", 6,
                    Emotes.C(Emotes.Cue.BigPlay, "Preempt", 0.15, "playful"),
                    Emotes.C(Emotes.Cue.Outplayed, "Mistake", 0.3, "self-mocking"),
                    Emotes.C(Emotes.Cue.HelpfulPass, "Thanks", 0.3, "sincere")),
            },
        };

        private const ulong MixSalt = 0x706572736F6E5F6DUL;
        private const ulong ChanceSalt = 0x706572736F6E5F63UL;
        private const ulong PaceSalt = 0x706572736F6E5F70UL;
        private const ulong DecisionSalt = 0x706572736F6E5F64UL;

        // Every profile's extra pause after a searched play stays under this
        // on average (review 2026-10-31, against the latency the player named).
        public const double PauseMeanCap = 0.5;

        // Settings that mean no personality, accepted without a warning (the
        // settings page may write them).
        public static readonly string[] NoneNames = { "none", "off" };

        // The profile a setting names for a game, or null (today's emotes).
        public static Profile Choose(string setting, int seed)
        {
            string name = setting?.Trim().ToLowerInvariant();
            if (name == Mixed)
            {
                return Profiles[(int)(Stream(seed, MixSalt).NextDouble() * Profiles.Length)];
            }
            return Profiles.FirstOrDefault(profile => profile.Name == name);
        }

        // A setting that is neither empty nor a profile nor "mixed": the glue
        // logs it and keeps today's emotes.
        public static bool Unknown(string setting)
        {
            string name = setting?.Trim().ToLowerInvariant();
            return !string.IsNullOrEmpty(name) && name != Mixed && !NoneNames.Contains(name) && Profiles.All(profile => profile.Name != name);
        }

        // The profiles' names, in table order; Choose finds each of them.
        public static string[] Names => Profiles.Select(profile => profile.Name).ToArray();

        // The profile for a game given both settings: GWENT_AI_EMOTES=0
        // silences a personality too (the settings page's "Emotes: Off").
        public static Profile ChooseFor(string emotes, string setting, int seed)
        {
            return emotes?.Trim() == "0" ? null : Choose(setting, seed);
        }

        // The persona whose look and end-of-game habits the game's opponent
        // follows: the personality's look style, else the persona the seed
        // draws (Profiles, PracticeProfiles, the good-game exchange).
        public static Emotes.Persona StyleFor(string setting, int seed, double rate)
        {
            return Choose(setting, seed)?.Look.Style ?? Emotes.PersonaFor(seed, rate);
        }

        public static Emotes.Persona StyleFor(int seed)
        {
            return StyleFor(Environment.GetEnvironmentVariable(Variable), seed, Emotes.Rate);
        }

        private static SplitMix64 Stream(int seed, ulong salt)
        {
            return new SplitMix64(((ulong)(uint)seed << 32) ^ salt);
        }

        // One event of the game, as the log line and the game record keep it.
        public sealed class Entry
        {
            public double Time;
            // heard, saw, scheduled, ignored, shown, lapsed or paced.
            public string Event;
            // reply, reaction or decision.
            public string Source;
            public string Trigger;
            public string Line;
            public string Reading;
            public double? Delay;
            public string Why;

            public override string ToString()
            {
                string what = Line == null ? "" : $" {Line}{(Reading == null ? "" : $" ({Reading})")}";
                string trigger = Trigger == null ? "" : $" {(Source == null ? "" : Source + " to ")}{Trigger}";
                string delay = Delay.HasValue ? $", delay {Delay.Value:0.00} s" : "";
                string why = Why == null ? "" : $": {Why}";
                return $"{Event}{what}{trigger} at {Time:0.00} s{delay}{why}";
            }
        }

        private sealed class Pending
        {
            public string Source;
            public string Trigger;
            public string Line;
            public string Reading;
            public double Made;
            public double Due;
            public double Delay;
            // The decided match's gg may repeat a line.
            public bool MayRepeat;
        }

        public readonly Profile Kind;
        public readonly Emotes Decisions;
        public readonly List<Entry> Log = new List<Entry>();
        // Every emote shown, from every source, in order.
        public readonly List<Emotes.Taunt> Shown = new List<Emotes.Taunt>();
        private readonly Func<double> m_Chance;
        private readonly Func<double> m_Pace;
        private Pending m_Pending;
        private int m_Count;
        private int m_Round = 1;
        private int m_RoundCount;
        private int m_Replies;
        private double m_LastShown = double.NegativeInfinity;
        private string m_LastLine;
        private double m_LastLineTime = double.NegativeInfinity;
        private double m_LastReply = double.NegativeInfinity;
        private double m_ClientReady = double.NegativeInfinity;
        private double m_ClientLast;
        private int m_ClientCount;
        private int m_Moves;
        private bool m_HeardAny;
        private bool m_Decided;
        private int m_Preempts;
        // A hold of the seat's search start (Holds): since when, and the
        // seconds waited since the last answer.
        private double? m_HoldStart;
        private double m_Waited;
        // The time of the decision Decided is asking about, for Hush.
        private double m_Now;

        // uniform replaces every stream's draws (tests force them).
        public Personality(Profile profile, int seed, Func<double> uniform = null)
        {
            Kind = profile;
            m_Chance = uniform ?? Stream(seed, ChanceSalt).NextDouble;
            m_Pace = uniform ?? Stream(seed, PaceSalt).NextDouble;
            Decisions = new Emotes(seed, profile.Decisions, profile.Look.Style,
                uniform ?? Stream(seed, DecisionSalt).NextDouble, () => !MaySpeak(m_Now, null, false));
        }

        public string Name => Kind.Name;

        // A decided match (MatchWon or MatchLost seen).
        public bool MatchDecided => m_Decided;

        // It said "Well played" once the match was decided: the good-game
        // exchange at the end screen should not send another.
        public bool SaidGoodGame { get; private set; }

        // The seconds the last answer's search start waited for an emote (Pause).
        public double LastWaited { get; private set; }

        // A reply or reaction waits to show, and whether its time has come.
        public bool HasPending => m_Pending != null;

        public bool IsDue(double now) => m_Pending != null && now >= m_Pending.Due;

        // The game is over or gone: a pending emote dies with it.
        public void Ended(double now, string why)
        {
            Drop(now, why);
        }

        // A note in the log (the glue's own events: why a due emote waits).
        public void Note(double now, string what, string why)
        {
            Add(now, what, null, null, null, null, null, why);
        }

        // The round being played, from 1: a new one opens the round cap.
        public void Round(int round)
        {
            if (round != m_Round)
            {
                m_Round = round;
                m_RoundCount = 0;
            }
        }

        // A card played or a pass, by either seat: a pending emote dies.
        public void Moved(double now)
        {
            m_Moves++;
            // A hold for a request that a move overtook is not the next answer's wait.
            m_HoldStart = null;
            m_Waited = 0;
            Drop(now, "a move came first");
        }

        // The player sent an emote (its client category, Preempt1 to 3 as
        // Preempt). ahead: the AI leads (rounds, then this round's score).
        public void Heard(string category, double now, bool ahead)
        {
            string heard = Normal(category);
            bool opener = m_Moves == 0 && !m_HeardAny && OpeningLines.Contains(heard);
            m_HeardAny = true;
            Add(now, "heard", null, heard, null, null, null, null);
            string why = null;
            Reply row = null;
            if (m_Replies >= Kind.ReplyCap)
            {
                why = "reply cap";
            }
            else if (now - m_LastReply < ExchangeSeconds)
            {
                why = "an answer to its reply: the exchange ends";
            }
            else if (m_Pending != null)
            {
                why = "another emote is pending";
            }
            else
            {
                row = opener && Kind.Opener != null
                    ? Kind.Opener
                    : Kind.Replies.FirstOrDefault(reply => reply.Heard == heard && Holds(reply.When, ahead));
                if (row == null)
                {
                    why = $"no reply to {heard}";
                }
                else if (!Roll(row.Chance))
                {
                    why = "its chance not taken";
                    row = null;
                }
            }
            if (row == null)
            {
                Add(now, "ignored", "reply", heard, null, null, null, why);
                return;
            }
            Schedule("reply", heard, row.Say ?? heard, row.Reading, now, Kind.ReplyDelay, mayRepeat: false);
        }

        // Board moments that hold now (a round's result can hold several);
        // the first reaction in the table whose moment holds and whose chance
        // is taken speaks.
        public void Saw(ICollection<Moment> moments, double now)
        {
            if (moments.Count == 0)
            {
                return;
            }
            bool decided = moments.Contains(Moment.MatchWon) || moments.Contains(Moment.MatchLost);
            m_Decided |= decided;
            string seen = string.Join("+", moments.Select(moment => moment.ToString()).ToArray());
            Add(now, "saw", null, seen, null, null, null, null);
            if (m_Pending != null)
            {
                Add(now, "ignored", "reaction", seen, null, null, null, "another emote is pending");
                return;
            }
            foreach (Reaction row in Kind.Reactions)
            {
                if (moments.Contains(row.Moment) && Roll(row.Chance))
                {
                    Schedule("reaction", row.Moment.ToString(), row.Say, row.Reading, now, Kind.ReactionDelay, mayRepeat: decided);
                    return;
                }
            }
            Add(now, "ignored", "reaction", seen, null, null, null, "no reaction taken");
        }

        private void Schedule(string source, string trigger, string line, string reading, double now, Range delays, bool mayRepeat)
        {
            double delay = delays.Draw(m_Chance());
            double due = now + delay;
            if (!MaySpeak(due, line, mayRepeat))
            {
                Add(now, "ignored", source, trigger, line, reading, delay, Limit(due, line, mayRepeat));
                return;
            }
            m_Pending = new Pending
            {
                Source = source, Trigger = trigger, Line = line, Reading = reading, Made = now, Due = due, Delay = delay,
                MayRepeat = mayRepeat,
            };
            Add(now, "scheduled", source, trigger, line, reading, delay, null);
        }

        // The pending emote to show now, or null. busy: its own search runs;
        // blocked: a person in its seat could not emote now (the round-end,
        // board-clear and results screens); muted: the player muted it.
        public Emotes.Taunt Due(double now, bool busy, bool blocked, bool muted)
        {
            Pending pending = m_Pending;
            if (pending == null)
            {
                return null;
            }
            if (muted)
            {
                Drop(now, "muted");
                return null;
            }
            if (now >= pending.Made + Lapse)
            {
                Drop(now, "not shown in time");
                return null;
            }
            if (now < pending.Due || blocked || (busy && Kind.QuietWhileThinking))
            {
                return null;
            }
            m_Pending = null;
            if (!MaySpeak(now, pending.Line, pending.MayRepeat))
            {
                Add(now, "lapsed", pending.Source, pending.Trigger, pending.Line, pending.Reading, pending.Delay, Limit(now, pending.Line, pending.MayRepeat));
                return null;
            }
            bool held = now - pending.Due > HeldAfter;
            Emotes.Taunt taunt = new Emotes.Taunt
            {
                Decision = Decisions.Decisions,
                Round = m_Round,
                Category = Category(pending.Line),
                Trigger = pending.Trigger,
                Reading = pending.Reading,
                // Late is the personas' one-decision-late flag; a
                // personality's emote is never late, only held (seconds past due).
                Late = false,
                Held = now - pending.Due,
                Source = pending.Source,
                Seconds = now,
                Delay = now - pending.Made,
            };
            Spoke(now, pending.Line, taunt);
            if (pending.Source == "reply")
            {
                m_Replies++;
                m_LastReply = now;
            }
            Add(now, "shown", pending.Source, pending.Trigger, taunt.Category, pending.Reading, now - pending.Made,
                held ? $"held {now - pending.Due:0.00} s past its time" : null);
            return taunt;
        }

        // The seat should not start its search yet: a pending emote comes
        // due within HoldMax and could show once the search waits.
        // Called each time the seat could start; it counts the wait.
        public bool Holds(double now, bool blocked, bool muted)
        {
            Pending pending = m_Pending;
            bool holds = Kind.QuietWhileThinking && pending != null && !blocked && !muted
                         && now < pending.Made + Lapse && pending.Due - now <= HoldMax;
            if (holds && !m_HoldStart.HasValue)
            {
                m_HoldStart = now;
            }
            else if (!holds && m_HoldStart.HasValue)
            {
                m_Waited += now - m_HoldStart.Value;
                m_HoldStart = null;
            }
            return holds;
        }

        // The line tied to the AI's own decision (its Emotes table), or null.
        public Emotes.Taunt Decided(Emotes.Moment moment, double now)
        {
            m_Now = now;
            Emotes.Taunt taunt = Decisions.Decide(moment);
            if (taunt != null)
            {
                taunt.Source = "decision";
                taunt.Seconds = now;
                taunt.Delay = 0;
                taunt.Held = 0;
                Spoke(now, Normal(taunt.Category), taunt);
                Add(now, "shown", "decision", taunt.Trigger, taunt.Category, taunt.Reading, null, null);
            }
            return taunt;
        }

        // When the answer shows, in seconds from the request: never before the
        // search's own answer (elapsed), never past the clock's maximum unless
        // the search took longer. floor: the settled stop (half the clock);
        // fallback: today's pause, kept for mulligans and other requests;
        // now: the game's time, for the log. The seconds its search start
        // waited for an emote (Holds) count as part of the pause, and the
        // wait is consumed here (LastWaited keeps it for the record).
        public double Pause(Pace kind, double elapsed, double floor, double max, double fallback, double now, bool nonStacking = false)
        {
            double waited = m_Waited + (m_HoldStart.HasValue ? Math.Max(0, now - m_HoldStart.Value) : 0);
            m_Waited = 0;
            m_HoldStart = null;
            LastWaited = waited;
            double shown;
            if (kind == Pace.Mulligan || kind == Pace.Choice)
            {
                shown = Math.Max(elapsed, fallback - waited);
            }
            else if (kind == Pace.Instant)
            {
                shown = Math.Max(elapsed, Kind.InstantPause.Draw(m_Pace()) - waited);
            }
            else if (nonStacking)
            {
                double targetPace = Math.Max(0, Kind.InstantPause.Draw(m_Pace()) - waited);
                shown = Math.Max(elapsed, targetPace);
            }
            else
            {
                bool open = elapsed >= OpenFactor * floor;
                double extra = Math.Max(0, (open ? Kind.OpenPause : Kind.SettledPause).Draw(m_Pace()) - waited);
                shown = Math.Min(elapsed + extra, Math.Max(max, elapsed));
            }
            string waits = waited > 0 ? $", its start waited {waited:0.00} s for an emote" : "";
            Add(now, "paced", null, PaceName(kind, elapsed, floor), null, null, shown - elapsed,
                $"search {elapsed:0.00} s{waits}, shown at {shown:0.00} s");
            return shown;
        }

        // The pause's name for a kind: a searched play is settled or open.
        public static string PaceName(Pace kind, double elapsed, double floor)
        {
            switch (kind)
            {
                case Pace.Mulligan:
                    return "mulligan";
                case Pace.Choice:
                    return "choice";
                case Pace.Instant:
                    return "instant";
                default:
                    return elapsed >= OpenFactor * floor ? "open play" : "settled play";
            }
        }

        // Whether the AI may show `line` at `now` under its limits (line null:
        // a decision's line, whose own table keeps lines from repeating).
        public bool MaySpeak(double now, string line, bool mayRepeat)
        {
            return Limit(now, line, mayRepeat) == null;
        }

        // The limit that keeps the AI quiet at `now`, or null.
        private string Limit(double now, string line, bool mayRepeat)
        {
            if (m_Count >= Kind.GameCap)
            {
                return "game cap";
            }
            if (m_RoundCount >= Kind.RoundCap)
            {
                return "round cap";
            }
            if (now - m_LastShown < Kind.Gap)
            {
                return $"{Kind.Gap:0} s between its emotes";
            }
            if (now < m_ClientReady)
            {
                return "the client's limit on a person's emotes";
            }
            if (line != null && !mayRepeat && line == m_LastLine && now - m_LastLineTime < RepeatSeconds)
            {
                return "the same line again";
            }
            return null;
        }

        private void Spoke(double now, string line, Emotes.Taunt taunt)
        {
            if (m_Decided && line == "WellPlayed")
            {
                SaidGoodGame = true;
            }
            m_ClientCount = Math.Max(0, m_ClientCount - (int)Math.Floor((now - m_ClientLast) / ClientDecay));
            m_ClientReady = now + ClientGap + ClientStep * m_ClientCount;
            m_ClientCount++;
            m_ClientLast = now;
            m_LastShown = now;
            m_Count++;
            m_RoundCount++;
            m_LastLine = line;
            m_LastLineTime = now;
            Shown.Add(taunt);
        }

        private void Drop(double now, string why)
        {
            Pending pending = m_Pending;
            if (pending == null)
            {
                return;
            }
            m_Pending = null;
            Add(now, "lapsed", pending.Source, pending.Trigger, pending.Line, pending.Reading, pending.Delay, why);
        }

        private bool Holds(When when, bool ahead)
        {
            return when == When.Any || (when == When.Ahead && ahead) || (when == When.Decided && m_Decided);
        }

        private bool Roll(double chance)
        {
            return m_Chance() < Math.Min(1, chance);
        }

        // The client category for a line: "Watch this" is Preempt1, 2 and 3 in turn.
        private string Category(string line)
        {
            return line == "Preempt" ? "Preempt" + (1 + m_Preempts++ % 3) : line;
        }

        public static string Normal(string category)
        {
            return category != null && category.StartsWith("Preempt") ? "Preempt" : category;
        }

        private void Add(double time, string what, string source, string trigger, string line, string reading, double? delay, string why)
        {
            Log.Add(new Entry
            {
                Time = time, Event = what, Source = source, Trigger = trigger, Line = line, Reading = reading, Delay = delay, Why = why,
            });
        }

        // The drawn look with the profile's set ids in place.
        public static Profiles.Look Dress(Profiles.Look look, Look wear)
        {
            if (look == null || wear == null)
            {
                return look;
            }
            if (wear.AvatarId != 0)
            {
                look.AvatarId = wear.AvatarId;
            }
            if (wear.BorderId != 0)
            {
                look.BorderId = wear.BorderId;
            }
            if (wear.TitleId != 0)
            {
                look.TitleId = wear.TitleId;
            }
            return look;
        }
    }
}
