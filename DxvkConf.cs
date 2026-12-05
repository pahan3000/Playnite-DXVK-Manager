using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace DxvkManager.Dxvk
{
    /// <summary>Variant-specific shared and per-game dxvk.conf helpers.</summary>
    public static class DxvkConf
    {
        public const string FileName = "dxvk.conf";
        private const string GtaIvProfileStart = "# BEGIN DXVK Manager profile: GTA IV";
        private const string GtaIvProfileEnd = "# END DXVK Manager profile: GTA IV";
        private const string EflcProfileStart = "# BEGIN DXVK Manager profile: Episodes from Liberty City";
        private const string EflcProfileEnd = "# END DXVK Manager profile: Episodes from Liberty City";
        private static readonly string[] GtaIvProfileSettings =
        {
            "d3d9.maxFrameLatency = 1",
            "d3d9.presentInterval = 1",
            "d3d9.numBackBuffers = 3"
        };

        public static string GamePath(string gameDirectory)
        {
            if (string.IsNullOrWhiteSpace(gameDirectory)) return null;
            return Path.Combine(gameDirectory, FileName);
        }

        /// <summary>
        /// Creates a config beside the selected DXVK build. Standard DXVK starts with an
        /// empty file; gplasync and low latency start with their small bundled defaults.
        /// Existing files are always left alone.
        /// </summary>
        public static string EnsureVariantConfig(string variantFolder, DxvkVariant variant)
        {
            if (string.IsNullOrWhiteSpace(variantFolder)) return null;
            Directory.CreateDirectory(variantFolder);
            var path = Path.Combine(variantFolder, FileName);
            if (File.Exists(path)) return path;

            File.WriteAllText(path, GetDefaultContents(variant), new UTF8Encoding(false));
            return path;
        }

        /// <summary>
        /// Puts the variant's default config back. The previous file is kept once more as
        /// dxvk.conf.reset.bak (overwritten on every reset).
        /// </summary>
        public static string ResetVariantConfig(string variantFolder, DxvkVariant variant)
        {
            if (string.IsNullOrWhiteSpace(variantFolder)) return null;
            Directory.CreateDirectory(variantFolder);
            var path = Path.Combine(variantFolder, FileName);
            if (File.Exists(path))
                File.Copy(path, path + ".reset.bak", overwrite: true);
            File.WriteAllText(path, GetDefaultContents(variant), new UTF8Encoding(false));
            return path;
        }

        /// <summary>
        /// A standard config is changed when it has non-whitespace content. gplasync and
        /// low latency configs are changed when they differ from their bundled defaults.
        /// </summary>
        public static bool HasVariantConfigChanges(string variantFolder, DxvkVariant variant)
        {
            var path = EnsureVariantConfig(variantFolder, variant);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            var current = File.ReadAllText(path);
            var defaults = GetDefaultContents(variant);
            if (string.IsNullOrWhiteSpace(defaults))
                return !string.IsNullOrWhiteSpace(current);
            return !string.Equals(NormalizeConfig(current),
                NormalizeConfig(defaults), StringComparison.Ordinal);
        }

        /// <summary>
        /// Puts the selected build's dxvk.conf into the game folder next to the DXVK DLLs. A config the game
        /// already has (and that is not empty) is never overwritten, so edits survive re-injecting or
        /// switching builds. A known GTA IV/EFLC profile is applied on top.
        /// </summary>
        public static string PrepareGameConfig(string gameName, string gameDirectory,
            string variantFolder, DxvkVariant variant)
        {
            try
            {
                var gamePath = GamePath(gameDirectory);
                if (string.IsNullOrWhiteSpace(gamePath)) return null;
                Directory.CreateDirectory(gameDirectory);

                if (!File.Exists(gamePath) || new FileInfo(gamePath).Length == 0)
                {
                    var sourcePath = EnsureVariantConfig(variantFolder, variant);
                    if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath) && new FileInfo(sourcePath).Length > 0)
                        File.Copy(sourcePath, gamePath, overwrite: true);
                    else
                        File.WriteAllText(gamePath, string.Empty, new UTF8Encoding(false));
                }

                if (IsGtaIvTitle(gameName) || IsEflcTitle(gameName))
                    return ApplyKnownGameProfile(gameName, gameDirectory);

                return null;
            }
            catch (Exception ex)
            {
                return "DXVK config was not copied: " + ex.Message;
            }
        }

        /// <summary>Creates a blank per-game file if one does not already exist.</summary>
        public static string EnsureGame(string gameDirectory)
        {
            if (string.IsNullOrWhiteSpace(gameDirectory)) return null;
            Directory.CreateDirectory(gameDirectory);
            var dest = GamePath(gameDirectory);
            if (!File.Exists(dest))
                File.WriteAllText(dest, string.Empty, new UTF8Encoding(false));
            return dest;
        }

        /// <summary>
        /// Applies the built-in DXVK profile for GTA IV or Episodes from Liberty City.
        /// Unrelated settings (including the dxvk-gplasync options) are preserved; the
        /// original file is backed up once before the profile is applied.
        /// Returns null when the game has no built-in profile, or a user-facing status.
        /// </summary>
        public static string ApplyKnownGameProfile(string gameName, string gameDirectory)
        {
            var isGtaIv = IsGtaIvTitle(gameName);
            var isEflc = IsEflcTitle(gameName);
            if (!isGtaIv && !isEflc) return null;

            try
            {
                var path = EnsureGame(gameDirectory);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return "GTA IV / Episodes from Liberty City profile was not applied: the game configuration file could not be created.";

                var backupPath = path + ".dxvk-manager.bak";
                if (!File.Exists(backupPath))
                    File.Copy(path, backupPath, overwrite: false);

                var text = File.ReadAllText(path);
                var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n').ToList();
                if (lines.Count > 0 && lines[lines.Count - 1].Length == 0)
                    lines.RemoveAt(lines.Count - 1);

                var preserved = new List<string>();
                var inManagedBlock = false;
                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    if (IsManagedProfileStart(trimmed))
                    {
                        inManagedBlock = true;
                        continue;
                    }
                    if (inManagedBlock)
                    {
                        if (IsManagedProfileEnd(trimmed))
                            inManagedBlock = false;
                        continue;
                    }

                    // Keep one authoritative set of these keys in the managed block below.
                    // The backup preserves any values the user had before the first apply.
                    // In particular, leave dxvk.enableAsync and
                    // dxvk.enableGraphicsPipelineLibrary untouched for dxvk-gplasync users.
                    if (Regex.IsMatch(line,
                        @"^\s*d3d9\.(?:maxFrameLatency|presentInterval|numBackBuffers)\s*=",
                        RegexOptions.IgnoreCase))
                        continue;

                    preserved.Add(line);
                }

                while (preserved.Count > 0 && string.IsNullOrWhiteSpace(preserved[preserved.Count - 1]))
                    preserved.RemoveAt(preserved.Count - 1);
                if (preserved.Count > 0)
                    preserved.Add(string.Empty);

                preserved.Add(isEflc ? EflcProfileStart : GtaIvProfileStart);
                preserved.AddRange(GtaIvProfileSettings);
                preserved.Add(isEflc ? EflcProfileEnd : GtaIvProfileEnd);

                File.WriteAllText(path, string.Join(Environment.NewLine, preserved) + Environment.NewLine,
                    new UTF8Encoding(false));
                var profileName = isEflc ? "Episodes from Liberty City" : "GTA IV";
                return profileName + " DXVK profile applied. Original config backup: " + backupPath;
            }
            catch (Exception ex)
            {
                return "GTA IV / Episodes from Liberty City DXVK profile could not be applied: " + ex.Message;
            }
        }

        private static bool IsManagedProfileStart(string line)
        {
            return string.Equals(line, GtaIvProfileStart, StringComparison.Ordinal) ||
                   string.Equals(line, EflcProfileStart, StringComparison.Ordinal);
        }

        private static bool IsManagedProfileEnd(string line)
        {
            return string.Equals(line, GtaIvProfileEnd, StringComparison.Ordinal) ||
                   string.Equals(line, EflcProfileEnd, StringComparison.Ordinal);
        }

        public static bool IsGtaIvTitle(string gameName)
        {
            var normalized = new string((gameName ?? string.Empty)
                .Where(char.IsLetterOrDigit)
                .ToArray())
                .ToLowerInvariant();

            return normalized.StartsWith("grandtheftautoiv", StringComparison.Ordinal) ||
                   normalized.StartsWith("gtaiv", StringComparison.Ordinal) ||
                   normalized.StartsWith("gta4", StringComparison.Ordinal);
        }

        public static bool IsEflcTitle(string gameName)
        {
            var normalized = new string((gameName ?? string.Empty)
                .Where(char.IsLetterOrDigit)
                .ToArray())
                .ToLowerInvariant();

            return normalized.StartsWith("grandtheftautoepisodesfromlibertycity", StringComparison.Ordinal) ||
                   normalized.StartsWith("episodesfromlibertycity", StringComparison.Ordinal) ||
                   normalized.StartsWith("gtaepisodesfromlibertycity", StringComparison.Ordinal) ||
                   normalized.StartsWith("gtaeflc", StringComparison.Ordinal);
        }

        public static void OpenInEditor(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                EnsureParentAndFile(path);
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = path,
                        UseShellExecute = true
                    });
                }
                catch
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "notepad.exe",
                        Arguments = "\"" + path + "\"",
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
                // Ignore — UI can show status separately.
            }
        }

        public static void OpenContainingFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir)) return;
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + dir + "\"",
                    UseShellExecute = true
                });
            }
            catch { }
        }

        private static void EnsureParentAndFile(string path)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            if (!File.Exists(path))
                File.WriteAllText(path, string.Empty, new UTF8Encoding(false));
        }

        /// <summary>Full upstream dxvk.conf of the low-latency fork, used for option descriptions.</summary>
        public const string LowLatencyReferenceFileName = "dxvk-low-latency.reference.conf";

        /// <summary>Upstream dxvk.conf of the standard build (also what gplasync is based on).</summary>
        public const string StandardReferenceFileName = "dxvk.reference.conf";

        /// <summary>Upstream dxvk.conf of the DXVK-GPLALL fork.</summary>
        public const string GplAllReferenceFileName = "dxvk-gplall.reference.conf";

        /// <summary>Path of a file shipped in the extension's Resources folder, or null.</summary>
        public static string FindBundled(string fileName)
        {
            try
            {
                var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                var candidates = new[]
                {
                    Path.Combine(dir, "Resources", fileName),
                    Path.Combine(dir, fileName),
                };
                return candidates.FirstOrDefault(File.Exists);
            }
            catch
            {
                return null;
            }
        }

        private static string ReadBundled(string fileName, string fallback)
        {
            var bundled = FindBundled(fileName);
            if (bundled != null)
            {
                try { return File.ReadAllText(bundled); }
                catch { }
            }
            return fallback;
        }

        /// <summary>What a fresh shared config of the variant contains.</summary>
        public static string GetDefaultContents(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync:
                    return ReadBundled(FileName,
                        "dxvk.enableAsync = True" + Environment.NewLine +
                        "dxvk.enableGraphicsPipelineLibrary = False" + Environment.NewLine);
                case DxvkVariant.LowLatency:
                    return ReadBundled("dxvk-low-latency.conf",
                        "dxvk.framePace = low-latency" + Environment.NewLine +
                        "dxvk.lowLatencyOffset = 0" + Environment.NewLine +
                        "dxvk.lowLatencyAllowCpuFramesOverlap = True" + Environment.NewLine);
                default:
                    return string.Empty;
            }
        }

        private static string NormalizeConfig(string text)
        {
            return (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        }
    }
}
