using Newtonsoft.Json.Linq;

namespace GwentAI.Tests
{
    internal static class SyntheticArena
    {
        public static string Json()
        {
            JArray cards = new JArray();
            string[] tiers = { "gold", "silver", "bronze", "leader" };
            for (int tier = 0; tier < tiers.Length; tier++)
            {
                for (int index = 0; index < (tier == 3 ? 8 : 120); index++)
                {
                    cards.Add(new JObject
                    {
                        ["id"] = 10000 + tier * 1000 + index,
                        ["tier"] = tiers[tier],
                        ["score"] = 2.0 + index % 20,
                        ["upside"] = 0.0,
                        ["tags"] = new JArray(),
                    });
                }
            }
            return new JObject { ["cards"] = cards }.ToString();
        }
    }
}
