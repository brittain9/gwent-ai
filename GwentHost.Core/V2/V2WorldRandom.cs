using System;
using GwentAI.Search;

namespace GwentHost.V2
{
    // Native Practice searches one environment. Its search seed, world-attempt sequence,
    // 24-bit belief draws and bounded shuffle draws must all select the same world.
    internal sealed class V2WorldRandom : Random
    {
        private readonly SplitMix64 m_Stream;

        internal V2WorldRandom(int searchSeed, int attempt) : base(0)
        {
            const ulong environmentSalt = 0xBF58_476D_1CE4_E5B9UL;
            const ulong increment = 0x9E37_79B9_7F4A_7C15UL;
            // Attempts start at 1. FastRng::new adds one more increment.
            m_Stream = new SplitMix64(unchecked((uint)(searchSeed & int.MaxValue) + environmentSalt +
                ((ulong)attempt + 1) * increment));
        }

        protected override double Sample() => NextDouble();

        public override int Next() => (int)(m_Stream.NextULong() % (uint)int.MaxValue);

        public override int Next(int maxValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maxValue);
            return maxValue <= 1 ? 0 : (int)(m_Stream.NextULong() % (uint)maxValue);
        }

        public override int Next(int minValue, int maxValue)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(minValue, maxValue);
            long range = (long)maxValue - minValue;
            return range <= 1 ? minValue : (int)(minValue + (long)(m_Stream.NextULong() % (ulong)range));
        }

        public override double NextDouble() => (m_Stream.NextULong() >> 40) / 16777216d;

        public override void NextBytes(byte[] buffer)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            NextBytes(buffer.AsSpan());
        }

        public override void NextBytes(Span<byte> buffer)
        {
            for (int index = 0; index < buffer.Length; index += 8)
            {
                ulong bits = m_Stream.NextULong();
                for (int offset = 0; offset < 8 && index + offset < buffer.Length; offset++)
                {
                    buffer[index + offset] = (byte)(bits >> (8 * offset));
                }
            }
        }

        internal int NextGameSeed() => Math.Max(1, (int)(m_Stream.NextULong() & int.MaxValue));
    }
}
