using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DxvkManager.Dxvk
{
    /// <summary>One detection result: the API and a short, human-readable reason for it.</summary>
    public sealed class ApiHint
    {
        public DxvkApiVersion Api { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Extra graphics-API evidence on top of the import-table scoring in <see cref="DxvkInjectionService"/>.
    /// It exists for games the import table cannot classify: ports that load Vulkan at runtime (volk, SDL, shadPS4 style),
    /// engines whose renderer lives in a DLL next to a thin exe, and games told which API to use on the command line.
    ///
    /// Self-contained on purpose (it only needs PeImportReader, DxvkApiVersion and the namespace's enums), so the same
    /// file can be dropped into another extension. Every method is safe to call on the UI thread's behalf from a worker:
    /// results are cached per file (path, size, timestamp), and the string scan only reads data sections, never code or resources.
    /// </summary>
    public static class GraphicsApiDetector
    {
        // ---- 1. Launch arguments ---------------------------------------------------------------

        private static readonly HashSet<string> ApiKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "renderer", "gfx", "graphicsapi", "graphics-api", "api", "rhi", "video", "gpuapi", "backend",
            "driver", "graphics", "renderapi", "renderingapi", "rendering-driver"
        };

        private static DxvkApiVersion ApiFromWord(string word)
        {
            switch ((word ?? string.Empty).Trim().Trim('"').ToLowerInvariant())
            {
                case "vulkan":
                case "vk": return DxvkApiVersion.Vulkan;
                case "dx12":
                case "d3d12":
                case "directx12": return DxvkApiVersion.D3D12;
                case "dx11":
                case "d3d11":
                case "directx11": return DxvkApiVersion.D3D11;
                case "dx10":
                case "d3d10":
                case "directx10": return DxvkApiVersion.D3D10;
                case "dx9":
                case "d3d9":
                case "directx9": return DxvkApiVersion.D3D9;
                case "dx8":
                case "d3d8":
                case "directx8": return DxvkApiVersion.D3D8;
                case "dx7":
                case "d3d7":
                case "directx7": return DxvkApiVersion.D3D7;
                case "opengl":
                case "gl":
                case "glcore":
                case "opengles": return DxvkApiVersion.OpenGL;
                default: return DxvkApiVersion.Unknown;
            }
        }

        /// <summary>
        /// Reads the API from launch arguments such as -vulkan, -dx12, -force-d3d11, -force-glcore, --renderer=vulkan.
        /// Null when the arguments do not name one.
        /// </summary>
        public static ApiHint FromLaunchArguments(string arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments)) return null;

            foreach (Match m in Regex.Matches(arguments, "\"[^\"]*\"|\\S+"))
            {
                var token = m.Value.Trim().Trim('"').Trim();
                if (token.Length < 2) continue;

                var body = token.TrimStart('-', '/');
                if (body.Length == token.Length) continue; // not an option
                if (body.StartsWith("force-", StringComparison.OrdinalIgnoreCase) ||
                    body.StartsWith("force_", StringComparison.OrdinalIgnoreCase))
                    body = body.Substring(6);

                DxvkApiVersion api;
                var sep = body.IndexOfAny(new[] { '=', ':' });
                if (sep > 0)
                {
                    if (!ApiKeys.Contains(body.Substring(0, sep))) continue;
                    api = ApiFromWord(body.Substring(sep + 1));
                }
                else
                {
                    api = ApiFromWord(body);
                }

                if (api != DxvkApiVersion.Unknown)
                    return new ApiHint { Api = api, Reason = "launch argument " + token };
            }
            return null;
        }

        // ---- 2. Vulkan in the exe ----------------------------------------------------------------

        private const long ExeScanBudget = 160L * 1024 * 1024;
        private const long DllScanBudget = 48L * 1024 * 1024;
        private const int MaxNeedleLength = 64;

        // Needle tags: 0 = the loader's file name ("vulkan-1.dll"), 1.. = Vulkan entry points a real renderer uses.
        // Entry points every SDL / loader stub carries (vkGetInstanceProcAddr, vkCreateInstance) are left out on purpose:
        // statically linked SDL would otherwise turn every OpenGL/D3D game into a "Vulkan game".
        private static readonly string[] HeavyFunctions =
        {
            "vkCreateDevice", "vkQueueSubmit", "vkCmdDraw", "vkCreateSwapchainKHR",
            "vkCreateGraphicsPipelines", "VK_KHR_swapchain"
        };

        private static readonly byte[][] NeedleBytes;
        private static readonly int[] NeedleTag;
        private static readonly List<int>[] NeedlesByFirstByte = new List<int>[256];
        private static readonly int TagCount = HeavyFunctions.Length + 1;

        private sealed class VkScan
        {
            public bool LoaderString;
            public int HeavyHits;
            public bool Strong => HeavyHits >= 3 || (LoaderString && HeavyHits >= 2);
        }

        private static readonly Dictionary<string, VkScan> ScanCache = new Dictionary<string, VkScan>();
        private static readonly object CacheLock = new object();

        static GraphicsApiDetector()
        {
            var bytes = new List<byte[]>();
            var tags = new List<int>();

            bytes.Add(Encoding.ASCII.GetBytes("vulkan-1.dll")); tags.Add(0);
            bytes.Add(Encoding.Unicode.GetBytes("vulkan-1.dll")); tags.Add(0);
            for (int i = 0; i < HeavyFunctions.Length; i++)
            {
                bytes.Add(Encoding.ASCII.GetBytes(HeavyFunctions[i]));
                tags.Add(i + 1);
            }

            NeedleBytes = bytes.ToArray();
            NeedleTag = tags.ToArray();
            for (int i = 0; i < NeedleBytes.Length; i++)
            {
                var first = NeedleBytes[i][0];
                if (NeedlesByFirstByte[first] == null) NeedlesByFirstByte[first] = new List<int>();
                NeedlesByFirstByte[first].Add(i);
            }

            byte[][] apiBytes;
            int[] apiTags;
            BuildApiNeedles(out apiBytes, out apiTags);
            ApiNeedleBytes = apiBytes;
            ApiNeedleTag = apiTags;
            for (int i = 0; i < ApiNeedleBytes.Length; i++)
            {
                var first = ApiNeedleBytes[i][0]; // lower-case letter: the scan folds case before the lookup
                if (ApiNeedlesByFirst[first] == null) ApiNeedlesByFirst[first] = new List<int>();
                ApiNeedlesByFirst[first].Add(i);
            }
        }

        private sealed class ImportInfo
        {
            public bool Vulkan;
            public bool OpenGL;
            public bool D3D8, D3D9, D3D10, D3D11, D3D12;
            public bool DDraw;      // imports ddraw.dll at all
            public bool DDrawEx;    // imports DirectDrawCreateEx (Direct3D 7) or d3dim.dll
            public bool AnyD3D => D3D8 || D3D9 || D3D10 || D3D11 || D3D12;
        }

        private static ImportInfo ReadImports(string path)
        {
            var info = new ImportInfo();
            try
            {
                foreach (var imp in PeImportReader.Read(path))
                {
                    var n = (imp.Name ?? string.Empty).ToLowerInvariant();
                    switch (n)
                    {
                        case "vulkan-1.dll":
                        case "vulkan.dll": info.Vulkan = true; break;
                        case "opengl32.dll": info.OpenGL = true; break;
                        case "d3d12.dll":
                        case "d3d12core.dll": info.D3D12 = true; break;
                        case "d3d11.dll": info.D3D11 = true; break;
                        case "d3d10.dll":
                        case "d3d10_1.dll":
                        case "d3d10core.dll": info.D3D10 = true; break;
                        case "d3d9.dll":
                        case "d3d9ex.dll": info.D3D9 = true; break;
                        case "d3d8.dll": info.D3D8 = true; break;
                        case "ddraw.dll":
                            info.DDraw = true;
                            if (imp.FunctionsRead && imp.Functions != null && imp.Functions.Contains("DirectDrawCreateEx")) info.DDrawEx = true;
                            break;
                        case "d3dim.dll":
                        case "d3dim700.dll": info.DDraw = true; info.DDrawEx = true; break;
                    }
                }
            }
            catch { /* packed or protected exe: no import information, the other signals still apply */ }
            return info;
        }

        private static bool LooksLikeBrowserEngine(string dir)
        {
            // Chromium / CEF / Electron apps carry Vulkan strings (ANGLE, Dawn) without being Vulkan games.
            try
            {
                if (string.IsNullOrEmpty(dir)) return false;
                return File.Exists(Path.Combine(dir, "libcef.dll")) ||
                       File.Exists(Path.Combine(dir, "v8_context_snapshot.bin")) ||
                       File.Exists(Path.Combine(dir, "chrome_100_percent.pak"));
            }
            catch { return false; }
        }

        /// <summary>
        /// Vulkan for games that the import table calls "unknown" or "DirectX 12":
        ///  - the exe imports vulkan-1.dll and no Direct3D, or
        ///  - the exe has no Direct3D import and carries the entry points of a real Vulkan renderer (loaded at runtime).
        /// A game that really links Direct3D (or ships the D3D12 runtime) is left to the normal scoring.
        /// Strings such as "d3d12.dll" are deliberately not counted against Vulkan: SDL, Qt and cross-API engines contain them
        /// for backends they never use, which is what made Vulkan ports look like DirectX 12 games.
        /// </summary>
        public static ApiHint DetectVulkan(string exePath, bool hasD3D12Runtime)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;
            if (LooksLikeBrowserEngine(Path.GetDirectoryName(exePath))) return null;

            var imports = ReadImports(exePath);
            if (imports.AnyD3D || imports.DDrawEx) return null; // a Direct3D 7-12 exe: left to the import scoring (and the faster path: no big scan)
            if (imports.Vulkan)
                return new ApiHint { Api = DxvkApiVersion.Vulkan, Reason = "the exe imports vulkan-1.dll and no Direct3D" };

            // A D3D12 runtime (Agility SDK D3D12Core.dll) next to the exe used to end the check here, so Vulkan ports and recompilations
            // that ship one for a shader tool were reported as Direct3D 12. The exe's own imports and strings decide instead.
            var scan = ScanForVulkan(exePath, ExeScanBudget);
            if (scan.Strong)
                return new ApiHint
                {
                    Api = DxvkApiVersion.Vulkan,
                    Reason = hasD3D12Runtime
                        ? "the exe loads Vulkan at run time and has no Direct3D import (the D3D12 runtime next to it is not imported by the exe)"
                        : "the exe loads Vulkan at run time and has no Direct3D import"
                };

            // The exe has no Direct3D import. Vulkan / SPIR-V files in the game folder (what the ReShade extension goes by) are enough,
            // even with a D3D12 runtime next to the exe.
            if (HasVulkanFiles(Path.GetDirectoryName(exePath)))
                return new ApiHint { Api = DxvkApiVersion.Vulkan, Reason = "no Direct3D import in the exe, and Vulkan / SPIR-V files are in the game folder" };
            if (hasD3D12Runtime) return null;

            // The exe says nothing (no Direct3D import, no clear Vulkan strings) but ships Vulkan / SPIR-V libraries beside it.
            if (!imports.OpenGL)
            {
                var lib = FindVulkanLibrary(Path.GetDirectoryName(exePath));
                if (lib != null)
                    return new ApiHint { Api = DxvkApiVersion.Vulkan, Reason = "no Direct3D import, and " + lib + " (a Vulkan / SPIR-V library) is next to the exe" };
            }
            return null;
        }

        /// <summary>
        /// File name of a Vulkan-only library in the folder (the loader, a SPIR-V compiler, a software Vulkan driver), or null.
        /// Vendor upscaler DLLs such as amd_fidelityfx_vk.dll are not counted: OptiScaler copies those into every game.
        /// </summary>
        private static string FindVulkanLibrary(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
                foreach (var file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    var n = Path.GetFileName(file).ToLowerInvariant();
                    if (n == "vulkan-1.dll" || n == "vulkan.dll" || n.StartsWith("glslang", StringComparison.Ordinal) ||
                        n.StartsWith("spirv", StringComparison.Ordinal) || n.StartsWith("shaderc", StringComparison.Ordinal) ||
                        n.StartsWith("libshaderc", StringComparison.Ordinal) || n.StartsWith("vk_swiftshader", StringComparison.Ordinal) ||
                        n.StartsWith("vklayer_", StringComparison.Ordinal) || n.StartsWith("libmoltenvk", StringComparison.Ordinal))
                        return Path.GetFileName(file);
                }
            }
            catch { }
            return null;
        }

        // ---- 3. Engine DLLs and files next to the exe ---------------------------------------------

        private static readonly string[] SkippedDllPrefixes =
        {
            "msvcp", "vcruntime", "api-ms", "ucrtbase", "concrt", "vccorlib", "d3d", "dxgi", "opengl32", "dinput",
            "xinput", "steam", "galaxy", "eossdk", "discord", "oo2core", "bink", "fmod", "wwise", "physx", "nvngx",
            "nvapi", "amd_", "ffx_", "libcurl", "libssl", "libcrypto", "openssl", "zlib", "sdl", "reshade", "dxvk",
            "vkd3d", "optiscaler", "crashpad", "libcef", "cef", "ffmpeg", "avcodec", "avformat", "tbb", "mimalloc",
            "openal", "wrap_oal", "libogg", "libvorbis", "unitycrash", "vulkan",
            // wrappers that sit in the game folder and import whatever they translate to
            "ddraw", "dgvoodoo", "cnc-ddraw", "d7vk", "dsound", "winmm", "dbghelp", "binkw", "smackw", "mss32", "msvcr"
        };

        private static bool IsSkippedDll(string fileName)
        {
            var n = (fileName ?? string.Empty).ToLowerInvariant();
            return SkippedDllPrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal));
        }

        private static bool HasVulkanFileName(string name)
        {
            var n = (name ?? string.Empty).ToLowerInvariant();
            return n.Contains("vulkan") || n.Contains("spirv") || n.Contains("shaderc") || n.Contains("glslang") ||
                   n.Contains("moltenvk") || n.Contains("vk_swiftshader") || n.EndsWith(".spv", StringComparison.Ordinal);
        }

        /// <summary>
        /// For an exe that told nothing (a launcher, a thin exe, or an engine that keeps its renderer in a DLL):
        /// looks at the game's own DLLs next to it (imports AND strings, Direct3D 7/8 included) and at Vulkan files in the folder.
        /// Returns null when there is nothing to go on.
        /// </summary>
        public static ApiHint DetectFromSiblings(string gameDir)
        {
            try
            {
                if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir)) return null;
                if (LooksLikeBrowserEngine(gameDir)) return null;

                var vulkanImport = false;
                var vulkanStrings = false;
                string vulkanDll = null;
                bool d3d8 = false, d3d9 = false, d3d10 = false, d3d11 = false, d3d12 = false;
                bool ddrawEx = false, ddraw = false;
                string d3dDll = null, ddrawDll = null;
                // Strings are weaker than imports (a DLL can mention an API it never uses), so they only decide when no DLL imports one.
                bool str8 = false, str7 = false, str9 = false;
                string strDll = null;

                // Old engines keep a small renderer DLL (well under 512 KB) next to a thin exe, so the size floor is low.
                var dlls = new DirectoryInfo(gameDir).EnumerateFiles("*.dll", SearchOption.TopDirectoryOnly)
                    .Where(f => f.Length >= 32 * 1024 && !IsSkippedDll(f.Name))
                    .OrderByDescending(f => f.Length)
                    .Take(20)
                    .ToList();

                long budget = ExeScanBudget;
                foreach (var dll in dlls)
                {
                    var imports = ReadImports(dll.FullName);
                    if (imports.Vulkan) { vulkanImport = true; vulkanDll = vulkanDll ?? dll.Name; }
                    if (imports.AnyD3D)
                    {
                        d3d8 |= imports.D3D8; d3d9 |= imports.D3D9; d3d10 |= imports.D3D10; d3d11 |= imports.D3D11; d3d12 |= imports.D3D12;
                        d3dDll = d3dDll ?? dll.Name;
                    }
                    if (imports.DDrawEx) { ddrawEx = true; ddrawDll = ddrawDll ?? dll.Name; }
                    else if (imports.DDraw) { ddraw = true; ddrawDll = ddrawDll ?? dll.Name; }

                    if (budget > 0)
                    {
                        var scanBudget = Math.Min(DllScanBudget, budget);
                        budget -= Math.Min(scanBudget, dll.Length);

                        if (!vulkanStrings && ScanForVulkan(dll.FullName, scanBudget).Strong)
                        {
                            vulkanStrings = true;
                            vulkanDll = vulkanDll ?? dll.Name;
                        }

                        var f = ScanApiStrings(dll.FullName, scanBudget);
                        if (f[TagD3D8Dll] || f[TagDirect3DCreate8]) { str8 = true; strDll = strDll ?? dll.Name; }
                        if (f[TagDirectDrawCreateEx]) { str7 = true; strDll = strDll ?? dll.Name; }
                        if (f[TagDirect3DCreate9]) { str9 = true; strDll = strDll ?? dll.Name; }
                    }
                }

                var anyD3D = d3d8 || d3d9 || d3d10 || d3d11 || d3d12;

                if ((vulkanImport || vulkanStrings) && !anyD3D)
                    return new ApiHint { Api = DxvkApiVersion.Vulkan, Reason = "the game DLL " + vulkanDll + " uses Vulkan and no Direct3D" };

                if (!anyD3D && !ddrawEx && !ddraw && !vulkanImport && !vulkanStrings && !str8 && !str7 && !str9 && HasVulkanFiles(gameDir))
                    return new ApiHint { Api = DxvkApiVersion.Vulkan, Reason = "Vulkan / SPIR-V files in the game folder" };

                if (anyD3D && !vulkanImport && !vulkanStrings)
                {
                    var api = d3d12 ? DxvkApiVersion.D3D12
                            : d3d11 ? DxvkApiVersion.D3D11
                            : d3d10 ? DxvkApiVersion.D3D10
                            : d3d9 ? DxvkApiVersion.D3D9
                            : DxvkApiVersion.D3D8;
                    return new ApiHint { Api = api, Reason = "the game DLL " + d3dDll + " imports it" };
                }

                if (!anyD3D && !vulkanImport && !vulkanStrings)
                {
                    if (ddrawEx)
                        return new ApiHint { Api = DxvkApiVersion.D3D7, Reason = "the game DLL " + ddrawDll + " imports DirectDrawCreateEx" };
                    if (str8)
                        return new ApiHint { Api = DxvkApiVersion.D3D8, Reason = "the game DLL " + strDll + " refers to Direct3D 8 (d3d8.dll / Direct3DCreate8)" };
                    if (str7)
                        return new ApiHint { Api = DxvkApiVersion.D3D7, Reason = "the game DLL " + strDll + " refers to DirectDrawCreateEx" };
                    if (ddraw)
                        return new ApiHint { Api = DxvkApiVersion.D3D7, Reason = "the game DLL " + ddrawDll + " imports DirectDraw (moderate confidence)" };
                    if (str9)
                        return new ApiHint { Api = DxvkApiVersion.D3D9, Reason = "the game DLL " + strDll + " refers to Direct3DCreate9" };
                }
            }
            catch { }
            return null;
        }

        internal static bool HasVulkanFiles(string gameDir)
        {
            try
            {
                var seen = 0;
                var queue = new Queue<Tuple<string, int>>();
                queue.Enqueue(Tuple.Create(gameDir, 0));
                while (queue.Count > 0 && seen < 400)
                {
                    var item = queue.Dequeue();
                    foreach (var entry in Directory.EnumerateFileSystemEntries(item.Item1))
                    {
                        if (++seen > 400) break;
                        var name = Path.GetFileName(entry);
                        if (HasVulkanFileName(name)) return true;
                        if (item.Item2 < 2 && Directory.Exists(entry)) queue.Enqueue(Tuple.Create(entry, item.Item2 + 1));
                    }
                }
            }
            catch { }
            return false;
        }

        // ---- 4. Case-insensitive API strings (Direct3D 7 / 8 included) ---------------------------

        // Windows file names are case-insensitive, so old engines write "D3D8.DLL", "DDRAW.DLL" or "d3d8" in their own style.
        // The previous scan only matched exact lower-case names in the first 6 MB, which is how such games came out as "Unknown".
        internal const int TagD3D8Dll = 0, TagDirect3DCreate8 = 1, TagDDrawDll = 2, TagDirectDrawCreateEx = 3, TagD3DIm = 4,
            TagD3D9Dll = 5, TagDirect3DCreate9 = 6, TagD3D10Dll = 7, TagD3D11Dll = 8, TagD3D12Dll = 9, TagOpenGlDll = 10, TagVulkanDll = 11;

        private static readonly string[] ApiNeedleNames =
        {
            "d3d8.dll", "direct3dcreate8", "ddraw.dll", "directdrawcreateex", "d3dim",
            "d3d9.dll", "direct3dcreate9", "d3d10.dll", "d3d11.dll", "d3d12.dll", "opengl32.dll", "vulkan-1.dll"
        };

        private static readonly byte[][] ApiNeedleBytes;
        private static readonly int[] ApiNeedleTag;
        private static readonly List<int>[] ApiNeedlesByFirst = new List<int>[256];
        private static readonly Dictionary<string, bool[]> ApiScanCache = new Dictionary<string, bool[]>();

        private static void BuildApiNeedles(out byte[][] bytes, out int[] tags)
        {
            var b = new List<byte[]>();
            var t = new List<int>();
            for (int i = 0; i < ApiNeedleNames.Length; i++)
            {
                b.Add(Encoding.ASCII.GetBytes(ApiNeedleNames[i])); t.Add(i);
                b.Add(Encoding.Unicode.GetBytes(ApiNeedleNames[i])); t.Add(i);
            }
            bytes = b.ToArray();
            tags = t.ToArray();
        }

        /// <summary>
        /// One pass over the file for every API name at once, ASCII and UTF-16, any letter case. Files up to 24 MB are read
        /// completely (old exes keep strings in code sections too); bigger ones only in their data sections. Cached per file.
        /// Index the result with the Tag… constants.
        /// </summary>
        internal static bool[] ScanApiStrings(string path, long budget)
        {
            var none = new bool[ApiNeedleNames.Length];
            FileInfo fi;
            try
            {
                fi = new FileInfo(path);
                if (!fi.Exists) return none;
            }
            catch { return none; }

            var key = path.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + budget;
            lock (CacheLock)
            {
                bool[] cached;
                if (ApiScanCache.TryGetValue(key, out cached)) return cached;
            }

            var found = new bool[ApiNeedleNames.Length];
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    List<long[]> ranges;
                    if (fi.Length <= 24L * 1024 * 1024)
                        ranges = new List<long[]> { new[] { 0L, Math.Min(fi.Length, Math.Max(budget, 1L * 1024 * 1024)) } };
                    else
                        ranges = GetScanRanges(fs, fi.Length, budget);

                    foreach (var range in ranges)
                        if (ScanRangeIgnoreCase(fs, range[0], range[1], found)) break;
                }
            }
            catch { }

            lock (CacheLock)
            {
                if (ApiScanCache.Count > 128) ApiScanCache.Clear();
                ApiScanCache[key] = found;
            }
            return found;
        }

        private static bool ScanRangeIgnoreCase(FileStream fs, long start, long length, bool[] found)
        {
            const int chunk = 4 * 1024 * 1024;
            var buffer = new byte[chunk + MaxNeedleLength];
            var pos = start;
            var end = start + length;

            while (pos < end)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                var want = (int)Math.Min((long)buffer.Length, end - pos);
                var got = 0;
                while (got < want)
                {
                    var n = fs.Read(buffer, got, want - got);
                    if (n <= 0) break;
                    got += n;
                }
                if (got <= 0) break;

                for (int i = 0; i < got; i++)
                {
                    var c = buffer[i];
                    if (c >= (byte)'A' && c <= (byte)'Z') c = (byte)(c + 32);
                    var candidates = ApiNeedlesByFirst[c];
                    if (candidates == null) continue;
                    for (int k = 0; k < candidates.Count; k++)
                    {
                        var needle = ApiNeedleBytes[candidates[k]];
                        if (i + needle.Length > got) continue;
                        int j = 1;
                        for (; j < needle.Length; j++)
                        {
                            var d = buffer[i + j];
                            if (d >= (byte)'A' && d <= (byte)'Z') d = (byte)(d + 32);
                            if (d != needle[j]) break;
                        }
                        if (j == needle.Length) found[ApiNeedleTag[candidates[k]]] = true;
                    }
                }

                var all = true;
                for (int i = 0; i < found.Length; i++) if (!found[i]) { all = false; break; }
                if (all) return true;
                pos += chunk; // the spare bytes of the buffer overlap the next chunk, so no needle is cut in two
            }
            return false;
        }

        // ---- 5. Engines that carry two renderers (RT64 recompilations, SDL ports ...) ----------------------

        /// <summary>
        /// True when the exe has a real Vulkan renderer inside (several device/queue/swapchain entry points). Used to notice
        /// "Direct3D 12 or Vulkan" games where the import table alone says Direct3D 12 although the game runs on Vulkan.
        /// Skipped for huge exes (the scan would be slow) and for browser engines.
        /// </summary>
        public static bool HasVulkanRenderer(string exePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;
                if (new FileInfo(exePath).Length > 160L * 1024 * 1024) return false;
                if (LooksLikeBrowserEngine(Path.GetDirectoryName(exePath))) return false;
                return ScanForVulkan(exePath, ExeScanBudget).Strong;
            }
            catch { return false; }
        }

        private static readonly Regex ConfigApiRegex = new Regex(
            "[\"']?\\b(api_option|graphics[_ -]?api|gfx[_ -]?api|render(?:ing)?[_ -]?api|renderer|rendering[_ -]?driver|rhi|video[_ -]?api|graphics[_ -]?backend|backend)\\b[\"']?\\s*[:=]\\s*[\"']?\\s*(vulkan|vk|d3d12|dx12|directx\\s*12|d3d11|dx11|directx\\s*11|d3d9|dx9|opengl|gl)\\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string NormalizeName(string s)
        {
            var sb = new StringBuilder();
            foreach (var ch in s ?? string.Empty)
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            return sb.ToString();
        }

        private static bool FolderNameMatches(string folderName, List<string> keys)
        {
            var f = NormalizeName(folderName);
            if (f.Length < 4) return false;
            foreach (var k in keys)
            {
                if (k.Length < 4) continue;
                if (f.Contains(k) || (f.Length >= 6 && k.Contains(f))) return true;
            }
            return false;
        }

        /// <summary>
        /// Reads the graphics API the game itself is set to use from its settings file (graphics.json, config.ini ...), looked up in the
        /// game folder and in the user's AppData / Documents folders named after the exe or the game. Only called for exes that
        /// contain both a Direct3D 12 and a Vulkan renderer, where nothing else says which one runs. Null when no file names one
        /// ("Auto" does not count).
        /// </summary>
        public static ApiHint FromRuntimeConfig(string exePath, string gameName)
        {
            try
            {
                var gameDir = Path.GetDirectoryName(exePath);
                var keys = new List<string>();
                var exeKey = NormalizeName(Path.GetFileNameWithoutExtension(exePath));
                var nameKey = NormalizeName(gameName);
                if (exeKey.Length >= 4) keys.Add(exeKey);
                if (nameKey.Length >= 4) keys.Add(nameKey);

                var dirs = new List<string>();
                if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
                {
                    dirs.Add(gameDir);
                    foreach (var sub in new[] { "config", "Config", "settings", "Settings", "data", "Data" })
                    {
                        var p = Path.Combine(gameDir, sub);
                        if (Directory.Exists(p)) dirs.Add(p);
                    }
                }

                if (keys.Count > 0)
                {
                    var roots = new List<string>
                    {
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games")
                    };
                    foreach (var root in roots)
                    {
                        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                        try
                        {
                            foreach (var sub in Directory.EnumerateDirectories(root))
                            {
                                if (!FolderNameMatches(Path.GetFileName(sub), keys)) continue;
                                dirs.Add(sub);
                                try { dirs.AddRange(Directory.EnumerateDirectories(sub).Take(12)); } catch { }
                            }
                        }
                        catch { }
                    }
                }

                var files = new List<string>();
                foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    foreach (var pattern in new[] { "*.json", "*.ini", "*.cfg", "*.conf", "*.toml", "*.yaml", "*.yml" })
                    {
                        try
                        {
                            foreach (var f in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                                files.Add(f);
                        }
                        catch { }
                    }
                    if (files.Count > 200) break;
                }

                Func<string, int> priority = f =>
                {
                    var n = Path.GetFileName(f).ToLowerInvariant();
                    if (n.Contains("graphic") || n.Contains("video") || n.Contains("render")) return 0;
                    if (n.Contains("config") || n.Contains("settings") || n.Contains("options")) return 1;
                    return 2;
                };

                foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(priority).Take(60))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.Length == 0 || info.Length > 256 * 1024) continue;
                        var m = ConfigApiRegex.Match(File.ReadAllText(file));
                        if (!m.Success) continue;
                        var api = ApiFromWord(Regex.Replace(m.Groups[2].Value, "\\s+", string.Empty));
                        if (api == DxvkApiVersion.Unknown) continue;
                        return new ApiHint { Api = api, Reason = Path.GetFileName(file) + " sets " + m.Groups[1].Value + " = " + m.Groups[2].Value };
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        // ---- String scan over the data sections ---------------------------------------------------

        private static VkScan ScanForVulkan(string path, long budget)
        {
            FileInfo fi;
            try
            {
                fi = new FileInfo(path);
                if (!fi.Exists) return new VkScan();
            }
            catch { return new VkScan(); }

            var key = path.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + budget;
            lock (CacheLock)
            {
                VkScan cached;
                if (ScanCache.TryGetValue(key, out cached)) return cached;
            }

            var result = new VkScan();
            try
            {
                var found = new bool[TagCount];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    foreach (var range in GetScanRanges(fs, fi.Length, budget))
                        if (ScanRange(fs, range[0], range[1], found)) break;
                }

                result.LoaderString = found[0];
                for (int i = 1; i < found.Length; i++)
                    if (found[i]) result.HeavyHits++;
            }
            catch { }

            lock (CacheLock)
            {
                if (ScanCache.Count > 64) ScanCache.Clear();
                ScanCache[key] = result;
            }
            return result;
        }

        /// <summary>Raw-data ranges of the sections that can hold strings: everything except code and resources.</summary>
        private static List<long[]> GetScanRanges(FileStream fs, long fileLength, long budget)
        {
            var ranges = new List<long[]>();
            try
            {
                using (var br = new BinaryReader(fs, Encoding.UTF8, true))
                {
                    fs.Seek(0x3C, SeekOrigin.Begin);
                    var pe = br.ReadInt32();
                    if (pe < 0 || pe > fileLength - 24) throw new InvalidDataException();
                    fs.Seek(pe, SeekOrigin.Begin);
                    if (br.ReadUInt32() != 0x00004550) throw new InvalidDataException();

                    br.ReadUInt16(); // machine
                    var sectionCount = br.ReadUInt16();
                    br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt32();
                    var optionalSize = br.ReadUInt16();
                    br.ReadUInt16();

                    var table = pe + 24L + optionalSize;
                    long total = 0;
                    for (int s = 0; s < sectionCount && s < 96; s++)
                    {
                        fs.Seek(table + 40L * s, SeekOrigin.Begin);
                        var nameBytes = br.ReadBytes(8);
                        br.ReadUInt32(); // virtual size
                        br.ReadUInt32(); // virtual address
                        var rawSize = br.ReadUInt32();
                        var rawPtr = br.ReadUInt32();
                        br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt16(); br.ReadUInt16();
                        var characteristics = br.ReadUInt32();

                        var name = Encoding.ASCII.GetString(nameBytes).TrimEnd('\0');
                        if (rawSize == 0 || rawPtr == 0 || rawPtr >= fileLength) continue;
                        if ((characteristics & 0x20000020u) != 0) continue; // executable / code
                        if (name.Equals(".rsrc", StringComparison.OrdinalIgnoreCase)) continue;

                        var length = Math.Min((long)rawSize, fileLength - rawPtr);
                        if (total + length > budget) length = budget - total;
                        if (length <= 0) break;
                        ranges.Add(new[] { (long)rawPtr, length });
                        total += length;
                    }
                }
            }
            catch
            {
                ranges.Clear();
            }

            if (ranges.Count == 0) // not a readable PE: look at the start of the file
                ranges.Add(new[] { 0L, Math.Min(fileLength, Math.Min(budget, 16L * 1024 * 1024)) });
            return ranges;
        }

        private static bool ScanDone(bool[] found)
        {
            var heavy = 0;
            for (int i = 1; i < found.Length; i++) if (found[i]) heavy++;
            return heavy >= 3 && found[0];
        }

        /// <summary>Scans one range for the needles. True when everything that can be learned has been found.</summary>
        private static bool ScanRange(FileStream fs, long start, long length, bool[] found)
        {
            const int chunk = 4 * 1024 * 1024;
            var buffer = new byte[chunk + MaxNeedleLength];
            var pos = start;
            var end = start + length;

            while (pos < end)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                var want = (int)Math.Min((long)buffer.Length, end - pos);
                var got = 0;
                while (got < want)
                {
                    var n = fs.Read(buffer, got, want - got);
                    if (n <= 0) break;
                    got += n;
                }
                if (got <= 0) break;

                for (int i = 0; i < got; i++)
                {
                    var candidates = NeedlesByFirstByte[buffer[i]];
                    if (candidates == null) continue;
                    for (int k = 0; k < candidates.Count; k++)
                    {
                        var needle = NeedleBytes[candidates[k]];
                        if (i + needle.Length > got) continue;
                        int j = 1;
                        for (; j < needle.Length; j++)
                            if (buffer[i + j] != needle[j]) break;
                        if (j == needle.Length) found[NeedleTag[candidates[k]]] = true;
                    }
                }

                if (ScanDone(found)) return true;
                pos += chunk; // the 64 spare bytes of the buffer overlap the next chunk, so no needle is cut in two
            }
            return false;
        }
    }
}
