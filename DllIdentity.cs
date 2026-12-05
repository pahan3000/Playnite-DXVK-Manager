using System;
using System.IO;
using System.Text;

namespace DxvkManager.Dxvk
{
    /// <summary>
    /// Tells DXVK's DLLs apart from other mods' DLLs that use the same file names: OptiScaler and ReShade both
    /// install themselves as a proxy DLL (dxgi.dll, d3d11.dll, d3d9.dll ...), exactly the names DXVK needs.
    /// Judged by what is inside the file, not by its name.
    /// </summary>
    internal static class DllIdentity
    {
        public static bool IsDxvk(string path)
        {
            return ContainsText(path, "DXVK");
        }

        /// <summary>Name of the mod a non-DXVK file belongs to, for messages.</summary>
        public static string Describe(string path)
        {
            if (ContainsText(path, "OptiScaler")) return "OptiScaler";
            if (ContainsText(path, "ReShade")) return "ReShade";
            return "another mod";
        }

        /// <summary>Hint on how to get out of a name clash with the mod that owns the file.</summary>
        public static string HintFor(string owner)
        {
            if (owner == "OptiScaler")
                return "Give OptiScaler a different proxy DLL for this game (for example winmm.dll) in the OptiScaler Injector " +
                       "settings, inject OptiScaler again, then inject DXVK.";
            if (owner == "ReShade")
                return "ReShade proxy DLLs are normally removed automatically. If you still see this, remove them via ReShade Manager > Remove, then inject again. For DXVK games ReShade can run as a Vulkan layer instead.";
            return "Remove or rename that file first if you want DXVK to replace it.";
        }

        /// <summary>True when the file contains the text, as ASCII or UTF-16, ignoring case.</summary>
        public static bool ContainsText(string path, string text)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

                var lower = text.ToLowerInvariant();
                var ascii = Encoding.ASCII.GetBytes(lower);
                var wide = Encoding.Unicode.GetBytes(lower);

                const int chunk = 1 << 20;
                var buffer = new byte[chunk + wide.Length];
                var carry = 0;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int read;
                    while ((read = stream.Read(buffer, carry, chunk)) > 0)
                    {
                        var total = carry + read;
                        if (Find(buffer, total, ascii) || Find(buffer, total, wide)) return true;

                        // keep a tail so a match that straddles two chunks is still found
                        carry = Math.Min(wide.Length - 1, total);
                        Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
                    }
                }
            }
            catch
            {
                // unreadable file: treat as "not identified"
            }
            return false;
        }

        private static bool Find(byte[] data, int length, byte[] needle)
        {
            var last = length - needle.Length;
            for (var i = 0; i <= last; i++)
            {
                var j = 0;
                for (; j < needle.Length; j++)
                {
                    var b = data[i + j];
                    if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
                    if (b != needle[j]) break;
                }
                if (j == needle.Length) return true;
            }
            return false;
        }
    }
}
