using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // CardRoles.Polarity (Rollout.Aim) from the roles.json payoffs.
    [Collection("Card data")]
    public class PolarityTests
    {
        public PolarityTests(CardDataFixture files)
        {
            CardRoles.Initialize(files.Client, files.Directory);
        }

        private const int ViperWitcher = 200124, TuirseachHunter = 152304, Swallow = 113310, Mandrake = 200223, VicovaroNovice = 122403;

        [CardRolesFact]
        public void DamageThatMayHitEitherSideAimsAtTheOpponent()
        {
            Assert.Equal(-1, CardRoles.Polarity(ViperWitcher));
            Assert.Equal(-1, CardRoles.Polarity(TuirseachHunter));
        }

        [CardRolesFact]
        public void ABoostThatMayHitEitherSideAimsAtItsOwnSide()
        {
            Assert.Equal(1, CardRoles.Polarity(Swallow));
        }

        [CardRolesFact]
        public void AModalCardOrOneWithoutSuchATargetFavoursNoSide()
        {
            Assert.Equal(0, CardRoles.Polarity(Mandrake));
            Assert.Equal(0, CardRoles.Polarity(VicovaroNovice));
        }
    }
}
