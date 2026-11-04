using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // The AI's arena draft (ArenaDraft): the local server's schedule
    // (server/deploy/arena.py draft_offers), the offers drawn apart from the
    // picks, and the deck a picker makes of them.
    public class ArenaDraftTests
    {
        private static readonly ArenaDraft.Pools Pools = new ArenaDraft.Pools(
            Enumerable.Range(100, 60).ToList(), Enumerable.Range(200, 60).ToList(),
            Enumerable.Range(300, 120).ToList(), Enumerable.Range(1, 15).ToList());

        [Fact]
        public void EveryDraftIsNineGoldEightSilverNineBronzeSingletonsFromTheirPools()
        {
            Random random = new Random(7);
            for (int draft = 0; draft < 300; draft++)
            {
                ArenaDraft.Result result = ArenaDraft.Pick(ArenaDraft.Draw(Pools, random), Pools, new ArenaDraft.RandomPicker(random));
                Assert.Equal(26, result.Cards.Count);
                Assert.Equal(26, result.Cards.Distinct().Count());
                Assert.Equal(9, result.Tiers.Count(tier => tier == ArenaDraft.Tier.Gold));
                Assert.Equal(8, result.Tiers.Count(tier => tier == ArenaDraft.Tier.Silver));
                Assert.Equal(9, result.Tiers.Count(tier => tier == ArenaDraft.Tier.Bronze));
                Assert.Contains(result.Leader, Pools.Leaders);
                for (int i = 0; i < result.Cards.Count; i++)
                {
                    Assert.Contains(result.Cards[i], Pools.Of(result.Tiers[i]));
                }
            }
        }

        // The schedule is shuffled: the tiers do not come in a fixed order.
        [Fact]
        public void TheTierScheduleIsShuffled()
        {
            Random random = new Random(11);
            HashSet<string> orders = new HashSet<string>();
            for (int draft = 0; draft < 20; draft++)
            {
                orders.Add(string.Join(",", ArenaDraft.Draw(Pools, random).Tiers));
            }
            Assert.True(orders.Count > 15);
        }

        // No card is offered twice in a draft, and each offer holds 4 cards
        // of its step's tier.
        [Fact]
        public void OffersAreFourCardsOfTheirTierAndNoCardIsOfferedTwice()
        {
            ArenaDraft.Offers offers = ArenaDraft.Draw(Pools, new Random(5));
            Assert.Equal(26, offers.Cards.Count);
            Assert.All(offers.Cards, offer => Assert.Equal(4, offer.Count));
            for (int i = 0; i < offers.Cards.Count; i++)
            {
                Assert.All(offers.Cards[i], card => Assert.Contains(card, Pools.Of(offers.Tiers[i])));
            }
            List<int> all = offers.Cards.SelectMany(offer => offer).ToList();
            Assert.Equal(all.Count, all.Distinct().Count());
            Assert.Equal(4, offers.Leaders.Distinct().Count());
        }

        // The offers of a random stream do not depend on who picks from
        // them: the bench draws one offer sequence per seed and lets every
        // drafter pick from it.
        [Fact]
        public void TheOffersOfAStreamDoNotDependOnThePicker()
        {
            ArenaDraft.Offers first = ArenaDraft.Draw(Pools, new Random(42));
            ArenaDraft.Offers second = ArenaDraft.Draw(Pools, new Random(42));
            Assert.Equal(first.Tiers, second.Tiers);
            Assert.Equal(first.Cards.Select(offer => string.Join(",", offer)), second.Cards.Select(offer => string.Join(",", offer)));
            Assert.Equal(first.Leaders, second.Leaders);
            ArenaDraft.Result random = ArenaDraft.Pick(first, Pools, new ArenaDraft.RandomPicker(new Random(1)));
            ArenaDraft.Result other = ArenaDraft.Pick(first, Pools, new ArenaDraft.RandomPicker(new Random(2)));
            Assert.Equal(random.Steps.Select(step => string.Join(",", step.Offer)), other.Steps.Select(step => string.Join(",", step.Offer)));
            for (int i = 0; i < 26; i++)
            {
                Assert.Equal(first.Cards[i], random.Steps[i].Offer);
                Assert.Contains(random.Cards[i], first.Cards[i]);
            }
            Assert.Equal(first.Leaders, random.Steps[26].Offer);
            Assert.Equal(ArenaDraft.Tier.Leader, random.Steps[26].Tier);
            Assert.Equal(random.Leader, random.Steps[26].Pick);
        }

        // A pool too small for every full offer still drafts while it lasts
        // (the last offers shrink); a tier that runs out is an error, not a
        // short deck. 9 gold steps of 4 offered: 33 golds last, 32 do not.
        [Fact]
        public void APoolThatRunsOutThrows()
        {
            ArenaDraft.Pools enough = new ArenaDraft.Pools(Enumerable.Range(1000, 33).ToList(), Enumerable.Range(2000, 29).ToList(), Enumerable.Range(3000, 33).ToList(), new[] { 99 });
            ArenaDraft.Result result = ArenaDraft.Pick(ArenaDraft.Draw(enough, new Random(3)), enough, new ArenaDraft.RandomPicker(new Random(3)));
            Assert.Equal(26, result.Cards.Distinct().Count());
            Assert.Equal(99, result.Leader);
            ArenaDraft.Pools short_ = new ArenaDraft.Pools(Enumerable.Range(1000, 32).ToList(), Enumerable.Range(2000, 29).ToList(), Enumerable.Range(3000, 33).ToList(), new[] { 99 });
            Assert.Throws<ArgumentException>(() => ArenaDraft.Draw(short_, new Random(3)));
        }

        // The server's run (GET /internal/arena/{user}) as the record's
        // human_draft: offers and picks in template ids, the leader last.
        [Fact]
        public void TheHumansDraftIsReadFromTheServersRunInTemplateIds()
        {
            string run = "{\"user_quest_id\": 1792338049029, \"state\": \"active\", " +
                         "\"deck\": {\"leader\": 20159500, \"cards\": [20022000, 14220200]}, " +
                         "\"offers\": [[20022000, 11210100, 11210200, 11210300], [14220200, 1, 2, 3], [20159500, 13110100, 20005500, 20015800]]}";
            Dictionary<string, object> draft = ArenaDraft.HumanDraft(run);
            Assert.Equal(1792338049029L, draft["quest_id"]);
            Assert.Equal(new[] { 200220, 142202, 201595 }, (List<int>)draft["picks"]);
            List<List<int>> offers = (List<List<int>>)draft["offers"];
            Assert.Equal(new[] { 200220, 112101, 112102, 112103 }, offers[0]);
            Assert.Equal(new[] { 201595, 131101, 200055, 200158 }, offers[2]);
            // A run whose leader is not picked yet has no leader in its picks.
            Dictionary<string, object> open = ArenaDraft.HumanDraft(run.Replace("\"leader\": 20159500", "\"leader\": null"));
            Assert.Equal(new[] { 200220, 142202 }, (List<int>)open["picks"]);
        }

        // The human's draft arrives on a background thread; an answer after
        // the record was written is reported as lost, never silent.
        [Fact]
        public void AHumanDraftThatArrivesAfterTheRecordIsReportedLate()
        {
            Dictionary<string, object> draft = new Dictionary<string, object> { ["quest_id"] = 1L };
            ArenaDraft.HumanDraftSlot early = new ArenaDraft.HumanDraftSlot();
            Assert.True(early.Fill(draft));
            Assert.Same(draft, early.Read());
            ArenaDraft.HumanDraftSlot late = new ArenaDraft.HumanDraftSlot();
            Assert.Null(late.Read());
            Assert.False(late.Fill(draft));
        }

        // GWENT_AI_ARENA_DRAFT=scored selects the scored picker; anything
        // else, or nothing, keeps the random one (flags first).
        [Theory]
        [InlineData("scored", true)]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("random", false)]
        [InlineData("Scored", false)]
        public void OnlyTheExactFlagValueSelectsTheScoredPicker(string value, bool scored)
        {
            Assert.Equal(scored, ArenaDraft.ScoredSelected(value));
        }

        // The drafter names the headless host and Practice accept; any other
        // value is not a drafter (Practice then drafts at random).
        [Theory]
        [InlineData("random", true)]
        [InlineData("scored", true)]
        [InlineData("learned", true)]
        [InlineData("scored-t3.6", true)]
        [InlineData("scored-t12", true)]
        [InlineData("scored-t0", false)]
        [InlineData("scored-t-1", false)]
        [InlineData("scored-t1e3", false)]
        [InlineData("scored-t1001", false)]
        [InlineData("scored-t", false)]
        [InlineData("scored-t.5", false)]
        [InlineData("scored-t5.", false)]
        [InlineData("scored-t3.1416", false)]
        [InlineData("scored-t+5", false)]
        [InlineData("Learned", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void TheKnownDrafterNamesAreExact(string value, bool known)
        {
            Assert.Equal(known, ArenaDraft.KnownDrafter(value));
        }

        // GWENT_AI_ARENA_BELIEF: "draft" is the draft belief at temperature 0,
        // "draft-tT" at T; anything else keeps the uniform fill.
        [Theory]
        [InlineData("draft", true, 0.0)]
        [InlineData("draft-t3.6", true, 3.6)]
        [InlineData("draft-t0", false, 0.0)]
        [InlineData("draft-t-2", false, 0.0)]
        [InlineData("draft-t", false, 0.0)]
        [InlineData("Draft", false, 0.0)]
        [InlineData("", false, 0.0)]
        [InlineData(null, false, 0.0)]
        public void TheArenaBeliefVariableSelectsTheDraftBeliefAndItsTemperature(string value, bool on, double temperature)
        {
            Assert.Equal(on, ArenaDraft.BeliefSelected(value, out double got));
            if (on)
            {
                Assert.Equal(temperature, got);
            }
        }
    }
}
