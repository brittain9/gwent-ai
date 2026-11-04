using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{
    // GWENT_NATIVE=1 refuses the belief flags its twins do not port.
    public class NativeRefusalTests
    {
        [Fact]
        public void TheOpponentDeckReorderIsNoLongerARefusal()
        {
            // :odr is ported (native-odr-2026-10-19.md): BeliefFlag has no parameter for it.
            Assert.Null(NativeRefusal.BeliefFlag(false, false, false, false, false));
        }

        [Fact]
        public void ThePlayoutPolicyIsRefusedOnlyUnderTheStageAPlayout()
        {
            // :po, :p2, :p3 and :fold are ported (native-fold-2026-10-20.md): the managed tree on the native engine
            // and the native search run them. GWENT_NATIVE_PLAYOUT (st_playout under the managed tree) plays the
            // heuristic play-out only.
            Assert.Null(NativeRefusal.PlayoutPolicy(true, false));
            Assert.Null(NativeRefusal.PlayoutPolicy(false, true));
            Assert.Contains("rollout policy", NativeRefusal.PlayoutPolicy(true, true));
        }

        [Fact]
        public void ThePlayoutPolicyIsRefusedOnTheNativeWorkerUntilAWorkerGateRuns()
        {
            // The worker's probe (worker_identity.sh) has no policy arm yet, so a native Practice worker
            // does not take a settings object with :po, :p2, :p3 or :fold: the managed worker does
            // (native-fold-review-2026-10-20.md finding 1).
            Assert.Contains("play-out policy", NativeRefusal.WorkerPolicy(true));
            Assert.Contains("worker", NativeRefusal.WorkerPolicy(true));
            Assert.Null(NativeRefusal.WorkerPolicy(false));
        }

        [Fact]
        public void TheListOracleIsRefused()
        {
            Assert.Contains(":oracled", NativeRefusal.BeliefFlag(true, false, false, false, false));
        }

        [Fact]
        public void TheArenaBeliefAndItsDraftModelAreRefused()
        {
            Assert.Contains(":arena", NativeRefusal.BeliefFlag(false, true, false, false, false));
            Assert.Contains(":adraft", NativeRefusal.BeliefFlag(false, true, true, false, false));
            Assert.Null(NativeRefusal.BeliefFlag(false, false, false, false, false));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void NativeBeliefAcceptsCreatedAndArmedFaceDownCards(bool created, bool armed)
        {
            Assert.Null(NativeRefusal.BeliefFlag(false, false, false, created, armed));
        }
    }
}
