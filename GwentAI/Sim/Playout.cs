using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using GwentAI.Search;
using GwentCore;
using GwentGameplay;

namespace GwentAI.Sim
{
    // A private copy of a live game, played forward without touching the
    // original. The copy's players are synchronous (RandomPlayers unless
    // given), so one Update() call runs as far as the rules allow.
    public class Playout
    {
        public readonly GameController Game;
        public EPlayerId Winner { get; private set; }
        public bool Ended { get; private set; }
        public int Updates { get; private set; }
        private bool m_Stopped;

        // Ends a run early, as a search does at its evaluation horizon.
        public void Stop()
        {
            m_Stopped = true;
        }

        private Playout(GameController game)
        {
            Game = game;
        }

        public static Playout Clone(GameController source, Random random)
        {
            return Clone(source, (players, id) => new RandomPlayer(players, id, random));
        }

        // A copy whose seats are the factory's synchronous players. exact:
        // repair the copy gaps RepairCopy leaves too (RepairCopyExact), as
        // GWENT_CLONE_EXACT=1 does for every copy in the process; a search
        // passes its agent's SearchSettings.CloneExact (:cx).
        public static Playout Clone(GameController source, Func<PlayerManager, EPlayerId, Player> seat, bool exact = false)
        {
            GameController clonedGame;
            // The client's targeting-history Copy reverses its list mapping and
            // clears the source. Intercept it before Clone, not in a later repair.
            using (exact || CloneExact ? HistoryCopyExact.Begin() : null)
            {
                clonedGame = source.Clone();
            }
            Playout playout = new Playout(clonedGame);
            GameController game = playout.Game;
            PlayerManager players = game.PlayerManager;
            for (int i = 0; i < players.Players.Length; i++)
            {
                Player cloned = players.Players[i];
                Player player = seat(players, cloned.Id);
                player.Copy(cloned, game);
                player.Restrictions.Copy(cloned.Restrictions, game);
                player.Restrictions.SetEnabledActions(AllActions);
                players.Players[i] = player;
            }
            // The copy inherits the original's pause requests but not the
            // TimeManager timers that release them (TimeManager.Copy copies
            // nothing), so a presentation delay such as the one after both
            // players pass would hold the copy forever. A copy presents
            // nothing; release them without calling back into the original's
            // requesters.
            foreach (PauseRequest pause in game.PauseRequests.ToArray())
            {
                game.PopPause(pause.Requester);
            }
            // The client's battle view closes this gate while it animates
            // and reopens it on the main game only; a copy made meanwhile
            // would never pass its next state change.
            game.CanAdvanceState = true;
            RepairCopy(source, game);
            if (exact || CloneExact)
            {
                RepairCopyExact(source, game);
            }
            AfterClone?.Invoke(source, game);
            playout.Game.EventManager.OnGameEnded.CoreEvent.AddListener(playout.OnGameEnded);
            return playout;
        }

        // The client's UI switches the local (human) player's actions on and
        // off with the turn (BattleRestrictions.SetEnabledActions), and no UI
        // runs in a copy to switch them back on: a copy made during the AI's
        // turn left the human's seat unable to play or pass, so every
        // simulated game stalled at the human's next turn. Rules restrict
        // through ForceDisable, which the copy keeps.
        private static readonly EPlayerAction AllActions =
            Enum.GetValues(typeof(EPlayerAction)).Cast<EPlayerAction>().Aggregate((EPlayerAction)0, (all, action) => all | action);

        // Engine gaps in GameController.Copy, most of which the stock AI never
        // hits because it never copies a game while an ability waits on a
        // player:
        // - ActionManager.Copy shares the original's pool of action objects,
        //   which is not thread-safe; a copy simulated on another thread
        //   (Practice, the stock search) races the live game over it. Each
        //   copy gets its own pool.
        // - PlayStack.Copy copies nothing (it loops over its own, just
        //   cleared, list), losing cards queued to be played from the deck or
        //   graveyard.
        // - Requests are copied before the abilities, so a request raised by
        //   an ability (targets, choices, a mulligan effect) finds no ability
        //   instance to link to. Answering it then never resumes the ability,
        //   and the copy stalls. Each is linked to the copy's instance of its
        //   original's ability.
        // - RequestLocationTargetsAction does not copy its rows, so the copy
        //   offers no valid row. They are copied onto the copy's board.
        // - RequestMulliganAction does not copy its blacklist (templates
        //   already mulliganed, which may not be drawn again). It is copied;
        //   Belief clears the opponent's, which their seat cannot see.
        private static readonly FieldInfo s_ActionPool = AccessTools.Field(typeof(ActionManager), "m_ActionPool");
        private static readonly FieldInfo s_Blacklist = AccessTools.Field(typeof(RequestMulliganAction), "m_BlacklistedTemplates");

        private static void RepairCopy(GameController source, GameController copy)
        {
            s_ActionPool.SetValue(copy.ActionManager, new Dictionary<Type, Stack<AAction>>());
            copy.PlayStack.PlayStackEntries.Clear();
            copy.PlayStack.PlayStackEntries.AddRange(source.PlayStack.PlayStackEntries);
            BoardManager board = copy.CardManager.BoardManager;
            foreach (ARequestAction request in copy.RequestManager.Requests)
            {
                ARequestAction original = source.RequestManager.Requests.Find(other => other.Id == request.Id && other.PlayerId == request.PlayerId &&
                                                                                       other.TargetPlayer == request.TargetPlayer);
                if (original is RequestMulliganAction mulligan)
                {
                    ((HashSet<int>)s_Blacklist.GetValue(request)).UnionWith((HashSet<int>)s_Blacklist.GetValue(mulligan));
                }
                if (original is RequestLocationTargetsAction rows)
                {
                    RequestLocationTargetsAction copied = (RequestLocationTargetsAction)request;
                    copied.ValidTargets.Clear();
                    copied.ValidTargets.AddRange(rows.ValidTargets.Select(row => board.GetLocation(row.PlayerId, row.Loc)));
                    copied.SelectedTargets.Clear();
                    copied.SelectedTargets.AddRange(rows.SelectedTargets.Select(row => board.GetLocation(row.PlayerId, row.Loc)));
                }
                PropertyInfo property = request.GetType().GetProperty("AbilityInstance", BindingFlags.Public | BindingFlags.Instance);
                if (property == null)
                {
                    continue;
                }
                AbilityInstance ability = original == null ? null : (AbilityInstance)property.GetValue(original, null);
                if (ability != null)
                {
                    // The setter is private to the declaring base class.
                    property.DeclaringType.GetProperty(property.Name).GetSetMethod(true)
                        .Invoke(request, new object[] { copy.AbilityManager.Find(ability.Id) });
                }
            }
        }

        // GWENT_CLONE_EXACT=1 (default off; the search design
        // section 3.6): the copy gaps RepairCopy leaves, repaired too, so a
        // copy's state dump (StateDump) equals its source's. Off, copies are
        // the ones every default player so far searched on. The agent flag :cx
        // (SearchSettings.CloneExact) turns it on for one agent's copies only,
        // so both can play in one process.
        public const string CloneExactVariable = "GWENT_CLONE_EXACT";
        public static readonly bool CloneExact = Environment.GetEnvironmentVariable(CloneExactVariable) == "1";

        // Called with the source and the finished copy, before the copy plays:
        // the clone audit (headless host --self-test clone-exact) compares
        // their state dumps here.
        public static Action<GameController, GameController> AfterClone;

        private static readonly MethodInfo s_SetTriggerInfo = AccessTools.PropertySetter(typeof(AbilityInstance), nameof(AbilityInstance.TriggerInfo));
        private static readonly MethodInfo s_SetBeingPlayed = AccessTools.PropertySetter(typeof(Card), nameof(Card.IsBeingPlayed));

        // The gaps of section 2.7 that RepairCopy does not repair:
        // - 8: ListExt.MapReferences(List<Location>) clears its list and then
        //   loops to the cleared count, so BattleRestrictions.ForcePlayLocations
        //   and ForcedSelectionOptions.ValidLocations are empty in every copy.
        //   They are mapped from the source's lists onto the copy's board.
        // - 9: Player.Copy does not copy HasMadeInitialMoveForCurrentTurn.
        // - 10: AbilityInstance.Clone clones its own TriggerInfo, so instances
        //   that shared one info (one trigger firing several passives) hold
        //   distinct infos in the copy, and AbortForAll/AbortForAbility, which
        //   compare infos by reference, abort nothing there. The copy's
        //   instances are regrouped onto one clone per source info.
        // - 12 (found by the clone audit, 2026-10-14): Card.Copy does not copy
        //   IsBeingPlayed, so a card on the execution stack being played is
        //   seen by its new owner's side (Card.IsVisibleTo) and pops as moved,
        //   not played (PopCardFromExecutionStackAction), in the copy.
        // - 13 (found by the native engine's M4 identity check, 2026-10-18):
        //   CardManager.Copy (:58) sets the copy's AllCards only after
        //   AllCards.CloneState returns, and Card.Copy (:232-235) clones the
        //   card's PersistentVariables inside that loop, so CardVar.CopyContent
        //   and CardListVar.CopyListContent look each card up in the copy's
        //   still empty AllCards (new Card[64]) and keep null. A copy made while
        //   such a variable holds a card loses it: She-Troll of Vergen (200534)
        //   keeps the unit it chose in "Card", so a copy made while that unit
        //   waits to be played never consumes it. Six more abilities keep a
        //   card this way (122205 ToDraw, 132316 Attacker, 142208, 200098 and
        //   200162 Card, 200294 CardPlayed). Each card's variables are copied
        //   again in place now that the copy's cards exist; in place, because
        //   AbilityInstance.Copy (:121) aliases Owner.PersistentVariables.
        //   Nothing else that names a card is copied inside that loop: CardData,
        //   CardTokens and CardPower call no GetCard, and BoardManager.Copy
        //   (:59) and AbilityManager.Copy (the instances' temporary variables)
        //   run after AllCards is set.
        // Gap 11 (DrawAction.Copy sets UseAllDeck from Random) is not a gap:
        // the method assigns UseAllDeck = drawAction.UseAllDeck again two
        // lines later (decompile :78), and the clone audit finds no difference.
        private static void RepairCopyExact(GameController source, GameController copy)
        {
            BoardManager board = copy.CardManager.BoardManager;
            for (int i = 0; i < copy.PlayerManager.Players.Length; i++)
            {
                Player original = source.PlayerManager.Players[i];
                Player player = copy.PlayerManager.Players[i];
                player.HasMadeInitialMoveForCurrentTurn = original.HasMadeInitialMoveForCurrentTurn;
                MapRows(player.Restrictions.ForcePlayLocations, original.Restrictions.ForcePlayLocations, board);
                MapRows(player.Restrictions.ForcedSelectionOptions.ValidLocations, original.Restrictions.ForcedSelectionOptions.ValidLocations, board);
            }
            Card[] sourceCards = source.CardManager.AllCards;
            Card[] copyCards = copy.CardManager.AllCards;
            for (int i = 0; i < copyCards.Length && i < sourceCards.Length; i++)
            {
                if (copyCards[i] != null && sourceCards[i] != null && copyCards[i].IsBeingPlayed != sourceCards[i].IsBeingPlayed)
                {
                    s_SetBeingPlayed.Invoke(copyCards[i], new object[] { sourceCards[i].IsBeingPlayed });
                }
            }
            for (int i = 0; i < copyCards.Length && i < sourceCards.Length; i++)
            {
                AbilityVariables copied = copyCards[i]?.PersistentVariables;
                AbilityVariables original = sourceCards[i]?.PersistentVariables;
                if (copied == null || original == null)
                {
                    continue;
                }
                for (int v = 0; v < copied.Variables.Count && v < original.Variables.Count; v++)
                {
                    copied.Variables[v].Copy(original.Variables[v], copy);
                }
            }
            List<AbilityInstance> originals = source.AbilityManager.ActiveInstances;
            List<AbilityInstance> copies = copy.AbilityManager.ActiveInstances;
            int[] shares = ShareGroups(originals.Select(instance => (object)instance.TriggerInfo).ToList());
            for (int i = 0; i < copies.Count && i < originals.Count; i++)
            {
                if (shares[i] != i && copies[i].Id == originals[i].Id)
                {
                    s_SetTriggerInfo.Invoke(copies[i], new object[] { copies[shares[i]].TriggerInfo });
                }
            }
        }

        private static int[] ShareGroups(List<object> items)
        {
            int[] groups = new int[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                groups[i] = i;
                if (items[i] == null) continue;
                for (int j = 0; j < i; j++)
                {
                    if (ReferenceEquals(items[i], items[j]))
                    {
                        groups[i] = j;
                        break;
                    }
                }
            }
            return groups;
        }

        private static void MapRows(List<Location> rows, List<Location> originals, BoardManager board)
        {
            rows.Clear();
            foreach (Location row in originals)
            {
                rows.Add(board.GetLocation(row.PlayerId, row.Loc));
            }
        }

        // Plays to the end of the game. Requests pending when the copy was
        // made were delivered to the original's players, so they are
        // re-delivered to the copy's own.
        public bool Run(int maxUpdates)
        {
            return RunUpdates(maxUpdates);
        }

        private bool RunUpdates(int maxUpdates)
        {
            ActionManager actions = Game.ActionManager;
            actions.BreakOnChange = false;
            foreach (ARequestAction request in Game.RequestManager.Requests.ToArray())
            {
                if (m_Stopped)
                {
                    break;
                }
                Game.PlayerManager.GetPlayer(request.PlayerId).OnRequestReceived(request);
            }
            while (!Ended && !m_Stopped && Updates < maxUpdates)
            {
                Game.Update();
                Updates++;
            }
            return Ended;
        }

        public static string Describe(GameController Game)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("state=").Append((EGameStateId)Game.StateMachine.GetCurrentStateID())
              .Append(" current=").Append(Game.PlayerManager.CurrentPlayerId)
              .Append(" round=").Append(Game.RoundManager.CurrentRoundIndex)
              .Append(" paused=").Append(Game.IsLogicPaused).Append('/').Append(Game.PauseRequests.Count)
              .Append(" actions=").Append(Game.ActionManager.HasActions)
              .Append(" abilities=").Append(Game.AbilityManager.HasInstances)
              .Append(" stacks=").Append(Game.ExecutionStack.HasCards).Append('/').Append(Game.PlayStack.HasCards)
              .Append(" dying=").Append(Game.CardManager.CardsWaitingToDie.Count)
              .Append(" dirty=").Append(Game.IsDirty)
              .Append(" advance=").Append(Game.CanAdvanceState)
              .Append(" main=").Append(Game.IsMainController)
              .Append(" authority=").Append(Game.HasAuthority)
              .Append(" mode=").Append(Game.GameInstance.GameMode)
              .Append(" network=").Append(Game.Network != null)
              .Append(" requests=");
            foreach (ARequestAction request in Game.RequestManager.Requests)
            {
                sb.Append(request.GetRequestType()).Append('/').Append(request.PlayerId).Append("->").Append(request.TargetPlayer)
                  .Append(request.Expired ? " expired" : "").Append(" #").Append(request.Id);
                if (request is RequestCardChoicesAction choices)
                {
                    sb.Append(" choices ").Append(choices.ValidChoices.Count).Append(" min ").Append(choices.MinChoices)
                      .Append(" max ").Append(choices.MaxChoices).Append(" selected ").Append(choices.SelectedChoices.Count);
                }
                sb.Append(',');
            }
            foreach (Player player in Game.PlayerManager.Players)
            {
                sb.Append(" [").Append(player.GetType().Name).Append(' ').Append(player).Append(']');
            }
            return sb.ToString();
        }

        // The score margin of the last finished round, from the seat's side.
        public int LastRoundMargin(EPlayerId seat)
        {
            int own = seat.ToIndex();
            int margin = 0;
            foreach (RoundInfo round in Game.RoundManager.Rounds)
            {
                if (round != null && round.Finished)
                {
                    margin = round.PlayerScores[own] - round.PlayerScores[1 - own];
                }
            }
            return margin;
        }

        // The score margin of the round with this index, from the seat's
        // side; null while it is not finished.
        public int? RoundMargin(EPlayerId seat, int index)
        {
            RoundInfo round = index < 0 ? null : Game.RoundManager.Rounds.ElementAtOrDefault(index);
            if (round == null || !round.Finished)
            {
                return null;
            }
            int own = seat.ToIndex();
            return round.PlayerScores[own] - round.PlayerScores[1 - own];
        }

        private void OnGameEnded(EPlayerId winner, EEndGameReason reason)
        {
            Winner = winner;
            Ended = true;
        }
    }
}
