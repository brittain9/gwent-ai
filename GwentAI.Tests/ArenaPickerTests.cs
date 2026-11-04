using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GwentAI.Practice;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GwentAI.Tests
{
    // The scored arena picker (ScoredPicker): card ratings plus synergy over
    // the cards already picked, potential early and realised late.
    public class ArenaPickerTests
    {
        // Gold 100-139, silver 200-239, bronze 300-339, leaders 1-8; every
        // card a plain 8 unless a test rates it otherwise.
        private static readonly ArenaDraft.Pools Pools = new ArenaDraft.Pools(
            Enumerable.Range(100, 40).ToList(), Enumerable.Range(200, 40).ToList(),
            Enumerable.Range(300, 40).ToList(), Enumerable.Range(1, 8).ToList());

        private static ArenaRatings Ratings(params (int id, double score, double upside, string[] tags, int[] targets)[] cards)
        {
            Dictionary<int, JObject> all = Pools.All.ToDictionary(id => id, id => new JObject { ["id"] = id, ["score"] = 8.0, ["upside"] = 0.0, ["tags"] = new JArray() });
            foreach ((int id, double score, double upside, string[] tags, int[] targets) in cards)
            {
                all[id] = new JObject { ["id"] = id, ["score"] = score, ["upside"] = upside, ["tags"] = new JArray(tags), ["targets"] = new JArray(targets ?? new int[0]) };
            }
            return ArenaRatings.Parse(new JObject { ["cards"] = new JArray(all.Values) }.ToString());
        }

        private static (int, double, double, string[], int[]) Card(int id, double score, double upside = 0, params string[] tags) => (id, score, upside, tags, null);

        // The draft's end: no steps left of any tier, every card seen.
        private static ArenaDraft.Context Late(params int[] picked) =>
            new ArenaDraft.Context(Pools, picked, Pools.All, new Dictionary<ArenaDraft.Tier, int>());

        // The draft's start: nothing picked or seen but the offer, every step to come.
        private static ArenaDraft.Context Early(params int[] offer) =>
            new ArenaDraft.Context(Pools, new int[0], offer, new Dictionary<ArenaDraft.Tier, int>
            {
                [ArenaDraft.Tier.Gold] = 9, [ArenaDraft.Tier.Silver] = 8, [ArenaDraft.Tier.Bronze] = 8, [ArenaDraft.Tier.Leader] = 1,
            });

        [Fact]
        public void WithoutSynergyTheHighestScoreIsPickedAndTiesGoToTheLowerId()
        {
            ScoredPicker picker = new ScoredPicker(Ratings(Card(301, 9), Card(302, 11), Card(303, 11)), Pools);
            List<double> values = picker.Values(new[] { 301, 303, 302, 304 }, Late());
            Assert.Equal(new[] { 9.0, 11.0, 11.0, 8.0 }, values);
            Assert.Equal(2, picker.Pick(ArenaDraft.Tier.Bronze, new[] { 301, 303, 302, 304 }, Late(), out _));
        }

        // A card that needs a mechanic is worth its upside only when the deck
        // supplies it: late in the draft a met need lifts it over a plain
        // card, an unmet one (nothing left to draft) drops it below its score.
        [Fact]
        public void ANeedMetByTheDeckBeatsAPlainCardAndAnUnmetNeedFallsBelowItsScore()
        {
            ScoredPicker picker = new ScoredPicker(Ratings(Card(301, 9, 6, "needs:frost"), Card(302, 10), Card(110, 10, 0, "gives:frost")), Pools);
            int[] offer = { 301, 302 };
            List<double> met = picker.Values(offer, Late(110));
            Assert.True(met[0] > met[1], $"met {met[0]} vs plain {met[1]}");
            List<double> unmet = picker.Values(offer, Late(120));
            Assert.True(unmet[0] < 9, $"unmet {unmet[0]}");
            Assert.True(unmet[0] < unmet[1]);
        }

        // Early, a need counts by what the rest of the pool can still supply.
        [Fact]
        public void EarlyANeedIsWorthItsPotentialAndLateOnlyWhatTheDeckHolds()
        {
            string[] givers = { "gives:frost" };
            ScoredPicker picker = new ScoredPicker(Ratings(Card(301, 9, 6, "needs:frost"),
                (110, 8, 0, givers, null), (111, 8, 0, givers, null), (210, 8, 0, givers, null), (211, 8, 0, givers, null), (310, 8, 0, givers, null)), Pools);
            double early = picker.Values(new[] { 301 }, Early(301))[0];
            double late = picker.Values(new[] { 301 }, Late())[0];
            Assert.True(early > late, $"early {early} vs late {late}");
        }

        // A card that gives what a picked card needs is worth part of that
        // card's upside.
        [Fact]
        public void AGiverIsWorthPartOfTheUpsideOfTheNeedersInTheDeck()
        {
            ScoredPicker picker = new ScoredPicker(Ratings(Card(110, 15, 10, "needs:consume"), Card(301, 8, 0, "gives:consume"), Card(302, 9)), Pools);
            List<double> values = picker.Values(new[] { 301, 302 }, Late(110));
            Assert.True(values[0] > values[1], $"giver {values[0]} vs plain {values[1]}");
        }

        // Diminishing returns: the second provider of a need adds less than the first.
        [Fact]
        public void ASecondProviderAddsLessThanTheFirst()
        {
            string[] givers = { "gives:frost" };
            ScoredPicker picker = new ScoredPicker(Ratings(Card(301, 9, 8, "needs:frost"), (110, 8, 0, givers, null), (111, 8, 0, givers, null)), Pools);
            double none = picker.Values(new[] { 301 }, Late())[0];
            double one = picker.Values(new[] { 301 }, Late(110))[0];
            double two = picker.Values(new[] { 301 }, Late(110, 111))[0];
            Assert.True(one - none > two - one && two > one, $"{none} {one} {two}");
        }

        // A tutor is worth its upside when one of its targets (roles.json's
        // tutor targets, in the ratings) is in the deck, and the target is
        // worth more to a deck that holds the tutor.
        [Fact]
        public void ATutorAndItsTargetValueEachOther()
        {
            ScoredPicker picker = new ScoredPicker(Ratings((301, 5, 7, new string[0], new[] { 302 }), Card(302, 7), Card(303, 7)), Pools);
            Assert.True(picker.Values(new[] { 301 }, Late(302))[0] > picker.Values(new[] { 301 }, Late(303))[0]);
            List<double> targets = picker.Values(new[] { 302, 303 }, Late(301));
            Assert.True(targets[0] > targets[1], $"target {targets[0]} vs other {targets[1]}");
        }

        // Cards of one archetype gain a little from each other, less with each.
        [Fact]
        public void SharedArchetypeTagsAddWithDiminishingReturns()
        {
            ScoredPicker picker = new ScoredPicker(Ratings(Card(301, 8, 0, "weather"), Card(110, 8, 0, "weather"), Card(111, 8, 0, "weather"), Card(112, 8, 0, "removal"), Card(113, 8, 0, "removal")), Pools);
            double none = picker.Values(new[] { 301 }, Late())[0];
            double one = picker.Values(new[] { 301 }, Late(110))[0];
            double two = picker.Values(new[] { 301 }, Late(110, 111))[0];
            Assert.True(one > none && two > one && two - one < one - none, $"{none} {one} {two}");
            // Generic roles such as removal are not an archetype.
            Assert.Equal(none, picker.Values(new[] { 301 }, Late(112, 113))[0]);
        }

        // The leader is picked by its score plus its synergy with the 26
        // cards, not by its faction.
        [Fact]
        public void TheLeaderIsPickedBySynergyWithTheDeck()
        {
            ScoredPicker picker = new ScoredPicker(Ratings(Card(1, 12), Card(2, 11.5, 0, "gives:frost"), Card(110, 12, 8, "needs:frost")), Pools);
            Assert.Equal(1, picker.Pick(ArenaDraft.Tier.Leader, new[] { 1, 2 }, Late(110), out List<double> values));
            Assert.True(values[1] > values[0]);
        }

        [Fact]
        public void EveryPoolCardNeedsARating()
        {
            JObject partial = new JObject { ["cards"] = new JArray(Pools.All.Skip(1).Select(id => new JObject { ["id"] = id, ["score"] = 8.0, ["upside"] = 0.0, ["tags"] = new JArray() })) };
            Assert.Throws<ArgumentException>(() => new ScoredPicker(ArenaRatings.Parse(partial.ToString()), Pools));
        }

        // A whole draft picks the best-valued card of each offer and records
        // every offered card's value.
        [Fact]
        public void AScoredDraftPicksTheBestValuedCardAndRecordsTheValues()
        {
            Random random = new Random(9);
            ScoredPicker picker = new ScoredPicker(Ratings(Pools.All.Select(id => Card(id, id % 7 + 5)).ToArray()), Pools);
            ArenaDraft.Result result = ArenaDraft.Pick(ArenaDraft.Draw(Pools, random), Pools, picker);
            Assert.Equal(26, result.Cards.Distinct().Count());
            Assert.Equal("scored", result.Picker);
            Assert.Equal(27, result.Steps.Count);
            foreach (ArenaDraft.Step step in result.Steps)
            {
                Assert.Equal(step.Offer.Count, step.Values.Count);
                Assert.Equal(step.Values.Max(), step.Values[step.Offer.IndexOf(step.Pick)]);
            }
        }

        // The learned drafter is the scored picker over the learned ratings,
        // named "learned" in the records, and it drafts a legal deck.
        [Fact]
        public void TheLearnedDrafterDraftsALegalDeckUnderItsOwnName()
        {
            string json = SyntheticArena.Json();
            JArray cards = (JArray)JObject.Parse(json)["cards"];
            List<int> Tier(string tier) => cards.Where(card => (string)card["tier"] == tier).Select(card => (int)card["id"]).ToList();
            ArenaDraft.Pools pools = new ArenaDraft.Pools(Tier("gold"), Tier("silver"), Tier("bronze"), Tier("leader"));
            ArenaRatings learned = ArenaRatings.Parse(SyntheticArena.Json());
            ScoredPicker picker = new ScoredPicker(learned, pools, ArenaDraft.LearnedName);
            ArenaDraft.Result draft = ArenaDraft.Pick(ArenaDraft.Draw(pools, new Random(2026)), pools, picker);
            Assert.Equal("learned", draft.Picker);
            Assert.Equal(26, draft.Cards.Distinct().Count());
            Assert.Equal("scored", new ScoredPicker(ArenaRatings.Parse(json), pools).Name);
        }

        // A tempered scored drafter (scored-tT, the bench's human-like stand-in)
        // drafts a legal deck under its own name, one per seed, and differs
        // from scored drafter's own choice at a human's temperature.
        [Fact]
        public void ATemperedDrafterDraftsALegalDeckThatVariesFromHydras()
        {
            string json = SyntheticArena.Json();
            JArray cards = (JArray)JObject.Parse(json)["cards"];
            List<int> Tier(string tier) => cards.Where(card => (string)card["tier"] == tier).Select(card => (int)card["id"]).ToList();
            ArenaDraft.Pools pools = new ArenaDraft.Pools(Tier("gold"), Tier("silver"), Tier("bronze"), Tier("leader"));
            ScoredPicker hydra = new ScoredPicker(ArenaRatings.Parse(json), pools);
            ArenaDraft.Offers offers = ArenaDraft.Draw(pools, new Random(2026));
            ArenaDraft.Result scored = ArenaDraft.Pick(offers, pools, hydra);
            ArenaDraft.Result Tempered(int seed) => ArenaDraft.Pick(offers, pools, new ArenaDraftSampler.TemperedPicker(hydra, 3.6, new Random(seed), "scored-t3.6"));
            ArenaDraft.Result first = Tempered(1), again = Tempered(1);
            Assert.Equal("scored-t3.6", first.Picker);
            Assert.Equal(26, first.Cards.Distinct().Count());
            Assert.Equal(first.Cards, again.Cards);
            Assert.NotEqual(scored.Cards, first.Cards);
            Assert.All(first.Steps, step => Assert.Contains(step.Pick, step.Offer));
            // The leader is scored drafter's choice for these 26 cards, not a softmax draw.
            ArenaDraft.Step leaderStep = first.Steps.Last();
            Assert.Equal(ArenaDraft.Tier.Leader, leaderStep.Tier);
            Assert.Equal(leaderStep.Offer[hydra.Pick(ArenaDraft.Tier.Leader, leaderStep.Offer,
                new ArenaDraft.Context(pools, first.Cards, first.Steps.SelectMany(step => step.Offer), new Dictionary<ArenaDraft.Tier, int> { [ArenaDraft.Tier.Leader] = 0 }), out _)],
                first.Leader);
        }

        // The committed ratings (data/arena/card-ratings.json) rate the whole
        // arena pool, 110 gold, 150 silver, 198 bronze and 21 leaders, and a
        // scored draft over them is a legal deck, the same every time.
        [Fact]
        public void SyntheticRatingsDraftALegalDeckDeterministically()
        {
            string json = SyntheticArena.Json();
            JArray cards = (JArray)JObject.Parse(json)["cards"];
            List<int> Tier(string tier) => cards.Where(card => (string)card["tier"] == tier).Select(card => (int)card["id"]).ToList();
            ArenaDraft.Pools pools = new ArenaDraft.Pools(Tier("gold"), Tier("silver"), Tier("bronze"), Tier("leader"));
            Assert.Equal(new[] { 120, 120, 120, 8 }, new[] { pools.Golds.Count, pools.Silvers.Count, pools.Bronzes.Count, pools.Leaders.Count });
            ScoredPicker picker = new ScoredPicker(ArenaRatings.Parse(json), pools);
            ArenaDraft.Offers offers = ArenaDraft.Draw(pools, new Random(2026));
            ArenaDraft.Result first = ArenaDraft.Pick(offers, pools, picker);
            ArenaDraft.Result second = ArenaDraft.Pick(offers, pools, picker);
            Assert.Equal(26, first.Cards.Distinct().Count());
            Assert.Equal(first.Cards, second.Cards);
            Assert.Equal(first.Leader, second.Leader);
        }
    }
}
