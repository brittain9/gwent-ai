using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using GwentAI.Sim;
using GwentGameplay;
using GwentUnity;

namespace GwentAI.Practice
{
    // Puts the rival Rivals chooses in the AI's seat and keeps the ladder
    // (RivalLedger) with GWENT_AI_RIVALS=1: the rival is chosen before the
    // AI's deck is dealt and its taste picks the deck family (Roster.Draw);
    // it wears its own look (PracticeProfiles); at the game's end the ledger
    // counts the result, the file is saved and the client's slide
    // notifications show the rating and any achievement. Arena games have no
    // rival (their decks are drafted); a casual game has one like a Practice
    // game. The rival's emotes, replies and pacing belong to the personality
    // system; the rival holds the id (Rivals.Rival.Personality) that
    // PracticeAI hands to PracticeEmotes.Begin for the game.
    //
    // Nothing here touches the game the search copies or any random stream
    // the deal, the game or the search draws from; the moves are read from
    // MoveLog, which reports the main game only. Every step that can fail is
    // logged and leaves the game as it was.
    internal static class PracticeRivals
    {
        // The first toast this long after the game's end (the results screen
        // first), the next ones this far apart, each shown this long.
        public const double FirstToast = 3;
        public const double ToastGap = 2.5;
        public const float ToastSeconds = 5;

        private static readonly Stopwatch s_Clock = Stopwatch.StartNew();
        private static readonly List<Toast> s_Toasts = new List<Toast>();
        private static RivalLedger s_Ledger;
        private static string s_LedgerPath;
        private static Game s_Current;
        private static Action<string> s_Log;

        private sealed class Toast
        {
            public double Due;
            public string Text;
            public UINotificationData.EIcon Icon;
        }

        // The game being played, or null without a rival.
        public static Game Current => s_Current;

        public sealed class Game
        {
            public readonly Rivals.Rival Rival;
            // The decks the rival plays: its archetypes when one is open, else its faction.
            public readonly Func<DeckSpec, bool> Taste;
            // The rivals the AI's decks could seat this game (RivalLedger.Apply's open).
            private readonly IList<Rivals.Rival> m_Open;
            // Its look this game; null when it could not be applied (the stock look).
            public Profiles.Look Look { get; private set; }
            private GameController m_Game;
            private EPlayerId m_Human;
            private EPlayerId m_Ai;
            private int m_Seed;
            private Action<string> m_Log;
            private readonly Dictionary<int, int> m_Plays = new Dictionary<int, int>();
            private bool m_Gold;
            private bool m_Left;
            // The game's end was counted: a second end event counts nothing.
            private bool m_Counted;
            private RivalLedger.Report m_Report;

            public Game(Rivals.Rival rival, Func<DeckSpec, bool> taste, IList<Rivals.Rival> open)
            {
                Rival = rival;
                Taste = taste;
                m_Open = open;
            }

            internal void Begin(GameController game, EPlayerId human, int seed, Action<string> log)
            {
                m_Game = game;
                m_Human = human;
                m_Ai = game.PlayerManager.GetOpponentPlayerId(human);
                m_Seed = seed;
                m_Log = log;
                Look = PracticeProfiles.Apply(game, human, Rival, log);
                MoveLog.Applied += OnMove;
                game.EventManager.OnGameEnded.CoreEvent.AddListener(OnGameEnded);
            }

            // The game is over or was left: no more moves are read.
            internal void Leave()
            {
                if (!m_Left)
                {
                    m_Left = true;
                    MoveLog.Applied -= OnMove;
                }
            }

            // The human's plays from hand by round, and whether one was a
            // gold. The leader is not a card from hand: its play counts for neither.
            private void OnMove(Move move)
            {
                try
                {
                    if (move.Player != m_Human || move.Kind != EMoveKind.Play)
                    {
                        return;
                    }
                    Card card = m_Game.CardManager.GetCard(move.CardId);
                    if (card != null && card.Template.Tier == ECardTier.Leader)
                    {
                        return;
                    }
                    int round = m_Game.RoundManager.CurrentRoundIndex + 1;
                    m_Plays[round] = (m_Plays.TryGetValue(round, out int plays) ? plays : 0) + 1;
                    m_Gold |= card != null && card.Template.Tier == ECardTier.Gold;
                }
                catch (Exception ex)
                {
                    m_Log("Rivals: a move could not be read (the game goes on): " + ex);
                }
            }

            private void OnGameEnded(EPlayerId winner, EEndGameReason reason)
            {
                Leave();
                if (m_Counted)
                {
                    return;
                }
                m_Counted = true;
                try
                {
                    RivalLedger.Facts facts = Facts(winner);
                    RivalLedger ledger = Ledger(m_Log);
                    m_Report = ledger.Apply(Rival, facts, m_Open);
                    Save(m_Log);
                    double due = s_Clock.Elapsed.TotalSeconds + FirstToast;
                    List<string> toasts = m_Report.Toasts();
                    for (int i = 0; i < toasts.Count; i++)
                    {
                        s_Toasts.Add(new Toast
                        {
                            Due = due + i * ToastGap,
                            Text = toasts[i],
                            Icon = i == 0 ? UINotificationData.EIcon.Info : UINotificationData.EIcon.Check,
                        });
                    }
                    m_Log($"Rivals: {RivalLedger.Name(facts.Result)} against {Rival.Name} ({Rival.Rating}); rating {m_Report.Before} -> {m_Report.After} " +
                          $"({m_Report.Delta:+0;-0;+0}); {m_Report.Headline()}" +
                          (m_Report.Earned.Count == 0 ? "" : "; achievements: " + string.Join(", ", m_Report.Earned.Select(earned => earned.Id).ToArray())));
                }
                catch (Exception ex)
                {
                    m_Log("Rivals: the ladder could not count this game: " + ex);
                }
            }

            private RivalLedger.Facts Facts(EPlayerId winner)
            {
                Player[] players = m_Game.PlayerManager.Players;
                int human = Array.FindIndex(players, player => player != null && player.Id == m_Human);
                int ai = Array.FindIndex(players, player => player != null && player.Id == m_Ai);
                RivalLedger.Facts facts = new RivalLedger.Facts
                {
                    Seed = m_Seed,
                    Time = DateTime.UtcNow,
                    Result = Result(winner),
                    HumanFaction = Deck(m_Human).FactionId.ToString(),
                    AiFaction = Deck(m_Ai).FactionId.ToString(),
                    AiDeck = Deck(m_Ai).Name,
                    Gold = m_Gold,
                };
                RoundInfo[] rounds = m_Game.RoundManager.Rounds.Where(round => round != null && round.Finished).ToArray();
                for (int i = 0; i < rounds.Length; i++)
                {
                    facts.Rounds.Add(new RivalLedger.Round
                    {
                        Result = Result(rounds[i].WinnerId),
                        Human = rounds[i].PlayerScores[human],
                        Ai = rounds[i].PlayerScores[ai],
                        Plays = m_Plays.TryGetValue(i + 1, out int plays) ? plays : 0,
                    });
                }
                return facts;
            }

            // From the human's seat; a round or match both sides won is a draw.
            private RivalLedger.Result Result(EPlayerId winner)
            {
                return winner == m_Human ? RivalLedger.Result.Win : winner == m_Ai ? RivalLedger.Result.Loss : RivalLedger.Result.Draw;
            }

            private BattleDeck Deck(EPlayerId id)
            {
                return m_Game.GameInstance.Settings.GetPlayerSettings(id).Deck;
            }

            // The game record's entries: the rival's id, and the human's
            // rating before and after (null for a game left without a result,
            // or one the ladder could not count).
            public void Record(Dictionary<string, object> game)
            {
                game["rival"] = Rival.Id;
                game["rating"] = m_Report == null ? null : new Dictionary<string, object>
                {
                    ["before"] = m_Report.Before,
                    ["after"] = m_Report.After,
                    ["delta"] = m_Report.Delta,
                    ["rival"] = m_Report.RivalRating,
                };
            }
        }

        // The game's rival, chosen before the AI's deck is dealt, from those
        // whose faction the installed decks offer now; null with rivals off,
        // or when no rival can play. Its own stream: no draw of the deal's.
        public static Game Choose(int seed, Roster roster, string human, Action<string> log)
        {
            if (!Rivals.Enabled)
            {
                return null;
            }
            try
            {
                RivalLedger ledger = Ledger(log);
                List<Rivals.Rival> open = Rivals.Roster.Where(rival => roster.Offers(human, deck => rival.Plays(deck.Faction))).ToList();
                Rivals.Rival chosen = Rivals.Choose(seed, open, ledger.LastRival, ledger.Met);
                if (chosen == null)
                {
                    log("Rivals: no rival plays a faction the installed decks offer; this game has none");
                    return null;
                }
                Func<DeckSpec, bool> prefers = deck => chosen.Prefers(deck.Faction, deck.Name);
                bool liked = roster.Offers(human, prefers);
                log($"Rivals: {chosen.Name} ({chosen.Personality}, {chosen.Faction}), one of {open.Count} who can play; " +
                    (liked ? "a deck it likes (" + string.Join(", ", chosen.Archetypes) + ")" : "none of the decks it likes is open, any of its faction"));
                return new Game(chosen, liked ? prefers : deck => chosen.Plays(deck.Faction), open);
            }
            catch (Exception ex)
            {
                log("Rivals: no rival this game (the deal goes on as without rivals): " + ex);
                return null;
            }
        }

        // A new Practice game: its rival (or none) takes the seat. After the
        // game's emotes and before the game record, whose game-end listener
        // then sees the rating.
        public static void Begin(Game game, GameController controller, EPlayerId human, int seed, Action<string> log)
        {
            s_Current?.Leave();
            s_Current = game;
            s_Log = log;
            // A new game: the last game's notifications not shown yet go.
            s_Toasts.Clear();
            if (game == null)
            {
                return;
            }
            try
            {
                game.Begin(controller, human, seed, log);
            }
            catch (Exception ex)
            {
                log("Rivals: the rival could not take the seat (the game goes on, unranked): " + ex);
                game.Leave();
                s_Current = null;
            }
        }

        // Each frame, on the main thread (PracticeAI.Update): the toasts that are due.
        public static void Update()
        {
            if (s_Toasts.Count == 0)
            {
                return;
            }
            double now = s_Clock.Elapsed.TotalSeconds;
            while (s_Toasts.Count > 0 && s_Toasts[0].Due <= now)
            {
                Toast toast = s_Toasts[0];
                s_Toasts.RemoveAt(0);
                try
                {
                    GwentUIManager.Instance.NotificationManager.ShowSlideNotification(new UINotificationData
                    {
                        icon = toast.Icon,
                        message = toast.Text,
                        messageIsLocKey = false,
                        durationInSec = ToastSeconds,
                    });
                }
                catch (Exception ex)
                {
                    // The rest would fail the same way: dropped, logged once.
                    s_Toasts.Clear();
                    s_Log?.Invoke("Rivals: a notification could not be shown (the ladder is saved): " + ex);
                }
            }
        }

        // The ledger, read once: GWENT_AI_RIVALS_LEDGER, or one kept for this
        // session only when the variable is unset.
        private static RivalLedger Ledger(Action<string> log)
        {
            if (s_Ledger != null)
            {
                return s_Ledger;
            }
            s_LedgerPath = Environment.GetEnvironmentVariable(Rivals.LedgerVariable);
            if (string.IsNullOrEmpty(s_LedgerPath))
            {
                s_LedgerPath = null;
                log($"Rivals: {Rivals.LedgerVariable} is not set; the ladder lasts this session only");
                s_Ledger = RivalLedger.Fresh(DateTime.UtcNow, Rivals.Roster);
                return s_Ledger;
            }
            s_Ledger = RivalLedger.Load(s_LedgerPath, DateTime.UtcNow, Rivals.Roster, log);
            log($"Rivals: ladder {s_LedgerPath}: season {s_Ledger.Season.Number} since {s_Ledger.Season.Started ?? "(no game yet)"}, " +
                $"rating {s_Ledger.Rating}, {s_Ledger.Totals.Games} games");
            return s_Ledger;
        }

        private static void Save(Action<string> log)
        {
            if (s_LedgerPath == null)
            {
                return;
            }
            try
            {
                s_Ledger.Save(s_LedgerPath);
            }
            catch (Exception ex)
            {
                log($"Rivals: the ladder could not be saved to {s_LedgerPath} (it is kept for the next game): " + ex);
            }
        }
    }
}
