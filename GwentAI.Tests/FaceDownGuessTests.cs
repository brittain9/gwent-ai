using System;
using System.Collections.Generic;
using System.Linq;
using GwentAI.Search;
using Xunit;

namespace GwentAI.Tests
{

    // Synthetic templates exercise creation history; model lookup tests use its own keys.
    public class FaceDownGuessTests
    {
        private const int FirstAmbush = FaceDownGuess.Toruviel;
        private const int SecondAmbush = FaceDownGuess.Malena;
        private const int DeckAmbush = 7013;
        private const int FixedAmbush = 7021;
        private const int ModeledCreator = FaceDownGuess.IsengrimOutlaw;
        private const int FixedPoolCreator = 7016;
        private const int UnknownCreator = 7018;
        private const int AnyPoolCreator = 7003;
        private const int CopyCreator = 7002;
        private const int CopiedUnit = 7004;
        private const int SharedCreator = 7000;
        private const int FixedCreator = 7014;
        private const int FixedSpawn = 7017;

        private static readonly List<int> s_AnyCreator = new List<int> { FirstAmbush, 7009, SecondAmbush, DeckAmbush, FixedAmbush };

        private static readonly HashSet<int> s_Ambushes = new HashSet<int> { FirstAmbush, 7009, SecondAmbush, DeckAmbush, FixedAmbush };
        private static readonly Predicate<int> s_IsAmbush = s_Ambushes.Contains;

        private static List<int> AmbushesOf(int creator)
        {
            return creator == ModeledCreator ? new List<int> { FirstAmbush, SecondAmbush }
                : creator == FixedPoolCreator ? new List<int> { FixedAmbush }
                : creator == 0 ? s_AnyCreator
                : new List<int>();
        }

        private static FaceDownGuess.SpawnSource SourceOf(int creator)
        {
            return creator == CopyCreator ? new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.TargetCopy }
                : creator == SharedCreator ? new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.Shared }
                : creator == FixedCreator ? new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.Fixed, Template = FixedSpawn }
                : new FaceDownGuess.SpawnSource { Kind = FaceDownGuess.SpawnKind.None };
        }

        private static List<int> UnseenDeck(Random random)
        {
            List<int> unseen = new List<int> { 7006, 7008, DeckAmbush, DeckAmbush, DeckAmbush, 7011, 7011, 7012, 7012, 7015, 7001 };
            DeckOrder.Shuffle(unseen, random);
            return unseen;
        }

        private static FaceDownGuess.Trace Spawn(ushort card, int creator, bool intoHandOrDeck = false, ushort spawner = 1, int seen = 0)
        {
            return new FaceDownGuess.Trace { Step = FaceDownGuess.Step.Spawn, Card = card, Spawner = spawner, Creator = creator, FromHidden = intoHandOrDeck, Template = seen };
        }

        private static FaceDownGuess.Trace Move(ushort card, bool fromHandOrDeck = false, bool toHandOrDeck = false)
        {
            return new FaceDownGuess.Trace { Step = FaceDownGuess.Step.Move, Card = card, FromHidden = fromHandOrDeck, ToHidden = toHandOrDeck };
        }

        private static FaceDownGuess.Trace Play(ushort card, bool fromHandOrDeck = true)
        {
            return new FaceDownGuess.Trace { Step = FaceDownGuess.Step.Play, Card = card, FromHidden = fromHandOrDeck };
        }

        private static FaceDownGuess.Trace Target(ushort source, int target)
        {
            return new FaceDownGuess.Trace { Step = FaceDownGuess.Step.Target, Card = source, Template = target };
        }

        private static List<FaceDownGuess.Trace> CreatorSpawns()
        {
            return new List<FaceDownGuess.Trace> { Spawn(58, 7019), Move(58), Spawn(59, ModeledCreator), Move(59) };
        }

        [Fact]
        public void WithTheFlagCreatorsFaceDownCardIsFirstAmbushOrSecondAmbushAndTheListKeepsItsSappers()
        {
            Dictionary<ushort, List<int>> created = FaceDownGuess.Created(CreatorSpawns(), new HashSet<ushort> { 59 }, AmbushesOf);
            Assert.Equal(new[] { (ushort)59 }, created.Keys.ToArray());
            Assert.Equal(new[] { FirstAmbush, SecondAmbush }, created[59]);
            Random random = new Random(11);
            int toruviel = 0;
            const int draws = 2000;
            for (int i = 0; i < draws; i++)
            {
                List<int> unseen = UnseenDeck(random);
                List<int> before = new List<int>(unseen);
                int template = FaceDownGuess.Template(unseen, s_IsAmbush, created[59], random);
                Assert.Contains(template, new[] { FirstAmbush, SecondAmbush });
                Assert.Equal(before, unseen);
                toruviel += template == FirstAmbush ? 1 : 0;
            }

            Assert.InRange(toruviel, 900, 1100);
        }

        [Fact]
        public void WithoutTheFlagTheFaceDownCardIsTheListsFirstUnseenAmbushAsBefore()
        {

            Random random = new Random(12);
            for (int i = 0; i < 200; i++)
            {
                List<int> unseen = UnseenDeck(random);
                int first = unseen.IndexOf(DeckAmbush);
                Assert.Equal(DeckAmbush, FaceDownGuess.Template(unseen, s_IsAmbush, null, random));
                Assert.Equal(10, unseen.Count);
                Assert.Equal(2, unseen.Count(id => id == DeckAmbush));
                Assert.True(first >= 0);
            }

            List<int> none = new List<int> { 7006, 7008 };
            Assert.Equal(FaceDownGuess.Invent, FaceDownGuess.Template(none, s_IsAmbush, null, random));
            Assert.Equal(new[] { 7006, 7008 }, none);
        }

        [Fact]
        public void TheFlagOffGuessIsTheGuessBeforeTheFlagDrawForDraw()
        {

            int[] pool = { 100, 101, 102, 103, FirstAmbush, 7009, SecondAmbush, DeckAmbush };
            for (int seed = 0; seed < 300; seed++)
            {
                Random shape = new Random(seed);
                int length = shape.Next(0, 12);
                List<int> unseen = Enumerable.Range(0, length).Select(_ => pool[shape.Next(pool.Length)]).ToList();
                int faceDown = shape.Next(0, 4);
                Random oldRandom = new Random(1000 + seed), newRandom = new Random(1000 + seed);
                List<int> oldUnseen = new List<int>(unseen), newUnseen = new List<int>(unseen);
                List<int> oldPlan = new List<int>(), newPlan = new List<int>();
                int oldInvented = 0, newInvented = 0;
                for (int card = 0; card < faceDown; card++)
                {

                    int index = oldUnseen.FindIndex(id => s_Ambushes.Contains(id));
                    int template;
                    if (index >= 0)
                    {
                        template = oldUnseen[index];
                        oldUnseen.RemoveAt(index);
                    }
                    else
                    {
                        template = 7022 + oldRandom.Next(7);
                        oldInvented++;
                    }
                    oldPlan.Add(template);

                    template = FaceDownGuess.Template(newUnseen, s_IsAmbush, null, newRandom);
                    if (template == FaceDownGuess.Invent)
                    {
                        template = 7022 + newRandom.Next(7);
                        newInvented++;
                    }
                    newPlan.Add(template);
                }
                Assert.Equal(oldPlan, newPlan);
                Assert.Equal(oldUnseen, newUnseen);
                Assert.Equal(oldInvented, newInvented);
                Assert.Equal(oldRandom.Next(), newRandom.Next());
            }
        }

        private static int FirstAmbushInTwoThousand(bool weighted, bool likeThisAi, int seed)
        {
            Dictionary<ushort, List<int>> created = FaceDownGuess.Created(CreatorSpawns(), new HashSet<ushort> { 59 },
                creator => FaceDownGuess.Pool(creator, AmbushesOf(creator), weighted, likeThisAi));
            Random random = new Random(seed);
            int toruviel = 0;
            for (int i = 0; i < 2000; i++)
            {
                toruviel += FaceDownGuess.Template(UnseenDeck(random), s_IsAmbush, created[59], random) == FirstAmbush ? 1 : 0;
            }
            return toruviel;
        }

        [Fact]
        public void WithoutWeightTheModelSamplesBothCandidatesUniformly()
        {

            Assert.InRange(2000 - FirstAmbushInTwoThousand(weighted: false, likeThisAi: false, seed: 21), 900, 1100);
            Assert.InRange(2000 - FirstAmbushInTwoThousand(weighted: false, likeThisAi: true, seed: 21), 900, 1100);
        }

        [Fact]
        public void TheHumanModelSamplesItsSmoothedDistribution()
        {

            Assert.InRange(FirstAmbushInTwoThousand(weighted: true, likeThisAi: false, seed: 22), 1500, 1700);
        }

        [Fact]
        public void TheAiModelSamplesItsFittedDistribution()
        {

            Assert.InRange(FirstAmbushInTwoThousand(weighted: true, likeThisAi: true, seed: 23), 1050, 1220);
        }

        [Fact]
        public void ThePoolIsTheCardDatasListItselfWithoutTheWeightAndTheCountsOfTheChosenSetWithIt()
        {

            List<int> data = AmbushesOf(ModeledCreator);
            Assert.Same(data, FaceDownGuess.Pool(ModeledCreator, data, weighted: false, likeThisAi: false));
            Assert.Same(data, FaceDownGuess.Pool(ModeledCreator, data, weighted: false, likeThisAi: true));
            List<int> human = FaceDownGuess.Pool(ModeledCreator, data, weighted: true, likeThisAi: false);
            List<int> ai = FaceDownGuess.Pool(ModeledCreator, data, weighted: true, likeThisAi: true);
            Assert.Equal(new[] { 8, 2 }, new[] { human.Count(id => id == FirstAmbush), human.Count(id => id == SecondAmbush) });
            Assert.Equal(new[] { 196, 150 }, new[] { ai.Count(id => id == FirstAmbush), ai.Count(id => id == SecondAmbush) });
            Assert.Equal(data, human.Distinct().ToList());
        }

        [Fact]
        public void TheWeightNeedsPickDataForEveryAmbushOfThePoolElseTheGuessStaysUniform()
        {

            foreach (bool likeThisAi in new[] { false, true })
            {
                foreach (int creator in new[] { FixedPoolCreator, UnknownCreator })
                {
                    List<int> pool = AmbushesOf(creator);
                    Assert.Same(pool, FaceDownGuess.Pool(creator, pool, weighted: true, likeThisAi));
                }
                List<int> unknownAmbush = new List<int> { FirstAmbush, SecondAmbush, DeckAmbush };
                Assert.Same(unknownAmbush, FaceDownGuess.Pool(ModeledCreator, unknownAmbush, weighted: true, likeThisAi));
            }
        }

        [Fact]
        public void AFixedCreationNeedsNoDraw()
        {

            Dictionary<ushort, List<int>> created = FaceDownGuess.Created(new[] { Spawn(61, FixedPoolCreator), Move(61) }, new HashSet<ushort> { 61 }, AmbushesOf);
            Random random = new Random(5), twin = new Random(5);
            List<int> unseen = new List<int> { DeckAmbush };
            Assert.Equal(FixedAmbush, FaceDownGuess.Template(unseen, s_IsAmbush, created[61], random));
            Assert.Equal(new[] { DeckAmbush }, unseen);
            Assert.Equal(twin.Next(), random.Next());
        }

        [Fact]
        public void OnlyACreatedFaceDownCardWhoseCreatorsPoolHoldsAnAmbushIsListed()
        {
            List<FaceDownGuess.Trace> spawns = new List<FaceDownGuess.Trace>
            {

                Spawn(59, ModeledCreator),

                Spawn(60, 0, spawner: 0),

                Spawn(62, UnknownCreator),

                Spawn(63, ModeledCreator),
            };

            Dictionary<ushort, List<int>> created = FaceDownGuess.Created(spawns, new HashSet<ushort> { 30, 60, 62, 63 }, AmbushesOf);
            Assert.Equal(new[] { (ushort)63 }, created.Keys.ToArray());
            Assert.Equal(new[] { FirstAmbush, SecondAmbush }, created[63]);
        }

        [Fact]
        public void AFaceDownCardFromACreatorTheSeatNeverSawIsAnyCreatorsAmbush()
        {

            List<FaceDownGuess.Trace> history = new List<FaceDownGuess.Trace> { Spawn(64, 0, spawner: 40), Move(64) };
            Dictionary<ushort, List<int>> created = FaceDownGuess.Created(history, new HashSet<ushort> { 64 }, AmbushesOf);
            Assert.Equal(new[] { (ushort)64 }, created.Keys.ToArray());
            Assert.Equal(s_AnyCreator, created[64]);
            Random random = new Random(3);
            List<int> unseen = UnseenDeck(random);
            List<int> before = new List<int>(unseen);
            Assert.Contains(FaceDownGuess.Template(unseen, s_IsAmbush, created[64], random), s_AnyCreator);
            Assert.Equal(before, unseen);

            Assert.Empty(FaceDownGuess.Created(new[] { Spawn(64, 0, spawner: 0), Move(64) }, new HashSet<ushort> { 64 }, AmbushesOf));
            Assert.Empty(FaceDownGuess.Created(new[] { Spawn(64, 0, intoHandOrDeck: true, spawner: 40), Move(64, fromHandOrDeck: true) }, new HashSet<ushort> { 64 }, AmbushesOf));
        }

        private static List<FaceDownGuess.Trace> CopyCreatorSpawns()
        {
            return new List<FaceDownGuess.Trace>
            {
                Spawn(30, 0, intoHandOrDeck: true, spawner: 0),
                Target(20, CopiedUnit), Play(20), Spawn(56, CopyCreator, intoHandOrDeck: true, spawner: 20), Spawn(59, CopyCreator, intoHandOrDeck: true, spawner: 20),
                Target(21, CopiedUnit), Play(21), Spawn(61, CopyCreator, intoHandOrDeck: true, spawner: 21), Spawn(62, CopyCreator, intoHandOrDeck: true, spawner: 21),
            };
        }

        [Fact]
        public void CopyCreatorsCopiesInTheDeckAreNamedTheirTarget()
        {
            HashSet<ushort> deck = new HashSet<ushort> { 30, 56, 59, 61, 62 };

            Assert.Empty(FaceDownGuess.Created(CopyCreatorSpawns(), deck, AmbushesOf));

            Dictionary<ushort, int> named = FaceDownGuess.Named(CopyCreatorSpawns(), deck, SourceOf);
            Assert.Equal(new[] { (ushort)56, (ushort)59, (ushort)61, (ushort)62 }, named.Keys.OrderBy(id => id).ToArray());
            Assert.All(named.Values, template => Assert.Equal(CopiedUnit, template));

            List<FaceDownGuess.Trace> drawn = CopyCreatorSpawns();
            drawn.Add(Move(56, fromHandOrDeck: true, toHandOrDeck: true));
            Assert.Equal(CopiedUnit, FaceDownGuess.Named(drawn, new HashSet<ushort> { 56 }, SourceOf)[56]);
        }

        [Fact]
        public void ACopyIsItsOwnPlaysTargetAndOnlyOneTheSeatKnows()
        {

            List<FaceDownGuess.Trace> unknown = new List<FaceDownGuess.Trace> { Target(20, 0), Play(20), Spawn(56, CopyCreator, true, 20) };
            Assert.Empty(FaceDownGuess.Named(unknown, new HashSet<ushort> { 56 }, SourceOf));

            const int OtherUnit = 7005;
            List<FaceDownGuess.Trace> replayed = new List<FaceDownGuess.Trace>
            {
                Target(20, CopiedUnit), Play(20), Spawn(56, CopyCreator, true, 20), Target(20, OtherUnit), Play(20), Spawn(57, CopyCreator, true, 20),
            };
            Dictionary<ushort, int> named = FaceDownGuess.Named(replayed, new HashSet<ushort> { 56, 57 }, SourceOf);
            Assert.Equal(CopiedUnit, named[56]);
            Assert.Equal(OtherUnit, named[57]);

            Assert.Empty(FaceDownGuess.Named(new[] { Target(20, CopiedUnit), Play(20), Spawn(56, 0, true, 20) }, new HashSet<ushort> { 56 }, SourceOf));
            Assert.Empty(FaceDownGuess.Named(new[] { Spawn(59, ModeledCreator), Move(59) }, new HashSet<ushort> { 59 }, SourceOf));
        }

        [Fact]
        public void SharedCreatorsCopyInTheOpponentsHandIsTheSeatsCopyAndStaysSoFaceDown()
        {

            List<FaceDownGuess.Trace> history = new List<FaceDownGuess.Trace>
            {
                Play(30), Spawn(70, SharedCreator, intoHandOrDeck: true, spawner: 30), Spawn(71, SharedCreator, intoHandOrDeck: true, spawner: 30, seen: DeckAmbush),
            };

            Assert.Empty(FaceDownGuess.Created(new[] { Spawn(70, SharedCreator, true, 30), Play(70) }, new HashSet<ushort> { 70 }, AmbushesOf));
            Assert.Equal(DeckAmbush, FaceDownGuess.Named(history, new HashSet<ushort> { 70 }, SourceOf)[70]);
            history.Add(Play(70));
            Assert.Equal(DeckAmbush, FaceDownGuess.Named(history, new HashSet<ushort> { 70 }, SourceOf)[70]);

            List<FaceDownGuess.Trace> otherSpawner = new List<FaceDownGuess.Trace>
            {
                Play(30), Spawn(70, SharedCreator, true, 30), Play(31), Spawn(71, SharedCreator, true, 31, DeckAmbush),
            };
            Assert.Empty(FaceDownGuess.Named(otherSpawner, new HashSet<ushort> { 70 }, SourceOf));

            List<FaceDownGuess.Trace> twoPlays = new List<FaceDownGuess.Trace>
            {
                Play(30), Spawn(70, SharedCreator, true, 30), Play(30), Spawn(71, SharedCreator, true, 30, DeckAmbush),
            };
            Assert.Empty(FaceDownGuess.Named(twoPlays, new HashSet<ushort> { 70 }, SourceOf));
        }

        [Fact]
        public void AFixedSpawnIsItsCard()
        {

            Dictionary<ushort, int> named = FaceDownGuess.Named(new[] { Play(12), Spawn(80, FixedCreator, true, 12) }, new HashSet<ushort> { 80 }, SourceOf);
            Assert.Equal(FixedSpawn, named[80]);
        }

        [Fact]
        public void ACreatedCardThatWentThroughAHandOrADeckIsNotLinked()
        {

            List<FaceDownGuess.Trace> history = new List<FaceDownGuess.Trace>
            {
                Spawn(70, ModeledCreator, intoHandOrDeck: true), Move(70, fromHandOrDeck: true),
                Spawn(71, ModeledCreator), Move(71), Move(71, toHandOrDeck: true), Move(71, fromHandOrDeck: true),
                Spawn(72, ModeledCreator), Move(72, toHandOrDeck: true), Move(72, fromHandOrDeck: true),
                Spawn(73, ModeledCreator), Move(73), Move(73),
            };
            Dictionary<ushort, List<int>> created = FaceDownGuess.Created(history, new HashSet<ushort> { 70, 71, 72, 73 }, AmbushesOf);
            Assert.Equal(new[] { (ushort)73 }, created.Keys.ToArray());

            history.Add(Move(30, toHandOrDeck: true));
            Assert.Equal(new[] { (ushort)73 }, FaceDownGuess.Created(history, new HashSet<ushort> { 30, 73 }, AmbushesOf).Keys.ToArray());
        }

        [Fact]
        public void ACreatorOrTargetIsTheOneTheObserverSeesOrRemembersAndAHiddenOneIsNeverRead()
        {
            Dictionary<ushort, int> recalled = new Dictionary<ushort, int> { { 14, ModeledCreator } };
            int reads = 0;
            Func<int> template = () => { reads++; return FixedPoolCreator; };

            Assert.Equal(FixedPoolCreator, FaceDownGuess.SeenTemplate(true, true, template, 15, recalled));
            Assert.Equal(1, reads);

            Assert.Equal(ModeledCreator, FaceDownGuess.SeenTemplate(true, false, template, 14, recalled));

            Assert.Equal(0, FaceDownGuess.SeenTemplate(true, false, template, 16, recalled));
            Assert.Equal(0, FaceDownGuess.SeenTemplate(true, false, template, 16, null));

            Assert.Equal(0, FaceDownGuess.SeenTemplate(false, false, template, 0, recalled));
            Assert.Equal(1, reads);
        }

        [Fact]
        public void AnArmedFaceDownCardIsArmedAgainAfterItsTransform()
        {
            const int doomed = 0x200; // ECardToken.Doomed: a template token the reset keeps by itself

            Assert.Equal(FaceDownGuess.AmbushToken, FaceDownGuess.Rearm(FaceDownGuess.AmbushToken, FaceDownGuess.AmbushToken));
            Assert.Equal(FaceDownGuess.AmbushToken | FaceDownGuess.ResilienceToken,
                         FaceDownGuess.Rearm(FaceDownGuess.AmbushToken, FaceDownGuess.AmbushToken | FaceDownGuess.ResilienceToken | doomed));

            Assert.Equal(0, FaceDownGuess.Rearm(4, FaceDownGuess.AmbushToken));
            Assert.Equal(0, FaceDownGuess.Rearm(0, FaceDownGuess.AmbushToken | FaceDownGuess.ResilienceToken));

            Assert.Equal(FaceDownGuess.ResilienceToken, FaceDownGuess.Rearm(FaceDownGuess.AmbushToken, FaceDownGuess.ResilienceToken));
            Assert.Equal(0, FaceDownGuess.Rearm(FaceDownGuess.AmbushToken, doomed));
        }

        private const int DisloyalToken = 0x80; // ECardToken.Disloyal

        private static int AddTokens(int tokens, int add) =>
            (add & FaceDownGuess.LockToken) != 0 ? (tokens | add) & ~(FaceDownGuess.ResilienceToken | FaceDownGuess.AmbushToken | DisloyalToken) : tokens | add;

        private static int Sampled(int live, int newTemplateTokens, bool onBoard) =>
            AddTokens(AddTokens(0, FaceDownGuess.Relock(live, onBoard)), FaceDownGuess.Rearm(live, newTemplateTokens));

        [Fact]
        public void ALockedFaceDownCardStaysLockedAfterItsTransform()
        {

            int live = AddTokens(FaceDownGuess.AmbushToken, FaceDownGuess.LockToken);
            Assert.Equal(FaceDownGuess.LockToken, live);
            Assert.Equal(0, FaceDownGuess.Rearm(live, FaceDownGuess.AmbushToken));
            Assert.Equal(live, Sampled(live, FaceDownGuess.AmbushToken, onBoard: true));

            Assert.Equal(FaceDownGuess.AmbushToken, Sampled(FaceDownGuess.AmbushToken, FaceDownGuess.AmbushToken, onBoard: true));

            Assert.Equal(0, Sampled(FaceDownGuess.LockToken, FaceDownGuess.AmbushToken, onBoard: false));

            int both = FaceDownGuess.LockToken | FaceDownGuess.AmbushToken;
            Assert.Equal(both, Sampled(both, FaceDownGuess.AmbushToken, onBoard: true));
            Assert.Equal(FaceDownGuess.LockToken, AddTokens(0, both));
        }

    }
}
