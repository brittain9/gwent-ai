using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // The text a search worker's ready message carries is compared with the live game's as a
    // string, so the managed game and the native state must produce the same one
    // (FingerprintText, used by Fingerprint.Of and NativeFingerprint.Of).
    public class FingerprintTextTests
    {
        [Fact]
        public void TheTextIsTheOneTheWorkersAlwaysCompared()
        {
            string text = FingerprintText.Compose(2, "PlayCard", false, 14, 9, 7, 6, 12, 13, 1, 0, false, true, new[] { "pass", "play 31:5 P1 Melee 0" });
            Assert.Equal("r2 PlayCard pending False score 14-9 hand 7-6 deck 12-13 crowns 1-0 passed False/True legal pass|play 31:5 P1 Melee 0", text);
        }

        [Fact]
        public void LegalKeysAreSortedOrdinalWhateverTheirOrder()
        {
            string a = FingerprintText.Compose(1, "PlayCard", true, 0, 0, 10, 10, 15, 15, 0, 0, false, false, new[] { "play b", "Play a", "pass" });
            string b = FingerprintText.Compose(1, "PlayCard", true, 0, 0, 10, 10, 15, 15, 0, 0, false, false, new[] { "pass", "play b", "Play a" });
            Assert.Equal(a, b);
            Assert.EndsWith("legal Play a|pass|play b", a);
        }

        [Fact]
        public void TheSeatsCountsComeBeforeTheOpponents()
        {
            string text = FingerprintText.Compose(3, "Mulligan", false, 1, 2, 3, 4, 5, 6, 7, 8, true, false, new string[0]);
            Assert.Contains("score 1-2 hand 3-4 deck 5-6 crowns 7-8 passed True/False legal ", text);
        }
    }
}
