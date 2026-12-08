using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace GwentHost.V2
{
    internal sealed record V2SearchTierDefaults(
        [property: JsonPropertyName("worlds")] int Worlds = 0,
        [property: JsonPropertyName("iters")] int Iters = 0,
        [property: JsonPropertyName("mulligan_worlds")] int MulliganWorlds = 0,
        [property: JsonPropertyName("mulligan_iters")] int MulliganIters = 0,
        [property: JsonPropertyName("c_scale")] double? CScale = null);

    internal sealed record V2SearchDefaults(
        [property: JsonPropertyName("c_scale")] double CScale = 1.0,
        [property: JsonPropertyName("root_temp")] double RootTemp = 1.08,
        [property: JsonPropertyName("priv_blend")] double PrivBlend = 0.35,
        [property: JsonPropertyName("min_pass_visits")] int MinPassVisits = 4,
        [property: JsonPropertyName("c_puct")] double CPuct = 1.25,
        [property: JsonPropertyName("midturn_topk")] int MidturnTopK = 4,
        [property: JsonPropertyName("max_midturn_steps")] int MaxMidturnSteps = 10,
        [property: JsonPropertyName("search_tiers")] IReadOnlyDictionary<string, V2SearchTierDefaults> SearchTiers = null)
    {
        internal static readonly V2SearchDefaults Standard = new();

        public bool Equals(V2SearchDefaults other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            if (CScale != other.CScale || RootTemp != other.RootTemp || PrivBlend != other.PrivBlend ||
                MinPassVisits != other.MinPassVisits || CPuct != other.CPuct ||
                MidturnTopK != other.MidturnTopK || MaxMidturnSteps != other.MaxMidturnSteps)
            {
                return false;
            }
            if (ReferenceEquals(SearchTiers, other.SearchTiers)) return true;
            if (SearchTiers == null || other.SearchTiers == null || SearchTiers.Count != other.SearchTiers.Count)
            {
                return false;
            }
            foreach (var kv in SearchTiers)
            {
                if (!other.SearchTiers.TryGetValue(kv.Key, out V2SearchTierDefaults rhs) || !Equals(kv.Value, rhs))
                {
                    return false;
                }
            }
            return true;
        }

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(CScale);
            hc.Add(RootTemp);
            hc.Add(PrivBlend);
            hc.Add(MinPassVisits);
            hc.Add(CPuct);
            hc.Add(MidturnTopK);
            hc.Add(MaxMidturnSteps);
            hc.Add(SearchTiers?.Count ?? 0);
            return hc.ToHashCode();
        }

        internal static V2SearchDefaults Load(string path)
        {
            if (!File.Exists(path)) return Standard;
            try
            {
                using var stream = File.OpenRead(path);
                using var metadata = JsonDocument.Parse(stream);
                if (metadata.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"Expected a JSON object in {path}");

                V2SearchDefaults settings = Standard;
                if (metadata.RootElement.TryGetProperty("search_defaults", out var block))
                {
                    settings = block.Deserialize<V2SearchDefaults>();
                    if (settings == null || !float.IsFinite((float)settings.CScale) || settings.CScale < 0 ||
                        !float.IsFinite((float)settings.RootTemp) || settings.RootTemp <= 0 ||
                        !double.IsFinite(settings.PrivBlend) || settings.PrivBlend is < 0 or > 1 ||
                        settings.MinPassVisits < 0 || !float.IsFinite((float)settings.CPuct) || settings.CPuct < 0 ||
                        settings.MidturnTopK < 0 || settings.MaxMidturnSteps < 1)
                    {
                        throw new InvalidDataException($"Invalid search_defaults in {path}");
                    }
                }

                IReadOnlyDictionary<string, V2SearchTierDefaults> tiers = settings.SearchTiers;
                if (metadata.RootElement.TryGetProperty("search_tiers", out var tiersBlock) &&
                    tiersBlock.ValueKind != JsonValueKind.Null)
                {
                    if (tiersBlock.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidDataException($"Invalid search_tiers in {path}");
                    }
                    tiers = tiersBlock.Deserialize<Dictionary<string, V2SearchTierDefaults>>();
                }
                if (tiers != null)
                {
                    var normalized = new Dictionary<string, V2SearchTierDefaults>(tiers.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in tiers)
                    {
                        V2SearchTierDefaults t = kv.Value;
                        if (string.IsNullOrWhiteSpace(kv.Key) || t == null || t.Worlds <= 0 || t.Iters <= 0 ||
                            t.MulliganWorlds < 0 || t.MulliganIters < 0 ||
                            (t.CScale.HasValue && (!float.IsFinite((float)t.CScale.Value) || t.CScale.Value < 0)))
                        {
                            throw new InvalidDataException($"Invalid search_tiers entry '{kv.Key}' in {path}");
                        }
                        normalized[kv.Key.Trim()] = t;
                    }
                    settings = settings with { SearchTiers = normalized };
                }
                return settings;
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Invalid ONNX metadata in {path}: {ex.Message}", ex);
            }
        }
    }

    public sealed class V2BatchInputs
    {
        public int BatchSize;
        public int MaxEntities;
        public int MaxActions;
        public int MaxPrivHand;

        public long[] EntityIds;
        public long[] EntityZones;
        public float[] EntityFeats;
        public long[] EntityCount;
        public float[] Globals;
        public long[] SourceTemplateId;
        public long[] ActionCardIds;
        public long[] ActionLeftIds;
        public long[] ActionRightIds;
        public long[] ActionKinds;
        public float[] ActionFeats;
        public long[] ActionCount;
        public long[] PrivHandIds;
        public float[] PrivHandFeats;
        public long[] PrivHandCount;
        public float[] PrivFeats;

        private static void Grow<T>(ref T[] buffer, int needed)
        {
            if (buffer == null || buffer.Length < needed)
            {
                buffer = new T[needed];
            }
        }

        public void EnsureCapacity(int batchSize, int maxEntities, int maxActions, int maxPrivHand)
        {
            int eLen = batchSize * maxEntities;
            int aLen = batchSize * maxActions;
            int phLen = batchSize * maxPrivHand;
            Grow(ref EntityIds, eLen);
            Grow(ref EntityZones, eLen);
            Grow(ref EntityFeats, eLen * V2Encoder.EntityFeatDim);
            Grow(ref EntityCount, batchSize);
            Grow(ref Globals, batchSize * V2Encoder.GlobalFeatDim);
            Grow(ref SourceTemplateId, batchSize);
            Grow(ref ActionCardIds, aLen);
            Grow(ref ActionLeftIds, aLen);
            Grow(ref ActionRightIds, aLen);
            Grow(ref ActionKinds, aLen);
            Grow(ref ActionFeats, aLen * V2Encoder.ActionFeatDim);
            Grow(ref ActionCount, batchSize);
            Grow(ref PrivHandIds, phLen);
            Grow(ref PrivHandFeats, phLen * V2Encoder.PrivHandFeatDim);
            Grow(ref PrivHandCount, batchSize);
            Grow(ref PrivFeats, batchSize * V2Encoder.PrivFeatDim);
        }
    }

    public sealed class V2FullOutputs
    {
        public int BatchSize;
        public int MaxActions;
        public int VocabSize;
        public float[] PolicyLogits;     // [B * MaxActions]
        public float[] FairV;            // [B]
        public float[] PrivV;            // [B]
        public float[] BeliefHandProbs;  // [B * VocabSize]
        public float[] BeliefDeckProbs;  // [B * VocabSize]
        public float[] BeliefBuffs;      // [B * 4]
    }

    /// <summary>
    /// Clean-room ONNX Runtime inference wrapper for the V2 Gwent2018Transformer ensemble
    /// (v2_ensemble.onnx + v2_midturn.onnx). Automatically probes GPU execution providers
    /// (CUDA -> DirectML -> CoreML) and falls back cleanly to multi-threaded CPU.
    /// </summary>
    public sealed class V2OnnxModel : IDisposable
    {
        private static readonly string[] s_FullOutputs =
            { "policy_logits", "fair_v", "priv_v", "belief_hand_probs", "belief_deck_probs", "belief_buffs" };
        private static readonly string[] s_RootOutputs =
            { "policy_logits", "fair_v", "belief_hand_probs", "belief_deck_probs", "belief_buffs" };
        private static readonly string[] s_BaselineOutputs = { "fair_v", "priv_v" };
        private static readonly string[] s_BaselineFairOnlyOutputs = { "fair_v" };
        private static readonly string[] s_BaselinePrivOnlyOutputs = { "priv_v" };
        private static readonly string[] s_LeafOutputs = { "policy_logits", "fair_v", "priv_v" };
        private static readonly string[] s_LeafFairOnlyOutputs = { "policy_logits", "fair_v" };
        private static readonly string[] s_LeafPrivOnlyOutputs = { "policy_logits", "priv_v" };
        private static readonly string[] s_MidturnPolicyOutput = { "policy_logits" };

        private readonly DirectoryInfo m_LocalModels;
        private readonly InferenceSession m_Ensemble;
        private readonly InferenceSession m_Midturn;
        private readonly bool m_MidturnTakesPriv;
        private readonly bool m_MidturnHasFairV;
        private readonly bool m_MidturnHasPrivV;

        public string ProviderName { get; }
        public bool MidturnHasValues => m_MidturnHasFairV && m_MidturnHasPrivV;
        internal V2SearchDefaults SearchDefaults { get; }

        public static string ResolveModelDir(string explicitDir)
        {
            if (!string.IsNullOrEmpty(explicitDir))
            {
                return explicitDir;
            }
            string envDir = Environment.GetEnvironmentVariable("GWENT_V2_ONNX_DIR") ?? Environment.GetEnvironmentVariable("GWENT_V2_MODEL_DIR");
            if (!string.IsNullOrEmpty(envDir))
            {
                return envDir;
            }
            string[] candidates =
            {
                Path.Combine("data", "model", "v2-onnx"),
                Path.Combine(AppContext.BaseDirectory, "..", "..", "data", "model", "v2-onnx"),
            };
            foreach (string c in candidates)
            {
                if (File.Exists(Path.Combine(c, "v2_ensemble.onnx")) && File.Exists(Path.Combine(c, "v2_midturn.onnx")))
                {
                    return Path.GetFullPath(c);
                }
            }
            return candidates[0];
        }

        [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "sysctlbyname", CharSet = CharSet.Ansi)]
        private static extern int SysctlByName(string name, out int value, ref nuint size, IntPtr newp, nuint newlen);

        private static int DetectCpuThreads()
        {
            if (OperatingSystem.IsMacOS())
            {
                try
                {
                    nuint size = (nuint)sizeof(int);
                    if (SysctlByName("hw.perflevel0.physicalcpu", out int pCores, ref size, IntPtr.Zero, 0) == 0 && pCores >= 2)
                    {
                        return Math.Clamp(pCores, 2, 12);
                    }
                }
                catch
                {
                    // Fall back to ProcessorCount heuristic below.
                }
            }
            return Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        }

        public V2OnnxModel(string modelDir, int cpuThreads = 0, Action<string> log = null,
            Func<float[]> clientTags = null)
        {
            string ensPath = Path.Combine(modelDir, "v2_ensemble.onnx");
            string midPath = Path.Combine(modelDir, "v2_midturn.onnx");
            if (!File.Exists(ensPath))
            {
                throw new FileNotFoundException("Neural ONNX ensemble model not found", ensPath);
            }
            if (!File.Exists(midPath))
            {
                throw new FileNotFoundException("Neural ONNX midturn model not found", midPath);
            }

            if (cpuThreads <= 0)
            {
                cpuThreads = DetectCpuThreads();
            }

            string metadataPath = Path.Combine(modelDir, "v2_meta.json");
            SearchDefaults = V2SearchDefaults.Load(metadataPath);
            OrtEnv.Instance().DisableTelemetryEvents();
            m_LocalModels = PrepareClientTags(metadataPath, ensPath, midPath, clientTags);
            if (m_LocalModels != null)
            {
                ensPath = Path.Combine(m_LocalModels.FullName, Path.GetFileName(ensPath));
                midPath = Path.Combine(m_LocalModels.FullName, Path.GetFileName(midPath));
            }
            try
            {
                m_Ensemble = CreateSession(ensPath, cpuThreads, log, out string ensembleProvider);
                m_Midturn = CreateSession(midPath, cpuThreads, log, out string midturnProvider);
                m_MidturnTakesPriv = m_Midturn.InputMetadata.ContainsKey("priv_hand_ids");
                m_MidturnHasFairV = m_Midturn.OutputMetadata.ContainsKey("fair_v");
                m_MidturnHasPrivV = m_Midturn.OutputMetadata.ContainsKey("priv_v");
                ProviderName = ensembleProvider == midturnProvider ? ensembleProvider
                    : $"ensemble {ensembleProvider}, midturn {midturnProvider}";
            }
            catch
            {
                Dispose();
                throw;
            }
            log?.Invoke($"Neural ONNX loaded from {modelDir} on {ProviderName} (threads={cpuThreads}, " +
                $"c_scale={SearchDefaults.CScale}, root_temp={SearchDefaults.RootTemp}, priv_blend={SearchDefaults.PrivBlend}, " +
                $"min_pass_visits={SearchDefaults.MinPassVisits}, c_puct={SearchDefaults.CPuct}, " +
                $"midturn_topk={SearchDefaults.MidturnTopK}, max_midturn_steps={SearchDefaults.MaxMidturnSteps}, " +
                $"midturn_values={MidturnHasValues})");
        }

        private static DirectoryInfo PrepareClientTags(string metadataPath, string ensemblePath,
            string midturnPath, Func<float[]> clientTags)
        {
            if (!File.Exists(metadataPath))
            {
                return null;
            }
            using JsonDocument metadata = JsonDocument.Parse(File.ReadAllBytes(metadataPath));
            if (!metadata.RootElement.TryGetProperty("client_static_tags_sha256", out JsonElement expected))
            {
                return null;
            }
            if (clientTags == null)
            {
                throw new InvalidOperationException("This model requires static tags from the installed client.");
            }

            ReadOnlySpan<byte> tags = MemoryMarshal.AsBytes(clientTags().AsSpan());
            string checksum = Convert.ToHexString(SHA256.HashData(tags));
            if (!string.Equals(checksum, expected.GetString(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The installed client's card definitions do not match this model.");
            }
            DirectoryInfo modelDirectory = Directory.CreateTempSubdirectory("gwent-model-");
            try
            {
                // ONNX resolves the external initializer next to each graph. The
                // installed model remains untouched, including on read-only filesystems.
                File.WriteAllBytes(Path.Combine(modelDirectory.FullName, "client-static-tags.bin"), tags);
                foreach (string path in new[] { ensemblePath, midturnPath })
                {
                    File.Copy(path, Path.Combine(modelDirectory.FullName, Path.GetFileName(path)));
                }
                return modelDirectory;
            }
            catch
            {
                DeleteLocalModels(modelDirectory);
                throw;
            }
        }

        private static void DeleteLocalModels(DirectoryInfo modelDirectory)
        {
            try
            {
                modelDirectory?.Delete(recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Warmup(Action<string> log = null)
        {
            Stopwatch sw = Stopwatch.StartNew();
            const int maxB = 16, e = 16, a = 8, ph = 4;
            var dummy = new V2BatchInputs();
            dummy.EnsureCapacity(maxB, e, a, ph);
            dummy.MaxEntities = e;
            dummy.MaxActions = a;
            dummy.MaxPrivHand = ph;
            for (int i = 0; i < maxB; i++)
            {
                dummy.EntityCount[i] = 1;
                dummy.ActionCount[i] = 1;
                dummy.PrivHandCount[i] = 1;
            }

            dummy.BatchSize = 1;
            EvalRoot(dummy);

            dummy.BatchSize = 16;
            EvalLeaves(dummy, SearchDefaults.PrivBlend);

            dummy.BatchSize = 8;
            EvalMidturn(dummy);
            if (MidturnHasValues)
            {
                EvalMidturnValues(dummy, SearchDefaults.PrivBlend);
            }

            log?.Invoke($"Neural ONNX warmed up on {ProviderName} in {sw.ElapsedMilliseconds} ms");
        }

        private static InferenceSession CreateSession(string path, int cpuThreads, Action<string> log, out string provider)
        {
            string forced = (Environment.GetEnvironmentVariable("GWENT_V2_ORT_PROVIDER") ?? "").Trim().ToLowerInvariant();
            if (forced != "cpu")
            {
                string[] order = forced switch
                {
                    "cuda" => new[] { "cuda" },
                    "dml" or "directml" => new[] { "dml" },
                    "webgpu" => new[] { "webgpu" },
                    "coreml" => new[] { "coreml" },
                    // On macOS, ONNX Runtime's WebGPU EP runs directly on Apple Metal
                    // with full dynamic-shape support and no CoreML static compilation.
                    _ => OperatingSystem.IsMacOS() ? new[] { "webgpu" } : new[] { "cuda", "dml" },
                };
                foreach (string ep in order)
                {
                    if (TryCreateWithEp(path, ep, cpuThreads, log, out InferenceSession session))
                    {
                        provider = ep.ToUpperInvariant();
                        return session;
                    }
                }
            }

            using SessionOptions opts = BaseOptions(cpuThreads);
            provider = "CPU";
            return new InferenceSession(path, opts);
        }

        private static SessionOptions BaseOptions(int cpuThreads)
        {
            SessionOptions opts = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = cpuThreads,
                InterOpNumThreads = 1,
            };
            return opts;
        }

        private static bool TryCreateWithEp(string path, string ep, int cpuThreads, Action<string> log, out InferenceSession session)
        {
            session = null;
            try
            {
                using SessionOptions opts = BaseOptions(cpuThreads);
                switch (ep)
                {
                    case "cuda":
                        using (var cudaOpts = new OrtCUDAProviderOptions())
                        {
                            cudaOpts.UpdateOptions(new Dictionary<string, string>
                            {
                                ["device_id"] = "0",
                                ["do_copy_in_default_stream"] = "1",
                                ["cudnn_conv_algo_search"] = "HEURISTIC",
                            });
                            opts.AppendExecutionProvider_CUDA(cudaOpts);
                        }
                        break;
                    case "dml":
                        opts.EnableMemoryPattern = false;
                        opts.AppendExecutionProvider_DML(0);
                        break;
                    case "webgpu":
                        opts.AddSessionConfigEntry("ep.webgpuexecutionprovider.powerPreference", "high-performance");
                        opts.AppendExecutionProvider("WebGPU", new Dictionary<string, string>());
                        break;
                    case "coreml":
                        opts.AppendExecutionProvider_CoreML((CoreMLFlags)0);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(ep), ep, null);
                }
                session = new InferenceSession(path, opts);
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"Neural ONNX {ep.ToUpperInvariant()} EP unavailable for {Path.GetFileName(path)}: {ex.Message}");
                session?.Dispose();
                session = null;
                return false;
            }
        }

        private static NamedOnnxValue Tensor1D(string name, long[] data, int d0) =>
            NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(data.AsMemory(0, d0), stackalloc int[] { d0 }));

        private static NamedOnnxValue Tensor2D(string name, long[] data, int d0, int d1) =>
            NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(data.AsMemory(0, d0 * d1), stackalloc int[] { d0, d1 }));

        private static NamedOnnxValue Tensor2D(string name, float[] data, int d0, int d1) =>
            NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(data.AsMemory(0, d0 * d1), stackalloc int[] { d0, d1 }));

        private static NamedOnnxValue Tensor3D(string name, float[] data, int d0, int d1, int d2) =>
            NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(data.AsMemory(0, d0 * d1 * d2), stackalloc int[] { d0, d1, d2 }));

        private static List<NamedOnnxValue> BuildFairFeeds(V2BatchInputs inp)
        {
            int b = inp.BatchSize;
            int e = Math.Max(1, inp.MaxEntities);
            int a = Math.Max(1, inp.MaxActions);
            return new List<NamedOnnxValue>(12)
            {
                Tensor2D("entity_ids", inp.EntityIds, b, e),
                Tensor2D("entity_zones", inp.EntityZones, b, e),
                Tensor3D("entity_feats", inp.EntityFeats, b, e, V2Encoder.EntityFeatDim),
                Tensor1D("entity_count", inp.EntityCount, b),
                Tensor2D("globals", inp.Globals, b, V2Encoder.GlobalFeatDim),
                Tensor1D("source_template_id", inp.SourceTemplateId, b),
                Tensor2D("action_card_ids", inp.ActionCardIds, b, a),
                Tensor2D("action_left_ids", inp.ActionLeftIds, b, a),
                Tensor2D("action_right_ids", inp.ActionRightIds, b, a),
                Tensor2D("action_kinds", inp.ActionKinds, b, a),
                Tensor3D("action_feats", inp.ActionFeats, b, a, V2Encoder.ActionFeatDim),
                Tensor1D("action_count", inp.ActionCount, b),
            };
        }

        private static List<NamedOnnxValue> BuildFullFeeds(V2BatchInputs inp)
        {
            int b = inp.BatchSize;
            int ph = Math.Max(1, inp.MaxPrivHand);
            List<NamedOnnxValue> feeds = BuildFairFeeds(inp);
            feeds.Capacity = 16;
            feeds.Add(Tensor2D("priv_hand_ids", inp.PrivHandIds, b, ph));
            feeds.Add(Tensor3D("priv_hand_feats", inp.PrivHandFeats, b, ph, V2Encoder.PrivHandFeatDim));
            feeds.Add(Tensor1D("priv_hand_count", inp.PrivHandCount, b));
            feeds.Add(Tensor2D("priv_feats", inp.PrivFeats, b, V2Encoder.PrivFeatDim));
            return feeds;
        }

        private static V2FullOutputs RunSession(InferenceSession session, List<NamedOnnxValue> feeds,
            IReadOnlyCollection<string> outputNames, int batchSize, int maxActions)
        {
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(feeds, outputNames);
            float[] pl = null, fv = null, pv = null, bh = null, bd = null, bb = null;
            int vocab = 0;
            foreach (DisposableNamedOnnxValue res in results)
            {
                var t = res.AsTensor<float>();
                switch (res.Name)
                {
                    case "policy_logits": pl = t.ToArray(); break;
                    case "fair_v": fv = t.ToArray(); break;
                    case "priv_v": pv = t.ToArray(); break;
                    case "belief_hand_probs":
                        bh = t.ToArray();
                        vocab = t.Dimensions[1];
                        break;
                    case "belief_deck_probs": bd = t.ToArray(); break;
                    case "belief_buffs": bb = t.ToArray(); break;
                }
            }

            return new V2FullOutputs
            {
                BatchSize = batchSize,
                MaxActions = maxActions,
                VocabSize = vocab,
                PolicyLogits = pl,
                FairV = fv,
                PrivV = pv,
                BeliefHandProbs = bh,
                BeliefDeckProbs = bd,
                BeliefBuffs = bb,
            };
        }

        public V2FullOutputs EvalFull(V2BatchInputs inp) =>
            RunSession(m_Ensemble, BuildFullFeeds(inp), s_FullOutputs, inp.BatchSize, Math.Max(1, inp.MaxActions));

        public V2FullOutputs EvalRoot(V2BatchInputs inp) =>
            RunSession(m_Ensemble, BuildFullFeeds(inp), s_RootOutputs, inp.BatchSize, Math.Max(1, inp.MaxActions));

        public V2FullOutputs EvalBaseline(V2BatchInputs inp, double privBlend = 0.35)
        {
            string[] outputs = privBlend == 0 ? s_BaselineFairOnlyOutputs
                : privBlend >= 0.999 ? s_BaselinePrivOnlyOutputs
                : s_BaselineOutputs;
            return RunSession(m_Ensemble, BuildFullFeeds(inp), outputs, inp.BatchSize, Math.Max(1, inp.MaxActions));
        }

        public V2FullOutputs EvalLeaves(V2BatchInputs inp, double privBlend = 0.35)
        {
            string[] outputs = privBlend == 0 ? s_LeafFairOnlyOutputs
                : privBlend >= 0.999 ? s_LeafPrivOnlyOutputs
                : s_LeafOutputs;
            return RunSession(m_Ensemble, BuildFullFeeds(inp), outputs, inp.BatchSize, Math.Max(1, inp.MaxActions));
        }

        public float[] EvalMidturn(V2BatchInputs inp)
        {
            List<NamedOnnxValue> feeds = m_MidturnTakesPriv ? BuildFullFeeds(inp) : BuildFairFeeds(inp);
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = m_Midturn.Run(feeds, s_MidturnPolicyOutput);
            return results.First().AsTensor<float>().ToArray();
        }

        public V2FullOutputs EvalMidturnValues(V2BatchInputs inp, double privBlend = 0.35)
        {
            bool canUseMidturn = (privBlend == 0 && m_MidturnHasFairV)
                || (privBlend >= 0.999 && m_MidturnHasPrivV)
                || (m_MidturnHasFairV && m_MidturnHasPrivV);
            if (!canUseMidturn)
            {
                return EvalBaseline(inp, privBlend);
            }
            string[] outputs = privBlend == 0 ? s_BaselineFairOnlyOutputs
                : privBlend >= 0.999 ? s_BaselinePrivOnlyOutputs
                : s_BaselineOutputs;
            List<NamedOnnxValue> feeds = m_MidturnTakesPriv ? BuildFullFeeds(inp) : BuildFairFeeds(inp);
            return RunSession(m_Midturn, feeds, outputs, inp.BatchSize, Math.Max(1, inp.MaxActions));
        }

        public void Dispose()
        {
            m_Ensemble?.Dispose();
            m_Midturn?.Dispose();
            DeleteLocalModels(m_LocalModels);
        }
    }
}
