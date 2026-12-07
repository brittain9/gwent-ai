using GwentAI.Practice;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GwentAI.Tests
{
    public class LocalMatchResultTests
    {
        [Theory]
        [InlineData(true, false, "win")]
        [InlineData(false, false, "loss")]
        [InlineData(null, false, "draw")]
        [InlineData(false, true, "forfeit")]
        [InlineData(true, true, "win")]
        public void RankedSendsTheSignedInUsersExplicitResult(bool? won, bool forfeit, string outcome)
        {
            var json = JObject.Parse(JsonConvert.SerializeObject(new LocalMatchResult(123, (1L << 60) + 456, 1, won, true, forfeit)));
            Assert.Equal(123, (long)json["user_id"]);
            Assert.Equal(1152921504606847432L, (long)json["game_id"]);
            Assert.Equal(1, (int)json["rounds_won"]);
            Assert.Equal(won == true, (bool)json["won"]);
            Assert.Equal("ranked", (string)json["mode"]);
            Assert.Equal(outcome, (string)json["outcome"]);
        }

        [Fact]
        public void APracticeOrCasualResultKeepsTheExistingProfileOnlyPayload()
        {
            var json = JObject.Parse(JsonConvert.SerializeObject(new LocalMatchResult(123, 456, 2, true, false, false)));
            var expected = JObject.Parse("{\"user_id\":123,\"game_id\":456,\"rounds_won\":2,\"won\":true}");
            Assert.True(JToken.DeepEquals(json, expected));
        }
    }
}
