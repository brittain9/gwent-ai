using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;

namespace GwentAI.Search
{
    public sealed class DiagnosticBinding
    {
        public readonly string Game, Seat;
        public readonly int Index, Request, MatchSeed, SearchSeed, Moves;
        public DiagnosticBinding(string game, string seat, int index, int request, int matchSeed, int searchSeed, int moves)
        {
            Game = game; Seat = seat; Index = index; Request = request;
            MatchSeed = matchSeed; SearchSeed = searchSeed; Moves = moves;
        }
        public void Require(DiagnosticBinding actual)
        {
            if (actual == null || Game != actual.Game || Seat != actual.Seat || Index != actual.Index || Request != actual.Request
                || MatchSeed != actual.MatchSeed || SearchSeed != actual.SearchSeed || Moves != actual.Moves)
                throw new InvalidOperationException("Passive diagnostic decision binding mismatch");
        }
    }

    public static class SearchContextDiagnostic
    {
        [ThreadStatic] private static Action<string, object> s_Observer;
        public static bool Enabled => s_Observer != null;
        public static void Publish(string phase, object value) => s_Observer?.Invoke(phase, value);
        public static IDisposable Observe(Action<string, object> observer) => new Observation(observer);

        // Capture buffers before an existing observer can mutate or reuse them.
        // The observer delegate itself is never installed, replaced or removed.
        public static void QueryCompleted<T>(T net, double[] scores, bool memory, Action<T, double[], bool> observers)
        {
            if (Enabled) Publish("prior-output", new object[] { net, scores, memory });
            observers?.Invoke(net, scores, memory);
        }

        private sealed class Observation : IDisposable
        {
            private readonly Action<string, object> m_Previous;
            private bool m_Disposed;
            public Observation(Action<string, object> observer)
            {
                if (observer == null) throw new ArgumentNullException("observer");
                m_Previous = s_Observer;
                s_Observer = observer;
            }
            public void Dispose()
            {
                if (m_Disposed) return;
                s_Observer = m_Previous;
                m_Disposed = true;
            }
        }
    }

    // A replay-only export has reached normal preparation, before simulation.
    public sealed class DiagnosticStopException : Exception
    {
        public DiagnosticStopException() : base("Passive diagnostic captured normal preparation; no simulation was requested") { }
    }

    // Engine-free, field-only snapshots. The caller supplies stable labels for
    // shared engine objects; unlabelled objects are inspected, never evaluated.
    // Returned containers contain only detached values, including alias/cycle ids.
    public sealed class DiagnosticSnapshot
    {
        private sealed class Identity : IEqualityComparer<object>
        {
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            // Even RuntimeHelpers.GetHashCode can initialize an object's identity
            // hash earlier than play would. Do not perturb later engine hash maps.
            public int GetHashCode(object value) => 0;
        }

        private readonly Dictionary<object, string> m_Boundaries = new Dictionary<object, string>(new Identity());
        private readonly Dictionary<object, int> m_Seen = new Dictionary<object, int>(new Identity());
        private readonly Dictionary<object, bool> m_ArrayHashRoots = new Dictionary<object, bool>(new Identity());
        private int m_Nodes;
        public Func<object, string> External;
        public bool HashLargeArrays = true;

        // Persistent model/net state uses the same exact array representation
        // even when reached through a raw game-state graph.
        public void HashLargeArraysWithin(object value)
        {
            if (value != null) m_ArrayHashRoots[value] = true;
        }

        public void Boundary(object value, string label)
        {
            if (value != null) m_Boundaries[value] = label;
        }

        public static object Capture(object value) => new DiagnosticSnapshot().Read(value);

        public object Read(object value, string path = "$") => Read(value, 0, path, HashLargeArrays);
        // Expand a labelled object's own fields once; references to it retain
        // their stable boundary labels. Used for the card/player state tables.
        public object ReadExpanded(object value, string path = "$") => Read(value, 0, path, HashLargeArrays, true);

        private object Read(object value, int depth, string path, bool hashArrays, bool expand = false)
        {
            ++m_Nodes;
            if (m_Nodes > 1000000 || depth > 256)
                throw new InvalidOperationException("Diagnostic snapshot exceeded its explicit "
                    + (m_Nodes > 1000000 ? "node" : "depth") + " bound (nodes=" + m_Nodes
                    + ", nodeLimit=1000000, depth=" + depth + ", depthLimit=256, path=" + path
                    + ", type=" + (value == null ? "null" : value.GetType().FullName) + ")");
            if (value == null) return null;
            Type type = value.GetType();
            hashArrays = hashArrays || m_ArrayHashRoots.ContainsKey(value);
            if (value is string || value is bool || value is char || type.IsPrimitive && !(value is float) && !(value is double)
                && !(value is IntPtr) && !(value is UIntPtr)) return value;
            if (value is double number)
                return new Dictionary<string, object> { ["$doubleBits"] = BitConverter.DoubleToInt64Bits(number).ToString("x16") };
            if (value is float single)
                return new Dictionary<string, object> { ["$floatBits"] = BitConverter.ToString(BitConverter.GetBytes(single)).Replace("-", "") };
            if (type.IsEnum) return new Dictionary<string, object> { ["$enum"] = type.FullName, ["value"] = Convert.ToInt64(value) };
            if (!expand && m_Boundaries.TryGetValue(value, out string boundary))
                return new Dictionary<string, object> { ["$external"] = boundary };
            string external = expand || External == null ? null : External(value);
            if (external != null) return new Dictionary<string, object> { ["$external"] = external };
            if (m_Seen.TryGetValue(value, out int old)) return new Dictionary<string, object> { ["$ref"] = old };
            int id = m_Seen.Count + 1;
            m_Seen.Add(value, id);
            var output = new Dictionary<string, object> { ["$id"] = id, ["$type"] = type.FullName };
            if (value is Type reflected)
            {
                output["name"] = reflected.AssemblyQualifiedName;
                return output;
            }
            if (value is MemberInfo member)
            {
                output["member"] = member.DeclaringType?.FullName + "." + member.Name;
                output["token"] = member.MetadataToken;
                return output;
            }
            if (value is IntPtr || value is UIntPtr)
            {
                output["omitted"] = "runtime pointer; not dereferenced or compared as game state";
                return output;
            }
            if (value is Delegate callback)
            {
                var callbacks = new List<object>();
                foreach (Delegate item in callback.GetInvocationList())
                    callbacks.Add(new Dictionary<string, object> { ["method"] = Read(item.Method, depth + 1, path + ".callbacks[" + callbacks.Count + "].method", hashArrays), ["target"] = Read(item.Target, depth + 1, path + ".callbacks[" + callbacks.Count + "].target", hashArrays) });
                output["callbacks"] = callbacks;
                return output;
            }
            if (value is Array array)
            {
                output["length"] = array.Length;
                int[] shape = new int[array.Rank], bounds = new int[array.Rank];
                for (int dimension = 0; dimension < array.Rank; dimension++)
                {
                    shape[dimension] = array.GetLength(dimension);
                    bounds[dimension] = array.GetLowerBound(dimension);
                }
                output["shape"] = shape;
                output["lowerBounds"] = bounds;
                if (hashArrays && type.GetElementType().IsPrimitive && array.Length > 256)
                {
                    byte[] bytes = new byte[Buffer.ByteLength(array)];
                    Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
                    using (SHA256 sha = SHA256.Create()) output["sha256"] = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                    output["byteOrder"] = BitConverter.IsLittleEndian ? "little" : "big";
                }
                else
                {
                    var items = new List<object>();
                    foreach (object item in array) items.Add(Read(item, depth + 1, path + "[" + items.Count + "]", hashArrays));
                    output["items"] = items;
                }
                return output;
            }
            // Enumerate only these exact BCL containers, never user IEnumerable.
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                var items = new List<object>();
                foreach (object item in (IList)value) items.Add(Read(item, depth + 1, path + "[" + items.Count + "]", hashArrays));
                output["items"] = items;
                return output;
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                var items = new List<object>();
                foreach (DictionaryEntry item in (IDictionary)value)
                    items.Add(new object[] { Read(item.Key, depth + 1, path + ".entries[" + items.Count + "].key", hashArrays), Read(item.Value, depth + 1, path + ".entries[" + items.Count + "].value", hashArrays) });
                output["entries"] = items;
                return output;
            }
            var ordered = new SortedDictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = type; current != null; current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    ordered[current.FullName + "." + field.Name] = field;
            var fields = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, FieldInfo> field in ordered) fields[field.Key] = Read(field.Value.GetValue(value), depth + 1, path + "." + field.Key, hashArrays);
            output["fields"] = fields;
            return output;
        }
    }
}
