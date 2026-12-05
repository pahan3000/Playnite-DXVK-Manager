using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Playnite.SDK.Models;

namespace DxvkManager
{
    /// <summary>
    /// Spots games protected by Easy Anti-Cheat so automatic injection can leave them alone
    /// (DXVK's proxy DLLs in an EAC-protected game can get the player kicked or banned).
    /// Detection is file based: EAC games ship an "EasyAntiCheat*" folder / launcher / driver or are
    /// started through start_protected_game.exe. Tags, features and the play action are checked too.
    /// </summary>
    internal static class AntiCheatDetector
    {
        private const string EacPrefix = "easyanticheat";
        private const string ProtectedLauncher = "start_protected_game.exe";

        // EAC usually sits in the install root or next to the exe (Binaries\Win64\...). Keep the walk cheap.
        private const int MaxDepth = 4;
        private const int MaxEntries = 40000;

        /// <summary>True when the game looks like it uses Easy Anti-Cheat; <paramref name="evidence"/> says why.</summary>
        public static bool TryDetectEasyAntiCheat(Game game, string exeDirectory, out string evidence)
        {
            evidence = null;
            if (game == null) return false;

            try
            {
                foreach (var name in NamesOf(game.Tags).Concat(NamesOf(game.Features)).Concat(NamesOf(game.Categories)))
                {
                    if (LooksLikeEacLabel(name))
                    {
                        evidence = "tagged \"" + name + "\"";
                        return true;
                    }
                }

                if (game.GameActions != null)
                {
                    foreach (var action in game.GameActions)
                    {
                        var text = ((action?.Path ?? string.Empty) + " " + (action?.Arguments ?? string.Empty)).ToLowerInvariant();
                        if (text.Contains(EacPrefix) || text.Contains("start_protected_game"))
                        {
                            evidence = "play action uses Easy Anti-Cheat (" + (action.Path ?? action.Name) + ")";
                            return true;
                        }
                    }
                }
            }
            catch { /* metadata is only a hint; fall through to the file check */ }

            var roots = new List<string>();
            if (!string.IsNullOrWhiteSpace(game.InstallDirectory)) roots.Add(game.InstallDirectory);
            if (!string.IsNullOrWhiteSpace(exeDirectory)) roots.Add(exeDirectory);

            foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string found;
                if (TryFindEacFile(root, out found))
                {
                    evidence = "found " + found;
                    return true;
                }
            }
            return false;
        }

        private static IEnumerable<string> NamesOf<T>(IEnumerable<T> items) where T : DatabaseObject
        {
            if (items == null) yield break;
            foreach (var item in items)
            {
                var name = item?.Name;
                if (!string.IsNullOrWhiteSpace(name)) yield return name;
            }
        }

        private static bool LooksLikeEacLabel(string name)
        {
            var compact = new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            return compact.Contains(EacPrefix);
        }

        private static bool IsEacName(string fileOrFolderName)
        {
            return fileOrFolderName.StartsWith(EacPrefix, StringComparison.OrdinalIgnoreCase) ||
                   fileOrFolderName.Equals(ProtectedLauncher, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryFindEacFile(string root, out string found)
        {
            found = null;
            try
            {
                if (!Directory.Exists(root)) return false;

                var pending = new Queue<KeyValuePair<string, int>>();
                pending.Enqueue(new KeyValuePair<string, int>(root, 0));
                int seen = 0;

                while (pending.Count > 0)
                {
                    var current = pending.Dequeue();
                    IEnumerable<string> entries;
                    try { entries = Directory.EnumerateFileSystemEntries(current.Key); }
                    catch { continue; } // unreadable folder

                    foreach (var entry in entries)
                    {
                        if (++seen > MaxEntries) return false;

                        var name = Path.GetFileName(entry);
                        if (IsEacName(name))
                        {
                            found = entry;
                            return true;
                        }

                        if (current.Value >= MaxDepth) continue;
                        try
                        {
                            var attributes = File.GetAttributes(entry);
                            if ((attributes & FileAttributes.Directory) == 0) continue;
                            if ((attributes & FileAttributes.ReparsePoint) != 0) continue; // never follow junctions/symlinks
                            pending.Enqueue(new KeyValuePair<string, int>(entry, current.Value + 1));
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return false;
        }
    }
}
