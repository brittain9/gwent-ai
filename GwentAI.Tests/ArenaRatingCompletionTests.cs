using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Practice;
using GwentAI.Search;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GwentAI.Tests
{
    public sealed class ArenaRatingCompletionTests
    {
        private static ArenaRatings Ratings()
        {
            return ArenaRatings.Parse(@"{""cards"":[
                {""id"":1,""score"":8,""upside"":4,""tags"":[""needs:soldier"",""needs:spy"",""gives:spy""]},
                {""id"":2,""score"":5,""upside"":0,""tags"":[""removal""]},
                {""id"":3,""score"":6,""upside"":1,""tags"":[]}
            ]}");
        }

        private static CardRoles.Data Facts()
        {
            CardRoles.Data data = new CardRoles.Data();
            foreach (int id in new[] { 1, 2, 3 })
            {
                data.Roles[id] = new HashSet<string>();
                data.ArenaCategories[id] = new List<string>();
            }
            data.Roles[2].Add("deathwish");
            data.Roles[2].Add("spy");
            data.ArenaCategories[2].AddRange(new[] { "soldier", "spy", "unneeded" });
            data.ArenaTutorTargets[1] = new List<int> { 3, 1, 99, 2, 3 };
            return data;
        }

        [Fact]
        public void CompletionRestoresLocalFactsAndPreservesJudgments()
        {
            ArenaRatings ratings = Ratings().Complete(Facts());
            Assert.Equal(new[] { "needs:soldier", "needs:spy", "gives:spy" }, ratings.Cards[1].Tags);
            Assert.Equal(new[] { "removal", "gives:deathwish", "gives:spy", "gives:soldier" }, ratings.Cards[2].Tags);
            Assert.Equal(new[] { 2, 3 }, ratings.Cards[1].Targets);
            Assert.Empty(ratings.Cards[2].Targets);
            Assert.Equal((8d, 4d), (ratings.Cards[1].Score, ratings.Cards[1].Upside));
            Assert.Same(ratings, ratings.Complete(Facts()));
            Assert.Equal(4, ratings.Cards[2].Tags.Count);
        }

        [Fact]
        public void MissingLocalCategoriesFailBeforeDrafting()
        {
            CardRoles.Data data = Facts();
            data.ArenaCategories.Remove(2);
            Assert.Throws<InvalidOperationException>(() => Ratings().Complete(data));
        }

        [Fact]
        public void CategoryNamesDoNotSubstituteForMechanicRoles()
        {
            CardRoles.Data data = Facts();
            data.Roles[2].Clear();
            ArenaRatings ratings = Ratings().Complete(data);
            Assert.Equal(new[] { "removal", "gives:soldier" }, ratings.Cards[2].Tags);
        }

        [Fact]
        public void OnlyMatchingLocalParametersSupplyCategoryMemberships()
        {
            string roles = @"{""cards"":{""1"":{""id"":1,""roles"":[],""tutor_scope"":[""category""],""tutor_targets"":[2,3]}}}";
            JObject numbers = new JObject
            {
                ["roles_sha256"] = CardDataFixture.Hash(roles),
                ["arena_categories"] = new JObject { ["1"] = new JArray("soldier") },
            };
            CardRoles.Data matched = CardRoles.ParseAll(roles, numbers.ToString());
            Assert.Equal(new[] { "soldier" }, matched.ArenaCategories[1]);
            Assert.Equal(new[] { 2, 3 }, matched.ArenaTutorTargets[1]);
            numbers["roles_sha256"] = "different card table";
            Assert.Empty(CardRoles.ParseAll(roles, numbers.ToString()).ArenaCategories);
        }

        [Fact]
        public void MissingTutorTargetsAreRejectedButAnEmptyArrayIsValid()
        {
            JObject roles = JObject.Parse(@"{""cards"":{""1"":{""id"":1,""roles"":[],""tutor_scope"":[""named""]}}}");
            Assert.Throws<System.IO.InvalidDataException>(() => CardRoles.ParseAll(roles.ToString()));
            roles["cards"]["1"]["tutor_targets"] = new JArray();
            Assert.Empty(CardRoles.ParseAll(roles.ToString()).ArenaTutorTargets[1]);
        }
    }
}
