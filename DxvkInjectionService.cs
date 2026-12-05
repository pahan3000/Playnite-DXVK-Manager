using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace DxvkManager.Dxvk
{
    /// <summary>
    /// Handles the actual filesystem work of turning DXVK "on" or "off" for a game
    /// directory: architecture detection, graphics-API detection, and dll copy/removal.
    /// </summary>
    public class DxvkInjectionService
    {
        private static readonly Dictionary<DxvkModule, string> ModuleFileNames = new Dictionary<DxvkModule, string>
        {
            { DxvkModule.D3D9, "d3d9.dll" },
            { DxvkModule.D3D10Core, "d3d10core.dll" },
            { DxvkModule.D3D11, "d3d11.dll" },
            { DxvkModule.Dxgi, "dxgi.dll" },
            { DxvkModule.D3D8, "d3d8.dll" },
            { DxvkModule.DDraw, "ddraw.dll" },
        };

        /// <summary>
        /// Folder the DLL of a module is copied from. Everything comes from the selected DXVK build except
        /// ddraw.dll, which only D7VK provides (its own folder, x32/x64 below it like the other builds).
        /// </summary>
        private static string SourceDirFor(DxvkModule module, string buildSrcDir, string d7vkFolder, GameArchitecture arch)
        {
            if (module != DxvkModule.DDraw) return buildSrcDir;
            if (string.IsNullOrWhiteSpace(d7vkFolder)) return null;
            return Path.Combine(d7vkFolder, arch == GameArchitecture.X64 ? "x64" : "x32");
        }


        /// <summary>
        /// Reads the PE header of the exe to determine x86 vs x64. Cheap and reliable —
        /// no need to launch the process or shell out to anything.
        /// </summary>
        public GameArchitecture DetectArchitecture(string exePath)
        {
            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(fs))
            {
                if (fs.Length < 0x40) return GameArchitecture.Unknown;

                fs.Seek(0x3C, SeekOrigin.Begin); // e_lfanew: offset to PE header
                var peHeaderOffset = reader.ReadInt32();

                fs.Seek(peHeaderOffset, SeekOrigin.Begin);
                var peSignature = reader.ReadUInt32(); // should be "PE\0\0"
                if (peSignature != 0x00004550) return GameArchitecture.Unknown;

                var machine = reader.ReadUInt16();
                switch (machine)
                {
                    case 0x8664: return GameArchitecture.X64; // IMAGE_FILE_MACHINE_AMD64
                    case 0x014c: return GameArchitecture.X86; // IMAGE_FILE_MACHINE_I386
                    default: return GameArchitecture.Unknown;
                }
            }
        }

        // Scores below this are noise (e.g. d3d9.dll imported only for PIX markers) and are
        // dropped before any API is picked, so they can't "win" by default.
        private const int MinCredibleScore = 20;

        /// <summary>Convenience wrapper — see <see cref="Detect"/>.</summary>
        public DxvkApiVersion DetectDirectXVersion(string exePath) => Detect(exePath).Api;

        /// <summary>
        /// Multi-signal graphics API detection.
        ///
        /// What makes this more reliable than "which d3d*.dll names does the exe import":
        ///   * For the D3D DLLs it also reads WHICH FUNCTIONS are imported. A d3d9.dll import
        ///     that only pulls D3DPERF_* (PIX/profiler markers — very common in D3D11 games) is
        ///     not a D3D9 renderer; Direct3DCreate9/Ex is. Same idea for D3D10/11/12 CreateDevice.
        ///   * D3DX helper DLLs (d3dx9_NN / d3dx10_NN / d3dx11_NN) are API-specific tie-breakers.
        ///   * When two D3D9/10/11 APIs are both genuinely used (scores within 2x), the result
        ///     lists both (AlsoApis) so both modules get injected, instead of silently picking one.
        ///
        /// Priority (strong → weak):
        ///   1. PE imports (static outranks delay-load)
        ///   2. On-disk D3D12 runtime next to the exe (UE-style D3D12 redistributable)
        ///   3. Embedded DLL-name strings / sibling DLLs / engine markers — only if the PE said nothing
        ///   4. Filename tokens — last resort (also a tiny tie-breaker for scored APIs)
        ///
        /// OpenGL and Vulkan are recognized only so a native OpenGL/Vulkan title is reported as such
        /// instead of Unknown or a wrong D3D guess — DXVK has no module to inject for either
        /// (see <see cref="DxvkManagerPlugin.ModulesForApi"/>).
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DxvkDetectionResult> DetectCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DxvkDetectionResult>();

        /// <summary>
        /// Result cache key: the exe (path, size, time), the game folder's last-change time (a wrapper DLL dropped in changes the answer),
        /// the launch arguments. Null when the exe can't be inspected.
        /// </summary>
        private static string BuildDetectCacheKey(string exePath, string launchArguments)
        {
            try
            {
                var fi = new FileInfo(exePath);
                if (!fi.Exists) return null;
                long dirTicks = 0;
                try { dirTicks = Directory.GetLastWriteTimeUtc(fi.DirectoryName).Ticks; } catch { }
                return fi.FullName.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + dirTicks + "|" + (launchArguments ?? string.Empty);
            }
            catch { return null; }
        }

        /// <summary>
        /// Detects the graphics API. Results are cached per exe/folder state, so reopening the panel for the same game is instant;
        /// pass <paramref name="useCache"/> = false (the Detect button) to look again. <paramref name="gameName"/> is only used to
        /// find a game's own settings file when the exe carries two renderers.
        /// </summary>
        public DxvkDetectionResult Detect(string exePath, string launchArguments = null, string gameName = null, bool useCache = true)
        {
            var key = string.IsNullOrWhiteSpace(exePath) ? null : BuildDetectCacheKey(exePath, launchArguments);
            if (useCache && key != null)
            {
                DxvkDetectionResult cached;
                if (DetectCache.TryGetValue(key, out cached)) return cached;
            }

            var result = DetectCore(exePath, launchArguments, gameName);

            if (key != null)
            {
                if (DetectCache.Count > 256) DetectCache.Clear();
                DetectCache[key] = result;
            }
            return result;
        }

        private DxvkDetectionResult DetectCore(string exePath, string launchArguments, string gameName)
        {
            var result = new DxvkDetectionResult();
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                result.Evidence.Add("Executable not found.");
                return result;
            }

            // 1. The launch arguments say it outright (-vulkan, -dx12, -force-d3d11, --renderer=vulkan ...).
            var hint = GraphicsApiDetector.FromLaunchArguments(launchArguments);
            if (hint != null)
            {
                result.Api = hint.Api;
                result.FromHint = true;
                result.Evidence.Add("Play action: " + hint.Reason + " → " + hint.Api + ".");
                return result;
            }

            var gameDir = Path.GetDirectoryName(exePath);
            var layout = ScanLocalGraphicsLayout(gameDir);

            // 2. Vulkan evidence: imports vulkan-1.dll with no Direct3D, or loads it at run time (ports, SDL, recompilations, engines with a renderer DLL).
            var vulkan = GraphicsApiDetector.DetectVulkan(exePath, layout.HasD3D12Redist);
            if (vulkan != null)
            {
                result.Api = vulkan.Api;
                result.FromHint = true;
                result.Evidence.Add("Vulkan: " + vulkan.Reason + ".");
                return result;
            }

            // 3. The import-table scoring below (function-level, static outranks delay-load).
            result = DetectFromPe(exePath, layout);

            // 3b. An exe that imports Direct3D 12/11 but also carries a real Vulkan renderer (RT64 recompilations, some SDL ports) may well
            //     run on Vulkan. Only the game's own settings can tell; without them the import verdict stays and the evidence says why.
            if ((result.Api == DxvkApiVersion.D3D12 || result.Api == DxvkApiVersion.D3D11) && GraphicsApiDetector.HasVulkanRenderer(exePath))
            {
                var configured = GraphicsApiDetector.FromRuntimeConfig(exePath, gameName);
                if (configured != null)
                {
                    result.Api = configured.Api;
                    result.AlsoApis.Clear();
                    result.FromHint = true;
                    result.Evidence.Insert(0, "The exe has both a Direct3D and a Vulkan renderer; the game's settings (" + configured.Reason + ") choose " + configured.Api + ".");
                }
                else if (GraphicsApiDetector.HasVulkanFiles(gameDir))
                {
                    result.Api = DxvkApiVersion.Vulkan;
                    result.AlsoApis.Clear();
                    result.FromHint = true;
                    result.Evidence.Insert(0, "The exe has both a Direct3D and a Vulkan renderer, and Vulkan / SPIR-V files are in the game folder → Vulkan.");
                }
                else
                {
                    result.Evidence.Add("The exe has both a Direct3D and a Vulkan renderer and no settings file says which one runs. If this game runs on Vulkan, pick Vulkan in the DirectX version preset.");
                }
            }

            // 4. A weak exe verdict (nothing, a guess from strings/file name, or a plain DirectDrawCreate) is checked against the game's own DLLs:
            //    their imports are real evidence. This is where thin exes with a separate renderer DLL (old Direct3D 7/8 engines) are caught.
            bool weakExe = result.Api == DxvkApiVersion.Unknown
                || result.Evidence.Any(e => e.StartsWith("No usable Direct3D imports", StringComparison.Ordinal))
                || (result.Api == DxvkApiVersion.D3D7 && !result.Evidence.Any(e => e.IndexOf("DirectDrawCreateEx", StringComparison.Ordinal) >= 0));
            if (weakExe)
            {
                var sibling = GraphicsApiDetector.DetectFromSiblings(gameDir);
                if (sibling != null)
                {
                    result.Api = sibling.Api;
                    result.AlsoApis.Clear();
                    result.FromHint = true;
                    result.Evidence.Insert(0, "Game folder: " + sibling.Reason + " → " + sibling.Api + ".");
                }
            }
            return result;
        }

        private DxvkDetectionResult DetectFromPe(string exePath, LocalGraphicsLayout layout)
        {
            var result = new DxvkDetectionResult();
            var pe = ScorePe(exePath);
            result.Evidence.AddRange(pe.Evidence);
            result.FromImportTable = pe.Regular.Count > 0 || pe.Delay.Count > 0;

            var regularScores = pe.Regular;
            var delayScores = pe.Delay;

            var gameDir = Path.GetDirectoryName(exePath);

            // Strong on-disk D3D12 redistributable (e.g. UE: Binaries\Win64\D3D12\x64\D3D12Core.dll)
            // outranks a PE that only statically imports d3d11.dll — common on D3D12 titles.
            if (layout.HasD3D12Redist)
            {
                bool peOnlyD3D11 =
                    regularScores.ContainsKey(DxvkApiVersion.D3D11)
                    && !regularScores.ContainsKey(DxvkApiVersion.D3D12)
                    && !regularScores.ContainsKey(DxvkApiVersion.D3D9)
                    && !regularScores.ContainsKey(DxvkApiVersion.D3D10)
                    && !regularScores.ContainsKey(DxvkApiVersion.OpenGL)
                    && !regularScores.ContainsKey(DxvkApiVersion.Vulkan);
                bool peHasD3D12 = regularScores.ContainsKey(DxvkApiVersion.D3D12)
                    || delayScores.ContainsKey(DxvkApiVersion.D3D12);
                if (peOnlyD3D11 || peHasD3D12 || regularScores.Count == 0)
                {
                    result.Api = DxvkApiVersion.D3D12;
                    result.Evidence.Add("Ships a D3D12 runtime (D3D12Core.dll) next to the exe → Direct3D 12.");
                    return result;
                }
            }

            // Merge static + delay for resolution. Delay alone is weaker (lower weights), but a
            // static-only d3d9 import must not hide a delay-loaded d3d11 (Halo MCC pattern).
            var combined = new Dictionary<DxvkApiVersion, int>(regularScores);
            foreach (var kv in delayScores)
            {
                if (combined.TryGetValue(kv.Key, out var e))
                    combined[kv.Key] = e + kv.Value;
                else
                    combined[kv.Key] = kv.Value;
            }

            if (layout.HasD3D12Redist)
            {
                if (combined.TryGetValue(DxvkApiVersion.D3D12, out var s12))
                    combined[DxvkApiVersion.D3D12] = s12 + 80;
                else
                    combined[DxvkApiVersion.D3D12] = 80;
                result.Evidence.Add("Ships a D3D12 runtime next to the exe (+Direct3D 12).");
            }

            // Filename tokens (…_dx9.exe etc.) only break ties between APIs the PE already scored.
            var fromName = DetectFromFileName(exePath);
            if (fromName != DxvkApiVersion.Unknown && combined.ContainsKey(fromName))
            {
                combined[fromName] += 8;
                result.Evidence.Add("Exe file name hints " + fromName + " (tie-breaker only).");
            }

            if (combined.Count > 0)
            {
                var picked = PickBest(combined, result.AlsoApis);
                if (picked != DxvkApiVersion.Unknown)
                {
                    result.Api = picked;
                    if (result.AlsoApis.Count > 0)
                        result.Evidence.Add("Both " + picked + " and " +
                            string.Join(" / ", result.AlsoApis) +
                            " are genuinely used by this exe — modules for all of them will be injected.");
                    return result;
                }
            }

            // Weak signals — only when PE tables said nothing useful.
            var weak = new Dictionary<DxvkApiVersion, int>();
            void AddWeak(DxvkApiVersion api, int weight)
            {
                if (api == DxvkApiVersion.Unknown || weight <= 0) return;
                if (weak.TryGetValue(api, out var e)) weak[api] = e + weight;
                else weak[api] = weight;
            }

            try { ScoreEmbeddedApiStrings(exePath, AddWeak); }
            catch { }

            if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
            {
                ScoreSiblingDlls(gameDir, AddWeak);
                ScoreEngineMarkers(gameDir, exePath, AddWeak);
            }

            if (layout.HasD3D12Redist)
                AddWeak(DxvkApiVersion.D3D12, 90);
            if (layout.HasD3D11Dll)
                AddWeak(DxvkApiVersion.D3D11, 25);
            if (layout.HasD3D9Dll)
                AddWeak(DxvkApiVersion.D3D9, 25);
            if (layout.HasD3D8Dll)
                AddWeak(DxvkApiVersion.D3D8, 25);
            if (layout.HasDDrawDll)
                AddWeak(DxvkApiVersion.D3D7, 25);

            if (fromName != DxvkApiVersion.Unknown)
                AddWeak(fromName, weak.Count == 0 ? 40 : 8);

            foreach (var api in pe.MarkerOnly)
                weak.Remove(api);

            result.Api = PickBest(weak, result.AlsoApis);
            if (weak.Count > 0)
            {
                result.Evidence.Add("No usable Direct3D imports in the exe — guessed from weaker hints (" +
                    string.Join(", ", weak.OrderByDescending(kv => kv.Value).Select(kv => kv.Key + "=" + kv.Value)) +
                    "). Verify, or use the DirectX version preset.");
            }
            else
            {
                result.Evidence.Add("No Direct3D/OpenGL/Vulkan signals found in the exe or its folder.");
            }
            return result;
        }

        public bool DetectedFromImportTable(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return false;
            try
            {
                var pe = ScorePe(exePath);
                return pe.Regular.Count > 0 || pe.Delay.Count > 0;
            }
            catch { return false; }
        }

        // -------------------------------------------------------------------------------
        // Import-table scoring
        // -------------------------------------------------------------------------------

        private sealed class PeScan
        {
            public readonly Dictionary<DxvkApiVersion, int> Regular = new Dictionary<DxvkApiVersion, int>();
            public readonly Dictionary<DxvkApiVersion, int> Delay = new Dictionary<DxvkApiVersion, int>();
            public readonly List<string> Evidence = new List<string>();

            /// <summary>
            /// APIs whose DLL is imported but only for non-rendering helpers (e.g. d3d9.dll for PIX
            /// markers). The DLL's name is still sitting in the exe as a string, so the weak
            /// "embedded strings" fallback must not count it as evidence for that API.
            /// </summary>
            public readonly HashSet<DxvkApiVersion> MarkerOnly = new HashSet<DxvkApiVersion>();
        }

        private static PeScan ScorePe(string exePath)
        {
            var scan = new PeScan();
            List<PeImport> imports;
            try
            {
                imports = PeImportReader.Read(exePath);
            }
            catch (Exception ex)
            {
                scan.Evidence.Add("Couldn't read the exe's import table (" + ex.Message + ").");
                return scan;
            }

            foreach (var imp in imports)
                ScoreImport(imp, imp.IsDelay ? scan.Delay : scan.Regular, scan.Evidence, scan.MarkerOnly);

            Prune(scan.Regular);
            Prune(scan.Delay);
            return scan;
        }

        private static void Prune(Dictionary<DxvkApiVersion, int> scores)
        {
            foreach (var key in scores.Where(kv => kv.Value < MinCredibleScore).Select(kv => kv.Key).ToList())
                scores.Remove(key);
        }

        /// <summary>How an imported graphics DLL is actually used, judged from its imported function names.</summary>
        private enum ImportUse
        {
            /// <summary>Function list unavailable (ordinal-only, unreadable) — can't tell.</summary>
            Unknown,
            /// <summary>Functions imported, but none that create a device (PIX markers, debug helpers…).</summary>
            Marker,
            /// <summary>Imports the API's device-creation entry point — it really renders with it.</summary>
            Real
        }

        private static ImportUse Classify(PeImport imp, Func<string, bool> isDeviceCreation, out string hit)
        {
            hit = null;
            if (!imp.FunctionsRead) return ImportUse.Unknown;
            foreach (var f in imp.Functions)
            {
                if (isDeviceCreation(f)) { hit = f; return ImportUse.Real; }
            }
            // Ordinal imports could hide a device-creation call we can't name.
            if (imp.OrdinalCount > 0 || imp.Functions.Count == 0) return ImportUse.Unknown;
            return ImportUse.Marker;
        }

        private static int UseWeight(bool delay, ImportUse use)
        {
            // Static import ≈ real link dependency; delay-load is often optional/fallback.
            switch (use)
            {
                case ImportUse.Real: return delay ? 100 : 220;
                case ImportUse.Unknown: return delay ? 60 : 120;
                default: return delay ? 5 : 10; // Marker
            }
        }

        private static string FirstFew(List<string> names)
        {
            var shown = string.Join(", ", names.Take(3));
            return names.Count > 3 ? shown + ", …" : shown;
        }

        private static void ScoreImport(PeImport imp, Dictionary<DxvkApiVersion, int> scores, List<string> evidence,
            HashSet<DxvkApiVersion> markerOnly)
        {
            var name = (imp.Name ?? "").ToLowerInvariant();
            if (name.Length == 0) return;
            var kind = imp.IsDelay ? "delay-load" : "static";

            void Add(DxvkApiVersion api, int weight)
            {
                if (weight <= 0) return;
                scores.TryGetValue(api, out var cur);
                scores[api] = cur + weight;
            }

            void Describe(DxvkApiVersion api, string label, ImportUse use, string hit)
            {
                switch (use)
                {
                    case ImportUse.Real:
                        evidence.Add($"{imp.Name} ({kind}): imports {hit} → really uses {label}.");
                        break;
                    case ImportUse.Marker:
                        markerOnly.Add(api);
                        evidence.Add($"{imp.Name} ({kind}): only {FirstFew(imp.Functions)} → not a {label} renderer, ignored.");
                        break;
                    default:
                        evidence.Add($"{imp.Name} ({kind}): imported, function list unreadable → counted as {label} (lower confidence).");
                        break;
                }
            }

            string h;
            ImportUse u;
            switch (name)
            {
                case "vulkan-1.dll":
                case "vulkan.dll":
                    Add(DxvkApiVersion.Vulkan, imp.IsDelay ? 75 : 140);
                    evidence.Add($"{imp.Name} ({kind}) → Vulkan.");
                    return;

                case "opengl32.dll":
                case "libopengl32.dll":
                    Add(DxvkApiVersion.OpenGL, imp.IsDelay ? 50 : 115);
                    evidence.Add($"{imp.Name} ({kind}) → OpenGL.");
                    return;

                case "d3d12core.dll":
                case "d3d12sdklayers.dll":
                    Add(DxvkApiVersion.D3D12, imp.IsDelay ? 60 : 120);
                    evidence.Add($"{imp.Name} ({kind}) → Direct3D 12.");
                    return;

                case "d3d12.dll":
                    u = Classify(imp, f => f == "D3D12CreateDevice", out h);
                    Add(DxvkApiVersion.D3D12, UseWeight(imp.IsDelay, u));
                    Describe(DxvkApiVersion.D3D12, "Direct3D 12", u, h);
                    return;

                case "d3d11.dll":
                    u = Classify(imp, f => f.StartsWith("D3D11CreateDevice", StringComparison.Ordinal), out h);
                    Add(DxvkApiVersion.D3D11, UseWeight(imp.IsDelay, u));
                    Describe(DxvkApiVersion.D3D11, "Direct3D 11", u, h);
                    // d3d11on12 bridge: a strong D3D12 signal, even though it lives in d3d11.dll.
                    if (imp.FunctionsRead && imp.Functions.Contains("D3D11On12CreateDevice"))
                    {
                        Add(DxvkApiVersion.D3D12, imp.IsDelay ? 55 : 120);
                        evidence.Add($"{imp.Name} ({kind}): imports D3D11On12CreateDevice → Direct3D 12 bridge.");
                    }
                    return;

                case "d3d11on12.dll":
                    Add(DxvkApiVersion.D3D12, imp.IsDelay ? 55 : 120);
                    Add(DxvkApiVersion.D3D11, imp.IsDelay ? 10 : 25);
                    evidence.Add($"{imp.Name} ({kind}) → Direct3D 12 (via the 11-on-12 bridge).");
                    return;

                case "d3d10.dll":
                case "d3d10_1.dll":
                case "d3d10core.dll":
                    u = Classify(imp,
                        f => f.StartsWith("D3D10CreateDevice", StringComparison.Ordinal)
                          || f.StartsWith("D3D10CoreCreate", StringComparison.Ordinal),
                        out h);
                    Add(DxvkApiVersion.D3D10, UseWeight(imp.IsDelay, u));
                    Describe(DxvkApiVersion.D3D10, "Direct3D 10", u, h);
                    return;

                case "d3d9.dll":
                case "d3d9ex.dll":
                    u = Classify(imp, f => f.StartsWith("Direct3DCreate9", StringComparison.Ordinal), out h);
                    Add(DxvkApiVersion.D3D9, UseWeight(imp.IsDelay, u));
                    Describe(DxvkApiVersion.D3D9, "Direct3D 9", u, h);
                    return;

                case "d3d8.dll":
                    // Direct3DCreate8 is the one entry point of Direct3D 8.
                    u = Classify(imp, f => f == "Direct3DCreate8", out h);
                    Add(DxvkApiVersion.D3D8, UseWeight(imp.IsDelay, u));
                    Describe(DxvkApiVersion.D3D8, "Direct3D 8", u, h);
                    return;

                case "ddraw.dll":
                    // DirectDrawCreateEx is how a Direct3D 7 game starts (IDirectDraw7). Plain DirectDrawCreate is DirectDraw 1-6
                    // (also Direct3D 3/5/6, which D7VK covers too) but is also used by 2D-only games and by newer games
                    // for adapter queries, so it only counts as a moderate hint. Enumeration-only imports are ignored.
                    if (imp.FunctionsRead && imp.Functions.Contains("DirectDrawCreateEx"))
                    {
                        Add(DxvkApiVersion.D3D7, imp.IsDelay ? 100 : 220);
                        evidence.Add($"{imp.Name} ({kind}): imports DirectDrawCreateEx → really uses Direct3D 7.");
                    }
                    else if (imp.FunctionsRead && imp.Functions.Contains("DirectDrawCreate"))
                    {
                        Add(DxvkApiVersion.D3D7, imp.IsDelay ? 35 : 70);
                        evidence.Add($"{imp.Name} ({kind}): imports DirectDrawCreate → DirectDraw / Direct3D 7 or older (moderate confidence).");
                    }
                    else if (imp.FunctionsRead && imp.Functions.Count > 0 && imp.OrdinalCount == 0)
                    {
                        markerOnly.Add(DxvkApiVersion.D3D7);
                        evidence.Add($"{imp.Name} ({kind}): only {FirstFew(imp.Functions)} → not a DirectDraw renderer, ignored.");
                    }
                    else
                    {
                        Add(DxvkApiVersion.D3D7, imp.IsDelay ? 20 : 40);
                        evidence.Add($"{imp.Name} ({kind}): imported, function list unreadable → counted as Direct3D 7 (low confidence).");
                    }
                    return;

                case "d3dim.dll":
                case "d3dim700.dll":
                    Add(DxvkApiVersion.D3D7, imp.IsDelay ? 60 : 120);
                    evidence.Add($"{imp.Name} ({kind}) → Direct3D immediate mode (Direct3D 7 or older).");
                    return;
            }

            // D3DX helper libraries only work with their own API generation.
            if (Regex.IsMatch(name, @"^d3dx9_\d+\.dll$"))
            {
                Add(DxvkApiVersion.D3D9, imp.IsDelay ? 25 : 60);
                evidence.Add($"{imp.Name} ({kind}) → D3DX9 helper library (Direct3D 9).");
            }
            else if (Regex.IsMatch(name, @"^d3dx8(?:_\d+)?\.dll$"))
            {
                Add(DxvkApiVersion.D3D8, imp.IsDelay ? 25 : 60);
                evidence.Add($"{imp.Name} ({kind}) → D3DX8 helper library (Direct3D 8).");
            }
            else if (Regex.IsMatch(name, @"^d3dx10_\d+\.dll$"))
            {
                Add(DxvkApiVersion.D3D10, imp.IsDelay ? 25 : 60);
                evidence.Add($"{imp.Name} ({kind}) → D3DX10 helper library (Direct3D 10).");
            }
            else if (Regex.IsMatch(name, @"^d3dx11_\d+\.dll$"))
            {
                Add(DxvkApiVersion.D3D11, imp.IsDelay ? 25 : 60);
                evidence.Add($"{imp.Name} ({kind}) → D3DX11 helper library (Direct3D 11).");
            }
            // Intentionally do NOT map bare dxgi.dll → D3D11 (false positives on many titles).
        }


        private static void ScoreSiblingDlls(string gameDir, Action<DxvkApiVersion, int> add)
        {
            var layout = ScanLocalGraphicsLayout(gameDir);
            if (layout.HasD3D12Redist) add(DxvkApiVersion.D3D12, 50);
            if (layout.HasD3D11Dll) add(DxvkApiVersion.D3D11, 25);
            if (layout.HasD3D10Dll) add(DxvkApiVersion.D3D10, 20);
            if (layout.HasD3D9Dll) add(DxvkApiVersion.D3D9, 25);
        }

        private struct LocalGraphicsLayout
        {
            public bool HasD3D12Redist;
            public bool HasD3D11Dll;
            public bool HasD3D10Dll;
            public bool HasD3D9Dll;
            public bool HasD3D8Dll;
            public bool HasDDrawDll;
        }

        /// <summary>
        /// Walk a few levels under the exe folder for shipped D3D runtimes.
        /// UE5 D3D12 titles typically place D3D12Core.dll under ...\D3D12\x64\ next to the exe.
        /// </summary>
        private static LocalGraphicsLayout ScanLocalGraphicsLayout(string gameDir)
        {
            var layout = new LocalGraphicsLayout();
            if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir))
                return layout;

            try
            {
                // Breadth-first, limited depth so we don't crawl the whole Steam library tree.
                var queue = new Queue<Tuple<string, int>>();
                queue.Enqueue(Tuple.Create(gameDir, 0));
                const int maxDepth = 3;
                const int maxDirs = 80;
                int visited = 0;

                while (queue.Count > 0 && visited < maxDirs)
                {
                    var item = queue.Dequeue();
                    var dir = item.Item1;
                    var depth = item.Item2;
                    visited++;

                    try
                    {
                        var dirName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (!string.IsNullOrEmpty(dirName) &&
                            dirName.Equals("D3D12", StringComparison.OrdinalIgnoreCase))
                            layout.HasD3D12Redist = true;

                        foreach (var file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly))
                        {
                            var name = Path.GetFileName(file).ToLowerInvariant();
                            if (name == "d3d12core.dll" || name == "d3d12.dll" || name == "d3d12sdklayers.dll")
                                layout.HasD3D12Redist = true;
                            else if (name == "d3d11.dll")
                                layout.HasD3D11Dll = true;
                            else if (name == "d3d10.dll" || name == "d3d10_1.dll" || name == "d3d10core.dll")
                                layout.HasD3D10Dll = true;
                            else if (name == "d3d9.dll" || name == "d3d9ex.dll")
                                layout.HasD3D9Dll = true;
                            else if (name == "d3d8.dll")
                                layout.HasD3D8Dll = true;
                            else if (name == "ddraw.dll")
                                layout.HasDDrawDll = true;
                        }

                        if (depth >= maxDepth) continue;
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                        {
                            // Skip huge unrelated trees
                            var subName = Path.GetFileName(sub);
                            if (subName.Equals("Engine", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals("Content", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals("Intermediate", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals(".git", StringComparison.OrdinalIgnoreCase))
                                continue;
                            queue.Enqueue(Tuple.Create(sub, depth + 1));
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return layout;
        }

        private static void ScoreEngineMarkers(string gameDir, string exePath, Action<DxvkApiVersion, int> add)
        {
            var markerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddDir(string dir)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                        markerNames.Add(Path.GetFileName(f));
                }
                catch { }
            }
            AddDir(gameDir);
            try
            {
                var parent = Directory.GetParent(gameDir);
                if (parent != null) AddDir(parent.FullName);
                if (parent?.Parent != null) AddDir(parent.Parent.FullName);
            }
            catch { }

            bool HasFile(string name) => markerNames.Contains(name);
            bool HasSubstring(string token) =>
                markerNames.Any(m => m.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);

            // Weak hints only — never override a solid PE import result (caller gates that).
            if (HasFile("UnityPlayer.dll") || HasFile("UnityCrashHandler64.exe") || HasFile("UnityCrashHandler32.exe"))
                add(DxvkApiVersion.D3D11, 15);
            if (HasSubstring("UE5") || HasFile("UnrealEditor.exe"))
                add(DxvkApiVersion.D3D12, 12);
            else if (HasSubstring("UE4"))
                add(DxvkApiVersion.D3D11, 12);
            if (HasFile("CrySystem.dll") || HasFile("CryRenderD3D11.dll"))
                add(DxvkApiVersion.D3D11, 20);
            if (HasFile("CryRenderD3D12.dll"))
                add(DxvkApiVersion.D3D12, 20);
            if (HasFile("CryRenderD3D9.dll"))
                add(DxvkApiVersion.D3D9, 20);
        }

        private static void ScoreEmbeddedApiStrings(string exePath, Action<DxvkApiVersion, int> add)
        {
            // One pass, any letter case ("D3D8.DLL" counts), whole file for exes up to 24 MB, data sections for bigger ones.
            var f = GraphicsApiDetector.ScanApiStrings(exePath, 64L * 1024 * 1024);

            if (f[GraphicsApiDetector.TagD3D12Dll]) add(DxvkApiVersion.D3D12, 70);
            if (f[GraphicsApiDetector.TagD3D11Dll]) add(DxvkApiVersion.D3D11, 55);
            if (f[GraphicsApiDetector.TagD3D9Dll]) add(DxvkApiVersion.D3D9, 50);
            if (f[GraphicsApiDetector.TagDirect3DCreate9]) add(DxvkApiVersion.D3D9, 40);
            if (f[GraphicsApiDetector.TagD3D10Dll]) add(DxvkApiVersion.D3D10, 50);
            if (f[GraphicsApiDetector.TagD3D8Dll]) add(DxvkApiVersion.D3D8, 50);
            if (f[GraphicsApiDetector.TagDirect3DCreate8]) add(DxvkApiVersion.D3D8, 40);
            // Many newer programs mention ddraw.dll without rendering through it, so the bare name is weak; DirectDrawCreateEx is not.
            if (f[GraphicsApiDetector.TagDDrawDll]) add(DxvkApiVersion.D3D7, 30);
            if (f[GraphicsApiDetector.TagDirectDrawCreateEx]) add(DxvkApiVersion.D3D7, 70);
            if (f[GraphicsApiDetector.TagD3DIm]) add(DxvkApiVersion.D3D7, 35);

            if (f[GraphicsApiDetector.TagOpenGlDll]) add(DxvkApiVersion.OpenGL, 50);
            if (f[GraphicsApiDetector.TagVulkanDll]) add(DxvkApiVersion.Vulkan, 60);
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle)
        {
            if (needle == null || needle.Length == 0 || haystack.Length < needle.Length)
                return -1;
            // First-byte filter: much faster than a pure nested loop on multi-MB buffers.
            byte first = needle[0];
            int limit = haystack.Length - needle.Length;
            for (int i = 0; i <= limit; i++)
            {
                if (haystack[i] != first) continue;
                int j = 1;
                for (; j < needle.Length; j++)
                    if (haystack[i + j] != needle[j]) break;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        /// <summary>
        /// Picks the winning API from a score table.
        ///
        /// Vulkan/OpenGL/D3D12 win outright when they outscore every D3D9/10/11 candidate.
        /// Among D3D9/10/11 the highest score wins; any other of the three scoring within 2x of
        /// the winner is a genuine second API and is returned in <paramref name="also"/>.
        ///
        /// (The previous version said "prefer D3D11 unless D3D9 > 2x D3D11", but a game that
        /// statically imports both scores them about equally, so D3D9 could never win — every
        /// D3D9+D3D11 exe, e.g. most Unreal Engine 3 titles, was reported as D3D11.)
        /// </summary>
        private static DxvkApiVersion PickBest(Dictionary<DxvkApiVersion, int> scores, List<DxvkApiVersion> also)
        {
            also?.Clear();
            if (scores == null || scores.Count == 0)
                return DxvkApiVersion.Unknown;

            int Get(DxvkApiVersion api) => scores.TryGetValue(api, out var s) ? s : 0;

            int s7 = Get(DxvkApiVersion.D3D7), s8 = Get(DxvkApiVersion.D3D8);
            int s9 = Get(DxvkApiVersion.D3D9), s10 = Get(DxvkApiVersion.D3D10), s11 = Get(DxvkApiVersion.D3D11);
            int s12 = Get(DxvkApiVersion.D3D12), sgl = Get(DxvkApiVersion.OpenGL), svk = Get(DxvkApiVersion.Vulkan);

            int maxLegacy = Math.Max(Math.Max(s7, s8), Math.Max(s9, Math.Max(s10, s11)));
            int maxD3D = Math.Max(maxLegacy, s12);

            // Non-D3D: a high enough score wins outright against D3D noise.
            if (svk > 0 && svk >= maxD3D)
                return DxvkApiVersion.Vulkan;
            if (sgl > 0 && sgl >= maxD3D && svk == 0)
                return DxvkApiVersion.OpenGL;

            // D3D12 (no DXVK module) beats the legacy APIs only when it clearly leads or ties.
            if (s12 > 0 && s12 >= maxLegacy)
                return DxvkApiVersion.D3D12;

            if (maxLegacy <= 0)
                return DxvkApiVersion.Unknown;

            // Strict ">" keeps the OLDER API on an exact tie (D3D7 < D3D8 < D3D9 < D3D10 < D3D11).
            var legacyOrder = new[] { DxvkApiVersion.D3D7, DxvkApiVersion.D3D8, DxvkApiVersion.D3D9, DxvkApiVersion.D3D10, DxvkApiVersion.D3D11 };
            var primary = DxvkApiVersion.Unknown;
            int best = 0;
            foreach (var api in legacyOrder)
            {
                var s = Get(api);
                if (s > best) { best = s; primary = api; }
            }

            if (also != null)
            {
                foreach (var api in legacyOrder)
                {
                    if (api != primary && Get(api) * 2 > best)
                        also.Add(api);
                }
            }
            return primary;
        }


        private static DxvkApiVersion DetectFromFileName(string exePath)
        {
            var name = Path.GetFileNameWithoutExtension(exePath)?.ToLowerInvariant() ?? "";
            // Require clearer tokens than a bare "12" in a version number.
            if (name.Contains("d3d12") || name.Contains("dx12") || name.Contains("directx12") || name.EndsWith("_dx12"))
                return DxvkApiVersion.D3D12;
            if (name.Contains("d3d11") || name.Contains("dx11") || name.Contains("directx11") || name.EndsWith("_dx11"))
                return DxvkApiVersion.D3D11;
            if (name.Contains("d3d10") || name.Contains("dx10") || name.Contains("directx10") || name.EndsWith("_dx10"))
                return DxvkApiVersion.D3D10;
            if (name.Contains("d3d9") || name.Contains("dx9") || name.Contains("directx9") || name.EndsWith("_dx9"))
                return DxvkApiVersion.D3D9;
            if (name.Contains("d3d8") || name.Contains("dx8") || name.Contains("directx8") || name.EndsWith("_dx8"))
                return DxvkApiVersion.D3D8;
            if (name.Contains("d3d7") || name.Contains("dx7") || name.Contains("directx7") || name.EndsWith("_dx7"))
                return DxvkApiVersion.D3D7;
            if (name.Contains("vulkan")) return DxvkApiVersion.Vulkan;
            if (name.Contains("opengl") || name.Contains("opengles")) return DxvkApiVersion.OpenGL;
            return DxvkApiVersion.Unknown;
        }


        /// <summary>
        /// Copies the requested DXVK modules into the game directory, overwriting any
        /// existing file of the same name.
        /// </summary>
        public DxvkGameConfig Inject(string gameDir, string dxvkVersionDir, GameArchitecture arch,
            DxvkModule modules, DxvkVariant variant, string version, string gameName, string d7vkFolder = null)
        {
            if (arch == GameArchitecture.Unknown)
                throw new InvalidOperationException(
                    "Could not determine game architecture — refusing to guess which DXVK build to use.");

            var srcDir = Path.Combine(dxvkVersionDir, arch == GameArchitecture.X64 ? "x64" : "x32");
            if (!Directory.Exists(srcDir))
                throw new DirectoryNotFoundException($"DXVK build missing expected folder: {srcDir}");

            if ((modules & DxvkModule.DDraw) != 0)
            {
                var ddrawSrc = SourceDirFor(DxvkModule.DDraw, srcDir, d7vkFolder, arch);
                if (ddrawSrc == null || !File.Exists(Path.Combine(ddrawSrc, "ddraw.dll")))
                    throw new FileNotFoundException(
                        "DirectDraw / Direct3D 7 needs D7VK's ddraw.dll, but D7VK isn't installed for " +
                        (arch == GameArchitecture.X64 ? "64-bit" : "32-bit") +
                        " games. Install it from the Downloads page of DXVK Manager's settings.");
            }

            var config = new DxvkGameConfig
            {
                Enabled = true,
                InstalledVersion = version,
                Variant = variant,
                ActiveModules = modules,
                InjectedDirectory = gameDir
            };

            // Never overwrite another mod's DLL that happens to use DXVK's file name (OptiScaler's or ReShade's
            // proxy ...). Checked for every module before anything is copied.
            // ReShade is special: it can run as a Vulkan layer once DXVK owns the proxy slot, so we
            // automatically remove ReShade's proxy DLLs (and leave its config/presets alone) and continue.
            // Other mods still cause a hard refusal so the user can fix the name clash themselves.
            var reshadeCleared = false;
            foreach (var kvp in ModuleFileNames)
            {
                if ((modules & kvp.Key) == 0) continue;
                var existing = Path.Combine(gameDir, kvp.Value);
                var checkDir = SourceDirFor(kvp.Key, srcDir, d7vkFolder, arch);
                if (checkDir == null || !File.Exists(Path.Combine(checkDir, kvp.Value)) || !File.Exists(existing) || DllIdentity.IsDxvk(existing)) continue;

                var owner = DllIdentity.Describe(existing);
                if (owner == "ReShade")
                {
                    // Safe auto-cleanup: only delete files that still identify as ReShade.
                    if (DllIdentity.ContainsText(existing, "ReShade"))
                    {
                        File.Delete(existing);
                        reshadeCleared = true;
                    }
                    continue;
                }

                throw new InvalidOperationException(
                    kvp.Value + " in the game folder belongs to " + owner + ", not DXVK, and DXVK needs exactly that file name. " +
                    DllIdentity.HintFor(owner));
            }

            // Also clear any other common ReShade proxy names that DXVK does not use but that
            // would leave a mixed / half-removed install (d3d12, opengl32, etc.).
            if (reshadeCleared)
            {
                foreach (var extra in new[] { "d3d12.dll", "opengl32.dll", "dinput8.dll", "winmm.dll" })
                {
                    var path = Path.Combine(gameDir, extra);
                    if (File.Exists(path) && DllIdentity.ContainsText(path, "ReShade"))
                        File.Delete(path);
                }
            }

            foreach (var kvp in ModuleFileNames)
            {
                if ((modules & kvp.Key) == 0) continue;

                var fileName = kvp.Value;
                var moduleSrcDir = SourceDirFor(kvp.Key, srcDir, d7vkFolder, arch);
                if (moduleSrcDir == null) continue;
                var srcFile = Path.Combine(moduleSrcDir, fileName);
                var destFile = Path.Combine(gameDir, fileName);

                if (!File.Exists(srcFile))
                    continue; // this DXVK build doesn't ship this module (e.g. old d3d10core naming, or d3d8 before DXVK 2.4)

                File.Copy(srcFile, destFile, overwrite: true);
            }

            // dxvk.conf goes into the game folder next to the DLLs (an existing game config is kept).
            // D7VK is only a ddraw.dll add-on and has no dxvk.conf template of its own.
            if (variant != DxvkVariant.D7vk)
                config.ConfigProfileStatus =
                    DxvkConf.PrepareGameConfig(gameName, gameDir, dxvkVersionDir, variant);

            if (reshadeCleared)
            {
                config.AutoClearedNote =
                    "ReShade proxy DLLs were automatically removed so DXVK could take the names.";
            }

            return config;
        }

        /// <summary>
        /// Removes DXVK's dlls from the game directory.
        /// Idempotent — safe to call even if partially injected.
        /// </summary>
        /// <summary>Names of the DXVK / D7VK DLLs currently in the folder (files that are not DXVK are not listed).</summary>
        public List<string> FindDxvkDlls(string gameDir)
        {
            var found = new List<string>();
            if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir)) return found;
            foreach (var name in ModuleFileNames.Values)
            {
                var path = Path.Combine(gameDir, name);
                if (File.Exists(path) && DllIdentity.IsDxvk(path)) found.Add(name);
            }
            return found;
        }

        public List<string> Remove(string gameDir, DxvkGameConfig config)
        {
            var warnings = new List<string>();
            // Every DXVK DLL in the folder goes, not just the ones currently ticked: an earlier module or preset
            // choice may have left others behind. Files that are not DXVK are never touched (checked below).
            foreach (var kvp in ModuleFileNames)
            {
                var destFile = Path.Combine(gameDir, kvp.Value);
                if (!File.Exists(destFile)) continue;

                // Another mod (OptiScaler, ReShade ...) may own this name now: never delete a file that is not DXVK.
                if (DllIdentity.IsDxvk(destFile))
                    File.Delete(destFile);
                else
                    warnings.Add($"{kvp.Value} is no longer DXVK ({DllIdentity.Describe(destFile)} uses it now), so it was left in place.");
            }

            config.Enabled = false;
            return warnings;
        }

        /// <summary>
        /// Replaces the DXVK DLLs of an injected game with the ones from <paramref name="dxvkFolder"/>. Only files that
        /// are still DXVK are touched. False when nothing changed (same build, files gone, or not DXVK any more).
        /// </summary>
        public bool RefreshInjectedGame(DxvkGameConfig config, string dxvkFolder, string label, bool ddrawOnly = false)
        {
            if (config == null || !config.Enabled || string.IsNullOrEmpty(config.InjectedDirectory) ||
                !Directory.Exists(config.InjectedDirectory) || string.IsNullOrEmpty(dxvkFolder))
                return false;

            var arch = config.ManualArchitecture;
            if (arch == GameArchitecture.Unknown)
            {
                foreach (var name in ModuleFileNames.Values)
                {
                    var probe = Path.Combine(config.InjectedDirectory, name);
                    if (File.Exists(probe)) { arch = DetectArchitecture(probe); break; }
                }
            }
            if (arch == GameArchitecture.Unknown) return false;

            var srcDir = Path.Combine(dxvkFolder, arch == GameArchitecture.X64 ? "x64" : "x32");
            if (!Directory.Exists(srcDir)) return false;

            var changed = false;
            foreach (var kvp in ModuleFileNames)
            {
                if ((config.ActiveModules & kvp.Key) == 0) continue;
                // ddraw.dll is only ever updated from D7VK's folder, every other DLL from the DXVK build.
                var fromD7vk = ddrawOnly || config.Variant == DxvkVariant.D7vk;
                if ((kvp.Key == DxvkModule.DDraw) != fromD7vk) continue;
                var src = Path.Combine(srcDir, kvp.Value);
                var dest = Path.Combine(config.InjectedDirectory, kvp.Value);
                if (!File.Exists(src) || !File.Exists(dest) || !DllIdentity.IsDxvk(dest)) continue;

                var a = new FileInfo(src);
                var b = new FileInfo(dest);
                if (a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc) continue;

                File.Copy(src, dest, overwrite: true);
                changed = true;
            }

            if (changed && !string.IsNullOrEmpty(label)) config.InstalledVersion = label;
            return changed;
        }

        /// <summary>Checks that an injection really left the DXVK DLLs in place. Null when everything is fine.</summary>
        public string Verify(DxvkGameConfig config, string dxvkFolder, GameArchitecture arch, string d7vkFolder = null)
        {
            if (config == null || string.IsNullOrEmpty(config.InjectedDirectory)) return "no injection record.";

            var srcDir = Path.Combine(dxvkFolder ?? string.Empty, arch == GameArchitecture.X64 ? "x64" : "x32");
            var anyChecked = false;
            foreach (var kvp in ModuleFileNames)
            {
                if ((config.ActiveModules & kvp.Key) == 0) continue;
                var moduleSrc = SourceDirFor(kvp.Key, srcDir, d7vkFolder, arch);
                if (moduleSrc == null || !File.Exists(Path.Combine(moduleSrc, kvp.Value))) continue; // this build does not ship that module
                anyChecked = true;

                var dest = Path.Combine(config.InjectedDirectory, kvp.Value);
                if (!File.Exists(dest)) return kvp.Value + " is missing from the game folder.";
                if (!DllIdentity.IsDxvk(dest)) return kvp.Value + " in the game folder is not a DXVK build.";
            }
            return anyChecked ? null : "none of the selected modules exist in this DXVK build.";
        }
    }


    /// <summary>One DLL an exe imports, optionally with the names of the functions it pulls from it.</summary>
    internal sealed class PeImport
    {
        public string Name;
        public bool IsDelay;
        /// <summary>True if the function list was actually read (it's only read for Direct3D DLLs).</summary>
        public bool FunctionsRead;
        /// <summary>Imports by ordinal (no name available).</summary>
        public int OrdinalCount;
        public readonly List<string> Functions = new List<string>();
    }

    /// <summary>
    /// Minimal PE import-table reader — lists the DLLs an exe imports (regular and delay-loaded)
    /// and, for the Direct3D DLLs, which functions it imports from each. Used to work out which
    /// Direct3D API a game really renders with. Not a general-purpose PE parser (no forwarded
    /// exports, no bound-import handling, etc.), but that's all detection needs.
    /// </summary>
    internal static class PeImportReader
    {
        private struct SectionInfo
        {
            public uint VirtualAddress;
            public uint VirtualSize;
            public uint PointerToRawData;
        }

        private const int MaxFunctionsPerDll = 2048;

        public struct ImportedDllNames
        {
            public List<string> Regular;
            public List<string> Delay;
        }

        /// <summary>Just the DLL names an exe imports (static and delay-loaded), for <see cref="GraphicsApiDetector"/>.</summary>
        public static ImportedDllNames ReadImportedDllNames(string exePath)
        {
            var all = Read(exePath);
            return new ImportedDllNames
            {
                Regular = all.Where(i => !i.IsDelay).Select(i => i.Name).ToList(),
                Delay = all.Where(i => i.IsDelay).Select(i => i.Name).ToList()
            };
        }

        /// <summary>Function names are only worth reading for the DLLs where they change the verdict.</summary>
        private static bool WantFunctions(string name)
        {
            var n = name.ToLowerInvariant();
            return n.StartsWith("d3d8", StringComparison.Ordinal)
                || n.StartsWith("ddraw", StringComparison.Ordinal)
                || n.StartsWith("d3d9", StringComparison.Ordinal)
                || n.StartsWith("d3d10", StringComparison.Ordinal)
                || n.StartsWith("d3d11", StringComparison.Ordinal)
                || n.StartsWith("d3d12", StringComparison.Ordinal);
        }

        /// <summary>
        /// Reads DataDirectory[1] (regular imports) and DataDirectory[13] (delay imports). Delay-loaded
        /// imports are common in modern engines and anything wrapped by an anti-tamper loader, but are
        /// a weaker signal than a static import, so each <see cref="PeImport"/> records which table it
        /// came from. Partial results are returned if a table turns out to be malformed.
        /// </summary>
        public static List<PeImport> Read(string exePath)
        {
            var result = new List<PeImport>();
            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new BinaryReader(fs))
            {
                if (fs.Length < 0x40) throw new InvalidDataException("File too small to be a PE.");

                fs.Seek(0x3C, SeekOrigin.Begin);
                var peHeaderOffset = reader.ReadInt32();
                if (peHeaderOffset <= 0 || peHeaderOffset > fs.Length - 24)
                    throw new InvalidDataException("Not a valid PE file.");

                fs.Seek(peHeaderOffset, SeekOrigin.Begin);
                if (reader.ReadUInt32() != 0x00004550) // "PE\0\0"
                    throw new InvalidDataException("Not a valid PE file.");

                reader.ReadUInt16(); // Machine
                var numberOfSections = reader.ReadUInt16();
                fs.Seek(12, SeekOrigin.Current); // TimeDateStamp, PointerToSymbolTable, NumberOfSymbols
                var sizeOfOptionalHeader = reader.ReadUInt16();
                reader.ReadUInt16(); // Characteristics

                var optionalHeaderStart = fs.Position;
                var magic = reader.ReadUInt16();
                if (magic != 0x20B && magic != 0x10B)
                    throw new InvalidDataException("Unknown PE optional-header format.");
                bool isPe32Plus = magic == 0x20B;

                // Offset from the start of the optional header to the start of the DataDirectory array.
                var dataDirectoryOffset = isPe32Plus ? 112 : 96;

                // NumberOfRvaAndSizes is the 4 bytes right before the array. Don't trust directory
                // indexes beyond it — they'd read into the section table.
                fs.Seek(optionalHeaderStart + dataDirectoryOffset - 4, SeekOrigin.Begin);
                var numberOfDirectories = reader.ReadUInt32();

                uint importTableRva = 0, importTableSize = 0, delayImportRva = 0, delayImportSize = 0;
                if (numberOfDirectories > 1)
                {
                    fs.Seek(optionalHeaderStart + dataDirectoryOffset + 1 * 8, SeekOrigin.Begin);
                    importTableRva = reader.ReadUInt32();
                    importTableSize = reader.ReadUInt32();
                }
                if (numberOfDirectories > 13)
                {
                    fs.Seek(optionalHeaderStart + dataDirectoryOffset + 13 * 8, SeekOrigin.Begin);
                    delayImportRva = reader.ReadUInt32();
                    delayImportSize = reader.ReadUInt32();
                }

                if ((importTableRva == 0 || importTableSize == 0) && (delayImportRva == 0 || delayImportSize == 0))
                    return result;

                // Section headers immediately follow the optional header.
                var sectionHeaderStart = optionalHeaderStart + sizeOfOptionalHeader;
                var sections = new List<SectionInfo>();
                fs.Seek(sectionHeaderStart, SeekOrigin.Begin);
                for (int i = 0; i < numberOfSections; i++)
                {
                    fs.Seek(8, SeekOrigin.Current); // Name[8]
                    var virtualSize = reader.ReadUInt32();
                    var virtualAddress = reader.ReadUInt32();
                    var sizeOfRawData = reader.ReadUInt32();
                    var pointerToRawData = reader.ReadUInt32();
                    fs.Seek(16, SeekOrigin.Current); // relocs/linenums/characteristics
                    sections.Add(new SectionInfo
                    {
                        VirtualAddress = virtualAddress,
                        VirtualSize = Math.Max(virtualSize, sizeOfRawData),
                        PointerToRawData = pointerToRawData
                    });
                }

                long RvaToOffset(uint rva)
                {
                    foreach (var s in sections)
                    {
                        if (rva >= s.VirtualAddress && rva < s.VirtualAddress + s.VirtualSize)
                            return s.PointerToRawData + (rva - s.VirtualAddress);
                    }
                    throw new InvalidDataException($"RVA 0x{rva:X} not found in any section.");
                }

                string ReadAsciiZ(long offset)
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    var bytes = new List<byte>(32);
                    int b;
                    while ((b = fs.ReadByte()) > 0)
                    {
                        bytes.Add((byte)b);
                        if (bytes.Count > 260) throw new InvalidDataException("Unterminated name.");
                    }
                    if (b < 0) throw new InvalidDataException("Unexpected end of file while reading a name.");
                    return Encoding.ASCII.GetString(bytes.ToArray());
                }

                // Walks an import-lookup-table (array of 4/8-byte thunks) and records imported names.
                void ReadFunctions(PeImport imp, uint thunkTableRva)
                {
                    if (thunkTableRva == 0) return;
                    try
                    {
                        var tableOffset = RvaToOffset(thunkTableRva);
                        int thunkSize = isPe32Plus ? 8 : 4;
                        ulong ordinalFlag = isPe32Plus ? 0x8000000000000000UL : 0x80000000UL;

                        for (int i = 0; i < MaxFunctionsPerDll; i++)
                        {
                            fs.Seek(tableOffset + (long)i * thunkSize, SeekOrigin.Begin);
                            ulong thunk = isPe32Plus ? reader.ReadUInt64() : reader.ReadUInt32();
                            if (thunk == 0) break;
                            if ((thunk & ordinalFlag) != 0) { imp.OrdinalCount++; continue; }

                            // IMAGE_IMPORT_BY_NAME: 2-byte hint, then the NUL-terminated name.
                            imp.Functions.Add(ReadAsciiZ(RvaToOffset((uint)(thunk & 0x7FFFFFFF)) + 2));
                        }
                        imp.FunctionsRead = true;
                    }
                    catch (InvalidDataException) { }
                    catch (EndOfStreamException) { }
                }

                // Regular import table: array of IMAGE_IMPORT_DESCRIPTOR (20 bytes), terminated by an
                // all-zero descriptor.
                if (importTableRva != 0 && importTableSize != 0)
                {
                    try
                    {
                        var descriptorOffset = RvaToOffset(importTableRva);
                        const int descriptorSize = 20;

                        for (int guard = 0; guard < 4096; guard++)
                        {
                            fs.Seek(descriptorOffset, SeekOrigin.Begin);
                            var originalFirstThunk = reader.ReadUInt32();
                            var timeDateStamp = reader.ReadUInt32();
                            var forwarderChain = reader.ReadUInt32();
                            var nameRva = reader.ReadUInt32();
                            var firstThunk = reader.ReadUInt32();

                            if (originalFirstThunk == 0 && timeDateStamp == 0 && forwarderChain == 0 &&
                                nameRva == 0 && firstThunk == 0)
                                break; // null terminator descriptor

                            if (nameRva != 0)
                            {
                                var imp = new PeImport { Name = ReadAsciiZ(RvaToOffset(nameRva)), IsDelay = false };
                                if (WantFunctions(imp.Name))
                                    ReadFunctions(imp, originalFirstThunk != 0 ? originalFirstThunk : firstThunk);
                                result.Add(imp);
                            }

                            descriptorOffset += descriptorSize;
                        }
                    }
                    catch (InvalidDataException) { /* keep what we have; still try the delay table */ }
                    catch (EndOfStreamException) { }
                }

                // Delay-import table: array of IMAGE_DELAYLOAD_DESCRIPTOR (32 bytes), terminated by an
                // all-zero descriptor. Name RVA at +4, import-name-table RVA at +16.
                if (delayImportRva != 0 && delayImportSize != 0)
                {
                    try
                    {
                        var descriptorOffset = RvaToOffset(delayImportRva);
                        const int descriptorSize = 32;

                        for (int guard = 0; guard < 4096; guard++)
                        {
                            fs.Seek(descriptorOffset, SeekOrigin.Begin);
                            var attributes = reader.ReadUInt32();
                            var dllNameRva = reader.ReadUInt32();
                            reader.ReadUInt32(); // ModuleHandleRVA
                            reader.ReadUInt32(); // ImportAddressTableRVA
                            var importNameTableRva = reader.ReadUInt32();

                            if (attributes == 0 && dllNameRva == 0)
                                break; // null terminator descriptor

                            if (dllNameRva != 0)
                            {
                                try
                                {
                                    var imp = new PeImport { Name = ReadAsciiZ(RvaToOffset(dllNameRva)), IsDelay = true };
                                    // Bit 0 set = fields are RVAs (every modern linker). Old VA-style
                                    // descriptors can't be followed without the image base.
                                    if ((attributes & 1) != 0 && WantFunctions(imp.Name))
                                        ReadFunctions(imp, importNameTableRva);
                                    result.Add(imp);
                                }
                                catch (InvalidDataException) { /* skip malformed entry */ }
                            }

                            descriptorOffset += descriptorSize;
                        }
                    }
                    catch (InvalidDataException) { /* malformed delay table — regular imports (if any) still count */ }
                    catch (EndOfStreamException) { }
                }
            }
            return result;
        }
    }
}
