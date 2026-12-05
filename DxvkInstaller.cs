using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DxvkManager.Dxvk
{
    public class DxvkRelease
    {
        public DxvkVariant Variant { get; set; }
        /// <summary>Folder-style label, e.g. "dxvk-3.1.1" or "dxvk-gplasync-v2.7.1-1".</summary>
        public string Label { get; set; }
        public string DownloadUrl { get; set; }
        /// <summary>Lower-case hex SHA-256 if the host published one; null otherwise.</summary>
        public string Sha256 { get; set; }
    }

    public class DxvkInstallResult
    {
        public string Label { get; set; }
        public string TargetDir { get; set; }
        public bool AlreadyUpToDate { get; set; }
        public bool ChecksumVerified { get; set; }
    }

    /// <summary>
    /// Finds, downloads and installs DXVK releases without the user touching a browser or an
    /// archive. UI-free: callers pass IProgress callbacks.
    /// </summary>
    public static class DxvkInstaller
    {
        private const string GitHubRepoUrl = "https://github.com/doitsujin/dxvk";
        private const string GitHubApiTagUrl = "https://api.github.com/repos/doitsujin/dxvk/releases/tags/";
        private const string GitLabTreeUrl =
            "https://gitlab.com/api/v4/projects/Ph42oN%2Fdxvk-gplasync/repository/tree?path=releases&per_page=100&page=";
        private const string GitLabRawUrl = "https://gitlab.com/Ph42oN/dxvk-gplasync/-/raw/main/releases/";

        private static readonly HttpClient Http = CreateClient(true);
        private static readonly HttpClient NoRedirectHttp = CreateClient(false);

        private static HttpClient CreateClient(bool followRedirects)
        {
            // .NET Framework 4.6.2 doesn't enable TLS 1.2 by default; GitHub/GitLab require it.
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }

            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = followRedirects })
            {
                Timeout = TimeSpan.FromMinutes(5)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PlayniteDxvkManager/1.1");
            return client;
        }

        public static Task<DxvkRelease> GetLatestReleaseAsync(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync: return GetLatestGplAsyncAsync();
                case DxvkVariant.LowLatency: return GetLatestLowLatencyAsync();
                case DxvkVariant.GplAll: return GetLatestGplAllAsync();
                case DxvkVariant.D7vk: return GetLatestD7vkAsync();
                default: return GetLatestStandardAsync();
            }
        }

        /// <summary>Display name of a build, used in messages and as the fallback version label.</summary>
        public static string VariantName(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync: return "DXVK gplasync";
                case DxvkVariant.LowLatency: return "DXVK low latency";
                case DxvkVariant.GplAll: return "GPLAsync Low Latency (Recommended)";
                case DxvkVariant.D7vk: return "D7VK (DirectX 7)";
                default: return "DXVK";
            }
        }

        // ------------------------------------------------------------------------------
        // DXVK low latency (GitHub: netborg-afps/dxvk-low-latency)
        // ------------------------------------------------------------------------------

        private const string LowLatencyRepo = "netborg-afps/dxvk-low-latency";
        private const string LowLatencyTagPrefix = "low-latency-framepacing-";

        private static readonly Regex LowLatencyAssetRegex = new Regex(
            "href=\"(?<path>/" + Regex.Escape(LowLatencyRepo) + "/releases/download/[^\"]+?\\.(?:tar\\.gz|tgz|zip|7z))\"",
            RegexOptions.IgnoreCase);

        private static async Task<DxvkRelease> GetLatestLowLatencyAsync()
        {
            // Same trick as the standard build: the /releases/latest redirect names the newest tag
            // without touching the rate-limited API.
            string tag;
            using (var request = new HttpRequestMessage(HttpMethod.Head, "https://github.com/" + LowLatencyRepo + "/releases/latest"))
            using (var response = await NoRedirectHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                var location = response.Headers.Location;
                if (location == null)
                    throw new InvalidOperationException("GitHub didn't report a latest DXVK low latency release (HTTP " + (int)response.StatusCode + ").");

                var path = (location.IsAbsoluteUri ? location : new Uri(new Uri("https://github.com"), location)).AbsolutePath;
                var idx = path.LastIndexOf("/tag/", StringComparison.Ordinal);
                if (idx < 0)
                    throw new InvalidOperationException("Couldn't work out the latest DXVK low latency version from GitHub.");
                tag = Uri.UnescapeDataString(path.Substring(idx + 5));
            }

            // The release's own asset list names the file, so no archive name has to be guessed.
            var downloadUrl = await FindLowLatencyAssetAsync(tag).ConfigureAwait(false);
            var version = tag.StartsWith(LowLatencyTagPrefix, StringComparison.OrdinalIgnoreCase)
                ? tag.Substring(LowLatencyTagPrefix.Length)
                : tag.TrimStart('v', 'V');
            return new DxvkRelease
            {
                Variant = DxvkVariant.LowLatency,
                Label = "dxvk-low-latency-" + version,
                DownloadUrl = downloadUrl
            };
        }

        private static async Task<string> FindLowLatencyAssetAsync(string tag)
        {
            var candidates = new List<string>();

            try
            {
                var html = await Http.GetStringAsync("https://github.com/" + LowLatencyRepo + "/releases/expanded_assets/" + Uri.EscapeDataString(tag)).ConfigureAwait(false);
                foreach (Match m in LowLatencyAssetRegex.Matches(html))
                    candidates.Add("https://github.com" + System.Net.WebUtility.HtmlDecode(m.Groups["path"].Value));
            }
            catch { /* fall back to the API below */ }

            if (candidates.Count == 0)
            {
                var json = await Http.GetStringAsync("https://api.github.com/repos/" + LowLatencyRepo + "/releases/tags/" + Uri.EscapeDataString(tag)).ConfigureAwait(false);
                foreach (var asset in JObject.Parse(json)["assets"] as JArray ?? new JArray())
                {
                    var name = (string)asset["name"];
                    var url = (string)asset["browser_download_url"];
                    if (name != null && url != null && Regex.IsMatch(name, @"\.(tar\.gz|tgz|zip|7z)$", RegexOptions.IgnoreCase))
                        candidates.Add(url);
                }
            }

            // Skip the DXVK Native (Linux) package; take the Windows DLL package.
            var pick = candidates.FirstOrDefault(u => u.IndexOf("native", StringComparison.OrdinalIgnoreCase) < 0)
                       ?? candidates.FirstOrDefault();
            if (pick == null)
                throw new InvalidOperationException("The latest DXVK low latency release has no downloadable build archive.");
            return pick;
        }

        // ------------------------------------------------------------------------------
        // DXVK-GPLALL (GitHub: Digger1955/dxvk-gplall) — gplasync + low latency + extras
        // ------------------------------------------------------------------------------

        private const string GplAllRepo = "Digger1955/dxvk-gplall";
        private const string GplAllTagPrefix = "DXVK-GPLALL-";

        private static readonly Regex GplAllAssetRegex = new Regex(
            "href=\"(?<path>/" + Regex.Escape(GplAllRepo) + "/releases/download/[^\"]+?\\.(?:tar\\.gz|tgz|zip|7z))\"",
            RegexOptions.IgnoreCase);

        private static async Task<DxvkRelease> GetLatestGplAllAsync()
        {
            // Same no-API trick as the other GitHub builds: /releases/latest redirects to the newest tag.
            string tag;
            using (var request = new HttpRequestMessage(HttpMethod.Head, "https://github.com/" + GplAllRepo + "/releases/latest"))
            using (var response = await NoRedirectHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                var location = response.Headers.Location;
                if (location == null)
                    throw new InvalidOperationException("GitHub didn't report a latest GPLAsync Low Latency (Recommended) release (HTTP " + (int)response.StatusCode + ").");

                var path = (location.IsAbsoluteUri ? location : new Uri(new Uri("https://github.com"), location)).AbsolutePath;
                var idx = path.LastIndexOf("/tag/", StringComparison.Ordinal);
                if (idx < 0)
                    throw new InvalidOperationException("Couldn't work out the latest GPLAsync Low Latency (Recommended) version from GitHub.");
                tag = Uri.UnescapeDataString(path.Substring(idx + 5));
            }

            var asset = await FindGplAllAssetAsync(tag).ConfigureAwait(false);
            var version = tag.StartsWith(GplAllTagPrefix, StringComparison.OrdinalIgnoreCase)
                ? tag.Substring(GplAllTagPrefix.Length)
                : tag.TrimStart('v', 'V');
            return new DxvkRelease
            {
                Variant = DxvkVariant.GplAll,
                Label = "dxvk-gplall-" + version,
                DownloadUrl = asset.Url,
                Sha256 = asset.Sha256
            };
        }

        /// <summary>
        /// A release carries ~15 files: several DLL builds (GCC / MSVC, SSE2 / SSE4.2 / AVX2), DXVK
        /// Native (Linux) packages, source zips and dxvk.conf. Only the Windows DLL packages are
        /// candidates, and of those the GCC SSE2 build is taken: it runs on every x86-64 CPU and the
        /// author recommends the GCC builds as the fastest. Anything else is a fallback.
        /// </summary>
        private static async Task<GplAllAsset> FindGplAllAssetAsync(string tag)
        {
            var candidates = new List<GplAllAsset>();

            try
            {
                var html = await Http.GetStringAsync("https://github.com/" + GplAllRepo + "/releases/expanded_assets/" + Uri.EscapeDataString(tag)).ConfigureAwait(false);
                foreach (Match m in GplAllAssetRegex.Matches(html))
                    candidates.Add(new GplAllAsset { Url = "https://github.com" + System.Net.WebUtility.HtmlDecode(m.Groups["path"].Value) });
            }
            catch { /* fall back to the API below */ }

            if (candidates.Count == 0)
            {
                var json = await Http.GetStringAsync("https://api.github.com/repos/" + GplAllRepo + "/releases/tags/" + Uri.EscapeDataString(tag)).ConfigureAwait(false);
                foreach (var asset in JObject.Parse(json)["assets"] as JArray ?? new JArray())
                {
                    var name = (string)asset["name"];
                    var url = (string)asset["browser_download_url"];
                    if (name == null || url == null || !Regex.IsMatch(name, @"\.(tar\.gz|tgz|zip|7z)$", RegexOptions.IgnoreCase)) continue;
                    var digest = (string)asset["digest"];
                    candidates.Add(new GplAllAsset
                    {
                        Url = url,
                        Sha256 = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                            ? digest.Substring(7).ToLowerInvariant() : null
                    });
                }
            }

            string FileOf(GplAllAsset a) => Uri.UnescapeDataString(a.Url.Substring(a.Url.LastIndexOf('/') + 1));
            bool Has(GplAllAsset a, string text) => FileOf(a).IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;

            var dllPackages = candidates
                .Where(a => !Has(a, "native") && !Has(a, "source"))
                .ToList();

            var pick = dllPackages.FirstOrDefault(a => Has(a, "GCC") && Has(a, "SSE2"))
                       ?? dllPackages.FirstOrDefault(a => Has(a, "GCC"))
                       ?? dllPackages.FirstOrDefault(a => Has(a, "SSE2"))
                       ?? dllPackages.FirstOrDefault();
            if (pick == null)
                throw new InvalidOperationException("The latest GPLAsync Low Latency (Recommended) release has no downloadable build archive.");
            return pick;
        }

        private sealed class GplAllAsset
        {
            public string Url;
            public string Sha256;
        }

        // ------------------------------------------------------------------------------
        // D7VK (GitHub: WinterSnowfall/d7vk) — DirectDraw / Direct3D 3-7 on Vulkan, ships only ddraw.dll.
        // DirectX 8 needs no extra download: d3d8.dll is part of DXVK 2.4 and newer.
        // ------------------------------------------------------------------------------

        private const string D7vkRepo = "WinterSnowfall/d7vk";

        private static async Task<DxvkRelease> GetLatestD7vkAsync()
        {
            string tag;
            using (var request = new HttpRequestMessage(HttpMethod.Head, "https://github.com/" + D7vkRepo + "/releases/latest"))
            using (var response = await NoRedirectHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                var location = response.Headers.Location;
                if (location == null)
                    throw new InvalidOperationException("GitHub didn't report a latest D7VK release (HTTP " + (int)response.StatusCode + ").");

                var path = (location.IsAbsoluteUri ? location : new Uri(new Uri("https://github.com"), location)).AbsolutePath;
                var idx = path.LastIndexOf("/tag/", StringComparison.Ordinal);
                if (idx < 0)
                    throw new InvalidOperationException("Couldn't work out the latest D7VK version from GitHub.");
                tag = Uri.UnescapeDataString(path.Substring(idx + 5));
            }

            // Release assets are named d7vk-<tag>.zip (e.g. tag v2.4 -> d7vk-v2.4.zip).
            var fileName = "d7vk-" + tag + ".zip";
            return new DxvkRelease
            {
                Variant = DxvkVariant.D7vk,
                Label = "d7vk-" + tag,
                DownloadUrl = "https://github.com/" + D7vkRepo + "/releases/download/" + Uri.EscapeDataString(tag) + "/" + fileName,
                Sha256 = await TryGetGitHubSha256Async(tag, fileName, "https://api.github.com/repos/" + D7vkRepo + "/releases/tags/").ConfigureAwait(false)
            };
        }

        // ------------------------------------------------------------------------------
        // Standard DXVK (GitHub)
        // ------------------------------------------------------------------------------

        private static async Task<DxvkRelease> GetLatestStandardAsync()
        {
            // Resolve the newest tag from github.com's own /releases/latest redirect instead of
            // api.github.com: the API allows only 60 unauthenticated requests/hour per IP, which
            // shared networks and VPNs exhaust easily.
            string tag;
            using (var request = new HttpRequestMessage(HttpMethod.Head, GitHubRepoUrl + "/releases/latest"))
            using (var response = await NoRedirectHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                var location = response.Headers.Location;
                if (location == null)
                    throw new InvalidOperationException("GitHub didn't report a latest DXVK release (HTTP " + (int)response.StatusCode + ").");

                var path = (location.IsAbsoluteUri ? location : new Uri(new Uri("https://github.com"), location)).AbsolutePath;
                var idx = path.LastIndexOf("/tag/", StringComparison.Ordinal);
                if (idx < 0)
                    throw new InvalidOperationException("Couldn't work out the latest DXVK version from GitHub.");
                tag = Uri.UnescapeDataString(path.Substring(idx + 5));
            }

            var version = tag.TrimStart('v', 'V');
            var fileName = "dxvk-" + version + ".tar.gz";
            return new DxvkRelease
            {
                Variant = DxvkVariant.Standard,
                Label = "dxvk-" + version,
                DownloadUrl = GitHubRepoUrl + "/releases/download/" + Uri.EscapeDataString(tag) + "/" + fileName,
                Sha256 = await TryGetGitHubSha256Async(tag, fileName).ConfigureAwait(false)
            };
        }

        /// <summary>Best effort only: the API may be rate-limited or not publish a digest. Never throws.</summary>
        private static async Task<string> TryGetGitHubSha256Async(string tag, string fileName, string apiTagUrl = null)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, (apiTagUrl ?? GitHubApiTagUrl) + Uri.EscapeDataString(tag)))
                {
                    request.Headers.Accept.ParseAdd("application/vnd.github+json");
                    using (var response = await Http.SendAsync(request).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode) return null;
                        var json = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                        var assets = json["assets"] as JArray;
                        if (assets == null) return null;
                        foreach (var asset in assets)
                        {
                            if ((string)asset["name"] != fileName) continue;
                            var digest = (string)asset["digest"];
                            if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                                return digest.Substring(7).ToLowerInvariant();
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        // ------------------------------------------------------------------------------
        // dxvk-gplasync (GitLab) — archives are committed to the repo's releases/ folder
        // ------------------------------------------------------------------------------

        private static readonly Regex GplAsyncFileRegex = new Regex(
            @"^dxvk-gplasync-v?(?<ver>\d+(?:\.\d+)*)-(?<rev>\d+)\.tar\.gz$", RegexOptions.IgnoreCase);

        private static async Task<DxvkRelease> GetLatestGplAsyncAsync()
        {
            string bestName = null;
            int[] bestVersion = null;
            int bestRevision = -1;

            for (int page = 1; page <= 5; page++)
            {
                var json = await Http.GetStringAsync(GitLabTreeUrl + page).ConfigureAwait(false);
                var items = JArray.Parse(json);

                foreach (var item in items)
                {
                    var name = (string)item["name"];
                    if (name == null) continue;
                    var m = GplAsyncFileRegex.Match(name);
                    if (!m.Success) continue;

                    var version = m.Groups["ver"].Value.Split('.').Select(int.Parse).ToArray();
                    var revision = int.Parse(m.Groups["rev"].Value);

                    if (bestName == null || CompareVersions(version, revision, bestVersion, bestRevision) > 0)
                    {
                        bestName = name;
                        bestVersion = version;
                        bestRevision = revision;
                    }
                }

                if (items.Count < 100) break;
            }

            if (bestName == null)
                throw new InvalidOperationException("Couldn't find any dxvk-gplasync release archives on GitLab.");

            return new DxvkRelease
            {
                Variant = DxvkVariant.GplAsync,
                Label = bestName.Substring(0, bestName.Length - ".tar.gz".Length),
                DownloadUrl = GitLabRawUrl + Uri.EscapeDataString(bestName)
            };
        }

        private static int CompareVersions(int[] a, int aRev, int[] b, int bRev)
        {
            int len = Math.Max(a.Length, b.Length);
            for (int i = 0; i < len; i++)
            {
                int x = i < a.Length ? a[i] : 0;
                int y = i < b.Length ? b[i] : 0;
                if (x != y) return x.CompareTo(y);
            }
            return aRev.CompareTo(bRev);
        }

        // ------------------------------------------------------------------------------
        // Download + install
        // ------------------------------------------------------------------------------

        /// <summary>Downloads a release to <paramref name="destFile"/>, reporting 0..1 progress and verifying size/checksum.</summary>
        public static async Task<bool> DownloadAsync(DxvkRelease release, string destFile, IProgress<double> progress)
        {
            using (var response = await Http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? -1L;

                using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var target = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                using (var sha = SHA256.Create())
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    int n;
                    while ((n = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    {
                        await target.WriteAsync(buffer, 0, n).ConfigureAwait(false);
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        done += n;
                        if (total > 0) progress?.Report((double)done / total);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);

                    if (total > 0 && done != total)
                        throw new IOException("The download was cut short (" + done + " of " + total + " bytes).");

                    if (release.Sha256 != null)
                    {
                        var actual = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                        if (actual != release.Sha256)
                            throw new InvalidDataException("Checksum mismatch for " + release.Label +
                                " — the download is corrupt or has been tampered with, so it was not installed.");
                        return true;
                    }
                    return false;
                }
            }
        }

        /// <summary>
        /// Fetches the newest release of <paramref name="variant"/> and installs it into
        /// <paramref name="targetDir"/> — no dialogs, no browser. Skips the download if that
        /// version is already there.
        /// </summary>
        public static async Task<DxvkInstallResult> InstallLatestAsync(
            DxvkVariant variant, string targetDir, IProgress<string> status, IProgress<double> progress)
        {
            status?.Report("Checking for the latest release…");
            var release = await GetLatestReleaseAsync(variant).ConfigureAwait(false);
            var result = new DxvkInstallResult { Label = release.Label, TargetDir = targetDir };

            if (DxvkLocalSource.TryValidate(targetDir, out _) &&
                string.Equals(DxvkLocalSource.ReadVersionMarker(targetDir), release.Label, StringComparison.OrdinalIgnoreCase))
            {
                result.AlreadyUpToDate = true;
                return result;
            }

            var url = release.DownloadUrl ?? string.Empty;
            var archiveExt = url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip"
                           : url.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ? ".7z"
                           : ".tar.gz";
            var temp = Path.Combine(Path.GetTempPath(), "dxvk_dl_" + Guid.NewGuid().ToString("N") + archiveExt);
            try
            {
                status?.Report("Downloading " + release.Label + "…");
                result.ChecksumVerified = await DownloadAsync(release, temp, progress).ConfigureAwait(false);

                status?.Report("Installing " + release.Label + "…");
                await Task.Run(() => InstallFromArchive(temp, targetDir, release.Label)).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
            return result;
        }

        /// <summary>
        /// Installs a local DXVK archive (.zip, .tar.gz, or .7z — detected from extension / magic).
        /// Extracts to a staging folder first and only then swaps x32/x64 into place, so a
        /// bad archive never leaves the existing install half-overwritten.
        /// </summary>
        public static void InstallFromArchive(string archivePath, string targetDir, string label = null)
        {
            if (!File.Exists(archivePath))
                throw new FileNotFoundException("Archive not found.", archivePath);

            Directory.CreateDirectory(targetDir);
            var stage = Path.Combine(targetDir, ".staging_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);

            try
            {
                int count;
                var ext = Path.GetExtension(archivePath) ?? string.Empty;
                if (string.Equals(ext, ".7z", StringComparison.OrdinalIgnoreCase))
                {
                    count = Extract7zDxvkFolders(archivePath, stage);
                }
                else
                {
                    using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var magic = new byte[2];
                        int read = fs.Read(magic, 0, 2);
                        fs.Seek(0, SeekOrigin.Begin);

                        if (read == 2 && magic[0] == 0x1F && magic[1] == 0x8B)
                            count = TarGzExtractor.ExtractDxvkFolders(fs, stage);
                        else if (read == 2 && magic[0] == (byte)'P' && magic[1] == (byte)'K')
                            count = DxvkArchiveLayout.ExtractZip(fs, stage);
                        else
                            throw new InvalidOperationException(
                                "Unsupported archive — expected a DXVK release .zip, .tar.gz or .7z.");
                    }
                }

                if (count == 0 || (!Directory.Exists(Path.Combine(stage, "x32")) && !Directory.Exists(Path.Combine(stage, "x64"))))
                    throw new InvalidOperationException("Archive does not contain x32/ or x64/ folders (expected DXVK release layout).");

                foreach (var arch in new[] { "x32", "x64" })
                {
                    var src = Path.Combine(stage, arch);
                    if (!Directory.Exists(src)) continue;
                    var dest = Path.Combine(targetDir, arch);
                    if (Directory.Exists(dest)) Directory.Delete(dest, true);
                    Directory.Move(src, dest);
                }

                File.WriteAllText(Path.Combine(targetDir, DxvkLocalSource.VersionMarkerFileName),
                    label ?? LabelFromArchiveName(archivePath));
            }
            finally
            {
                try { Directory.Delete(stage, true); } catch { }
            }
        }

        /// <summary>
        /// Unpacks a .7z via the bundled 7za.exe, then copies only the x32/x64 tree into
        /// <paramref name="destDir"/> using the same path mapping as zip/tar.gz.
        /// </summary>
        private static int Extract7zDxvkFolders(string archivePath, string destDir)
        {
            var seven = Find7za();
            if (seven == null)
                throw new InvalidOperationException(
                    "Need 7za.exe to unpack .7z archives. It ships in the extension's Tools folder.");

            var temp = Path.Combine(Path.GetTempPath(), "dxvk_7z_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = seven,
                    Arguments = "x \"" + archivePath + "\" -o\"" + temp + "\" -y",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) throw new InvalidOperationException("Failed to start 7za.");
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(120000);
                    if (p.ExitCode != 0)
                        throw new InvalidOperationException("7za failed (exit " + p.ExitCode + ").");
                }

                int count = 0;
                foreach (var file in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories))
                {
                    var relFromTemp = file.Substring(temp.Length)
                        .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Replace('\\', '/');
                    var mapped = DxvkArchiveLayout.MapEntry(relFromTemp);
                    if (mapped == null) continue;

                    var dest = DxvkArchiveLayout.SafeCombine(destDir, mapped);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    File.Copy(file, dest, overwrite: true);
                    count++;
                }
                return count;
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }
        }

        private static string Find7za()
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
            var candidates = new[]
            {
                Path.Combine(dir, "Tools", "7za.exe"),
                Path.Combine(dir, "7za.exe"),
                Path.Combine(dir, "Tools", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7za.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7za.exe"),
            };
            return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
        }

        private static string LabelFromArchiveName(string archivePath)
        {
            var name = Path.GetFileName(archivePath);
            foreach (var ext in new[] { ".tar.gz", ".tgz", ".zip", ".7z" })
            {
                if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    return name.Substring(0, name.Length - ext.Length);
            }
            return name;
        }

        /// <summary>
        /// Where an install for <paramref name="variant"/> should go.
        /// Always under the extension data folder (Playnite ExtensionsData\{id}):
        ///   {pluginData}/DXVK/DXVK
        ///   {pluginData}/DXVK/DXVK gplasync
        ///   {pluginData}/DXVK/DXVK low latency
        /// If a configured path already holds a valid build inside that tree, it is updated in place.
        /// </summary>
        public static string ResolveTargetFolder(DxvkVariant variant, string configuredPath, string pluginDataDir)
        {
            var fallback = DefaultFolder(variant, pluginDataDir);

            if (string.IsNullOrWhiteSpace(configuredPath) || string.IsNullOrWhiteSpace(pluginDataDir))
                return fallback;

            try
            {
                var configuredFull = Path.GetFullPath(configuredPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var dataFull = Path.GetFullPath(pluginDataDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                // Only reuse a configured path when it lives under extension data and is already valid
                // (or does not exist yet but is the default layout path).
                if (configuredFull.StartsWith(dataFull, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(configuredFull, dataFull.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                {
                    if (!Directory.Exists(configuredFull) || DxvkLocalSource.TryValidate(configuredFull, out _))
                        return configuredFull;
                }
            }
            catch
            {
                // Fall through to the default extension-data path.
            }

            return fallback;
        }

        /// <summary>
        /// Extension data defaults under Playnite's ExtensionsData\{plugin-id} folder.
        /// </summary>
        public static string DefaultFolder(DxvkVariant variant, string pluginDataDir)
        {
            if (string.IsNullOrWhiteSpace(pluginDataDir))
                throw new ArgumentException("Plugin data directory is required.", nameof(pluginDataDir));
            // {data}/DXVK holds one dedicated folder per build, side by side:
            //   {data}/DXVK/DXVK            standard build
            //   {data}/DXVK/DXVK gplasync   gplasync build
            var root = Path.Combine(pluginDataDir, "DXVK");
            switch (variant)
            {
                case DxvkVariant.GplAsync: return Path.Combine(root, "DXVK gplasync");
                case DxvkVariant.LowLatency: return Path.Combine(root, "DXVK low latency");
                case DxvkVariant.GplAll: return Path.Combine(root, "DXVK gplall");
                case DxvkVariant.D7vk: return Path.Combine(root, "D7VK");
                default: return Path.Combine(root, "DXVK");
            }
        }

        /// <summary>
        /// Default gplasync folder for a given standard folder. In the dedicated layout
        /// ({data}/DXVK/DXVK) gplasync is its sibling ({data}/DXVK/DXVK gplasync); for a folder the
        /// user picked themselves it stays a named subfolder of that folder.
        /// </summary>
        public static string GplAsyncFolderFor(string standardFolder) => SiblingFolderFor(standardFolder, "DXVK gplasync");

        /// <summary>Same rule as <see cref="GplAsyncFolderFor"/>, for the DXVK low latency build.</summary>
        public static string LowLatencyFolderFor(string standardFolder) => SiblingFolderFor(standardFolder, "DXVK low latency");

        /// <summary>Same rule as <see cref="GplAsyncFolderFor"/>, for the DXVK-GPLALL build.</summary>
        public static string GplAllFolderFor(string standardFolder) => SiblingFolderFor(standardFolder, "DXVK gplall");

        /// <summary>Same rule as <see cref="GplAsyncFolderFor"/>, for D7VK (ddraw.dll for DirectX 7).</summary>
        public static string D7vkFolderFor(string standardFolder) => SiblingFolderFor(standardFolder, "D7VK");

        private static string SiblingFolderFor(string standardFolder, string name)
        {
            if (string.IsNullOrWhiteSpace(standardFolder)) return null;
            var trimmed = standardFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(parent) &&
                string.Equals(Path.GetFileName(trimmed), "DXVK", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(parent), "DXVK", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(parent, name);
            return Path.Combine(trimmed, name);
        }
    }
}
