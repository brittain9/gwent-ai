using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using GwentAI.Learn;

namespace GwentHost
{
    // `--self-test net-dump`: the shipped AI's own ValueNet and PolicyNet on
    // encoded inputs, for the native nets (engine/src/nets; plan 2026-10-19,
    // stage B). Environment: NET_DUMP_VNET, NET_DUMP_PNET (the net files),
    // NET_DUMP_CASES (engine/fixtures/nets-dump/cases-in.txt format),
    // NET_DUMP_OUT (output file), optional NET_DUMP_FS (a full-state .vnet) and
    // NET_DUMP_ROUNDS (timing rounds). Input lines (integers):
    //   V <ncards> <124 globals> <7 * ncards card ints>
    //   P <ncards> <124 globals> <7 * ncards card ints> <4 context ints> <nopt> <8 * nopt option ints>
    // Output: one line per input, the doubles as IEEE bit patterns (16 hex digits);
    // OUT.probs holds Probabilities(scores, 0.67) for each policy input;
    // OUT.fs the full-state ensemble's value for each value input;
    // OUT.folded the folded pass (FoldedScores, :fold) over the policy inputs in order, two sequences, a
    // line per input, "1 bits..." and "2 bits...": sequence 1 on slot 0 after a ResetFold, sequence 2 after
    // a ResetFold with the slot alternating (the policy input's place among the policy inputs, modulo 2) and
    // a ResetFold before the middle input (engine/fixtures/nets-dump/make-folded.py, engine/tests/B_nets.rs).
    internal static class NetDumps
    {
        public static int Run()
        {
            string[] args =
            {
                Env("NET_DUMP_VNET"), Env("NET_DUMP_PNET"), Env("NET_DUMP_CASES"), Env("NET_DUMP_OUT"),
                Environment.GetEnvironmentVariable("NET_DUMP_ROUNDS") ?? "0", Environment.GetEnvironmentVariable("NET_DUMP_FS"),
            };
            if (args[5] == null) Array.Resize(ref args, 5);
            return NetDumpsImpl.Dump(args);
        }

        private static string Env(string name)
        {
            string value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(value)) throw new ArgumentException("set " + name);
            return value;
        }
    }

    internal static class NetDumpsImpl
    {
        sealed class Case
        {
            public bool Policy;
            public EncodedState State = new EncodedState();
            public int[] Context = new int[4];
            public int[] Options = new int[0];
            public int OptionCount;
        }

        static Case Parse(string line)
        {
            string[] t = line.Split(' ');
            int at = 0;
            Case c = new Case { Policy = t[at++] == "P" };
            int n = int.Parse(t[at++], CultureInfo.InvariantCulture);
            for (int i = 0; i < StateEncoder.GlobalCount; i++) c.State.Globals[i] = int.Parse(t[at++], CultureInfo.InvariantCulture);
            c.State.CardCount = n;
            if (c.State.Cards.Length < n * StateEncoder.CardFields) c.State.Cards = new int[n * StateEncoder.CardFields];
            for (int i = 0; i < n * StateEncoder.CardFields; i++) c.State.Cards[i] = int.Parse(t[at++], CultureInfo.InvariantCulture);
            if (c.Policy)
            {
                for (int i = 0; i < 4; i++) c.Context[i] = int.Parse(t[at++], CultureInfo.InvariantCulture);
                c.OptionCount = int.Parse(t[at++], CultureInfo.InvariantCulture);
                c.Options = new int[c.OptionCount * OptionEncoder.OptionFields];
                for (int i = 0; i < c.Options.Length; i++) c.Options[i] = int.Parse(t[at++], CultureInfo.InvariantCulture);
            }
            return c;
        }

        static string B(double x) { return BitConverter.DoubleToInt64Bits(x).ToString("x16", CultureInfo.InvariantCulture); }
        static string R(double x) { return x.ToString("R", CultureInfo.InvariantCulture); }

        public static int Dump(string[] args)
        {
            ValueNet vnet = ValueNet.Load(args[0]);
            PolicyNet pnet = PolicyNet.Load(args[1]);
            int rounds = args.Length > 4 ? int.Parse(args[4]) : 0;
            List<Case> cases = new List<Case>();
            foreach (string line in File.ReadAllLines(args[2])) if (line.Length > 0) cases.Add(Parse(line));
            StringBuilder text = new StringBuilder();
            StringBuilder probs = new StringBuilder();
            const double ProbabilityTemperature = 0.67;
            const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            foreach (Case c in cases)
            {
                if (!c.Policy)
                {
                    double[] o = vnet.Evaluate(c.State);
                    text.Append(B(o[0])).Append(' ').Append(B(o[1])).Append(' ').Append(B(o[2])).Append('\n');
                }
                else
                {
                    // Scores' buffer holds 32 options until Add grows it; a request
                    // fed straight to Scores grows it here the same way.
                    if (c.OptionCount > 32)
                    {
                        typeof(PolicyNet).GetField("m_Scores", Private).SetValue(pnet, new double[c.OptionCount * 2]);
                        typeof(PolicyNet).GetField("m_Probs", Private).SetValue(pnet, new double[c.OptionCount * 2]);
                    }
                    double[] s = pnet.Scores(c.State, c.Context, c.Options, c.OptionCount);
                    for (int i = 0; i < c.OptionCount; i++) text.Append(i > 0 ? " " : "").Append(B(s[i]));
                    text.Append('\n');
                    // Probabilities reads the option count Add keeps.
                    typeof(PolicyNet).GetField("m_OptionCount", Private).SetValue(pnet, c.OptionCount);
                    double[] p = pnet.Probabilities(s, ProbabilityTemperature);
                    for (int i = 0; i < c.OptionCount; i++) probs.Append(i > 0 ? " " : "").Append(B(p[i]));
                    probs.Append('\n');
                }
            }
            File.WriteAllText(args[3], text.ToString());
            File.WriteAllText(args[3] + ".probs", probs.ToString());
            List<Case> policies = cases.FindAll(c => c.Policy);
            StringBuilder folded = new StringBuilder();
            for (int sequence = 1; sequence <= 2; sequence++)
            {
                pnet.ResetFold();
                for (int i = 0; i < policies.Count; i++)
                {
                    Case c = policies[i];
                    if (sequence == 2 && i == policies.Count / 2)
                    {
                        pnet.ResetFold();
                    }
                    if (c.OptionCount > 32)
                    {
                        typeof(PolicyNet).GetField("m_Scores", Private).SetValue(pnet, new double[c.OptionCount * 2]);
                        typeof(PolicyNet).GetField("m_Probs", Private).SetValue(pnet, new double[c.OptionCount * 2]);
                    }
                    double[] f = pnet.FoldedScores(c.State, c.Context, c.Options, c.OptionCount, sequence == 2 ? i % 2 : 0);
                    folded.Append(sequence);
                    for (int o = 0; o < c.OptionCount; o++) folded.Append(' ').Append(B(f[o]));
                    folded.Append('\n');
                }
            }
            File.WriteAllText(args[3] + ".folded", folded.ToString());
            if (args.Length > 5)
            {
                // A full-state ensemble (file version 2) on the same value inputs:
                // each is read as if it were a full-state view, which exercises the
                // mirror and the ensemble arithmetic.
                ValueNet ensemble = ValueNet.Load(args[5]);
                StringBuilder fs = new StringBuilder();
                foreach (Case c in cases) if (!c.Policy) fs.Append(B(ensemble.Evaluate(c.State)[0])).Append('\n');
                File.WriteAllText(args[3] + ".fs", fs.ToString());
            }
            if (rounds > 0)
            {
                long options = 0, nv = 0, np = 0;
                foreach (Case c in cases) { if (c.Policy) { np++; options += c.OptionCount; } else nv++; }
                double sink = 0;
                for (int pass = 0; pass < 2; pass++)  // pass 0 warms the JIT
                {
                    int r = pass == 0 ? Math.Max(1, rounds / 10) : rounds;
                    Stopwatch vw = Stopwatch.StartNew();
                    for (int k = 0; k < r; k++) foreach (Case c in cases) if (!c.Policy) sink += vnet.Evaluate(c.State)[0];
                    vw.Stop();
                    Stopwatch pw = Stopwatch.StartNew();
                    for (int k = 0; k < r; k++) foreach (Case c in cases) if (c.Policy) sink += pnet.Scores(c.State, c.Context, c.Options, c.OptionCount)[0];
                    pw.Stop();
                    if (pass == 1)
                    {
                        Console.WriteLine("timing vnet_evals_per_s " + R((double)nv * r / vw.Elapsed.TotalSeconds));
                        Console.WriteLine("timing pnet_requests_per_s " + R((double)np * r / pw.Elapsed.TotalSeconds));
                        Console.WriteLine("timing pnet_mean_options " + R((double)options / Math.Max(1, np)));
                    }
                }
                Console.WriteLine("sink " + R(sink));
            }
            return 0;
        }
    }
}
