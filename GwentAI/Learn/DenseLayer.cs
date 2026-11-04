using System;
using System.IO;

namespace GwentAI.Learn
{
    // The nets' dense layer: y = W x + b, W row-major [y][x], ReLU when asked.
    // Engine-free, so GwentAI.Tests checks it bit for bit against the plain
    // loop it replaced.
    public static class DenseLayer
    {
        // The scratch Forward needs for an input of `inputs` values.
        public static int BlocksFor(int inputs)
        {
            return inputs / 4 + 1;
        }

        // Each output keeps four partial sums: term i goes to sum i % 4 (the
        // inputs past the last whole group of four to sum 0), in order of i,
        // and the output is bias + ((s0 + s1) + (s2 + s3)). The order of
        // additions is fixed, so results do not depend on the machine.
        //
        // A group of four inputs that are all zero (ReLU outputs, an empty
        // zone of the encoding) is skipped. Its terms are w * (+-0) = +-0,
        // and adding a zero changes no partial sum: a nonzero sum stays as it
        // is, and a sum that starts at +0 stays +0 (+0 + -0 is +0, and a sum
        // of nonzero terms that cancels is +0 too). Every other term enters
        // the same sum in the same order as before, so each output is the
        // same double, bit for bit, for finite weights: Inf * 0 and NaN * 0
        // are NaN, so the nets read their weights through ReadWeights, which
        // refuses the others. The inputs may be anything. `blocks`
        // (BlocksFor(x.Length) entries) is the caller's scratch: the starts
        // of the nonzero groups.
        // `count` float32 weights of a net file. Every one must be finite:
        // Forward's skipped terms are +-0 only for a finite weight.
        public static float[] ReadWeights(BinaryReader reader, int count)
        {
            float[] values = new float[count];
            for (int i = 0; i < count; i++)
            {
                float value = reader.ReadSingle();
                if (float.IsNaN(value) || float.IsInfinity(value))
                {
                    throw new InvalidDataException($"Net weight {i} of {count} is {value}; a net's weights must be finite");
                }
                values[i] = value;
            }
            return values;
        }

        public static unsafe void Forward(double[] weights, double[] bias, double[] x, double[] y, bool relu, int[] blocks)
        {
            int n = x.Length;
            int outputs = y.Length;
            int blocked = n & ~3;
            if (weights.Length < outputs * n || bias.Length < outputs || blocks.Length < BlocksFor(n))
            {
                throw new ArgumentException($"dense layer of {outputs} x {n}: {weights.Length} weights, {bias.Length} biases, {blocks.Length} blocks");
            }
            int count = 0;
            for (int i = 0; i < blocked; i += 4)
            {
                if (x[i] != 0 || x[i + 1] != 0 || x[i + 2] != 0 || x[i + 3] != 0)
                {
                    blocks[count++] = i;
                }
            }
            fixed (double* w0 = weights, v0 = x)
            fixed (int* starts = blocks)
            {
                for (int o = 0; o < outputs; o++)
                {
                    double s0 = 0, s1 = 0, s2 = 0, s3 = 0;
                    double* row = w0 + o * n;
                    for (int b = 0; b < count; b++)
                    {
                        int i = starts[b];
                        double* w = row + i;
                        double* v = v0 + i;
                        s0 += w[0] * v[0];
                        s1 += w[1] * v[1];
                        s2 += w[2] * v[2];
                        s3 += w[3] * v[3];
                    }
                    for (int i = blocked; i < n; i++)
                    {
                        s0 += row[i] * v0[i];
                    }
                    double sum = bias[o] + ((s0 + s1) + (s2 + s3));
                    y[o] = relu && sum < 0 ? 0 : sum;
                }
            }
        }
    }
}
