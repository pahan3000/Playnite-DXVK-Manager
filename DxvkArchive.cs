using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace DxvkManager.Dxvk
{
    /// <summary>
    /// Shared rules for what we pull out of a DXVK release archive, whatever its format.
    /// Only the x32/ and x64/ trees are kept (that's all the injector uses), and every entry
    /// path is validated so a crafted archive can't write outside the destination folder.
    /// </summary>
    internal static class DxvkArchiveLayout
    {
        /// <summary>
        /// Maps an archive entry name to a path relative to the DXVK folder (e.g.
        /// "dxvk-3.1.1/x64/d3d11.dll" → "x64/d3d11.dll"), or null if the entry should be skipped.
        /// The x32/x64 folder may sit at the archive root or one folder down (the layout of the
        /// official releases); anything with ".." or a drive/colon in it is rejected outright.
        /// </summary>
        public static string MapEntry(string entryName)
        {
            if (string.IsNullOrEmpty(entryName)) return null;

            var parts = entryName.Replace('\\', '/')
                .Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p != ".")
                .ToArray();

            if (parts.Any(p => p == ".." || p.IndexOf(':') >= 0))
                return null;

            int archIndex = -1;
            for (int i = 0; i < parts.Length && i <= 1; i++)
            {
                if (parts[i] == "x32" || parts[i] == "x64") { archIndex = i; break; }
            }

            // Need at least one path segment below the arch folder (i.e. an actual file).
            if (archIndex < 0 || archIndex >= parts.Length - 1)
                return null;

            return string.Join("/", parts, archIndex, parts.Length - archIndex);
        }

        /// <summary>Combines <paramref name="root"/> and a relative path, refusing anything that escapes root.</summary>
        public static string SafeCombine(string root, string relativePath)
        {
            var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archive entry would be written outside the destination folder: " + relativePath);
            return full;
        }

        /// <summary>Extracts the x32/x64 files of a .zip release into <paramref name="destDir"/>.</summary>
        public static int ExtractZip(Stream zipStream, string destDir)
        {
            int count = 0;
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                    var rel = MapEntry(entry.FullName);
                    if (rel == null) continue;

                    var dest = SafeCombine(destDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (var input = entry.Open())
                    using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                        input.CopyTo(output);
                    count++;
                }
            }
            return count;
        }
    }

    /// <summary>
    /// Minimal tar reader on top of GZipStream. .NET Framework 4.6.2 has no tar support, and the
    /// official DXVK releases (and dxvk-gplasync's) are .tar.gz only. Handles the header variants
    /// GNU tar and bsdtar actually produce: ustar prefix, GNU long names ('L'), and pax extended
    /// headers ('x'/'g'). Streams straight through — nothing is buffered beyond one file's chunk.
    /// </summary>
    internal static class TarGzExtractor
    {
        private const int BlockSize = 512;
        private const long MaxMetadataSize = 64 * 1024;

        /// <summary>
        /// Extracts only the x32/ and x64/ files (see <see cref="DxvkArchiveLayout.MapEntry"/>) from a
        /// .tar.gz stream into <paramref name="destDir"/>. Returns how many files were written.
        /// </summary>
        public static int ExtractDxvkFolders(Stream gzipStream, string destDir)
        {
            int extracted = 0;
            using (var tar = new GZipStream(gzipStream, CompressionMode.Decompress, leaveOpen: true))
            {
                var header = new byte[BlockSize];
                string longName = null;
                string paxPath = null;
                bool sawEndMarker = false;

                while (true)
                {
                    // GZipStream ends silently on a cut-off file, so a missing end-of-archive marker is
                    // the only way to notice a truncated download — never accept that as complete.
                    if (!ReadBlock(tar, header)) break;
                    if (IsZeroBlock(header)) { sawEndMarker = true; break; }

                    var name = ReadString(header, 0, 100);
                    var size = ReadNumber(header, 124, 12);
                    var type = (char)header[156];

                    if (ReadString(header, 257, 5) == "ustar")
                    {
                        var prefix = ReadString(header, 345, 155);
                        if (prefix.Length > 0) name = prefix + "/" + name;
                    }

                    if (size < 0) throw new InvalidDataException("Corrupt tar header (negative size).");
                    var padding = (BlockSize - (size % BlockSize)) % BlockSize;

                    switch (type)
                    {
                        case 'L': // GNU long name for the NEXT entry
                            longName = ReadMetadataString(tar, size);
                            Skip(tar, padding);
                            continue;
                        case 'x': // pax extended header for the NEXT entry
                            paxPath = ParsePaxPath(ReadMetadata(tar, size)) ?? paxPath;
                            Skip(tar, padding);
                            continue;
                        case 'g': // pax global header — nothing we need
                            Skip(tar, size + padding);
                            continue;
                    }

                    var entryName = paxPath ?? longName ?? name;
                    paxPath = null;
                    longName = null;

                    bool isRegularFile = type == '0' || type == '\0' || type == '7';
                    var rel = isRegularFile ? DxvkArchiveLayout.MapEntry(entryName) : null;

                    if (rel == null)
                    {
                        Skip(tar, size + padding); // directory, symlink, README, license, …
                        continue;
                    }

                    var dest = DxvkArchiveLayout.SafeCombine(destDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                        CopyExactly(tar, output, size);
                    Skip(tar, padding);
                    extracted++;
                }

                if (!sawEndMarker)
                    throw new InvalidDataException("Archive is truncated or corrupt (no end-of-archive marker).");
            }
            return extracted;
        }

        private static bool ReadBlock(Stream s, byte[] buffer)
        {
            int total = 0;
            while (total < BlockSize)
            {
                int n = s.Read(buffer, total, BlockSize - total);
                if (n <= 0)
                {
                    if (total == 0) return false;
                    throw new InvalidDataException("Archive is truncated (partial tar header).");
                }
                total += n;
            }
            return true;
        }

        private static bool IsZeroBlock(byte[] block)
        {
            for (int i = 0; i < block.Length; i++)
                if (block[i] != 0) return false;
            return true;
        }

        private static string ReadString(byte[] buffer, int offset, int length)
        {
            int end = offset;
            int max = offset + length;
            while (end < max && buffer[end] != 0) end++;
            return Encoding.UTF8.GetString(buffer, offset, end - offset);
        }

        /// <summary>Tar numeric field: octal text, or GNU base-256 when the high bit of the first byte is set.</summary>
        private static long ReadNumber(byte[] buffer, int offset, int length)
        {
            if ((buffer[offset] & 0x80) != 0)
            {
                long value = buffer[offset] & 0x7F;
                for (int i = 1; i < length; i++)
                    value = (value << 8) | buffer[offset + i];
                return value;
            }

            var text = ReadString(buffer, offset, length).Trim();
            if (text.Length == 0) return 0;
            try { return Convert.ToInt64(text, 8); }
            catch (Exception) { throw new InvalidDataException("Corrupt tar header (bad size field)."); }
        }

        private static byte[] ReadMetadata(Stream s, long size)
        {
            if (size > MaxMetadataSize)
                throw new InvalidDataException("Corrupt tar archive (oversized metadata entry).");
            var data = new byte[size];
            int total = 0;
            while (total < size)
            {
                int n = s.Read(data, total, (int)size - total);
                if (n <= 0) throw new InvalidDataException("Archive is truncated.");
                total += n;
            }
            return data;
        }

        private static string ReadMetadataString(Stream s, long size)
        {
            var data = ReadMetadata(s, size);
            int len = Array.IndexOf(data, (byte)0);
            if (len < 0) len = data.Length;
            return Encoding.UTF8.GetString(data, 0, len);
        }

        /// <summary>Finds "path=" in pax records of the form "&lt;len&gt; key=value\n".</summary>
        private static string ParsePaxPath(byte[] data)
        {
            int pos = 0;
            while (pos < data.Length)
            {
                int space = Array.IndexOf(data, (byte)' ', pos);
                if (space < 0) break;
                if (!int.TryParse(Encoding.ASCII.GetString(data, pos, space - pos), out var recordLength)
                    || recordLength <= 0 || pos + recordLength > data.Length)
                    break;

                var record = Encoding.UTF8.GetString(data, space + 1, pos + recordLength - space - 2);
                if (record.StartsWith("path=", StringComparison.Ordinal))
                    return record.Substring(5);

                pos += recordLength;
            }
            return null;
        }

        private static void Skip(Stream s, long count)
        {
            if (count <= 0) return;
            var scratch = new byte[Math.Min(count, 81920)];
            while (count > 0)
            {
                int n = s.Read(scratch, 0, (int)Math.Min(scratch.Length, count));
                if (n <= 0) throw new InvalidDataException("Archive is truncated.");
                count -= n;
            }
        }

        private static void CopyExactly(Stream input, Stream output, long count)
        {
            var buffer = new byte[81920];
            while (count > 0)
            {
                int n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
                if (n <= 0) throw new InvalidDataException("Archive is truncated.");
                output.Write(buffer, 0, n);
                count -= n;
            }
        }
    }
}
