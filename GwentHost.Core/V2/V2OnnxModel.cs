using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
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
    /// (CUDA -> DirectML -> CoreML MLProgram with static-shape buckets on macOS) and falls
    /// back cleanly to multi-threaded CPU.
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

        private sealed class StaticCoreMlBucket : IDisposable
        {
            public readonly string Key;
            public readonly bool IsMidturn;
            public readonly string ModelPath;
            public readonly string CacheDir;
            public readonly int B;
            public readonly int E;
            public readonly int A;
            public readonly int PH;
            public readonly double EstMs;
            public readonly bool Prewarm;
            public readonly string SymB;
            public readonly string SymE;
            public readonly string SymA;
            public readonly string SymPH;
            public volatile InferenceSession Session;
            public volatile bool Failed;
            public int Queued;
            public readonly object CompileLock = new object();

            public StaticCoreMlBucket(string key, bool isMidturn, string modelPath, string cacheDir,
                int b, int e, int a, int ph, double estMs, bool prewarm,
                string symB, string symE, string symA, string symPH)
            {
                Key = key;
                IsMidturn = isMidturn;
                ModelPath = modelPath;
                CacheDir = cacheDir;
                B = b;
                E = e;
                A = a;
                PH = ph;
                EstMs = estMs;
                Prewarm = prewarm;
                SymB = symB;
                SymE = symE;
                SymA = symA;
                SymPH = symPH;
            }

            public bool Fits(int e, int a, int ph) => e <= E && a <= A && ph <= PH;

            public double EstimatedCost(int b)
            {
                int chunks = (b + B - 1) / B;
                return chunks * EstMs;
            }

            public bool HasDiskCache()
            {
                try
                {
                    return Directory.Exists(CacheDir) && Directory.EnumerateDirectories(CacheDir).Any();
                }
                catch
                {
                    return false;
                }
            }

            public void Dispose()
            {
                InferenceSession s = Interlocked.Exchange(ref Session, null);
                s?.Dispose();
            }
        }

        private readonly DirectoryInfo m_LocalModels;
        private readonly bool m_DeleteLocalModels;
        private readonly InferenceSession m_Ensemble;
        private readonly InferenceSession m_Midturn;
        private readonly bool m_MidturnTakesPriv;
        private readonly bool m_MidturnHasFairV;
        private readonly bool m_MidturnHasPrivV;
        private readonly int m_CpuThreads;
        private readonly Action<string> m_Log;

        // macOS CoreML MLProgram static-shape accelerator (Apple Silicon ANE/GPU).
        private readonly StaticCoreMlBucket[] m_EnsembleBuckets;
        private readonly StaticCoreMlBucket[] m_MidturnBuckets;
        private readonly V2BatchInputs m_PadScratch = new V2BatchInputs();
        private readonly object m_CoreMlLock = new object();
        private readonly Queue<StaticCoreMlBucket> m_CompileQueue = new Queue<StaticCoreMlBucket>();
        private readonly CancellationTokenSource m_DisposeCts = new CancellationTokenSource();
        private readonly Thread m_CompilerThread;
        private int m_ActiveInference;
        private bool m_Disposed;
        private readonly bool m_Profile = Environment.GetEnvironmentVariable("GWENT_V2_PROFILE") == "1";
        private readonly Dictionary<string, (int Calls, int Items, double Ms)> m_Prof = new Dictionary<string, (int, int, double)>();

        internal void ResetProfile()
        {
            if (!m_Profile) return;
            lock (m_Prof) m_Prof.Clear();
        }

        internal string FormatProfile()
        {
            if (!m_Profile) return "";
            lock (m_Prof)
            {
                if (m_Prof.Count == 0) return "";
                return string.Join(", ", m_Prof.OrderByDescending(kv => kv.Value.Ms)
                    .Select(kv => $"{kv.Key}:{kv.Value.Calls}c/{kv.Value.Items}b/{kv.Value.Ms:F0}ms"));
            }
        }

        private void RecordProfile(string tag, int items, double ms)
        {
            if (!m_Profile) return;
            lock (m_Prof)
            {
                m_Prof.TryGetValue(tag, out var cur);
                m_Prof[tag] = (cur.Calls + 1, cur.Items + items, cur.Ms + ms);
            }
        }

        public string ProviderName { get; }
        public bool MidturnHasValues => m_MidturnHasFairV && m_MidturnHasPrivV;
        internal V2SearchDefaults SearchDefaults { get; }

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

        private static string ResolveCoreMlCacheRoot()
        {
            string env = (Environment.GetEnvironmentVariable("GWENT_V2_COREML_CACHE_DIR") ?? "").Trim();
            if (!string.IsNullOrEmpty(env))
            {
                return env;
            }
            return Path.Combine(Path.GetTempPath(), "gwent-v2-coreml-cache");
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
            m_CpuThreads = cpuThreads;
            m_Log = log;

            string forced = (Environment.GetEnvironmentVariable("GWENT_V2_ORT_PROVIDER") ?? "").Trim().ToLowerInvariant();
            bool useCoreMlMlProgram = OperatingSystem.IsMacOS() &&
                (forced == "" || forced == "coreml" || forced == "coreml-mlprogram");

            string metadataPath = Path.Combine(modelDir, "v2_meta.json");
            SearchDefaults = V2SearchDefaults.Load(metadataPath);
            OrtEnv.Instance().DisableTelemetryEvents();

            string cacheKey = null;
            m_LocalModels = PrepareClientTags(metadataPath, ensPath, midPath, clientTags,
                persistentCacheRoot: useCoreMlMlProgram ? ResolveCoreMlCacheRoot() : null,
                out m_DeleteLocalModels, out cacheKey);
            if (m_LocalModels != null)
            {
                ensPath = Path.Combine(m_LocalModels.FullName, Path.GetFileName(ensPath));
                midPath = Path.Combine(m_LocalModels.FullName, Path.GetFileName(midPath));
            }
            try
            {
                if (useCoreMlMlProgram)
                {
                    // Dynamic CPU sessions start in <200 ms, serve B<=2/B<=3 faster than ANE,
                    // and cover overflow shapes and warm-up without stalling worker startup.
                    using SessionOptions ensOpts = BaseOptions(cpuThreads);
                    m_Ensemble = new InferenceSession(ensPath, ensOpts);
                    using SessionOptions midOpts = BaseOptions(cpuThreads);
                    m_Midturn = new InferenceSession(midPath, midOpts);
                }
                else
                {
                    m_Ensemble = CreateSession(ensPath, cpuThreads, log, out string ensembleProvider);
                    m_Midturn = CreateSession(midPath, cpuThreads, log, out string midturnProvider);
                    ProviderName = ensembleProvider == midturnProvider ? ensembleProvider
                        : $"ensemble {ensembleProvider}, midturn {midturnProvider}";
                }

                m_MidturnTakesPriv = m_Midturn.InputMetadata.ContainsKey("priv_hand_ids");
                m_MidturnHasFairV = m_Midturn.OutputMetadata.ContainsKey("fair_v");
                m_MidturnHasPrivV = m_Midturn.OutputMetadata.ContainsKey("priv_v");

                if (useCoreMlMlProgram)
                {
                    string ortCacheBase = Path.Combine(ResolveCoreMlCacheRoot(), cacheKey ?? ComputeModelKey(ensPath, midPath, "notags"), "ort");
                    if (TryBuildCoreMlBuckets(ensPath, midPath, ortCacheBase, out m_EnsembleBuckets, out m_MidturnBuckets))
                    {
                        ProviderName = "COREML-MLPROGRAM";
                        m_CompilerThread = new Thread(CoreMlCompileLoop)
                        {
                            Name = "GwentCoreMlCompiler",
                            IsBackground = true,
                            Priority = ThreadPriority.BelowNormal,
                        };
                        m_CompilerThread.Start();
                        if (Environment.GetEnvironmentVariable("GWENT_V2_COREML_SYNC") != "1")
                        {
                            EnqueuePrewarmBuckets();
                        }
                    }
                    else
                    {
                        ProviderName = "CPU";
                    }
                }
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

        private static string ComputeModelKey(string ensemblePath, string midturnPath, string tagsChecksum)
        {
            var ensInfo = new FileInfo(ensemblePath);
            var midInfo = new FileInfo(midturnPath);
            string desc = $"{tagsChecksum}|{ensInfo.Length}|{ensInfo.LastWriteTimeUtc.Ticks}|{midInfo.Length}|{midInfo.LastWriteTimeUtc.Ticks}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(desc));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        private static void EnsureCachedFile(string sourcePath, string destPath)
        {
            var srcInfo = new FileInfo(sourcePath);
            if (File.Exists(destPath))
            {
                var dstInfo = new FileInfo(destPath);
                if (dstInfo.Length == srcInfo.Length && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                {
                    return;
                }
            }
            string tmp = destPath + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
            try
            {
                File.Copy(sourcePath, tmp, overwrite: true);
                File.SetLastWriteTimeUtc(tmp, srcInfo.LastWriteTimeUtc);
                File.Move(tmp, destPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static void EnsureCachedBytes(ReadOnlySpan<byte> data, string destPath)
        {
            if (File.Exists(destPath) && new FileInfo(destPath).Length == data.Length)
            {
                return;
            }
            string tmp = destPath + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(data);
                }
                File.Move(tmp, destPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static DirectoryInfo PrepareClientTags(string metadataPath, string ensemblePath,
            string midturnPath, Func<float[]> clientTags, string persistentCacheRoot,
            out bool deleteOnDispose, out string cacheKey)
        {
            deleteOnDispose = true;
            cacheKey = null;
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

            if (!string.IsNullOrEmpty(persistentCacheRoot))
            {
                cacheKey = ComputeModelKey(ensemblePath, midturnPath, checksum);
                string persistentModelDir = Path.Combine(persistentCacheRoot, cacheKey, "models");
                try
                {
                    Directory.CreateDirectory(persistentModelDir);
                    EnsureCachedBytes(tags, Path.Combine(persistentModelDir, "client-static-tags.bin"));
                    EnsureCachedFile(ensemblePath, Path.Combine(persistentModelDir, Path.GetFileName(ensemblePath)));
                    EnsureCachedFile(midturnPath, Path.Combine(persistentModelDir, Path.GetFileName(midturnPath)));
                    deleteOnDispose = false;
                    return new DirectoryInfo(persistentModelDir);
                }
                catch
                {
                    // Fall back to ephemeral temp directory if persistent cache is not writable.
                }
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
                deleteOnDispose = true;
                return modelDirectory;
            }
            catch
            {
                DeleteLocalModels(modelDirectory);
                throw;
            }
        }

        private static bool ExtractSymbolicDims(InferenceSession session, out string symB, out string symE, out string symA, out string symPH)
        {
            symB = symE = symA = symPH = null;
            if (session.InputMetadata.TryGetValue("entity_ids", out NodeMetadata entMeta) && entMeta.SymbolicDimensions.Length >= 2)
            {
                symB = entMeta.SymbolicDimensions[0];
                symE = entMeta.SymbolicDimensions[1];
            }
            if (session.InputMetadata.TryGetValue("action_card_ids", out NodeMetadata actMeta) && actMeta.SymbolicDimensions.Length >= 2)
            {
                symA = actMeta.SymbolicDimensions[1];
            }
            if (session.InputMetadata.TryGetValue("priv_hand_ids", out NodeMetadata phMeta) && phMeta.SymbolicDimensions.Length >= 2)
            {
                symPH = phMeta.SymbolicDimensions[1];
            }
            return !string.IsNullOrEmpty(symB) && !string.IsNullOrEmpty(symE) && !string.IsNullOrEmpty(symA);
        }

        private bool TryBuildCoreMlBuckets(string ensPath, string midPath, string ortCacheBase,
            out StaticCoreMlBucket[] ensBuckets, out StaticCoreMlBucket[] midBuckets)
        {
            ensBuckets = null;
            midBuckets = null;
            if (!ExtractSymbolicDims(m_Ensemble, out string eB, out string eE, out string eA, out string ePH) ||
                !ExtractSymbolicDims(m_Midturn, out string mB, out string mE, out string mA, out string mPH))
            {
                return false;
            }

            try
            {
                Directory.CreateDirectory(ortCacheBase);
            }
            catch (Exception ex)
            {
                m_Log?.Invoke($"CoreML MLProgram cache directory unavailable ({ortCacheBase}): {ex.Message}");
                return false;
            }

            // Static buckets calibrated on Apple Silicon ANE/GPU (CoreML MLProgram):
            //   - E=64/A=32 covers Round 1 & early Round 2 (21 ms @ B=16, 35 ms @ B=32)
            //   - E=96/A=32 covers Round 2 & most of Round 3 (50 ms @ B=32)
            //   - E=128/A=48 @ B=16 stays in ANE SRAM for heavy late Round 3 boards (72 ms @ B=16)
            //   - Midturn E=96/A=32 covers R1-R3 in one bucket (13.5 ms @ B=16, 20.3 ms @ B=32)
            ensBuckets = new[]
            {
                new StaticCoreMlBucket("ens_b32_e64_a32", false, ensPath, Path.Combine(ortCacheBase, "ens_b32_e64_a32_p16"),
                    32, 64, 32, 16, 35.3, prewarm: true, eB, eE, eA, ePH),
                new StaticCoreMlBucket("ens_b32_e96_a32", false, ensPath, Path.Combine(ortCacheBase, "ens_b32_e96_a32_p16"),
                    32, 96, 32, 16, 50.3, prewarm: true, eB, eE, eA, ePH),
                new StaticCoreMlBucket("ens_b16_e64_a32", false, ensPath, Path.Combine(ortCacheBase, "ens_b16_e64_a32_p16"),
                    16, 64, 32, 16, 21.4, prewarm: true, eB, eE, eA, ePH),
                new StaticCoreMlBucket("ens_b16_e128_a48", false, ensPath, Path.Combine(ortCacheBase, "ens_b16_e128_a48_p16"),
                    16, 128, 48, 16, 71.9, prewarm: false, eB, eE, eA, ePH),
            };
            midBuckets = new[]
            {
                new StaticCoreMlBucket("mid_b32_e96_a32", true, midPath, Path.Combine(ortCacheBase, "mid_b32_e96_a32_p16"),
                    32, 96, 32, 16, 20.3, prewarm: true, mB, mE, mA, mPH),
                new StaticCoreMlBucket("mid_b16_e96_a32", true, midPath, Path.Combine(ortCacheBase, "mid_b16_e96_a32_p16"),
                    16, 96, 32, 16, 13.5, prewarm: true, mB, mE, mA, mPH),
            };
            return true;
        }

        private void EnqueuePrewarmBuckets()
        {
            // Order: midturn B=32 (fast 14s cold / 2s warm), ensemble B=32 E=64, ensemble B=32 E=96,
            // then B=16 Fast-tier buckets so both Master (2048) and Fast (512) run at full ANE speed.
            StaticCoreMlBucket[] order =
            {
                m_MidturnBuckets[0],   // mid_b32_e96
                m_EnsembleBuckets[0],  // ens_b32_e64
                m_EnsembleBuckets[1],  // ens_b32_e96
                m_MidturnBuckets[1],   // mid_b16_e96
                m_EnsembleBuckets[2],  // ens_b16_e64
            };
            foreach (StaticCoreMlBucket b in order)
            {
                EnqueueBucket(b);
            }
        }

        private void EnqueueBucket(StaticCoreMlBucket bucket)
        {
            if (bucket == null || bucket.Session != null || bucket.Failed)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref bucket.Queued, 1, 0) != 0)
            {
                return;
            }
            lock (m_CoreMlLock)
            {
                if (!m_Disposed)
                {
                    m_CompileQueue.Enqueue(bucket);
                    Monitor.Pulse(m_CoreMlLock);
                }
            }
        }

        private void CoreMlCompileLoop()
        {
            CancellationToken ct = m_DisposeCts.Token;
            while (!ct.IsCancellationRequested)
            {
                StaticCoreMlBucket next;
                lock (m_CoreMlLock)
                {
                    while (!m_Disposed && m_CompileQueue.Count == 0)
                    {
                        Monitor.Wait(m_CoreMlLock, 500);
                    }
                    if (m_Disposed) return;
                    next = m_CompileQueue.Dequeue();
                }

                // Wait briefly if a live search is actively running and this bucket requires a cold compile.
                if (!next.HasDiskCache())
                {
                    while (!ct.IsCancellationRequested && Volatile.Read(ref m_ActiveInference) > 0)
                    {
                        Thread.Sleep(50);
                    }
                }
                if (ct.IsCancellationRequested) return;

                CompileBucket(next);
            }
        }

        private void CompileBucket(StaticCoreMlBucket bucket)
        {
            lock (bucket.CompileLock)
            {
                if (bucket.Session != null || bucket.Failed || m_DisposeCts.IsCancellationRequested)
                {
                    return;
                }
                Stopwatch sw = Stopwatch.StartNew();
                InferenceSession session = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    bool hadCache = bucket.HasDiskCache();
                    try
                    {
                        Directory.CreateDirectory(bucket.CacheDir);
                        using SessionOptions opts = BaseOptions(m_CpuThreads);
                        opts.AddFreeDimensionOverrideByName(bucket.SymB, bucket.B);
                        opts.AddFreeDimensionOverrideByName(bucket.SymE, bucket.E);
                        opts.AddFreeDimensionOverrideByName(bucket.SymA, bucket.A);
                        if (!string.IsNullOrEmpty(bucket.SymPH))
                        {
                            opts.AddFreeDimensionOverrideByName(bucket.SymPH, bucket.PH);
                        }
                        string computeUnits = (Environment.GetEnvironmentVariable("GWENT_V2_COREML_UNITS") ?? "ALL").Trim();
                        if (string.IsNullOrEmpty(computeUnits)) computeUnits = "ALL";
                        opts.AppendExecutionProvider("CoreML", new Dictionary<string, string>
                        {
                            ["ModelFormat"] = "MLProgram",
                            ["MLComputeUnits"] = computeUnits,
                            ["AllowLowPrecisionAccumulationOnGPU"] = "1",
                            ["ModelCacheDirectory"] = bucket.CacheDir,
                        });
                        session = new InferenceSession(bucket.ModelPath, opts);
                        if (m_DisposeCts.IsCancellationRequested)
                        {
                            session.Dispose();
                            return;
                        }
                        lock (m_CoreMlLock)
                        {
                            if (m_Disposed)
                            {
                                session.Dispose();
                                return;
                            }
                            bucket.Session = session;
                            session = null;
                        }
                        m_Log?.Invoke($"CoreML MLProgram bucket {bucket.Key} ready in {sw.ElapsedMilliseconds} ms");
                        return;
                    }
                    catch (Exception ex)
                    {
                        session?.Dispose();
                        session = null;
                        if (attempt == 0 && hadCache && !m_DisposeCts.IsCancellationRequested)
                        {
                            // Recover cleanly if a prior run was interrupted mid-compile.
                            try { Directory.Delete(bucket.CacheDir, recursive: true); } catch { }
                            continue;
                        }
                        bucket.Failed = true;
                        m_Log?.Invoke($"CoreML MLProgram bucket {bucket.Key} unavailable: {ex.Message}");
                        return;
                    }
                }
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
            bool syncCoreMl = Environment.GetEnvironmentVariable("GWENT_V2_COREML_SYNC") == "1";
            if (syncCoreMl && m_EnsembleBuckets != null && m_MidturnBuckets != null)
            {
                // Synchronously compile/load the primary buckets (used by benchmarks and parity checks).
                foreach (StaticCoreMlBucket b in new[]
                {
                    m_MidturnBuckets[0],
                    m_EnsembleBuckets[0],
                    m_EnsembleBuckets[1],
                    m_MidturnBuckets[1],
                    m_EnsembleBuckets[2],
                })
                {
                    CompileBucket(b);
                }
            }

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
                    "coreml-legacy" => new[] { "coreml" },
                    _ => new[] { "cuda", "dml" },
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

        private StaticCoreMlBucket SelectCoreMlBucket(StaticCoreMlBucket[] buckets, int b, int e, int a, int ph, int minBatchForCoreMl)
        {
            if (buckets == null || b < minBatchForCoreMl)
            {
                return null;
            }
            StaticCoreMlBucket bestReady = null;
            double bestReadyCost = double.PositiveInfinity;
            StaticCoreMlBucket bestUnready = null;
            double bestUnreadyCost = double.PositiveInfinity;

            for (int i = 0; i < buckets.Length; i++)
            {
                StaticCoreMlBucket cand = buckets[i];
                if (cand.Failed || !cand.Fits(e, a, ph))
                {
                    continue;
                }
                double cost = cand.EstimatedCost(b);
                if (cand.Session != null)
                {
                    if (cost < bestReadyCost)
                    {
                        bestReadyCost = cost;
                        bestReady = cand;
                    }
                }
                else if (cost < bestUnreadyCost)
                {
                    bestUnreadyCost = cost;
                    bestUnready = cand;
                }
            }

            if (bestUnready != null && (bestReady == null || bestUnreadyCost < bestReadyCost * 0.85))
            {
                EnqueueBucket(bestUnready);
            }
            return bestReady;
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

        private void PackPaddedChunk(V2BatchInputs src, int rowOffset, int chunkLen,
            int padB, int padE, int padA, int padPH, bool includePriv)
        {
            int srcE = Math.Max(1, src.MaxEntities);
            int srcA = Math.Max(1, src.MaxActions);
            int srcPH = Math.Max(1, src.MaxPrivHand);

            V2BatchInputs dst = m_PadScratch;
            dst.EnsureCapacity(padB, padE, padA, padPH);
            dst.BatchSize = padB;
            dst.MaxEntities = padE;
            dst.MaxActions = padA;
            dst.MaxPrivHand = padPH;

            int eTotal = padB * padE;
            int aTotal = padB * padA;
            Array.Clear(dst.EntityIds, 0, eTotal);
            Array.Clear(dst.EntityZones, 0, eTotal);
            Array.Clear(dst.EntityFeats, 0, eTotal * V2Encoder.EntityFeatDim);
            Array.Clear(dst.Globals, 0, padB * V2Encoder.GlobalFeatDim);
            Array.Clear(dst.SourceTemplateId, 0, padB);
            Array.Clear(dst.ActionCardIds, 0, aTotal);
            Array.Clear(dst.ActionLeftIds, 0, aTotal);
            Array.Clear(dst.ActionRightIds, 0, aTotal);
            Array.Clear(dst.ActionKinds, 0, aTotal);
            Array.Clear(dst.ActionFeats, 0, aTotal * V2Encoder.ActionFeatDim);

            Array.Copy(src.Globals, rowOffset * V2Encoder.GlobalFeatDim, dst.Globals, 0, chunkLen * V2Encoder.GlobalFeatDim);
            Array.Copy(src.SourceTemplateId, rowOffset, dst.SourceTemplateId, 0, chunkLen);
            Array.Copy(src.EntityCount, rowOffset, dst.EntityCount, 0, chunkLen);
            Array.Copy(src.ActionCount, rowOffset, dst.ActionCount, 0, chunkLen);
            for (int r = chunkLen; r < padB; r++)
            {
                dst.EntityCount[r] = 1;
                dst.ActionCount[r] = 1;
            }

            int eFeatRow = srcE * V2Encoder.EntityFeatDim;
            int padEFeatRow = padE * V2Encoder.EntityFeatDim;
            int aFeatRow = srcA * V2Encoder.ActionFeatDim;
            int padAFeatRow = padA * V2Encoder.ActionFeatDim;

            for (int i = 0; i < chunkLen; i++)
            {
                int sr = rowOffset + i;
                Array.Copy(src.EntityIds, sr * srcE, dst.EntityIds, i * padE, srcE);
                Array.Copy(src.EntityZones, sr * srcE, dst.EntityZones, i * padE, srcE);
                Array.Copy(src.EntityFeats, sr * eFeatRow, dst.EntityFeats, i * padEFeatRow, eFeatRow);

                Array.Copy(src.ActionCardIds, sr * srcA, dst.ActionCardIds, i * padA, srcA);
                Array.Copy(src.ActionLeftIds, sr * srcA, dst.ActionLeftIds, i * padA, srcA);
                Array.Copy(src.ActionRightIds, sr * srcA, dst.ActionRightIds, i * padA, srcA);
                Array.Copy(src.ActionKinds, sr * srcA, dst.ActionKinds, i * padA, srcA);
                Array.Copy(src.ActionFeats, sr * aFeatRow, dst.ActionFeats, i * padAFeatRow, aFeatRow);
            }

            if (includePriv)
            {
                int phTotal = padB * padPH;
                Array.Clear(dst.PrivHandIds, 0, phTotal);
                Array.Clear(dst.PrivHandFeats, 0, phTotal * V2Encoder.PrivHandFeatDim);
                Array.Clear(dst.PrivFeats, 0, padB * V2Encoder.PrivFeatDim);
                Array.Copy(src.PrivFeats, rowOffset * V2Encoder.PrivFeatDim, dst.PrivFeats, 0, chunkLen * V2Encoder.PrivFeatDim);
                Array.Copy(src.PrivHandCount, rowOffset, dst.PrivHandCount, 0, chunkLen);
                for (int r = chunkLen; r < padB; r++)
                {
                    dst.PrivHandCount[r] = 1;
                }
                int phFeatRow = srcPH * V2Encoder.PrivHandFeatDim;
                int padPHFeatRow = padPH * V2Encoder.PrivHandFeatDim;
                for (int i = 0; i < chunkLen; i++)
                {
                    int sr = rowOffset + i;
                    Array.Copy(src.PrivHandIds, sr * srcPH, dst.PrivHandIds, i * padPH, srcPH);
                    Array.Copy(src.PrivHandFeats, sr * phFeatRow, dst.PrivHandFeats, i * padPHFeatRow, phFeatRow);
                }
            }
        }

        private V2FullOutputs RunBucketed(StaticCoreMlBucket bucket, V2BatchInputs inp,
            IReadOnlyCollection<string> outputNames, bool includePriv)
        {
            int b = inp.BatchSize;
            int a = Math.Max(1, inp.MaxActions);
            float[] pl = null, fv = null, pv = null, bh = null, bd = null, bb = null;
            int vocab = 0;

            InferenceSession sess = bucket.Session;
            for (int offset = 0; offset < b; offset += bucket.B)
            {
                int chunk = Math.Min(bucket.B, b - offset);
                PackPaddedChunk(inp, offset, chunk, bucket.B, bucket.E, bucket.A, bucket.PH, includePriv);
                List<NamedOnnxValue> feeds = includePriv ? BuildFullFeeds(m_PadScratch) : BuildFairFeeds(m_PadScratch);
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = sess.Run(feeds, outputNames);
                foreach (DisposableNamedOnnxValue res in results)
                {
                    var t = res.AsTensor<float>();
                    float[] src = t is DenseTensor<float> dt ? dt.Buffer.ToArray() : t.ToArray();
                    switch (res.Name)
                    {
                        case "policy_logits":
                            pl ??= new float[b * a];
                            for (int i = 0; i < chunk; i++)
                            {
                                Array.Copy(src, i * bucket.A, pl, (offset + i) * a, a);
                            }
                            break;
                        case "fair_v":
                            fv ??= new float[b];
                            Array.Copy(src, 0, fv, offset, chunk);
                            break;
                        case "priv_v":
                            pv ??= new float[b];
                            Array.Copy(src, 0, pv, offset, chunk);
                            break;
                        case "belief_hand_probs":
                            vocab = t.Dimensions[1];
                            bh ??= new float[b * vocab];
                            Array.Copy(src, 0, bh, offset * vocab, chunk * vocab);
                            break;
                        case "belief_deck_probs":
                            if (vocab == 0) vocab = t.Dimensions[1];
                            bd ??= new float[b * vocab];
                            Array.Copy(src, 0, bd, offset * vocab, chunk * vocab);
                            break;
                        case "belief_buffs":
                            bb ??= new float[b * 4];
                            Array.Copy(src, 0, bb, offset * 4, chunk * 4);
                            break;
                    }
                }
            }

            return new V2FullOutputs
            {
                BatchSize = b,
                MaxActions = a,
                VocabSize = vocab,
                PolicyLogits = pl,
                FairV = fv,
                PrivV = pv,
                BeliefHandProbs = bh,
                BeliefDeckProbs = bd,
                BeliefBuffs = bb,
            };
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

        private V2FullOutputs EvalEnsembleCore(V2BatchInputs inp, IReadOnlyCollection<string> outputs)
        {
            Interlocked.Increment(ref m_ActiveInference);
            try
            {
                long t0 = m_Profile ? Stopwatch.GetTimestamp() : 0;
                int e = Math.Max(1, inp.MaxEntities);
                int a = Math.Max(1, inp.MaxActions);
                int ph = Math.Max(1, inp.MaxPrivHand);
                StaticCoreMlBucket bucket = SelectCoreMlBucket(m_EnsembleBuckets, inp.BatchSize, e, a, ph, minBatchForCoreMl: 3);
                V2FullOutputs res = bucket != null
                    ? RunBucketed(bucket, inp, outputs, includePriv: true)
                    : RunSession(m_Ensemble, BuildFullFeeds(inp), outputs, inp.BatchSize, a);
                if (m_Profile)
                {
                    double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    RecordProfile(bucket != null ? bucket.Key : "ens_cpu", inp.BatchSize, ms);
                }
                return res;
            }
            finally
            {
                Interlocked.Decrement(ref m_ActiveInference);
            }
        }

        public V2FullOutputs EvalFull(V2BatchInputs inp) => EvalEnsembleCore(inp, s_FullOutputs);

        public V2FullOutputs EvalRoot(V2BatchInputs inp) => EvalEnsembleCore(inp, s_RootOutputs);

        public V2FullOutputs EvalBaseline(V2BatchInputs inp, double privBlend = 0.35)
        {
            string[] outputs = privBlend == 0 ? s_BaselineFairOnlyOutputs
                : privBlend >= 0.999 ? s_BaselinePrivOnlyOutputs
                : s_BaselineOutputs;
            return EvalEnsembleCore(inp, outputs);
        }

        public V2FullOutputs EvalLeaves(V2BatchInputs inp, double privBlend = 0.35)
        {
            string[] outputs = privBlend == 0 ? s_LeafFairOnlyOutputs
                : privBlend >= 0.999 ? s_LeafPrivOnlyOutputs
                : s_LeafOutputs;
            return EvalEnsembleCore(inp, outputs);
        }

        public float[] EvalMidturn(V2BatchInputs inp)
        {
            Interlocked.Increment(ref m_ActiveInference);
            try
            {
                long t0 = m_Profile ? Stopwatch.GetTimestamp() : 0;
                int e = Math.Max(1, inp.MaxEntities);
                int a = Math.Max(1, inp.MaxActions);
                int ph = m_MidturnTakesPriv ? Math.Max(1, inp.MaxPrivHand) : 1;
                StaticCoreMlBucket bucket = SelectCoreMlBucket(m_MidturnBuckets, inp.BatchSize, e, a, ph, minBatchForCoreMl: 5);
                float[] logits;
                if (bucket != null)
                {
                    logits = RunBucketed(bucket, inp, s_MidturnPolicyOutput, includePriv: m_MidturnTakesPriv).PolicyLogits;
                }
                else
                {
                    List<NamedOnnxValue> feeds = m_MidturnTakesPriv ? BuildFullFeeds(inp) : BuildFairFeeds(inp);
                    using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = m_Midturn.Run(feeds, s_MidturnPolicyOutput);
                    logits = results.First().AsTensor<float>().ToArray();
                }
                if (m_Profile)
                {
                    double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    RecordProfile(bucket != null ? bucket.Key : "mid_cpu", inp.BatchSize, ms);
                }
                return logits;
            }
            finally
            {
                Interlocked.Decrement(ref m_ActiveInference);
            }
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
            Interlocked.Increment(ref m_ActiveInference);
            try
            {
                long t0 = m_Profile ? Stopwatch.GetTimestamp() : 0;
                int e = Math.Max(1, inp.MaxEntities);
                int a = Math.Max(1, inp.MaxActions);
                int ph = m_MidturnTakesPriv ? Math.Max(1, inp.MaxPrivHand) : 1;
                StaticCoreMlBucket bucket = SelectCoreMlBucket(m_MidturnBuckets, inp.BatchSize, e, a, ph, minBatchForCoreMl: 5);
                V2FullOutputs res;
                if (bucket != null)
                {
                    res = RunBucketed(bucket, inp, outputs, includePriv: m_MidturnTakesPriv);
                }
                else
                {
                    List<NamedOnnxValue> feeds = m_MidturnTakesPriv ? BuildFullFeeds(inp) : BuildFairFeeds(inp);
                    res = RunSession(m_Midturn, feeds, outputs, inp.BatchSize, a);
                }
                if (m_Profile)
                {
                    double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    RecordProfile(bucket != null ? bucket.Key + "_v" : "midv_cpu", inp.BatchSize, ms);
                }
                return res;
            }
            finally
            {
                Interlocked.Decrement(ref m_ActiveInference);
            }
        }

        public void Dispose()
        {
            lock (m_CoreMlLock)
            {
                m_Disposed = true;
                m_CompileQueue.Clear();
                Monitor.PulseAll(m_CoreMlLock);
            }
            m_DisposeCts.Cancel();
            if (m_CompilerThread != null && m_CompilerThread.IsAlive)
            {
                m_CompilerThread.Join(TimeSpan.FromSeconds(2));
            }
            if (m_EnsembleBuckets != null)
            {
                foreach (StaticCoreMlBucket b in m_EnsembleBuckets) b.Dispose();
            }
            if (m_MidturnBuckets != null)
            {
                foreach (StaticCoreMlBucket b in m_MidturnBuckets) b.Dispose();
            }
            m_Ensemble?.Dispose();
            m_Midturn?.Dispose();
            m_DisposeCts.Dispose();
            if (m_DeleteLocalModels)
            {
                DeleteLocalModels(m_LocalModels);
            }
        }
    }
}
