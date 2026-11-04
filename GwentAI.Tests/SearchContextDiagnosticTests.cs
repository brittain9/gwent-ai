using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using GwentAI.Search;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GwentAI.Tests
{
    public class SearchContextDiagnosticTests
    {
        private sealed class Dangerous : IEnumerable
        {
            public int Value = 17;
            public Dangerous Self;
            public int Getter => throw new Exception("getter invoked");
            public override int GetHashCode() => throw new Exception("hash invoked");
            public override bool Equals(object other) => throw new Exception("equality invoked");
            public IEnumerator GetEnumerator() => throw new Exception("enumerator invoked");
        }

        private sealed class ModelState
        {
            public byte[] Bytes;
            public int Calls = 37;
        }

        private sealed class SearchState
        {
            public ModelState Prior, Value;
        }

        private sealed class SimulatedPlayerState
        {
            public SearchState Decider;
            public int Restriction = 19;
            public int[] Random = new int[624];
            public SimulatedPlayerState Self;
        }

        private static JToken Field(JToken value, Type type, string name) => value["fields"][type.FullName + "." + name];

        [Fact]
        public void SimulationPlayerRetainsSearchStateWithoutExpandingModelBytesPastNodeBound()
        {
            // Actual retained net byte lengths. The raw path crosses one million
            // nodes before it can finish the second net, even without tensors.
            var prior = new ModelState { Bytes = new byte[570488] };
            var value = new ModelState { Bytes = new byte[501116] };
            var player = new SimulatedPlayerState { Decider = new SearchState { Prior = prior, Value = value } };
            player.Self = player;
            player.Random[623] = 47;
            var snapshot = new DiagnosticSnapshot { HashLargeArrays = false };
            snapshot.Boundary(player, "player:P1");
            snapshot.HashLargeArraysWithin(prior);
            snapshot.HashLargeArraysWithin(value);
            JObject captured = JObject.FromObject(snapshot.ReadExpanded(player));
            JToken priorFields = Field(Field(captured, typeof(SimulatedPlayerState), "Decider"), typeof(SearchState), "Prior");
            JToken priorBytes = Field(priorFields, typeof(ModelState), "Bytes");
            string before = captured.ToString();
            prior.Bytes[0] = 1;
            player.Random[623] = 99;
            Assert.Equal(before, captured.ToString());
            Assert.Contains("\"sha256\"", before);
            Assert.Contains("570488", before);
            Assert.Contains("501116", before);
            Assert.Contains("\"$external\": \"player:P1\"", before);
            Assert.Equal(624, ((JArray)captured["fields"][typeof(SimulatedPlayerState).FullName + ".Random"]["items"]).Count);
            Assert.Equal(47, (int)captured["fields"][typeof(SimulatedPlayerState).FullName + ".Random"]["items"][623]);
            Assert.Contains(".Restriction\": 19", before);
            Assert.Contains(".Calls\": 37", before);
            Assert.Equal(new[] { 570488 }, priorBytes["shape"].ToObject<int[]>());
            Assert.Equal(new[] { 0 }, priorBytes["lowerBounds"].ToObject<int[]>());
            Assert.Equal(BitConverter.IsLittleEndian ? "little" : "big", (string)priorBytes["byteOrder"]);
            Assert.Null(priorBytes["items"]);
            var changed = new DiagnosticSnapshot { HashLargeArrays = false };
            changed.HashLargeArraysWithin(prior);
            Assert.NotEqual((string)priorBytes["sha256"], (string)Field(JObject.FromObject(changed.Read(prior)), typeof(ModelState), "Bytes")["sha256"]);
        }

        [Fact]
        public void ModelArrayModeAppliesToFirstRawAliasAndPreservesLaterReferences()
        {
            var model = new ModelState { Bytes = new byte[624] };
            var snapshot = new DiagnosticSnapshot { HashLargeArrays = false };
            snapshot.HashLargeArraysWithin(model);
            var first = JObject.FromObject(snapshot.Read(new object[] { model, new SearchState { Prior = model, Value = model } }));
            JToken original = first["items"][0];
            JToken search = first["items"][1];
            Assert.NotNull(Field(original, typeof(ModelState), "Bytes")["sha256"]);
            Assert.Equal((int)original["$id"], (int)Field(search, typeof(SearchState), "Prior")["$ref"]);
            Assert.Equal((int)original["$id"], (int)Field(search, typeof(SearchState), "Value")["$ref"]);
            Assert.Equal((int)original["$id"], (int)JObject.FromObject(snapshot.Read(model))["$ref"]);
        }

        [Fact]
        public void RawModelBytesStillFailClosedWithExactNodePathAndCount()
        {
            var player = new SimulatedPlayerState
            {
                Decider = new SearchState
                {
                    Prior = new ModelState { Bytes = new byte[570488] },
                    Value = new ModelState { Bytes = new byte[501116] },
                },
            };
            var snapshot = new DiagnosticSnapshot { HashLargeArrays = false };
            var error = Assert.Throws<InvalidOperationException>(() => snapshot.ReadExpanded(player, "gameContext.players[P1]"));
            Assert.Contains("explicit node bound", error.Message);
            Assert.Contains("nodes=1000001", error.Message);
            Assert.Contains("depth=4", error.Message);
            Assert.Contains("path=gameContext.players[P1]." + typeof(SimulatedPlayerState).FullName + ".Decider.", error.Message);
            Assert.Contains(typeof(SearchState).FullName + ".Value." + typeof(ModelState).FullName + ".Bytes[", error.Message);
            Assert.Contains("type=System.Byte", error.Message);
        }

        [Fact]
        public void DeepFieldGraphStillFailsClosedAtUnchangedDepthBound()
        {
            var root = new Dangerous();
            Dangerous tail = root;
            for (int i = 0; i < 257; i++) tail = tail.Self = new Dangerous();
            var error = Assert.Throws<InvalidOperationException>(() => DiagnosticSnapshot.Capture(root));
            Assert.Contains("explicit depth bound", error.Message);
            Assert.Contains("depth=257", error.Message);
            Assert.Contains("depthLimit=256", error.Message);
            Assert.Contains("path=$." + typeof(Dangerous).FullName + ".Self", error.Message);
        }

        [Fact]
        public void SnapshotReadsFieldsWithoutExecutingUserCodeAndDetachesCycles()
        {
            var value = new Dangerous();
            value.Self = value;
            object captured = DiagnosticSnapshot.Capture(value);
            string before = JsonConvert.SerializeObject(captured);
            value.Value = 99;
            Assert.Equal(before, JsonConvert.SerializeObject(captured));
            Assert.Contains("17", before);
            Assert.Contains("$ref", before);
            Assert.DoesNotContain("Getter", before);
        }

        [Fact]
        public void ExpandingLabelledStateReadsItsFieldsWithoutExpandingSelfReferences()
        {
            var value = new Dangerous();
            value.Self = value;
            var snapshot = new DiagnosticSnapshot();
            snapshot.Boundary(value, "card:17");
            string captured = JsonConvert.SerializeObject(snapshot.ReadExpanded(value));
            Assert.Contains("\"$external\":\"card:17\"", captured);
            Assert.Contains("Value\":17", captured);
            Assert.DoesNotContain("Getter", captured);
        }

        [Fact]
        public void SnapshotDoesNotDrawRandomOrRetainMutableDictionaryEntries()
        {
            var random = new Random(41);
            var memory = new Dictionary<int, int> { [3] = 29 };
            var input = new object[] { random, memory, new double[] { -0.0, 0.0 } };
            string snapshot = JsonConvert.SerializeObject(DiagnosticSnapshot.Capture(input));
            Assert.Equal(new Random(41).Next(), random.Next());
            memory[3] = 88;
            Assert.Contains("8000000000000000", snapshot);
            Assert.Contains("0000000000000000", snapshot);
            Assert.Contains("29", snapshot);
            Assert.Equal(29, (int)JObject.Parse(snapshot)["items"][1]["entries"][0][1]);
        }

        [Fact]
        public void ScopeRestoresOuterObserverOnFailureAndOffPathDoesNothing()
        {
            Assert.False(SearchContextDiagnostic.Enabled);
            SearchContextDiagnostic.Publish("off", null);
            var calls = new List<string>();
            using (SearchContextDiagnostic.Observe((phase, value) => calls.Add(phase)))
            {
                Assert.Throws<InvalidOperationException>(() =>
                {
                    using (SearchContextDiagnostic.Observe((phase, value) => throw new InvalidOperationException()))
                        SearchContextDiagnostic.Publish("inner", null);
                });
                SearchContextDiagnostic.Publish("outer", null);
            }
            Assert.Equal(new[] { "outer" }, calls);
            Assert.False(SearchContextDiagnostic.Enabled);
        }

        [Theory]
        [InlineData("wrong", "P1", 12, 60, 31107000, 2018279692, 42)]
        [InlineData("game", "P2", 12, 60, 31107000, 2018279692, 42)]
        [InlineData("game", "P1", 12, 61, 31107000, 2018279692, 42)]
        [InlineData("game", "P1", 12, 60, 31107001, 2018279692, 42)]
        [InlineData("game", "P1", 12, 60, 31107000, 2018279693, 42)]
        [InlineData("game", "P1", 12, 60, 31107000, 2018279692, 41)]
        public void BindingRejectsMismatchedCapture(string game, string seat, int index, int request, int matchSeed, int searchSeed, int moves)
        {
            var expected = new DiagnosticBinding("game", "P1", 12, 60, 31107000, 2018279692, 42);
            Assert.Throws<InvalidOperationException>(() => expected.Require(new DiagnosticBinding(game, seat, index, request, matchSeed, searchSeed, moves)));
        }

        [Fact]
        public void BindingAlsoRequiresDecisionIndexAndAcceptsExactReplayIdentity()
        {
            var expected = new DiagnosticBinding("replay", "P1", 0, 60, 31107000, 2018279692, 42);
            expected.Require(new DiagnosticBinding("replay", "P1", 0, 60, 31107000, 2018279692, 42));
            Assert.Throws<InvalidOperationException>(() => expected.Require(new DiagnosticBinding("replay", "P1", 12, 60, 31107000, 2018279692, 42)));
        }

        [Fact]
        public void FirstQueryOutputPrecedesMutatingAndReentrantExistingObserver()
        {
            object captured = null;
            double[] scores = { 0.5 };
            int calls = 0;
            Action<object, double[], bool> existing = null;
            existing = (net, values, memory) =>
            {
                calls++;
                values[0] = 9;
                if (calls == 1) SearchContextDiagnostic.QueryCompleted(net, values, memory, existing);
            };
            using (SearchContextDiagnostic.Observe((phase, payload) =>
            {
                if (captured == null) captured = DiagnosticSnapshot.Capture(((object[])payload)[1]);
            }))
                SearchContextDiagnostic.QueryCompleted(new object(), scores, true, existing);
            Assert.Equal(2, calls);
            Assert.Equal(9, scores[0]);
            Assert.Equal("3fe0000000000000", (string)JObject.Parse(JsonConvert.SerializeObject(captured))["items"][0]["$doubleBits"]);
        }

        [Fact]
        public void DisabledQueryHookPassesOriginalReferencesToExistingObserver()
        {
            var net = new object();
            var scores = new[] { 0.25 };
            bool called = false;
            Action<object, double[], bool> existing = (actual, values, memory) =>
            {
                Assert.Same(net, actual);
                Assert.Same(scores, values);
                Assert.True(memory);
                called = true;
            };
            SearchContextDiagnostic.QueryCompleted(net, scores, true, existing);
            Assert.True(called);
            Assert.False(SearchContextDiagnostic.Enabled);
        }

        [Fact]
        public void MatrixSnapshotPreservesShapeAndDetachedRowMajorValues()
        {
            var matrix = new int[,] { { 1, 2 }, { 3, 4 } };
            var captured = DiagnosticSnapshot.Capture(matrix);
            matrix[0, 0] = 9;
            JObject json = JObject.Parse(JsonConvert.SerializeObject(captured));
            Assert.Equal(new[] { 2, 2 }, json["shape"].ToObject<int[]>());
            Assert.Equal(new[] { 0, 0 }, json["lowerBounds"].ToObject<int[]>());
            Assert.Equal(new[] { 1, 2, 3, 4 }, json["items"].ToObject<int[]>());
        }

        [Fact]
        public void RawRandomStateModeRetainsEveryArrayValueRatherThanOnlyHash()
        {
            var values = new int[624];
            values[623] = 47;
            var snapshot = new DiagnosticSnapshot { HashLargeArrays = false };
            object captured = snapshot.Read(values);
            values[623] = 99;
            JObject json = JObject.Parse(JsonConvert.SerializeObject(captured));
            Assert.Equal(624, ((JArray)json["items"]).Count);
            Assert.Equal(47, (int)json["items"][623]);
            Assert.Null(json["sha256"]);
        }

        [Fact]
        public void ActiveCaptureDoesNotObserveAnotherThreadsSearch()
        {
            int observed = 0;
            bool otherEnabled = true;
            using (SearchContextDiagnostic.Observe((phase, value) => observed++))
            {
                var thread = new Thread(() =>
                {
                    otherEnabled = SearchContextDiagnostic.Enabled;
                    SearchContextDiagnostic.Publish("other search", null);
                });
                thread.Start();
                thread.Join();
                SearchContextDiagnostic.Publish("own search", null);
            }
            Assert.False(otherEnabled);
            Assert.Equal(1, observed);
        }
    }
}
