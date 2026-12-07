using System;
using System.Linq;
using System.Numerics;
using GwentCore;
using GwentGameplay;

namespace GwentHost.V2
{
    /// <summary>Rebuilds model inputs from the installed client's templates.</summary>
    internal static class V2StaticTags
    {
        internal const int Width = 80;
        private const int CategoryColumns = 48;
        private const int SemanticColumns = 16;
        private const int MaxBits = 256;

        internal static float[] Build(V2Catalog catalog)
        {
            var categoryCounts = new int[MaxBits];
            var semanticCounts = new int[MaxBits];
            var templates = new CardTemplate[catalog.VocabSize];
            for (int row = 1; row < templates.Length; row++)
            {
                CardTemplate template = catalog.TemplatesById[catalog.VocabToTemplate[row]];
                templates[row] = template;
                CountBits(template.Categories?.Value?.BitMasks, categoryCounts);
                CountBits(template.SemanticTags?.Value?.BitMasks, semanticCounts);
            }
            int[] categories = TopBits(categoryCounts, CategoryColumns);
            int[] semantics = TopBits(semanticCounts, SemanticColumns);
            var tags = new float[checked(templates.Length * Width)];
            for (int row = 1; row < templates.Length; row++)
            {
                CardTemplate template = templates[row];
                StaticCardMeta meta = catalog.MetaByVocab[row];
                Span<float> features = tags.AsSpan(row * Width, Width);
                WriteBits(template.Categories?.Value?.BitMasks, categories, features);
                WriteBits(template.SemanticTags?.Value?.BitMasks, semantics, features[CategoryColumns..]);
                int faction = meta.Faction switch
                {
                    EFactionId.Monsters => 1,
                    EFactionId.Nilfgaard => 2,
                    EFactionId.NorthernRealms => 3,
                    EFactionId.Scoiatael => 4,
                    EFactionId.Skellige => 5,
                    _ => 0,
                };
                features[64 + faction] = 1f;
                features[70] = meta.Tier == ECardTier.Bronze ? 1f : 0f;
                features[71] = meta.Tier == ECardTier.Silver ? 1f : 0f;
                features[72] = meta.Tier == ECardTier.Gold ? 1f : 0f;
                features[73] = meta.Tier == ECardTier.Leader ? 1f : 0f;
                features[74] = meta.IsUnit ? 1f : 0f;
                features[75] = meta.IsUnit ? 0f : 1f;
                features[76] = meta.IsDisloyal ? 1f : 0f;
                features[77] = meta.IsAmbush ? 1f : 0f;
                features[78] = template.Power / 20f;
                features[79] = template.Armor / 10f;
            }
            return tags;
        }

        private static void CountBits(ulong[] words, int[] counts)
        {
            int wordCount = Math.Min(words?.Length ?? 0, MaxBits / 64);
            for (int word = 0; word < wordCount; word++)
            {
                ulong bits = words[word];
                while (bits != 0)
                {
                    counts[word * 64 + BitOperations.TrailingZeroCount(bits)]++;
                    bits &= bits - 1;
                }
            }
        }

        private static int[] TopBits(int[] counts, int limit)
        {
            return Enumerable.Range(0, counts.Length)
                .Where(bit => counts[bit] > 0)
                .OrderByDescending(bit => counts[bit])
                .ThenBy(bit => bit)
                .Take(limit)
                .ToArray();
        }

        private static void WriteBits(ulong[] words, int[] bits, Span<float> features)
        {
            int wordCount = words?.Length ?? 0;
            for (int column = 0; column < bits.Length; column++)
            {
                int bit = bits[column];
                int word = bit / 64;
                if (word < wordCount && (words[word] & (1UL << (bit % 64))) != 0)
                {
                    features[column] = 1f;
                }
            }
        }
    }
}
