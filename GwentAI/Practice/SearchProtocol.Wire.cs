using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GwentAI.Search;
using Newtonsoft.Json;

namespace GwentAI.Practice
{
    // Engine-free wire types of the neural search worker protocol.
    public partial class WorkerMessage
    {
        public const string Setup = "setup", Search = "search", Stop = "stop";
        public const string Ready = "ready", Progress = "progress", Done = "done", Error = "error";

        public string Type;
        public int Id;
        public string Context;

        // setup
        public int Seed;
        public string Starting;
        public DeckSpec P1;
        public DeckSpec P2;
        public string Observer;
        public List<DeckSpec> Prior;

        // search
        public List<string> Moves;
        public string Request;
        public List<string> Prefix;
        public List<int[]> Remembered;
        public int SearchSeed;
        public int Iterations;
        public int TimeBudgetMs;
        public bool? Ranked;
        public int? Worlds;
        [JsonConverter(typeof(NullablePlainDoubleConverter))]
        public double? CScale;
        public string SearchTier;
        public string Fingerprint;
        public long? Draws;
        public string Hidden;

        // ready, progress, done, error
        public string Message;
        public int Index;
        public double ReplayMs;
        public int Unfinished;
        public int Evaluated;
        public double CloneMs, DeterminizeMs, RunMs, DecideMs;
        public long Updates;
        public string Stall;
        public int ShownMismatches;
        public int DeckStatesLost;
        public long PriorCalls, HiddenFallbacks;
        public List<RootReport> Roots;

        private static readonly JsonSerializerSettings s_Json = CreateJsonSettings();

        private static JsonSerializerSettings CreateJsonSettings()
        {
            return new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore,
                Converters = { new ExactDoubleConverter() },
            };
        }

        public string Serialize()
        {
            return JsonConvert.SerializeObject(this, s_Json);
        }

        public static WorkerMessage Parse(string line)
        {
            return JsonConvert.DeserializeObject<WorkerMessage>(line, s_Json);
        }

        public static List<int[]> RememberedList(IDictionary<ushort, int> remembered)
        {
            return remembered == null ? null : remembered.Select(entry => new[] { (int)entry.Key, entry.Value }).ToList();
        }

        public static Dictionary<ushort, int> RememberedMap(List<int[]> remembered)
        {
            Dictionary<ushort, int> map = new Dictionary<ushort, int>();
            if (remembered != null)
            {
                foreach (int[] entry in remembered)
                {
                    map[(ushort)entry[0]] = entry[1];
                }
            }
            return map;
        }
    }

    public sealed class ExactDoubleConverter : JsonConverter
    {
        public override bool CanConvert(Type type)
        {
            return type == typeof(double);
        }

        public static string Encode(double value)
        {
            return "x" + BitConverter.DoubleToInt64Bits(value).ToString("x16");
        }

        public static double Decode(object value)
        {
            string text = value as string;
            if (text != null && text.Length == 17 && text[0] == 'x')
            {
                return BitConverter.Int64BitsToDouble(Convert.ToInt64(text.Substring(1), 16));
            }
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            writer.WriteValue(Encode((double)value));
        }

        public override object ReadJson(JsonReader reader, Type type, object existing, JsonSerializer serializer)
        {
            return Decode(reader.Value);
        }
    }

    public sealed class NullablePlainDoubleConverter : JsonConverter
    {
        public override bool CanConvert(Type type)
        {
            return type == typeof(double?);
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            if (value == null)
            {
                writer.WriteNull();
            }
            else
            {
                writer.WriteValue((double)value);
            }
        }

        public override object ReadJson(JsonReader reader, Type type, object existing, JsonSerializer serializer)
        {
            return reader.TokenType == JsonToken.Null ? (double?)null : ExactDoubleConverter.Decode(reader.Value);
        }
    }

    public static class WireFields
    {
        public static void Copy<T>(T from, T to)
        {
            foreach (System.Reflection.FieldInfo field in typeof(T).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                field.SetValue(to, field.GetValue(from));
            }
        }
    }

    public class RootReport
    {
        public string Key;
        public int Visits;
        public double Reward;
        public double Squares;
        public double Margin;
        public double MarginSquares;
        public int MarginCount;
        public double PriorSum;
        public int PriorCount;
        public List<RootReport> Children;

        public static RootReport Of(RootStat stat, bool withChildren)
        {
            return new RootReport
            {
                Key = stat.Key, Visits = stat.Visits, Reward = stat.Reward, Squares = stat.RewardSquares,
                Margin = stat.Margin, MarginSquares = stat.MarginSquares, MarginCount = stat.MarginCount,
                PriorSum = stat.PriorSum, PriorCount = stat.PriorCount,
                Children = withChildren && stat.Children != null ? stat.Children.Select(child => Of(child, false)).ToList() : null,
            };
        }

        public static List<RootReport> Of(IEnumerable<RootStat> stats, bool withChildren)
        {
            return stats.Select(stat => Of(stat, withChildren)).ToList();
        }

        public RootStat ToStat()
        {
            return new RootStat
            {
                Key = Key, Visits = Visits, Reward = Reward, RewardSquares = Squares, Margin = Margin, MarginSquares = MarginSquares, MarginCount = MarginCount,
                PriorSum = PriorSum, PriorCount = PriorCount,
            };
        }

        public static IEnumerable<RootStat> ToStats(IEnumerable<RootReport> reports)
        {
            return (reports ?? Enumerable.Empty<RootReport>()).Select(report => report.ToStat());
        }
    }
}
