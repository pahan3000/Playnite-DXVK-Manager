using System.IO;

namespace DxvkManager.Dxvk
{
    /// <summary>
    /// Validates a user-picked "DXVK extracted here" folder instead of downloading
    /// anything. The user is expected to have already grabbed a DXVK (or dxvk-gplasync)
    /// release themselves and extracted it somewhere; we just need to confirm the
    /// folder looks right and hand back the correct architecture subfolder.
    /// Expected layout: {folder}/x32/*.dll and/or {folder}/x64/*.dll — exactly what
    /// the official DXVK release archives extract to.
    /// </summary>
    public static class DxvkLocalSource
    {
        public static bool TryValidate(string folderPath, out string error)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                error = "No DXVK folder is set. Open DXVK Manager settings and pick the folder you extracted DXVK into.";
                return false;
            }

            if (!Directory.Exists(folderPath))
            {
                error = $"DXVK folder does not exist: {folderPath}";
                return false;
            }

            var x32 = Path.Combine(folderPath, "x32");
            var x64 = Path.Combine(folderPath, "x64");

            if (!Directory.Exists(x32) && !Directory.Exists(x64))
            {
                error = "That folder doesn't look like an extracted DXVK build — expected an x32 and/or x64 " +
                        "subfolder containing the DLLs. Point this at the folder produced by extracting the " +
                        "DXVK (or dxvk-gplasync) release archive.";
                return false;
            }

            error = null;
            return true;
        }

        public static string GetArchDir(string dxvkFolderPath, GameArchitecture arch)
        {
            var sub = arch == GameArchitecture.X64 ? "x64" : "x32";
            return Path.Combine(dxvkFolderPath, sub);
        }

        /// <summary>Written by the installer so the exact installed version survives a generic folder name.</summary>
        public const string VersionMarkerFileName = "dxvk-version.txt";

        public static string ReadVersionMarker(string dxvkFolderPath)
        {
            try
            {
                var marker = Path.Combine(dxvkFolderPath, VersionMarkerFileName);
                if (!File.Exists(marker)) return null;
                var text = File.ReadAllText(marker).Trim();
                return text.Length > 0 ? text : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Display label for the configured build: the installer's version marker if present
        /// (e.g. "dxvk-3.1.1"), otherwise the folder name (e.g. a hand-extracted "dxvk-2.4").
        /// </summary>
        public static string GetDisplayLabel(string dxvkFolderPath)
        {
            if (string.IsNullOrEmpty(dxvkFolderPath)) return null;
            var marked = ReadVersionMarker(dxvkFolderPath);
            if (marked != null) return marked;
            var trimmed = dxvkFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.GetFileName(trimmed);
        }
    }
}
