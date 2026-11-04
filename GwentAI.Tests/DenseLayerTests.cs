using System;
using System.IO;
using GwentAI.Learn;
using Xunit;

namespace GwentAI.Tests
{
    // DenseLayer.Forward skips groups of four zero inputs and reads through
    // pointers; the nets' outputs must stay the same doubles, bit for bit, as
    // the plain loop it replaced (Reference, copied from ValueNet.Dense before
    // the change), or searches that tie on a last bit would play other moves.
    public class DenseLayerTests
    {
        private static void Reference(double[] weights, double[] bias, double[] x, double[] y, bool relu)
        {
            int n = x.Length;
            int blocked = n & ~3;
            for (int o = 0; o < y.Length; o++)
            {
                double s0 = 0, s1 = 0, s2 = 0, s3 = 0;
                int row = o * n;
                int i = 0;
                for (; i < blocked; i += 4)
                {
                    int w = row + i;
                    s0 += weights[w] * x[i];
                    s1 += weights[w + 1] * x[i + 1];
                    s2 += weights[w + 2] * x[i + 2];
                    s3 += weights[w + 3] * x[i + 3];
                }
                for (; i < n; i++)
                {
                    s0 += weights[row + i] * x[i];
                }
                double sum = bias[o] + ((s0 + s1) + (s2 + s3));
                y[o] = relu && sum < 0 ? 0 : sum;
            }
        }

        // Weights as the nets hold them: float32 values widened to double.
        private static double[] Weights(Random random, int count, double scale)
        {
            double[] values = new double[count];
            for (int i = 0; i < count; i++)
            {
                values[i] = (float)((random.NextDouble() * 2 - 1) * scale);
            }
            return values;
        }

        // Inputs of the kinds the nets see: dense, ReLU outputs (about half
        // +0 and some -0), the encoding's empty zones (runs of 32 zeros),
        // all zeros, and exact cancellations.
        private static double[] Inputs(Random random, int n, int kind)
        {
            double[] x = new double[n];
            for (int i = 0; i < n; i++)
            {
                double value = (random.NextDouble() * 2 - 1) * 3;
                switch (kind)
                {
                    case 0: x[i] = value; break;
                    case 1: x[i] = value < 0 ? (random.Next(4) == 0 ? -0.0 : 0.0) : value; break;
                    case 2: x[i] = (i / 32) % 3 == 1 ? 0.0 : value; break;
                    case 3: x[i] = random.Next(3) == 0 ? -0.0 : 0.0; break;
                    default: x[i] = random.Next(5) == 0 ? value : 0.0; break;
                }
            }
            return x;
        }

        [Theory]
        [InlineData(128, 582)]
        [InlineData(128, 540)]
        [InlineData(64, 128)]
        [InlineData(64, 64)]
        [InlineData(3, 64)]
        [InlineData(5, 7)]
        [InlineData(2, 2)]
        public void OutputsAreTheReferenceBitForBit(int outputs, int inputs)
        {
            Random random = new Random(outputs * 1000 + inputs);
            int[] blocks = new int[DenseLayer.BlocksFor(inputs)];
            for (int trial = 0; trial < 200; trial++)
            {
                double[] weights = Weights(random, outputs * inputs, 0.2);
                double[] bias = Weights(random, outputs, 0.5);
                if (trial % 7 == 0)
                {
                    Array.Clear(bias, 0, bias.Length);
                }
                double[] x = Inputs(random, inputs, trial % 5);
                foreach (bool relu in new[] { true, false })
                {
                    double[] expected = new double[outputs];
                    double[] actual = new double[outputs];
                    Reference(weights, bias, x, expected, relu);
                    DenseLayer.Forward(weights, bias, x, actual, relu, blocks);
                    for (int o = 0; o < outputs; o++)
                    {
                        Assert.Equal(BitConverter.DoubleToInt64Bits(expected[o]), BitConverter.DoubleToInt64Bits(actual[o]));
                    }
                }
            }
        }

        [Fact]
        public void CancellingTermsGiveTheReferenceZero()
        {
            // w * x terms that cancel to +0 inside a partial sum, beside zero groups.
            double[] weights = { 1, 1, 1, 1, -1, -1, -1, -1, 0.5, 0.25, 2, 4 };
            double[] x = { 0.5, 0.25, 2, 4, 0.5, 0.25, 2, 4, -0.0, 0.0, -0.0, 0.0 };
            double[] bias = { -0.0 };
            int[] blocks = new int[DenseLayer.BlocksFor(x.Length)];
            double[] expected = new double[1], actual = new double[1];
            Reference(weights, bias, x, expected, false);
            DenseLayer.Forward(weights, bias, x, actual, false, blocks);
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected[0]), BitConverter.DoubleToInt64Bits(actual[0]));
        }

        // The skip is exact for any input: NaN and the infinities are not
        // zero, so their groups are summed as before; denormals are ordinary
        // nonzero values.
        [Fact]
        public void NonFiniteAndDenormalInputsGiveTheReference()
        {
            double[] specials =
            {
                double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.Epsilon, -double.Epsilon,
                BitConverter.Int64BitsToDouble(0x000FFFFFFFFFFFFF), float.Epsilon, 0.0, -0.0,
            };
            Random random = new Random(11);
            const int outputs = 9, inputs = 23;
            int[] blocks = new int[DenseLayer.BlocksFor(inputs)];
            for (int trial = 0; trial < 300; trial++)
            {
                double[] weights = Weights(random, outputs * inputs, 0.2);
                for (int k = 0; k < 4; k++)
                {
                    // Finite weights at the edges: float32 denormals and zeros.
                    double[] edges = { float.Epsilon, -float.Epsilon, 1.1754942E-38f, 0.0, -0.0 };
                    weights[random.Next(weights.Length)] = edges[random.Next(edges.Length)];
                }
                double[] bias = Weights(random, outputs, 0.5);
                double[] x = Inputs(random, inputs, trial % 5);
                for (int k = 1 + trial % 3; k > 0; k--)
                {
                    x[random.Next(inputs)] = specials[random.Next(specials.Length)];
                }
                foreach (bool relu in new[] { true, false })
                {
                    double[] expected = new double[outputs];
                    double[] actual = new double[outputs];
                    Reference(weights, bias, x, expected, relu);
                    DenseLayer.Forward(weights, bias, x, actual, relu, blocks);
                    for (int o = 0; o < outputs; o++)
                    {
                        Assert.Equal(BitConverter.DoubleToInt64Bits(expected[o]), BitConverter.DoubleToInt64Bits(actual[o]));
                    }
                }
            }
        }

        [Fact]
        public void NoInputsGiveTheBias()
        {
            double[] bias = { 0.25, -0.0, -1.5 };
            foreach (bool relu in new[] { true, false })
            {
                double[] expected = new double[3], actual = new double[3];
                Reference(new double[0], bias, new double[0], expected, relu);
                DenseLayer.Forward(new double[0], bias, new double[0], actual, relu, new int[DenseLayer.BlocksFor(0)]);
                for (int o = 0; o < 3; o++)
                {
                    Assert.Equal(BitConverter.DoubleToInt64Bits(expected[o]), BitConverter.DoubleToInt64Bits(actual[o]));
                }
            }
        }

        private static BinaryReader Floats(params float[] values)
        {
            MemoryStream stream = new MemoryStream();
            BinaryWriter writer = new BinaryWriter(stream);
            foreach (float value in values)
            {
                writer.Write(value);
            }
            writer.Flush();
            stream.Position = 0;
            return new BinaryReader(stream);
        }

        // A weight w on a zero input is skipped, which is exact only when
        // w * 0 is a zero: Inf * 0 and NaN * 0 are NaN. Every net in
        // data/model and data/eval is finite (2026-11-01: 108 files).
        [Theory]
        [InlineData(float.NaN)]
        [InlineData(float.PositiveInfinity)]
        [InlineData(float.NegativeInfinity)]
        public void NetsRefuseNonFiniteWeights(float weight)
        {
            Assert.Throws<InvalidDataException>(() => DenseLayer.ReadWeights(Floats(0.5f, weight, 1f), 3));
        }

        [Fact]
        public void NetsReadFiniteWeightsAsStored()
        {
            float[] stored = { float.Epsilon, -0.0f, float.MaxValue, -1.5e-40f, 1f };
            float[] read = DenseLayer.ReadWeights(Floats(stored), stored.Length);
            Assert.Equal(stored.Length, read.Length);
            for (int i = 0; i < stored.Length; i++)
            {
                Assert.Equal(BitConverter.DoubleToInt64Bits(stored[i]), BitConverter.DoubleToInt64Bits(read[i]));
            }
        }

        [Fact]
        public void RefusesTooFewWeights()
        {
            Assert.Throws<ArgumentException>(() =>
                DenseLayer.Forward(new double[5], new double[2], new double[3], new double[2], false, new int[DenseLayer.BlocksFor(3)]));
        }
    }
}
