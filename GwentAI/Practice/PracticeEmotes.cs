using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using GwentAI.Search;
using GwentAI.Sim;
using GwentGameplay;
using GwentGameplay.Vanity.Taunts;
using GwentUnity;
using GwentUnity.Vanity;
using GwentUnity.Vanity.Taunts;
using GwentVisuals;
using RedTools;

namespace GwentAI.Practice
{
    // Shows the taunts Emotes decides in the client, as an online opponent's
    // taunt is shown: the game's OnTaunt event with the AI's seat as the
    // taunting player, which is all the engine's TauntAction does where it
    // has authority (Practice). The event goes straight to the client's
    // TauntsManager (speech bubble, voice line, the player's mute), so no
    // action enters the game's action queue and the game the search copies
    // is the same with emotes on and off. Everything runs on the main thread,
    // after the AI's decision is made; a failure here is logged and never
    // stops a play.
    //
    // With GWENT_AI_PERSONALITY (Personality) the opponent also hears the
    // player's emotes (OnTaunt from the player's seat), sees board moments as
    // they happen (round results, the player's spy, burn or big play, a
    // decided match), shows replies and reactions after a drawn delay from
    // PracticeAI.Update, and shapes the pause before its play shows. Without
    // it none of this is subscribed and today's emotes run as before.
    internal sealed class PracticeEmotes
    {
        private readonly GameController m_Game;
        private readonly EPlayerId m_Ai;
        private readonly EPlayerId m_Human;
        private readonly Action<string> m_Log;
        public readonly Emotes Rules;
        // The game's personality, or null (today's emotes).
        public readonly Personality Character;
        private readonly Stopwatch m_Clock = Stopwatch.StartNew();
        private int m_Logged;
        // The player's turn: the scores at its start, and when it played.
        private int m_TurnAiScore;
        private int m_TurnHumanScore;
        private double? m_TurnPlayed;
        private bool m_PlayedThisTurn;
        // Spies played this round by the AI and by the player.
        private int m_AiSpies;
        private int m_HumanSpies;
        private bool m_StartSeen;
        private bool m_DecidedSeen;
        // The game has ended: no tick reads its controller any more.
        private bool m_Ended;
        // Why a due emote last waited, logged once per reason.
        private string m_BlockedWhy;
        // One entry per answer for the record's "paces": the search's own
        // time and simulations beside any wait for an emote and the pause,
        // so a playtest shows that an emote costs no search time.
        private readonly List<Dictionary<string, object>> m_Paces = new List<Dictionary<string, object>>();
        // The current game's emotes, for the good-game exchange (SaidGoodGame).
        private static PracticeEmotes s_Current;
        private bool m_Resolved;
        private TauntPackDefinition m_Pack;
        private bool m_ReportedFailure;
        // When the AI's seat last answered a request, and in which round:
        // the human's turn runs from there to the AI's next request.
        private readonly Stopwatch m_SinceAnswer = new Stopwatch();
        private int m_AnswerRound;
        // The search record seen at the AI's last answer: an answer without a
        // search (one legal move) leaves the same record last in the list.
        private DecisionStat m_LastStat;

        private PracticeEmotes(GameController game, EPlayerId human, int seed, Action<string> log, Personality character)
        {
            m_Game = game;
            m_Human = human;
            m_Ai = game.PlayerManager.GetOpponentPlayerId(human);
            m_Log = log;
            Character = character;
            Rules = character != null ? character.Decisions : new Emotes(seed);
        }

        // A new Practice game's emotes; null when GWENT_AI_EMOTES is off and
        // no personality is set (a personality speaks with its own emotes).
        // Before the game record's Begin, so the end-of-game taunt is in it.
        // personality: this game's personality (a rival's), in place of
        // GWENT_AI_PERSONALITY's value; null reads the variable as before.
        public static PracticeEmotes Begin(GameController game, EPlayerId human, int seed, Action<string> log, string personality = null)
        {
            s_Current = null;
            string setting = personality ?? Environment.GetEnvironmentVariable(Personality.Variable);
            string switched = Environment.GetEnvironmentVariable(Emotes.Variable);
            // GWENT_AI_EMOTES=0 silences a personality too, a rival's included.
            Personality.Profile profile = Personality.ChooseFor(switched, setting, seed);
            if (profile == null && switched?.Trim() != "0" && Personality.Unknown(setting))
            {
                string source = personality != null ? "this game's personality" : Personality.Variable;
                log($"Practice AI personality: {source}={setting} is not polite, quiet, cocky, friendly, mixed or none; today's emotes");
            }
            if (profile == null && !Emotes.Enabled)
            {
                return null;
            }
            PracticeEmotes emotes = new PracticeEmotes(game, human, seed, log, profile == null ? null : new Personality(profile, seed));
            s_Current = emotes;
            game.EventManager.OnGameEnded.CoreEvent.AddListener(emotes.OnGameEnded);
            if (profile == null)
            {
                log($"Practice AI emotes: persona {emotes.Rules.Name}, cap {emotes.Rules.Cap}");
                return emotes;
            }
            emotes.Listen();
            log($"Practice AI personality: {profile.Name}{(setting.Trim().ToLowerInvariant() == Personality.Mixed ? " (drawn by mixed)" : "")}, " +
                $"look {profile.Look.Style}, at most {profile.GameCap} emotes a game, {profile.RoundCap} a round, {profile.ReplyCap} replies, " +
                $"{profile.Gap:0} s apart; quiet while thinking {(profile.QuietWhileThinking ? "on" : "off")}");
            return emotes;
        }

        // The live game's events a personality reads. Core events: they fire
        // as the game applies its actions, on the main thread; the search's
        // copies have events of their own.
        private void Listen()
        {
            m_Game.EventManager.OnTaunt.CoreEvent.AddListener(OnTaunt);
            m_Game.EventManager.OnMulliganStarted.CoreEvent.AddListener(OnMulliganStarted);
            m_Game.EventManager.OnTurnStarted.CoreEvent.AddListener(OnTurnStarted);
            m_Game.EventManager.OnPlayedCard.CoreEvent.AddListener(OnPlayedCard);
            m_Game.EventManager.OnPlayerPassed.CoreEvent.AddListener(OnPlayerPassed);
            m_Game.EventManager.OnTurnEnded.CoreEvent.AddListener(OnTurnEnded);
            m_Game.EventManager.OnRoundEnded.CoreEvent.AddListener(OnRoundEnded);
        }

        private double Now => m_Clock.Elapsed.TotalSeconds;

        private int Round => m_Game.RoundManager.CurrentRoundIndex + 1;

        private Player Ai => m_Game.PlayerManager.GetPlayer(m_Ai);

        private Player Human => m_Game.PlayerManager.GetPlayer(m_Human);

        // The AI leads: more rounds won, or as many and at least the
        // player's score in this round.
        private bool Ahead()
        {
            Player ai = Ai;
            Player human = Human;
            return ai.Crowns > human.Crowns || (ai.Crowns == human.Crowns && ai.CurrentScore >= human.CurrentScore);
        }

        // The player sent an emote; the AI's own come back through the same
        // event and are not answered.
        private void OnTaunt(TauntNotificationData data)
        {
            Guard(() =>
            {
                if (data == null || data.TauntingPlayerId != m_Human)
                {
                    return;
                }
                Character.Round(Round);
                Character.Heard(data.CategoryType.ToString(), Now, Ahead());
            });
        }

        private void OnMulliganStarted(EPlayerId player, List<Card> cards, int mulligans)
        {
            Guard(() =>
            {
                if (m_StartSeen)
                {
                    return;
                }
                m_StartSeen = true;
                Character.Saw(new[] { Personality.Moment.MatchStart }, Now);
            });
        }

        private void OnTurnStarted(EPlayerId player)
        {
            Guard(() =>
            {
                m_PlayedThisTurn = false;
                Character.Round(Round);
                if (player == m_Human)
                {
                    m_TurnAiScore = Ai.CurrentScore;
                    m_TurnHumanScore = Human.CurrentScore;
                    m_TurnPlayed = null;
                }
            });
        }

        // A card played: the turn's first play is a move (a pending emote
        // dies); cards its abilities play in the same turn are not.
        private void OnPlayedCard(EPlayerId player, Card card)
        {
            Guard(() =>
            {
                double now = Now;
                if (!m_PlayedThisTurn)
                {
                    m_PlayedThisTurn = true;
                    Character.Moved(now);
                    if (player == m_Human)
                    {
                        m_TurnPlayed = now;
                    }
                }
                if (card != null && CardRoles.Has(card.Template.Id, "spy"))
                {
                    if (player == m_Ai)
                    {
                        m_AiSpies++;
                    }
                    else if (player == m_Human)
                    {
                        m_HumanSpies++;
                        Character.Saw(new[] { Personality.Moment.HumanSpy }, now);
                    }
                }
                CheckDecided(now);
            });
        }

        private void OnPlayerPassed(EPlayerId player, bool passed, bool automatic)
        {
            Guard(() =>
            {
                if (!passed)
                {
                    return;
                }
                Character.Moved(Now);
                CheckDecided(Now);
            });
        }

        // The player's turn is over: a burn (the AI's board lost BurnPoints)
        // or a big play (the difference moved SwingPoints), timed from the play.
        private void OnTurnEnded(EPlayerId player)
        {
            Guard(() =>
            {
                if (player != m_Human || !m_TurnPlayed.HasValue)
                {
                    return;
                }
                int ai = Ai.CurrentScore;
                int human = Human.CurrentScore;
                int burn = m_TurnAiScore - ai;
                int swing = (human - ai) - (m_TurnHumanScore - m_TurnAiScore);
                if (burn >= Personality.BurnPoints)
                {
                    Character.Saw(new[] { Personality.Moment.Burned }, m_TurnPlayed.Value);
                }
                else if (swing >= Personality.SwingPoints)
                {
                    Character.Saw(new[] { Personality.Moment.HumanBigPlay }, m_TurnPlayed.Value);
                }
                m_TurnPlayed = null;
                CheckDecided(Now);
            });
        }

        private void OnRoundEnded(RoundInfo round)
        {
            Guard(() =>
            {
                bool spyWar = m_AiSpies > 0 && m_HumanSpies > 0;
                m_AiSpies = 0;
                m_HumanSpies = 0;
                // The match is over: its result speaks (a decided match), not the round's.
                if (round == null || m_Game.RoundManager.HasWinner())
                {
                    return;
                }
                int margin = Margin(round);
                List<Personality.Moment> moments = new List<Personality.Moment>();
                if (margin > 0)
                {
                    if (spyWar)
                    {
                        moments.Add(Personality.Moment.RoundWonSpyWar);
                    }
                    if (margin >= Emotes.Blowout)
                    {
                        moments.Add(Personality.Moment.RoundWonBlowout);
                    }
                    else if (margin <= Emotes.Close)
                    {
                        moments.Add(Personality.Moment.RoundWonClose);
                    }
                    moments.Add(Personality.Moment.RoundWon);
                }
                else if (margin < 0)
                {
                    if (-margin <= Emotes.Close)
                    {
                        moments.Add(Personality.Moment.RoundLostClose);
                    }
                    moments.Add(Personality.Moment.RoundLost);
                }
                Character.Saw(moments, Now);
            });
        }

        // In the round that decides the match (the leader of it has won a
        // round), the other seat has passed and the leader is known.
        private void CheckDecided(double now)
        {
            if (m_DecidedSeen)
            {
                return;
            }
            Player ai = Ai;
            Player human = Human;
            Personality.Moment? decided = null;
            if (human.HasPassed && ai.CurrentScore > human.CurrentScore && ai.Crowns >= 1)
            {
                decided = Personality.Moment.MatchWon;
            }
            else if (ai.HasPassed && human.CurrentScore > ai.CurrentScore && human.Crowns >= 1)
            {
                decided = Personality.Moment.MatchLost;
            }
            if (decided.HasValue)
            {
                m_DecidedSeen = true;
                Character.Saw(new[] { decided.Value }, now);
            }
        }

        // A person in the AI's seat could not emote now: the screens the
        // client locks the taunt wheel on (TauntsManager.RefreshTauntLock),
        // or the seat's taunt action disabled (an AI seat starts with every
        // action enabled; only a mode's DisableActions, for both seats,
        // turns taunts off).
        private bool Blocked()
        {
            return BlockedWhy() != null;
        }

        private string BlockedWhy()
        {
            object state = m_Game.StateMachine.GetCurrentState();
            if (state is RoundEndGameState || state is ClearBoardGameState || state is ResultsGameState)
            {
                return "the " + state.GetType().Name + " screen, where a person cannot emote";
            }
            return Ai.Restrictions.IsDisabled(EPlayerAction.Taunt) ? "the seat's taunt action is disabled" : null;
        }

        // Each frame, on the main thread: a reply or reaction whose time has
        // come shows. busy: the AI's seat is thinking. Nothing pending,
        // nothing read; after the game's end, nothing at all.
        public void Tick(bool busy)
        {
            if (Character == null || m_Ended || !Character.HasPending)
            {
                return;
            }
            double now = Now;
            try
            {
                Character.Round(Round);
                string blocked = Character.IsDue(now) ? BlockedWhy() : null;
                if (blocked != null && blocked != m_BlockedWhy)
                {
                    Character.Note(now, "waits", blocked);
                }
                m_BlockedWhy = blocked;
                Show(Character.Due(now, busy, blocked != null, Muted()));
            }
            catch (Exception ex)
            {
                // A game left without a result keeps this object until the
                // next game's start: its controller may no longer read.
                Character.Ended(now, "the game could not be read: " + ex.Message);
            }
            FlushLog();
        }

        // The AI's seat should wait before it starts its next search: a
        // pending emote comes due within Personality.HoldMax.
        public bool Holds()
        {
            if (Character == null || m_Ended)
            {
                return false;
            }
            try
            {
                // Personality counts the wait; a move resets it.
                return Character.Holds(Now, Blocked(), Muted());
            }
            catch (Exception ex)
            {
                Failed(ex);
                return false;
            }
        }

        // When the AI seat's answer shows, given the search's own time; null
        // without a personality (today's pause stands). Read on the first
        // frame its answer is ready, before Decided.
        public TimeSpan? Pause(Player ai, ARequestAction request, List<Move> moves, DecisionStat stat, TimeSpan elapsed, TimeSpan fallback,
                               int thinkMs, double extend)
        {
            if (Character == null || m_Ended || ai.Id != m_Ai || moves == null)
            {
                return null;
            }
            try
            {
                Personality.Pace kind;
                if (request is RequestMulliganAction)
                {
                    kind = Personality.Pace.Mulligan;
                }
                else if (request is RequestPlayCardAction)
                {
                    bool searched = stat != null && stat != m_LastStat && stat.Visits > 0 && stat.Round == Round;
                    kind = searched ? Personality.Pace.Play : Personality.Pace.Instant;
                }
                else
                {
                    kind = Personality.Pace.Choice;
                }
                double floor = thinkMs / 2000.0;
                double shown = Character.Pause(kind, elapsed.TotalSeconds, floor, thinkMs * Math.Max(1, extend) / 1000.0,
                    fallback.TotalSeconds, Now);
                double waited = Character.LastWaited;
                bool fresh = stat != null && stat != m_LastStat;
                m_Paces.Add(new Dictionary<string, object>
                {
                    ["kind"] = Personality.PaceName(kind, elapsed.TotalSeconds, floor),
                    ["decision"] = fresh ? stat.Index : (int?)null,
                    ["search_ms"] = fresh ? Math.Round(stat.Ms, 1) : (double?)null,
                    ["simulations"] = fresh ? stat.Iterations : (int?)null,
                    ["elapsed"] = Math.Round(elapsed.TotalSeconds, 3),
                    ["waited"] = Math.Round(waited, 3),
                    ["shown"] = Math.Round(shown, 3),
                });
                FlushLog();
                return TimeSpan.FromSeconds(shown);
            }
            catch (Exception ex)
            {
                Failed(ex);
                return null;
            }
        }

        private void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
            FlushLog();
        }

        // The personality's new log entries, one line each, so a playtest
        // reads back from the MelonLoader log.
        private void FlushLog()
        {
            if (Character == null)
            {
                return;
            }
            List<Personality.Entry> entries = Character.Log;
            for (; m_Logged < entries.Count; m_Logged++)
            {
                m_Log("Practice AI personality: " + entries[m_Logged]);
            }
        }

        // The AI's seat answered a request after thinking for `thinking`; its
        // moves are not applied yet, so the board is the one it decided on.
        // Only play decisions count.
        public void Decided(Player ai, ARequestAction request, List<Move> moves, DecisionStat stat, TimeSpan thinking)
        {
            try
            {
                if (ai.Id != m_Ai)
                {
                    return;
                }
                int round = m_Game.RoundManager.CurrentRoundIndex + 1;
                // The human's turn: from the AI's last answer in this round to
                // this request (the animations of both plays included).
                double? humanSeconds = m_SinceAnswer.IsRunning && m_AnswerRound == round
                    ? (m_SinceAnswer.Elapsed - thinking).TotalSeconds : (double?)null;
                m_SinceAnswer.Reset();
                m_SinceAnswer.Start();
                m_AnswerRound = round;
                bool fresh = stat != null && stat != m_LastStat;
                m_LastStat = stat;
                if (!(request is RequestPlayCardAction))
                {
                    return;
                }
                Player human = m_Game.PlayerManager.GetPlayer(m_Human);
                RoundInfo[] finished = m_Game.RoundManager.Rounds.Where(done => done != null && done.Finished).ToArray();
                bool searched = fresh && stat.Visits > 0 && stat.Round == round;
                Move play = moves?.FirstOrDefault(move => move.Kind == EMoveKind.Play);
                Card card = play == null ? null : m_Game.CardManager.GetCard(play.CardId);
                Emotes.Moment now = new Emotes.Moment
                {
                    Round = round,
                    RoundsFinished = finished.Length,
                    LastRoundMargin = finished.Length == 0 ? 0 : Margin(finished[finished.Length - 1]),
                    HumanPassed = human.HasPassed,
                    // A searched decision of this round (a pass-to-win, a
                    // forced or a fallback answer has no fresh search). The most visited
                    // root step is the play, so its mean is what the AI expects after it.
                    Value = searched ? stat.Value : (double?)null,
                    Expected = searched ? stat.BestMean : (double?)null,
                    Playing = card != null,
                    GoldPlay = card != null && card.Template.Tier == ECardTier.Gold,
                    // After the human passed, the AI plays on alone.
                    HumanSeconds = human.HasPassed ? null : humanSeconds,
                    Muted = Muted(),
                };
                if (Character == null)
                {
                    Show(Rules.Decide(now));
                    return;
                }
                // A reply or reaction held over its search shows first, before
                // the play: never after the next move.
                double seconds = Now;
                Character.Round(round);
                Show(Character.Due(seconds, false, Blocked(), now.Muted));
                Show(Character.Decided(now, seconds));
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
            FlushLog();
        }

        private void OnGameEnded(EPlayerId winner, EEndGameReason reason)
        {
            try
            {
                // A personality's gg comes when the match is decided, before
                // the results screen, where a person cannot emote.
                if (Character == null)
                {
                    Show(Rules.Ended(winner == m_Ai, winner == m_Human, m_Game.RoundManager.CurrentRoundIndex + 1, Muted()));
                }
                else
                {
                    m_Ended = true;
                    Character.Ended(Now, "the game ended");
                }
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
            FlushLog();
        }

        // The AI's score minus the human's in a finished round
        // (RoundInfo.PlayerScores follows PlayerManager.Players).
        private int Margin(RoundInfo round)
        {
            Player[] players = m_Game.PlayerManager.Players;
            int ai = 0;
            int human = 0;
            for (int i = 0; i < players.Length; i++)
            {
                if (players[i] == null)
                {
                    continue;
                }
                if (players[i].Id == m_Ai)
                {
                    ai = round.PlayerScores[i];
                }
                else if (players[i].Id == m_Human)
                {
                    human = round.PlayerScores[i];
                }
            }
            return ai - human;
        }

        // The player muted the opponent (or the setting mutes taunts).
        private static bool Muted()
        {
            BoardView board = ASingleton<BoardView>.Instance;
            TauntsManager manager = board == null ? null : board.TauntsManager;
            return manager != null && manager.IsOpponentMuted;
        }

        private void Show(Emotes.Taunt taunt)
        {
            if (taunt == null)
            {
                return;
            }
            ETauntCategoryType category = (ETauntCategoryType)Enum.Parse(typeof(ETauntCategoryType), taunt.Category);
            TauntPackDefinition pack = Pack();
            TauntCategorizedEntry entry = pack == null ? null : pack.GetCategoryEntry(category);
            if (entry == null || entry.TauntKeys == null || entry.TauntKeys.Count == 0)
            {
                m_Log($"Practice AI emote {taunt.Category} ({taunt.Trigger}, {taunt.Reading}) not shown: no line for it in the taunt pack");
                return;
            }
            m_Game.EventManager.OnTaunt.Invoke(new TauntNotificationData
            {
                TauntPackId = pack.BaseAssetId,
                CategoryType = category,
                // The line the client's own taunt picker sends for the category.
                VoiceKey = entry.TauntKeys[0],
                TauntingPlayerId = m_Ai,
            });
            string source = taunt.Source == null ? "" : $", {taunt.Source}{(taunt.Delay.HasValue ? $" after {taunt.Delay.Value:0.00} s" : "")}";
            m_Log($"Practice AI emote: {taunt.Category} ({taunt.Trigger}, {taunt.Reading}{(taunt.Late ? ", late" : "")}{source}), decision {taunt.Decision}, round {taunt.Round}");
        }

        // The taunt pack the client shows for the AI's seat: the one its
        // avatar carries (PlayerGameVanityResourcesManager.LoadVanityData,
        // as TauntsManager and BoardPlayerView load it). The speech bubble
        // needs that pack; without one the local player's pack still gives
        // the voice line, though the AI's seat then shows no bubble.
        private TauntPackDefinition Pack()
        {
            if (m_Resolved)
            {
                return m_Pack;
            }
            m_Resolved = true;
            PlayerGameVanityResourcesManager vanity = Singleton<PlayerGameVanityResourcesManager>.Instance;
            PlayerInfo info = m_Game.PlayerManager.GetPlayer(m_Ai).Info;
            m_Pack = info == null ? null : vanity.LoadVanityData(info.Vanity).TauntPackDefition;
            string source = "the AI seat's avatar " + (info == null ? "(none)" : info.Vanity.AvatarId.ToString());
            if (m_Pack == null)
            {
                m_Pack = vanity.LoadVanityData(Singleton<InventoryManager>.Instance.GetCurrentPlayerVanityData()).TauntPackDefition;
                source = "the local player's avatar (the AI seat has none: voice only, no bubble)";
            }
            m_Log(m_Pack == null
                ? "Practice AI emotes: no taunt pack found; taunts are recorded but not shown"
                : $"Practice AI emotes: taunt pack {m_Pack.Character} ({m_Pack.BaseAssetId}) from {source}");
            return m_Pack;
        }

        private void Failed(Exception ex)
        {
            if (!m_ReportedFailure)
            {
                m_ReportedFailure = true;
                m_Log("Practice AI emotes failed (the game goes on): " + ex);
            }
        }

        // The persona style the AI of `game` follows at its end screen: its
        // personality's look style (GWENT_AI_PERSONALITY's or a rival's, from
        // Begin), else Personality.StyleFor(seed).
        public static Emotes.Persona StyleFor(GameController game, int seed)
        {
            PracticeEmotes current = s_Current;
            if (current != null && current.m_Game == game && current.Character != null)
            {
                return current.Character.Kind.Look.Style;
            }
            return Personality.StyleFor(seed);
        }

        // The AI of `game` already said gg in the game: its personality's
        // "Well played" once the match was decided, or a persona's at the
        // game's end. The good-game exchange at the end screen then sends no
        // second one (PracticeGoodGame, branch beta-client-features).
        public static bool SaidGoodGame(GameController game)
        {
            PracticeEmotes current = s_Current;
            if (current == null || current.m_Game != game)
            {
                return false;
            }
            return current.Character != null ? current.Character.SaidGoodGame : current.Rules.SaidGoodGame;
        }

        // The game record's entries: the persona and every taunt sent; with a
        // personality also its name, each taunt's source, time and delay, and
        // every event of its log (heard, scheduled, shown, lapsed, ignored).
        public void Record(Dictionary<string, object> game)
        {
            game["persona"] = Rules.Name;
            game["taunts"] = (Character?.Shown ?? Rules.Sent).Select(taunt =>
            {
                Dictionary<string, object> entry = new Dictionary<string, object>
                {
                    ["decision"] = taunt.Decision,
                    ["round"] = taunt.Round,
                    ["category"] = taunt.Category,
                    ["trigger"] = taunt.Trigger,
                    ["reading"] = taunt.Reading,
                    ["late"] = taunt.Late,
                };
                if (taunt.Source != null)
                {
                    entry["source"] = taunt.Source;
                    entry["seconds"] = Math.Round(taunt.Seconds ?? 0, 2);
                    entry["delay"] = Math.Round(taunt.Delay ?? 0, 2);
                    // Seconds past its due time (a locked screen, or a hold);
                    // "late" stays the personas' one-decision-late flag.
                    entry["held"] = Math.Round(taunt.Held ?? 0, 2);
                }
                return entry;
            }).ToList();
            if (Character != null)
            {
                game["personality"] = Character.Name;
                game["emote_log"] = Character.Log.Select(entry => entry.ToString()).ToList();
                game["paces"] = m_Paces;
            }
        }
    }
}
