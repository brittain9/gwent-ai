using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;
using GwentCore;
using GwentGameplay;

namespace GwentAI.Practice
{
    // Engine-dependent fields and fingerprint checks of the search worker wire protocol
    // (SearchProtocol.Wire.cs holds the engine-free message fields).
    public partial class WorkerMessage
    {
        public Belief Belief;
        public SearchSettings Parameters;

        public static WorkerMessage DoneOf(int id, SearchResult result)
        {
            return new WorkerMessage
            {
                Type = Done, Id = id, Iterations = result.Iterations, Unfinished = result.Unfinished, Evaluated = result.Evaluated,
                CloneMs = result.CloneMs, DeterminizeMs = result.DeterminizeMs, RunMs = result.RunMs, DecideMs = result.DecideMs, Updates = result.Updates,
                Stall = result.Stall, ShownMismatches = result.ShownMismatches, DeckStatesLost = result.DeckStatesLost, PriorCalls = result.PriorCalls,
                HiddenFallbacks = result.HiddenFallbacks, Roots = RootReport.Of(result.Root, true),
            };
        }

        public static SearchResult Counts(List<WorkerMessage> reports)
        {
            return new SearchResult
            {
                Iterations = reports.Sum(report => report.Iterations),
                Unfinished = reports.Sum(report => report.Unfinished),
                Evaluated = reports.Sum(report => report.Evaluated),
                CloneMs = reports.Sum(report => report.CloneMs),
                DeterminizeMs = reports.Sum(report => report.DeterminizeMs),
                RunMs = reports.Sum(report => report.RunMs),
                DecideMs = reports.Sum(report => report.DecideMs),
                Updates = reports.Sum(report => report.Updates),
                ShownMismatches = reports.Sum(report => report.ShownMismatches),
                DeckStatesLost = reports.Sum(report => report.DeckStatesLost),
                PriorCalls = reports.Sum(report => report.PriorCalls),
                HiddenFallbacks = reports.Sum(report => report.HiddenFallbacks),
                Stall = reports.Select(report => report.Stall).FirstOrDefault(stall => stall != null),
            };
        }
    }

    public static class Fingerprint
    {
        public static string Of(GameController game, EPlayerId observer, ARequestAction request, ICollection<string> prefix, bool groupPlays,
                                bool neighbourSlots = false)
        {
            Player me = game.PlayerManager.GetPlayer(observer);
            Player them = me.OpponentPlayer;
            IEnumerable<string> legal = Actions.Legal(request, me, prefix, groupPlays, neighbourSlots: neighbourSlots).Select(action => action.Key).OrderBy(key => key, StringComparer.Ordinal);
            return FingerprintText.Compose(game.RoundManager.CurrentRoundIndex + 1, request.GetRequestType().ToString(), game.ActionManager.HasActions,
                                           me.CurrentScore, them.CurrentScore,
                                           me.GetCardsInLocation(ELocation.Hand).Count, them.GetCardsInLocation(ELocation.Hand).Count,
                                           me.GetCardsInLocation(ELocation.Deck).Count, them.GetCardsInLocation(ELocation.Deck).Count,
                                           me.Crowns, them.Crowns, me.HasPassed, them.HasPassed, legal);
        }

        public static string Hidden(GameController game, SearchSettings settings)
        {
            return settings.Oracle ? Hidden(game) : settings.ListOracle ? HandsAndLists(game) : settings.HandOracle ? Hands(game) : null;
        }

        private static string HandsAndLists(GameController game)
        {
            IEnumerable<string> seats = new[] { EPlayerId.P1, EPlayerId.P2 }.Select(id =>
            {
                Player player = game.PlayerManager.GetPlayer(id);
                return $"{id} hand {Templates(player.GetCardsInLocation(ELocation.Hand))} list {Templates(player.GetCardsInLocation(ELocation.Deck).OrderBy(card => card.Definition.TemplateId))}";
            });
            return string.Join(" | ", seats.ToArray());
        }

        private static string Hands(GameController game)
        {
            IEnumerable<string> seats = new[] { EPlayerId.P1, EPlayerId.P2 }.Select(id =>
                $"{id} hand {Templates(game.PlayerManager.GetPlayer(id).GetCardsInLocation(ELocation.Hand))}");
            return string.Join(" | ", seats.ToArray());
        }

        public static string Hidden(GameController game)
        {
            MersenneTwisterRandom next = new MersenneTwisterRandom(0);
            next.Copy(game.RandomGenerator);
            IEnumerable<string> seats = new[] { EPlayerId.P1, EPlayerId.P2 }.Select(id =>
            {
                Player player = game.PlayerManager.GetPlayer(id);
                return $"{id} hand {Templates(player.GetCardsInLocation(ELocation.Hand))} deck {Templates(player.GetCardsInLocation(ELocation.Deck))}";
            });
            return string.Join(" | ", seats.ToArray()) + $" | rng {game.RandomGenerator.NumTimesCalledSinceCreation} {next.NextUnsigned()}";
        }

        private static string Templates(IEnumerable<Card> cards)
        {
            return string.Join(",", cards.Select(card => card.Definition.TemplateId.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        }
    }
}
