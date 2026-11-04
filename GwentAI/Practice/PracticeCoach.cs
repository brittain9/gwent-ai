using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using GwentAI.Search;
using GwentAI.Sim;
using GwentGameplay;
using GwentUnity;
using HarmonyLib;
using Localization;

namespace GwentAI.Practice
{
    // Coach mode in the client (GWENT_AI_COACH=1; rules: Coach; spec and
    // test plan: the client integration). Off, PracticeAI never calls Install
    // and nothing here is patched, subscribed or allocated.
    //
    // While the human thinks in a Practice or casual game, the fair search
    // searches the human's seat: the human's open request is copied on the
    // main thread as the AI seat copies its own (PracticeAI.Seat.Start), and
    // the coach's FairAgent answers from the copy on a pool thread, through
    // its own WorkerSearch on the session's search workers. With no search
    // workers the coach is off: the engine cannot simulate on two threads in
    // one process, so it never searches here. Only the response's first step is
    // searched (the card or pass, the mulligan, the first target or choice).
    // The search is the AI's: its settings, nets, rules and iteration cap
    // at full strength (never an oracle's sight: a diagnostic oracle seat's
    // flags are cleared; never an Easy or Normal tier's cut budget or the
    // root sample's draw, Coach.Budget),
    // the belief over the roster's decks the AI may hold, and the human's own
    // memory of the AI's cards (FairAgent). It reads nothing the human cannot
    // see. Its seeds come from the game's seed (Coach.Seed); nothing here
    // draws from the dealer's or the AI's random streams.
    //
    // The coach searches only while no request of the AI's is open, and it
    // stops (WorkerSearch.Abort) when the human moves, when a request of the
    // AI's opens, when the game ends or is left, or at its hard cap. It hands
    // the workers back only once each one has reported its last roots, or
    // after the workers' grace (WorkerSearch.DoneGraceMs); the AI's search
    // waits for that hand-back. Each stop's time until the hand-back is
    // recorded (coach.yields); the client integration has the measured cost.
    //
    // The record is marked coached at once at the game's end (or when it is
    // left), before the full entry, so a coached game is never read as the
    // human's own play.
    //
    // On request (the hint key) or after the human has thought for the set
    // time, the coach's best step shows as a slide notification. At the
    // game's end a two-line summary shows, and the record gets the coach's
    // view of every human decision ("coach", added after the record is
    // written). Arena games are not coached: their opponent decks are drafted
    // and the roster belief does not model them.
    internal static class PracticeCoach
    {
        // The end toast waits for the board's end transition.
        private const int EndToastDelayMs = 1500;
        private const float HintSeconds = 6f;
        private const float SummarySeconds = 12f;
        private const float NoteSeconds = 3f;

        private static bool s_Installed;
        private static Action<string> s_Log;
        private static Func<Action<string, object>> s_Record;
        private static Func<bool> s_Arena;
        private static SearchSettings s_Settings;
        private static Belief s_Belief;
        private static WorkerSearch s_Workers;
        // The job whose search runs: the next one starts only once it is done,
        // in this game or the next (WorkerSearch.Abort and MoveCount are the
        // coach's one search's).
        private static volatile Job s_Running;
        private static UnityEngine.KeyCode s_Key;
        private static string s_KeyName;
        private static int s_HintAfterMs;
        private static int s_CapMs;
        // GWENT_AI_COACH_MS as read; the cap follows the AI's clock (Retime).
        private static int s_AskedCapMs;
        private static int s_MainThread;
        private static Game s_Game;

        // Install (PracticeAI.Install, last, only with Coach.Enabled): prior,
        // the decks the AI may play against (Roster.Prior), is the coach's
        // belief over the AI's deck; record gives the current game's record
        // writer (GameRecord.Add) or null; arena tells whether the current
        // game is an arena match. A failure here leaves Practice without the
        // coach and is logged.
        public static void Install(HarmonyLib.Harmony harmony, Action<string> log, List<DeckSpec> prior, Func<Action<string, object>> record, Func<bool> arena)
        {
            if (s_Installed || !Coach.Enabled)
            {
                return;
            }
            try
            {
                s_Log = log;
                s_Record = record;
                s_Arena = arena;
                Coach.Options options = Coach.Read(Environment.GetEnvironmentVariable);
                foreach (string problem in options.Problems)
                {
                    log("Coach: " + problem);
                }
                s_Key = Key(options.Key, log);
                s_KeyName = s_Key.ToString();
                s_HintAfterMs = options.HintAfterMs;
                SearchSettings ai = PracticeAI.Settings;
                s_AskedCapMs = options.CapMs;
                s_Settings = Settings(ai);
                Retime(ai);
                s_Belief = PracticeAI.DefaultBelief(prior);
                List<string> endpoints = WorkerSearch.Endpoints();
                if (endpoints.Count == 0)
                {
                    log("Coach: off: no search workers (the coach never searches in the client process)");
                    return;
                }
                s_Workers = new WorkerSearch(endpoints, s_Settings, s_Belief, prior, log);
                s_MainThread = Thread.CurrentThread.ManagedThreadId;
                MoveLog.Applied += OnMove;
                try
                {
                    // After PracticeAI's own postfix, which seeds the game and opens its record.
                    harmony.Patch(AccessTools.Method(typeof(GameController), nameof(GameController.SetupHumanVsAI)),
                        postfix: new HarmonyMethod(typeof(PracticeCoach), nameof(SetupHumanVsAIPostfix)) { priority = Priority.Low });
                }
                catch
                {
                    MoveLog.Applied -= OnMove;
                    throw;
                }
                s_Installed = true;
                log($"Coach: on; the hint key is {s_KeyName}" + (s_HintAfterMs > 0 ? $", and the hint shows by itself after {s_HintAfterMs / 1000.0:0.#} s of thinking" : "") +
                    $"; up to {s_Settings.Iterations} iterations and at most {s_CapMs} ms per decision" +
                    (s_Settings.Iterations != ai.Iterations ? $" (full strength, beside the {PracticeAI.Tier?.Name} tier's {ai.Iterations})" : "") + ", " +
                    $"on {s_Workers.Count} search workers; belief over {prior.Count} roster decks; arena games are not coached");
            }
            catch (Exception ex)
            {
                s_Workers = null;
                log("Coach: not installed (Practice plays without it): " + ex);
            }
        }

        // The AI's search settings with a clock the coach can stop: no work
        // budget (its checkpoints would wait for every worker), the AI's
        // budget at full strength (Coach.Budget: never a tier's cut budget or
        // the root sample's draw); the clock and the cap are Retime's.
        private static SearchSettings Settings(SearchSettings ai)
        {
            SearchSettings settings = ai.Clone();
            settings.WorkBudgetMs = 0;
            // The human's view only: a diagnostic oracle seat's sight is never the coach's.
            settings.Oracle = settings.HandOracle = settings.ListOracle = false;
            TierBudget budget = TeacherBudget(ai);
            settings.Iterations = budget.Iterations;
            settings.RootSample = budget.RootSample;
            return settings;
        }

        private static TierBudget TeacherBudget(SearchSettings ai)
        {
            return Coach.Budget(PracticeAI.Tier, new TierBudget
            {
                ThinkMs = ai.TimeBudgetMs, Iterations = ai.Iterations, Extend = ai.Extend, RootSample = ai.RootSample,
            }, PracticeAI.Iterations());
        }

        // The AI's clock as the game starts (the settings page sets it at the
        // next game's start, PracticeAI's postfix): the coach's clock and cap
        // follow it, unscaled by a tier below full strength (Coach.Budget),
        // or the coach's cap for an AI without a clock. Main thread, after
        // the left game's search was told to stop (it may still be finishing;
        // it reads the new clock, as the AI's settings are rewritten in place
        // at the same point).
        private static void Retime(SearchSettings ai)
        {
            int clock = TeacherBudget(ai).ThinkMs;
            s_CapMs = Coach.Cap(s_AskedCapMs, clock, ai.Extend);
            s_Settings.TimeBudgetMs = clock > 0 ? clock : s_CapMs;
        }

        // The hint delay at a game's start: GWENT_AI_COACH_HINT_S as Coach.Read takes it, which the settings
        // page changes between games (ModSettings.CoachHint); logged when it changes. Main thread.
        private static int HintAfter()
        {
            int ms = Coach.Read(Environment.GetEnvironmentVariable).HintAfterMs;
            if (ms != s_HintAfterMs)
            {
                s_HintAfterMs = ms;
                s_Log(ms > 0 ? $"Coach: the hint shows by itself after {ms / 1000.0:0.#} s of thinking from this game on" : "Coach: the hint shows only on its key from this game on");
            }
            return ms;
        }

        private static UnityEngine.KeyCode Key(string name, Action<string> log)
        {
            try
            {
                return (UnityEngine.KeyCode)Enum.Parse(typeof(UnityEngine.KeyCode), name, true);
            }
            catch (Exception)
            {
                log($"Coach: {Coach.KeyVariable}={name} is not a key name (UnityEngine.KeyCode); {Coach.DefaultKey} asks for a hint");
                return (UnityEngine.KeyCode)Enum.Parse(typeof(UnityEngine.KeyCode), Coach.DefaultKey);
            }
        }

        // Answers only the response's first step with a search; later steps
        // take their first legal step (the coach reads the first step's root).
        private sealed class CoachAgent : FairAgent
        {
            public int Before;

            public CoachAgent(SearchSettings settings, Belief belief, ISearch search) : base(settings, belief, checkFairness: false, search)
            {
            }

            protected override bool SkipSearch => Stats.Count > Before;
        }

        private sealed class Game
        {
            public GameController Live;
            public EPlayerId Human;
            public EPlayerId Ai;
            public int Seed;
            public Action<string, object> Record;
            public string Context;
            public CoachAgent Agent;
            // The cap and the clock of this game's searches (Retime).
            public int CapMs;
            public int TimeBudgetMs;
            // This game's hint delay (HintAfter; 0: the key only).
            public int HintAfterMs;
            public readonly List<Coach.Decision> Decisions = new List<Coach.Decision>();
            public readonly List<double> Yields = new List<double>();
            public Job Job;
            // The human's open request as last seen, and since when.
            public ARequestAction Seen;
            public int SeenId;
            public Stopwatch SeenClock;
            // The last request a job started for (or was skipped for).
            public ARequestAction Tried;
            public int TriedId;
            public bool Ended;
            public bool Left;
            public bool Closed;
            public readonly Stopwatch EndClock = new Stopwatch();
            public string[] Toast;
            public bool Toasted;
            public string Error;
        }

        // One coached request.
        private sealed class Job
        {
            public ARequestAction Request;
            public int RequestId;
            public ERequestType Type;
            public int Round;
            public int MoveIndex;
            public int Legal;
            // No search: one legal first step.
            public bool Skipped;
            public Playout Snapshot;
            public ARequestAction Copy;
            public Player Seat;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public int CapMs;
            // Why the coach stopped before its own rule did (main thread).
            private volatile string m_Stop;
            private volatile bool m_CapHit;
            // A hint asked on the key: the search stops this many ms after its
            // start (0: none), and whether that stopped it.
            private volatile int m_HintStopMs;
            private volatile bool m_HintHit;
            public Stopwatch YieldClock;
            public volatile bool Done;
            public SearchedDecision Decision;
            public Exception Error;
            public double SearchMs;
            public double? YieldMs;
            public string FreedAt;
            public bool Finished;
            // The human's first move of the response (main thread).
            public Move HumanMove;
            public string HumanKey;
            public string HumanText;
            public string HumanMoveText;
            public double? HumanMs;
            // The hint: how it was asked, when it showed and what it said.
            public string HintTrigger;
            public double? HintMs;
            public string HintText;
            public string BestText;

            public string StopReason => m_Stop;

            public bool For(ARequestAction request)
            {
                return request != null && request == Request && request.Id == RequestId;
            }

            // Main thread: the first reason stops the search.
            public void Stop(string reason)
            {
                if (m_Stop != null || Done)
                {
                    return;
                }
                YieldClock = Stopwatch.StartNew();
                m_Stop = reason;
            }

            // Main thread: the human asked for the hint; the search ends soon.
            public void HintAsked()
            {
                m_HintStopMs = (int)Math.Max(Clock.ElapsedMilliseconds, Coach.HintMinMs);
            }

            // The search thread's question, many times a second.
            public bool ShouldStop()
            {
                if (m_Stop != null)
                {
                    return true;
                }
                long elapsed = Clock.ElapsedMilliseconds;
                if (elapsed >= CapMs)
                {
                    m_CapHit = true;
                    return true;
                }
                if (m_HintStopMs > 0 && elapsed >= m_HintStopMs)
                {
                    m_HintHit = true;
                    return true;
                }
                return false;
            }

            // A stopped search may end without roots (OperationCanceledException):
            // no failure. Any other exception, or no workers to search on, is one.
            public bool Failed => Error != null && !(Error is OperationCanceledException && (m_Stop != null || m_CapHit || m_HintHit));

            // Why the search ended: a failure, the stop's reason, the cap, the hint, or its own rule.
            public string Outcome => Failed ? "error" : m_Stop ?? (m_CapHit ? "cap" : m_HintHit ? "hint" : "budget");
        }

        private static ISearch Search => s_Workers;

        // The record's coach mark, written at once on the main thread (the game's
        // end, a left game) or after a failed close: a coached game is never read
        // as the human's own play, whatever becomes of the full entry.
        private static void Mark(Game game, string end, string error)
        {
            game.Record?.Invoke("coach", new Dictionary<string, object>
            {
                ["schema"] = Coach.Schema,
                ["on"] = true,
                ["end"] = end,
                ["error"] = error,
            });
        }

        private static void SetupHumanVsAIPostfix(GameController __instance, EPlayerId humanPlayerID)
        {
            if (!__instance.IsMainController)
            {
                return;
            }
            try
            {
                Game left = s_Game;
                s_Game = null;
                if (left != null && !left.Ended)
                {
                    left.Left = true;
                    // PracticeAI's postfix wrote the left game's record (abandoned) first.
                    Mark(left, "pending", null);
                    left.Job?.Stop("left");
                    TryClose(left);
                }
                if (s_Arena != null && s_Arena())
                {
                    s_Log("Coach: off in this arena game");
                    return;
                }
                Retime(PracticeAI.Settings);
                Game game = new Game
                {
                    Live = __instance,
                    Human = humanPlayerID,
                    Ai = __instance.PlayerManager.GetOpponentPlayerId(humanPlayerID),
                    // PracticeAI's postfix began the live game with its seed.
                    Seed = LiveGame.Current?.Seed ?? 0,
                    // The coach's searches on the workers (WorkerSearch: game id / seat).
                    Context = (LiveGame.Current?.Id ?? "none") + "/" + humanPlayerID,
                    Record = s_Record?.Invoke(),
                    Agent = new CoachAgent(s_Settings, s_Belief, Search),
                    CapMs = s_CapMs,
                    TimeBudgetMs = s_Settings.TimeBudgetMs,
                    HintAfterMs = HintAfter(),
                };
                // After the record's own listener (PracticeAI's postfix ran
                // first), so the record is written when the coach adds to it.
                __instance.EventManager.OnGameEnded.CoreEvent.AddListener((winner, reason) => OnGameEnded(game));
                s_Game = game;
            }
            catch (Exception ex)
            {
                s_Log("Coach: not set up for this game (it plays without the coach): " + ex);
            }
        }

        private static void OnGameEnded(Game game)
        {
            try
            {
                game.Ended = true;
                game.EndClock.Start();
                // The record's own listener ran first, so the record is written.
                Mark(game, "pending", null);
                game.Job?.Stop("ended");
                TryClose(game);
            }
            catch (Exception ex)
            {
                Failed(game, ex);
            }
        }

        // Each frame, on the main thread (PracticeAI.Update).
        public static void Update()
        {
            Game game = s_Game;
            if (game == null)
            {
                return;
            }
            try
            {
                Tick(game);
            }
            catch (Exception ex)
            {
                Failed(game, ex);
            }
        }

        private static void Tick(Game game)
        {
            if (game.Ended)
            {
                TryClose(game);
                if (game.Toast != null && !game.Toasted && game.EndClock.ElapsedMilliseconds >= EndToastDelayMs)
                {
                    game.Toasted = true;
                    Show(string.Join("\n", game.Toast), SummarySeconds);
                }
                return;
            }
            GameController live = game.Live;
            ARequestAction open = Open(live, game.Human);
            bool aiBusy = Open(live, game.Ai) != null;
            if (open != game.Seen || (open != null && open.Id != game.SeenId))
            {
                game.Seen = open;
                game.SeenId = open?.Id ?? 0;
                game.SeenClock = open == null ? null : Stopwatch.StartNew();
            }
            Job job = game.Job;
            if (job != null && !job.Done)
            {
                if (aiBusy)
                {
                    job.Stop("ai");
                }
                else if (!job.For(open))
                {
                    job.Stop("closed");
                }
            }
            if (job != null && job.Done && !job.Finished && (job.HumanMove != null || !job.For(open)))
            {
                Finish(game, job);
            }
            if (open != null && !aiBusy && (job == null || job.Done) && s_Running == null && !(open == game.Tried && open.Id == game.TriedId) && Ready(live, open, game.Human))
            {
                job = Start(game, open);
            }
            bool pressed = UiReady && UnityEngine.Input.GetKeyDown(s_Key);
            if (open != null && job != null && job.For(open) && job.HumanMove == null)
            {
                Hint(game, job, pressed);
            }
            else if (pressed)
            {
                Show(aiBusy ? "Coach: your opponent is thinking" : open == null ? "Coach: no decision of yours is open" : Coach.ThinkingText, NoteSeconds);
            }
        }

        private static void Hint(Game game, Job job, bool pressed)
        {
            if (job.Skipped)
            {
                if (pressed)
                {
                    Show("Coach: only one choice here", NoteSeconds);
                }
                return;
            }
            if (job.HintTrigger == null)
            {
                if (pressed)
                {
                    job.HintTrigger = "key";
                    if (!job.Done)
                    {
                        job.HintAsked();
                        Show(Coach.ThinkingText, NoteSeconds);
                    }
                }
                else if (game.HintAfterMs > 0 && game.SeenClock != null && game.SeenClock.ElapsedMilliseconds >= game.HintAfterMs)
                {
                    job.HintTrigger = "timer";
                }
            }
            if (job.HintTrigger == null || job.HintMs != null || !job.Done)
            {
                return;
            }
            SearchResult result = job.Decision?.Result;
            RootStat best = result?.Root.FirstOrDefault();
            bool passWins = result?.Source == Ismcts.PassWinSource;
            job.BestText = job.BestText ?? BestText(game, job);
            job.HintText = best == null ? "Coach: no suggestion for this decision" :
                Coach.HintText(job.BestText ?? best.Key, best.Visits > 0 ? best.Mean : (double?)null, passWins);
            job.HintMs = game.SeenClock?.Elapsed.TotalMilliseconds ?? 0;
            Show(job.HintText, HintSeconds);
        }

        // The human's open request, or the AI's.
        private static ARequestAction Open(GameController live, EPlayerId player)
        {
            foreach (ARequestAction request in live.RequestManager.Requests)
            {
                if (request.TargetPlayer == player && !request.Expired)
                {
                    return request;
                }
            }
            return null;
        }

        // As the AI seat waits (PracticeAI.Seat.Start): queued actions
        // applied, and a play request the player may act on.
        private static bool Ready(GameController live, ARequestAction request, EPlayerId human)
        {
            if (!Replay.Settled(live))
            {
                return false;
            }
            BattleRestrictions restrictions = live.PlayerManager.GetPlayer(human).Restrictions;
            return !(request is RequestPlayCardAction) || restrictions.CanMakePlayableAction || restrictions.ForcePass;
        }

        private static Job Start(Game game, ARequestAction request)
        {
            game.Tried = request;
            game.TriedId = request.Id;
            GameController live = game.Live;
            Job job = new Job
            {
                Request = request,
                RequestId = request.Id,
                Type = request.GetRequestType(),
                Round = live.RoundManager.CurrentRoundIndex + 1,
                MoveIndex = LiveGame.Current?.Moves.Count ?? 0,
                CapMs = game.CapMs,
            };
            game.Job = job;
            job.Snapshot = Playout.Clone(live, (players, id) => new Player(players, id), s_Settings.CloneExact);
            job.Copy = job.Snapshot.Game.RequestManager.Requests.First(open => open.Id == request.Id && open.TargetPlayer == game.Human);
            job.Seat = job.Snapshot.Game.PlayerManager.GetPlayer(game.Human);
            List<GameAction> legal = Actions.Legal(job.Copy, job.Seat, new List<string>(), s_Settings.GroupPlays, neighbourSlots: s_Settings.NeighbourSlots);
            Actions.RemoveEarlyPass(legal, job.Seat, s_Settings);
            job.Legal = legal.Count;
            if (legal.Count < 2)
            {
                job.Skipped = true;
                job.Finished = true;
                job.Done = true;
                return job;
            }
            // The position holds the moves so far, as the AI seat sets it.
            s_Workers.MoveCount = job.MoveIndex;
            s_Running = job;
            ThreadPool.QueueUserWorkItem(_ => Run(game, job));
            return job;
        }

        // On a pool thread: the coach's search of the job's first step.
        private static void Run(Game game, Job job)
        {
            try
            {
                s_Workers.Abort = job.ShouldStop;
                CoachAgent agent = game.Agent;
                agent.Before = agent.Stats.Count;
                agent.OnDecision = decision => job.Decision = decision;
                agent.Respond(job.Snapshot.Game, job.Seat, job.Copy, decision => Coach.Seed(game.Seed, decision));
            }
            catch (Exception ex)
            {
                job.Error = ex;
            }
            finally
            {
                job.SearchMs = job.Clock.Elapsed.TotalMilliseconds;
                job.FreedAt = DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
                if (job.YieldClock != null)
                {
                    job.YieldMs = job.YieldClock.Elapsed.TotalMilliseconds;
                }
                job.Done = true;
                s_Running = null;
                TryClose(game);
            }
        }

        // The human's moves (MoveLog, main thread, before the engine applies
        // them): the first one answering the coached request is the human's
        // choice, and the coach stops.
        private static void OnMove(Move move)
        {
            Game game = s_Game;
            if (game == null || game.Ended || move.Player != game.Human)
            {
                return;
            }
            try
            {
                Job job = game.Job;
                if (job == null || job.Skipped || job.HumanMove != null || job.Request.Expired || job.Request.Id != job.RequestId ||
                    !game.Live.RequestManager.Requests.Contains(job.Request) || !move.Answers(job.Type))
                {
                    return;
                }
                job.HumanMove = move;
                job.HumanMs = game.SeenClock?.Elapsed.TotalMilliseconds;
                job.HumanMoveText = MoveLog.Describe(game.Live, move);
                Player human = game.Live.PlayerManager.GetPlayer(game.Human);
                GameAction step = Chosen(job.Request, human, move);
                if (step != null)
                {
                    job.HumanKey = s_Settings.GroupPlays && step.Kind == OptionKind.Play ? Coach.CardKeyOfPlay(step.Key) : step.Key;
                    job.HumanText = Text(step, game.Human, null, move.Kind == EMoveKind.Play ? move.Position : (CardPosition?)null);
                }
                job.Stop("human");
            }
            catch (Exception ex)
            {
                Failed(game, ex);
            }
        }

        // The legal first step the human's move takes: the same move, or for
        // a play the same card (the human may place it inside a row, where
        // the search lists the row's ends).
        private static GameAction Chosen(ARequestAction request, Player human, Move move)
        {
            List<GameAction> legal = Actions.Legal(request, human, new List<string>(), groupPlays: false, neighbourSlots: s_Settings.NeighbourSlots);
            return legal.Find(step => step.Move != null && Same(step.Move, move)) ??
                   (move.Kind == EMoveKind.Play ? legal.Find(step => step.Move != null && step.Move.Kind == EMoveKind.Play && step.Move.CardId == move.CardId) : null);
        }

        private static bool Same(Move a, Move b)
        {
            if (a.Kind != b.Kind || a.CardId != b.CardId)
            {
                return false;
            }
            switch (a.Kind)
            {
                case EMoveKind.Play:
                    return a.Position.PlayerId == b.Position.PlayerId && a.Position.Location == b.Position.Location && a.Position.Index == b.Position.Index;
                case EMoveKind.TargetRow:
                case EMoveKind.UntargetRow:
                    return a.Position.PlayerId == b.Position.PlayerId && a.Position.Location == b.Position.Location;
                default:
                    return true;
            }
        }

        // A done job's entry in the game's decisions.
        private static void Finish(Game game, Job job)
        {
            lock (game)
            {
                if (job.Finished)
                {
                    return;
                }
                job.Finished = true;
            }
            if (job.Failed && game.Error == null)
            {
                game.Error = job.Error.GetType().Name + ": " + job.Error.Message;
                s_Log("Coach: a search failed (the game goes on): " + job.Error);
            }
            Coach.Decision decision = new Coach.Decision
            {
                Round = job.Round,
                Request = job.Type.ToString(),
                MoveIndex = job.MoveIndex,
                Legal = job.Legal,
                HumanKey = job.HumanKey,
                HumanText = job.HumanText,
                HumanMove = job.HumanMoveText,
                HumanMs = job.HumanMs,
                SearchMs = job.SearchMs,
                YieldMs = job.YieldMs,
                FreedAt = job.FreedAt,
                Stop = job.Outcome,
                Hint = job.HintMs == null ? null : job.HintTrigger,
                HintMs = job.HintMs,
                HintText = job.HintText,
            };
            SearchedDecision searched = job.Decision;
            if (searched != null)
            {
                SearchResult result = searched.Result;
                decision.PassWins = result.Source == Ismcts.PassWinSource;
                decision.Source = result.Source;
                decision.BestNext = result.Next?.Key;
                decision.Steps = result.Root.Select(root => new Coach.Root
                {
                    Key = root.Key,
                    Visits = root.Visits,
                    Mean = root.Mean,
                    Error = root.Visits < 2 || double.IsInfinity(root.MeanVariance) ? (double?)null : Math.Sqrt(root.MeanVariance),
                }).ToList();
                decision.Visits = searched.Stat.Visits;
                decision.Value = searched.Stat.Visits > 0 ? searched.Stat.Value : (double?)null;
                decision.Iterations = result.Iterations;
                decision.BestText = job.BestText ?? BestText(game, job);
            }
            Coach.Judge(decision);
            lock (game)
            {
                decision.Index = game.Decisions.Count;
                game.Decisions.Add(decision);
                if (job.YieldMs != null)
                {
                    game.Yields.Add(job.YieldMs.Value);
                }
            }
            Coach.Root best = decision.Best;
            Coach.Root human = decision.Human;
            s_Log($"Coach: decision {decision.Index}, round {decision.Round} {decision.Request}: best {(best == null ? decision.PassWins ? "pass (wins the match)" : "none" : $"{best.Key} {best.Mean:F3} ({best.Visits} visits)")}, " +
                  $"human {decision.HumanKey ?? "unmatched"}{(human == null ? "" : $" {human.Mean:F3} ({human.Visits} visits)")}: {Coach.Name(decision.Verdict)}; " +
                  $"search {decision.SearchMs:F0} ms ({decision.Stop}){(job.YieldMs == null ? "" : $", workers free {job.YieldMs:F0} ms after the stop")}");
        }

        // Closes an ended or left game once its last search is done: its
        // last decision, its summary, the record's entry and the end toast.
        // From the main thread or the search thread, whichever is last.
        private static void TryClose(Game game)
        {
            Job job = game.Job;
            if (!(game.Ended || game.Left) || game.Closed || (job != null && !job.Done))
            {
                return;
            }
            lock (game)
            {
                if (game.Closed)
                {
                    return;
                }
                game.Closed = true;
            }
            try
            {
                if (job != null && !job.Finished)
                {
                    Finish(game, job);
                }
                Coach.Summary summary = Coach.Summarize(game.Decisions);
                Dictionary<string, object> coach = new Dictionary<string, object>
                {
                    ["schema"] = Coach.Schema,
                    ["on"] = true,
                    ["key"] = s_KeyName,
                    ["hint_after_s"] = game.HintAfterMs / 1000.0,
                    ["cap_ms"] = game.CapMs,
                    ["context"] = game.Context,
                    ["search"] = new Dictionary<string, object>
                    {
                        ["iterations"] = s_Settings.Iterations,
                        ["time_budget_ms"] = game.TimeBudgetMs,
                        ["extend"] = s_Settings.Extend,
                        ["workers"] = s_Workers.Count,
                    },
                    ["end"] = game.Ended ? "game" : "left",
                    ["decisions"] = game.Decisions.Select(decision => decision.Record()).ToList(),
                    ["summary"] = summary.Record(),
                    ["yields"] = Coach.Yields(game.Yields),
                    ["error"] = game.Error,
                };
                game.Record?.Invoke("coach", coach);
                s_Log($"Coach: game over: {summary.Lines[0]} / {summary.Lines[1]}; {game.Yields.Count} stops, the workers free at most {(game.Yields.Count == 0 ? 0 : game.Yields.Max()):F0} ms after one");
                if (game.Ended)
                {
                    game.Toast = summary.Lines;
                }
            }
            catch (Exception ex)
            {
                Mark(game, game.Ended ? "game" : "left", ex.GetType().Name + ": " + ex.Message);
                Failed(game, ex);
            }
        }

        // The coach's best step as the hint and the summary say it, read
        // from the copy once its search is done.
        private static string BestText(Game game, Job job)
        {
            SearchResult result = job.Decision?.Result;
            RootStat best = result?.Root.FirstOrDefault();
            if (best == null)
            {
                return null;
            }
            GameAction step = Actions.Legal(job.Copy, job.Seat, new List<string>(), s_Settings.GroupPlays, neighbourSlots: s_Settings.NeighbourSlots)
                .Find(candidate => candidate.Key == best.Key);
            return step == null ? null : Text(step, game.Human, result.Next?.Key, null);
        }

        // What a step reads as. next: the position step under a card step;
        // at: where the human placed a card.
        private static string Text(GameAction step, EPlayerId human, string next, CardPosition? at)
        {
            string kind = EnumName<OptionKind>.Of(step.Kind).ToLowerInvariant();
            string card = step.Card == null ? null : CardName(step.Card);
            string row = null;
            if (at != null)
            {
                row = Coach.Row(at.Value.PlayerId == human, EnumName<ELocation>.Of(at.Value.Location));
            }
            else if (step.Kind == OptionKind.Play || step.Kind == OptionKind.Row)
            {
                row = Coach.Row(step.Side == human, EnumName<ELocation>.Of(step.Location));
            }
            else if (step.Kind == OptionKind.Card && next != null)
            {
                // "play <card> <owner> <row> <index>"
                string[] words = next.Split(' ');
                if (words.Length >= 4)
                {
                    row = Coach.Row(words[2] == EnumName<EPlayerId>.Of(human), words[3]);
                }
            }
            return Coach.StepText(kind, card, row);
        }

        // The card's name in the client's language on the main thread with a
        // client UI; otherwise its template's debug name.
        private static string CardName(Card card)
        {
            if (UiReady)
            {
                try
                {
                    string name = LocalizationManager.Instance.GetTranslationText(card.Template.Id + "_name");
                    if (!string.IsNullOrEmpty(name))
                    {
                        return name;
                    }
                }
                catch (Exception)
                {
                    // The debug name below.
                }
            }
            return card.Template.DebugName;
        }

        // A client UI on this thread: never in the headless host, never off
        // the main thread.
        private static bool UiReady => Thread.CurrentThread.ManagedThreadId == s_MainThread && GwentUIManager.Instance != null;

        private static void Show(string text, float seconds)
        {
            if (!UiReady)
            {
                return;
            }
            UINotificationsPanel panel = GwentUIManager.Instance.NotificationManager;
            if (panel == null)
            {
                return;
            }
            panel.ShowSlideNotification(new UINotificationData
            {
                icon = UINotificationData.EIcon.Info,
                priority = UINotificationData.EPriority.High,
                message = text,
                messageIsLocKey = false,
                durationInSec = seconds,
            }, allowDuplicates: true);
        }

        private static void Failed(Game game, Exception ex)
        {
            if (game.Error == null)
            {
                game.Error = ex.GetType().Name + ": " + ex.Message;
                s_Log("Coach failed (the game goes on): " + ex);
            }
        }
    }
}
