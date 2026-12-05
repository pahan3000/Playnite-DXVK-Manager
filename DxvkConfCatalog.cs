using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DxvkManager.Dxvk
{
    /// <summary>One documented dxvk.conf option, taken from the comments of a reference file.</summary>
    public sealed class DxvkConfOption
    {
        public string Key { get; set; }

        /// <summary>The value written on the option's commented-out example line.</summary>
        public string DefaultValue { get; set; }

        /// <summary>The comment block above the option, without the leading "# ".</summary>
        public string Description { get; set; }

        /// <summary>Fixed set of accepted values (e.g. Auto/True/False), or empty for free input.</summary>
        public IList<string> Choices { get; set; } = new List<string>();

        /// <summary>
        /// Position in the build's "most useful" list (0 = first), or <see cref="int.MaxValue"/> when the
        /// option is not one of them. Recommended options are listed above all the others.
        /// </summary>
        public int Rank { get; set; } = int.MaxValue;

        public bool IsRecommended => Rank != int.MaxValue;

        public DxvkConfOption Clone()
        {
            return new DxvkConfOption
            {
                Key = Key,
                DefaultValue = DefaultValue,
                Description = Description,
                Choices = Choices == null ? new List<string>() : Choices.ToList(),
                Rank = Rank
            };
        }
    }

    /// <summary>
    /// Reads the documented options out of a reference dxvk.conf (every option is a commented-out
    /// "# key = value" line preceded by its description) so the visual editor can offer them in a
    /// list, show what they do and give enumerated values a drop-down.
    /// </summary>
    public static class DxvkConfCatalog
    {
        private static readonly Regex KeyLine = new Regex(
            @"^#\s*((?:dxvk|dxgi|d3d8|d3d9|d3d10|d3d11)\.[A-Za-z0-9_]+)\s*=\s*(.*?)\s*$",
            RegexOptions.Compiled);

        private static readonly Regex SimpleToken = new Regex(@"^[A-Za-z0-9_\-\.]+$", RegexOptions.Compiled);

        /// <summary>
        /// Options that only exist in the low-latency fork. Used only when a build's own reference file
        /// is missing and the low-latency reference has to stand in for it.
        /// </summary>
        private static readonly HashSet<string> LowLatencyForkOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dxvk.framePace",
            "dxvk.lowLatencyOffset",
            "dxvk.lowLatencyAllowCpuFramesOverlap",
            "dxvk.enablePresentTiming"
        };

        // Each build is documented by its own upstream dxvk.conf, so a build only lists options it understands:
        //   Standard, gplasync  -> dxvk.reference.conf          (doitsujin/dxvk release config)
        //   Low latency         -> dxvk-low-latency.reference.conf (netborg-afps/dxvk-low-latency release config)
        //   gplall              -> dxvk-gplall.reference.conf   (Digger1955/dxvk-gplall release config)
        private static readonly Dictionary<string, List<DxvkConfOption>> referenceCache =
            new Dictionary<string, List<DxvkConfOption>>(StringComparer.OrdinalIgnoreCase);
        private static readonly object cacheLock = new object();

        /// <summary>Frame pacing, latency and shader-compilation options shared by most builds.</summary>
        private static readonly string[] CommonTop =
        {
            "dxvk.maxFrameRate",
            "dxgi.syncInterval",
            "d3d9.presentInterval",
            "dxvk.tearFree",
            "dxgi.maxFrameLatency",
            "d3d9.maxFrameLatency",
            "dxvk.numCompilerThreads",
            "dxvk.enableGraphicsPipelineLibrary",
            "d3d11.samplerAnisotropy",
            "d3d9.samplerAnisotropy",
            "dxvk.hud",
            "dxvk.deviceFilter",
            "d3d9.maxAvailableMemory",
            "d3d11.relaxedBarriers",
            "dxgi.hideNvidiaGpu",
        };

        private static string[] RecommendedKeys(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync:
                    return new[] { "dxvk.enableAsync", "dxvk.gplAsyncCache" }.Concat(CommonTop).ToArray();

                case DxvkVariant.LowLatency:
                    return new[]
                    {
                        "dxvk.framePace",
                        "dxvk.lowLatencyOffset",
                        "dxvk.lowLatencyAllowCpuFramesOverlap",
                        "dxvk.latencySleep",
                        "dxvk.latencyTolerance",
                    }.Concat(CommonTop).ToArray();

                case DxvkVariant.GplAll:
                    return new[]
                    {
                        "dxvk.enableAsync",
                        "dxvk.gplAsyncCache",
                        "dxvk.framePace",
                        "dxvk.lowLatencyOffset",
                        "dxvk.lowLatencyAllowCpuFramesOverlap",
                        "dxvk.minSwapchainLatency",
                        "dxvk.latencySleep",
                    }.Concat(CommonTop).ToArray();

                default:
                    return new[] { "dxvk.latencySleep", "dxvk.latencyTolerance" }.Concat(CommonTop).ToArray();
            }
        }

        private static string ReferenceFileFor(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.LowLatency: return DxvkConf.LowLatencyReferenceFileName;
                case DxvkVariant.GplAll: return DxvkConf.GplAllReferenceFileName;
                default: return DxvkConf.StandardReferenceFileName;
            }
        }

        private static List<DxvkConfOption> LoadReference(string fileName)
        {
            lock (cacheLock)
            {
                List<DxvkConfOption> cached;
                if (referenceCache.TryGetValue(fileName, out cached)) return cached;

                var path = DxvkConf.FindBundled(fileName);
                string text = null;
                if (path != null)
                {
                    try { text = File.ReadAllText(path); } catch { }
                }
                cached = Parse(text);
                referenceCache[fileName] = cached;
                return cached;
            }
        }

        /// <summary>
        /// Options that exist in <paramref name="variant"/>, the most useful ones first (see
        /// <see cref="DxvkConfOption.Rank"/>) and the rest sorted by key.
        /// </summary>
        public static IList<DxvkConfOption> For(DxvkVariant variant)
        {
            var list = LoadReference(ReferenceFileFor(variant)).Select(o => o.Clone()).ToList();

            if (list.Count == 0)
            {
                // The build's own reference file is missing: fall back to the low-latency one and drop
                // what only that fork has (unless the build is a low-latency one).
                list = LoadReference(DxvkConf.LowLatencyReferenceFileName).Select(o => o.Clone()).ToList();
                if (variant != DxvkVariant.LowLatency && variant != DxvkVariant.GplAll)
                    list = list.Where(o => !LowLatencyForkOnly.Contains(o.Key)).ToList();
            }

            if (variant == DxvkVariant.GplAsync)
                ApplyGplAsyncAdditions(list);
            else if (variant == DxvkVariant.GplAll)
                ApplyGplAllDifferences(list);

            var order = RecommendedKeys(variant);
            foreach (var option in list)
            {
                var index = Array.FindIndex(order, k => string.Equals(k, option.Key, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) option.Rank = index;
            }

            return list
                .OrderBy(o => o.Rank)
                .ThenBy(o => o.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>gplasync is the standard build plus two async options that the standard config does not document.</summary>
        private static void ApplyGplAsyncAdditions(List<DxvkConfOption> list)
        {
            void AddIfMissing(string key, string description)
            {
                if (list.Any(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase))) return;
                list.Add(new DxvkConfOption
                {
                    Key = key,
                    DefaultValue = "True",
                    Description = description,
                    Choices = new List<string> { "True", "False" }
                });
            }

            AddIfMissing("dxvk.enableAsync",
                "Compile shaders asynchronously (dxvk-gplasync). Reduces shader-compilation stutter; " +
                "frames may briefly render with missing effects while a pipeline is still being built.");
            AddIfMissing("dxvk.gplAsyncCache",
                "Fixes for the state cache that let async compilation and the graphics pipeline library work together or separately.");
        }

        /// <summary>
        /// DXVK-GPLALL = gplasync + low latency + extras. The bundled reference file is the low-latency
        /// fork's, so GPLALL gets its own default pacing mode and the options only it documents.
        /// </summary>
        private static void ApplyGplAllDifferences(List<DxvkConfOption> list)
        {
            var pace = list.FirstOrDefault(o => o.Key == "dxvk.framePace");
            if (pace != null) pace.DefaultValue = "\"max-frame-latency\"";

            void AddIfMissing(string key, string value, string description, params string[] choices)
            {
                if (list.Any(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase))) return;
                list.Add(new DxvkConfOption
                {
                    Key = key,
                    DefaultValue = value,
                    Description = description,
                    Choices = choices.ToList()
                });
            }

            AddIfMissing("dxvk.enableAsync", "True",
                "Compile shaders asynchronously instead of blocking the render thread. Greatly reduces shader-compilation stutter; " +
                "frames may briefly render with missing effects while a pipeline is still being built.", "True", "False");
            AddIfMissing("dxvk.gplAsyncCache", "True",
                "Fixes for the state cache that let async compilation and the graphics pipeline library work together or separately.",
                "True", "False");
            AddIfMissing("dxvk.minSwapchainLatency", "False",
                "Allocate only the minimum number of swapchain images (double buffering) instead of one extra (triple buffering). " +
                "Cuts up to about one frame of input-to-display latency, but frame pacing can get less stable with V-Sync on while GPU bound.",
                "True", "False");
            AddIfMissing("dxvk.enableDescriptorUpdateTemplates", "True",
                "Use descriptor update templates. Helps CPU-bound performance on native x86-64, but is unsafe on some layered " +
                "environments (MoltenVK, VirGL/Venus, x86-to-ARM emulators).", "True", "False");
        }

        /// <summary>
        /// Recognises a commented-out option line such as "# dxvk.framePace = low-latency" and
        /// returns its key and value (a quoted empty string becomes empty).
        /// </summary>
        public static bool TryParseCommentedOption(string rawLine, out string key, out string value)
        {
            key = null;
            value = null;
            if (string.IsNullOrEmpty(rawLine)) return false;
            var match = KeyLine.Match(rawLine.Trim());
            if (!match.Success) return false;
            key = match.Groups[1].Value;
            value = match.Groups[2].Value.Trim();
            if (value == "\"\"") value = string.Empty;
            return true;
        }

        public static List<DxvkConfOption> Parse(string text)
        {
            var options = new List<DxvkConfOption>();
            if (string.IsNullOrEmpty(text)) return options;

            var description = new List<string>();
            var sawKey = false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawLine in text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (!line.StartsWith("#", StringComparison.Ordinal)) continue;

                var match = KeyLine.Match(line);
                if (match.Success)
                {
                    sawKey = true;
                    var key = match.Groups[1].Value;
                    if (!seen.Add(key)) continue;

                    var desc = BuildDescription(description);
                    var value = match.Groups[2].Value.Trim();
                    if (value == "\"\"") value = string.Empty;
                    var choices = ExtractChoices(description);
                    // Some reference files use prose as the example value (e.g. "Your FPS Limit Value");
                    // that is not something to write into a config, so fall back to a real default.
                    if (value.Length > 0 && value[0] != '"' && value.IndexOf(' ') >= 0)
                        value = key.EndsWith("maxFrameRate", StringComparison.OrdinalIgnoreCase) ? "-1" : string.Empty;
                    // A quoted default that is one of the fixed choices is shown as that choice.
                    if (value.Length > 2 && value[0] == '"' && value[value.Length - 1] == '"')
                    {
                        var inner = value.Substring(1, value.Length - 2);
                        var match2 = choices.FirstOrDefault(c => string.Equals(c, inner, StringComparison.OrdinalIgnoreCase));
                        if (match2 != null) value = match2;
                    }
                    options.Add(new DxvkConfOption
                    {
                        Key = key,
                        DefaultValue = value,
                        Description = desc,
                        Choices = choices
                    });
                    continue;
                }

                // A comment line after a key line starts the next option's description.
                if (sawKey)
                {
                    description.Clear();
                    sawKey = false;
                }

                var comment = line.TrimStart('#');
                if (comment.StartsWith(" ", StringComparison.Ordinal)) comment = comment.Substring(1);
                description.Add(comment.TrimEnd());
            }

            return options;
        }

        private static string BuildDescription(List<string> lines)
        {
            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// Finds a closed list of values in the description: either an inline
        /// "Supported values: A, B, C" or bullet lines such as "- Auto: ..." / "- True, False: ...".
        /// Anything that is not a short list of plain words (ranges, "any number") is free input.
        /// </summary>
        private static IList<string> ExtractChoices(List<string> lines)
        {
            var choices = new List<string>();
            var idx = lines.FindIndex(l => l.TrimStart().StartsWith("Supported values", StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return choices;

            var first = lines[idx];
            var colon = first.IndexOf(':');
            var inline = colon >= 0 ? first.Substring(colon + 1).Trim() : string.Empty;
            var tokens = new List<string>();

            if (inline.Length > 0)
            {
                if (inline.IndexOf('"') >= 0)
                {
                    // Quoted values, possibly followed by prose: "a", "b" and "c", where `x` is ...
                    // Only the quoted words count; template values such as "low-latency-vrr-x" need a
                    // number typed in, so they are not offered as a fixed choice.
                    foreach (Match quoted in Regex.Matches(inline, "\"([^\"]+)\""))
                    {
                        var word = quoted.Groups[1].Value.Trim();
                        if (!word.EndsWith("-x", StringComparison.OrdinalIgnoreCase))
                            tokens.Add(word);
                    }
                }
                else
                {
                    foreach (var part in inline.Split(','))
                        tokens.Add(part.Trim().Trim('"'));
                }
            }
            else
            {
                for (var i = idx + 1; i < lines.Count; i++)
                {
                    var l = lines[i].Trim();
                    // Wrapped continuation lines of a bullet are skipped, not the end of the list.
                    if (!l.StartsWith("-", StringComparison.Ordinal)) continue;
                    l = l.TrimStart('-', ' ');
                    var c = l.IndexOf(':');
                    var head = c >= 0 ? l.Substring(0, c) : l;
                    foreach (var part in head.Split(new[] { ',', '/' }))
                        tokens.Add(part.Trim().Trim('"'));
                }
            }

            tokens = tokens.Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (tokens.Count < 2 || tokens.Count > 12) return choices;
            if (!tokens.All(t => SimpleToken.IsMatch(t))) return choices;
            return tokens;
        }
    }
}
