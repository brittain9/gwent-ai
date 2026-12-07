using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    public class PracticeBattleScopeTests
    {
        [Fact]
        public void OnlyTheActualPracticeAssetIsEligibleInsideTheFactory()
        {
            object practice = new object();
            object scripted = new object();
            Assert.True(PracticeBattleScope.IsPracticeAsset(practice, new[] { practice }));
            Assert.False(PracticeBattleScope.IsPracticeAsset(scripted, new[] { practice }));
            Assert.False(PracticeBattleScope.IsPracticeAsset(practice, null));
            Assert.False(PracticeBattleScope.IsPracticeAsset(null, new object[] { null }));
            Assert.False(PracticeBattleScope.IsPracticeAsset(practice, new[] { practice }, scripted: true));
        }

        [Fact]
        public void LocalArenaUsingTheSamePracticeAssetDoesNotEarnLocalMatchProgress()
        {
            object practice = new object();
            Assert.True(PracticeBattleScope.IsLocalProgressionBattle(practice, new[] { practice }, false, false));
            Assert.False(PracticeBattleScope.IsLocalProgressionBattle(practice, new[] { practice }, false, true));
        }

        [Fact]
        public void ScriptedControllerStaysExcludedAfterFactoryReturnsAndDirectStandaloneRemainsEligible()
        {
            object scripted = new object();
            object practice = new object();
            object standalone = new object();
            bool? outer = PracticeBattleScope.Enter(false);
            PracticeBattleScope.Remember(scripted);
            bool? inner = PracticeBattleScope.Enter(true);
            PracticeBattleScope.Remember(practice);
            PracticeBattleScope.Leave(inner);
            Assert.False(PracticeBattleScope.CurrentAllowed);
            PracticeBattleScope.Leave(outer);
            PracticeBattleScope.Remember(standalone);
            Assert.False(PracticeBattleScope.Allows(scripted));
            Assert.True(PracticeBattleScope.Allows(practice));
            Assert.True(PracticeBattleScope.Allows(standalone));
            Assert.True(PracticeBattleScope.CurrentAllowed);
        }
    }
}
