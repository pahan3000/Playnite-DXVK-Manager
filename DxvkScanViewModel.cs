using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Playnite.SDK;
using Playnite.SDK.Models;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    /// <summary>
    /// Scans every installed game in the library, detects its DirectX API + architecture
    /// from its exe, and reports whether DXVK looks applicable — without touching anything
    /// until the user picks rows and clicks "Inject selected". Backs DxvkScanWindow.
    /// </summary>
    public class DxvkScanViewModel : ObservableObject
    {
        private readonly DxvkManagerPlugin plugin;
        private readonly DxvkInjectionService injection = new DxvkInjectionService();

        public IPlayniteAPI PlayniteApi => plugin.PlayniteApi;

        public ObservableCollection<DxvkGameScanResult> Results { get; } = new ObservableCollection<DxvkGameScanResult>();

        private bool busy;
        public bool Busy { get => busy; set => SetValue(ref busy, value); }

        private string summaryText = "Scanning...";
        public string SummaryText { get => summaryText; set => SetValue(ref summaryText, value); }

        public DxvkScanViewModel(DxvkManagerPlugin plugin)
        {
            this.plugin = plugin;
        }

        public ICommand ScanCommand => new RelayCommand(async () => await ScanAsync());
        public ICommand SelectAllEligibleCommand => new RelayCommand(SelectAllEligible);
        public ICommand SelectNoneCommand => new RelayCommand(SelectNone);
        public ICommand InjectSelectedCommand => new RelayCommand(async () => await InjectSelectedAsync());

        public async Task ScanAsync()
        {
            if (Busy) return;

            Busy = true;
            SummaryText = "Scanning installed games...";
            Application.Current?.Dispatcher.Invoke(() => Results.Clear());

            var settings = plugin.Settings.Settings;
            var folderOk = DxvkLocalSource.TryValidate(settings.DxvkFolderPath, out var folderError);

            var installedGames = PlayniteApi.Database.Games
                .Where(g => g.IsInstalled && !string.IsNullOrEmpty(g.InstallDirectory))
                .ToList();

            int eligibleCount = 0;
            int alreadyInjectedCount = 0;

            await Task.Run(() =>
            {
                foreach (var game in installedGames)
                {
                    DxvkGameScanResult row;
                    try
                    {
                        row = ScanGame(game, settings, folderOk);
                    }
                    catch (Exception ex)
                    {
                        row = new DxvkGameScanResult
                        {
                            GameId = game.Id,
                            GameName = game.Name,
                            InstallDirectory = game.InstallDirectory,
                            Eligible = false,
                            StatusText = $"Scan failed: {ex.Message}"
                        };
                    }

                    if (row.AlreadyInjected) System.Threading.Interlocked.Increment(ref alreadyInjectedCount);
                    if (row.Eligible && !row.AlreadyInjected) System.Threading.Interlocked.Increment(ref eligibleCount);

                    Application.Current?.Dispatcher.Invoke(() => Results.Add(row));
                }
            });

            if (!folderOk)
            {
                SummaryText = $"{folderError} (scan still ran, but nothing can be injected until this is fixed.)";
            }
            else
            {
                SummaryText = $"Scanned {installedGames.Count} installed game(s): " +
                               $"{eligibleCount} eligible for DXVK, {alreadyInjectedCount} already injected.";
            }

            Busy = false;
        }

        private DxvkGameScanResult ScanGame(Game game, DxvkManagerSettings settings, bool folderOk)
        {
            var row = new DxvkGameScanResult
            {
                GameId = game.Id,
                GameName = game.Name,
                InstallDirectory = game.InstallDirectory
            };

            var existing = plugin.ConfigStore.Load(game.Id);
            row.AlreadyInjected = existing != null && existing.Enabled;

            if (!Directory.Exists(game.InstallDirectory))
            {
                row.StatusText = "Install directory not found.";
                return row;
            }

            string exePath;
            try
            {
                exePath = GameSettingsViewModel.ResolveExePath(game);
            }
            catch (Exception ex)
            {
                row.StatusText = $"No play action: {ex.Message}";
                return row;
            }

            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                row.StatusText = "Executable not found.";
                return row;
            }

            row.ExePath = exePath;
            row.Architecture = injection.DetectArchitecture(exePath);
            var detection = injection.Detect(exePath, GameSettingsViewModel.GetLaunchArguments(game));
            row.DetectedApi = detection.Api;
            row.AlsoApis = detection.AlsoApis.ToList();
            row.SuggestedModules = DxvkManagerPlugin.ModulesForDetection(detection) & (settings.GetEnabledModuleMask() | DxvkModule.D3D8 | DxvkModule.DDraw);

            if (row.AlreadyInjected)
            {
                row.StatusText = $"DXVK already injected ({existing.InstalledVersion}).";
                return row;
            }

            if (row.Architecture == GameArchitecture.Unknown)
            {
                row.StatusText = "Could not determine architecture from exe.";
                return row;
            }

            if (row.SuggestedModules == DxvkModule.None)
            {
                row.StatusText = row.DetectedApi == DxvkApiVersion.Unknown
                    ? "Direct3D version not detected (dynamically loaded, or non-D3D game)."
                    : $"Detected {row.DetectedApi} — not a DX9-DX11 title, or its modules are disabled in settings.";
                return row;
            }

            row.Eligible = true;
            row.StatusText = folderOk
                ? $"Eligible ({row.ApiLabel}, {row.Architecture})."
                : $"Eligible ({row.ApiLabel}, {row.Architecture}) — set a DXVK folder in settings first.";
            return row;
        }

        private void SelectAllEligible()
        {
            foreach (var row in Results)
            {
                row.Selected = row.Eligible && !row.AlreadyInjected;
            }
        }

        private void SelectNone()
        {
            foreach (var row in Results)
            {
                row.Selected = false;
            }
        }

        public async Task InjectSelectedAsync()
        {
            if (Busy) return;

            var settings = plugin.Settings.Settings;

            var targets = Results.Where(r => r.Selected && r.Eligible && !r.AlreadyInjected).ToList();
            if (targets.Count == 0)
            {
                PlayniteApi.Dialogs.ShowMessage(
                    "No eligible games selected. Tick the games you want, or use \"Select all eligible\".",
                    "DXVK Manager");
                return;
            }

            // DirectX 7 games (ddraw.dll) come from D7VK, everything else from the standard DXVK build.
            var d7vkFolder = settings.GetFolderForVariant(DxvkVariant.D7vk);
            var needsDxvk = targets.Any(r => r.SuggestedModules != DxvkModule.DDraw);
            if (needsDxvk && !DxvkLocalSource.TryValidate(settings.DxvkFolderPath, out var folderError))
            {
                PlayniteApi.Dialogs.ShowMessage(folderError, "DXVK Manager");
                return;
            }

            Busy = true;
            var label = needsDxvk ? DxvkLocalSource.GetDisplayLabel(settings.DxvkFolderPath) : null;
            int successCount = 0, failCount = 0;

            foreach (var row in targets)
            {
                row.StatusText = "Injecting...";
                var targetDir = string.IsNullOrEmpty(row.ExePath) ? null : Path.GetDirectoryName(row.ExePath);
                if (string.IsNullOrEmpty(targetDir))
                {
                    row.StatusText = "Couldn't determine the executable's folder.";
                    failCount++;
                    continue;
                }
                try
                {
                    var d7vkOnly = row.SuggestedModules == DxvkModule.DDraw;
                    var buildFolder = d7vkOnly ? d7vkFolder : settings.DxvkFolderPath;
                    var buildVariant = d7vkOnly ? DxvkVariant.D7vk : DxvkVariant.Standard;
                    var rowLabel = d7vkOnly ? DxvkLocalSource.GetDisplayLabel(d7vkFolder) : label;
                    if (d7vkOnly && !DxvkLocalSource.TryValidate(d7vkFolder, out var d7Err))
                        throw new InvalidOperationException("D7VK isn't installed (needed for DirectX 7 games). " + d7Err);

                    var config = await Task.Run(() => injection.Inject(
                        targetDir, buildFolder, row.Architecture,
                        row.SuggestedModules, buildVariant, rowLabel, row.GameName, d7vkFolder));

                    plugin.ConfigStore.Save(row.GameId, config);
                    row.AlreadyInjected = true;
                    row.Selected = false;
                    row.StatusText = $"DXVK ({config.InstalledVersion}) injected ({row.Architecture}).";
                    if (!string.IsNullOrWhiteSpace(config.ConfigProfileStatus))
                        row.StatusText += " " + config.ConfigProfileStatus;
                    if (!string.IsNullOrWhiteSpace(config.AutoClearedNote))
                    {
                        var game = PlayniteApi.Database.Games.Get(row.GameId);
                        var reshadeMsg = plugin.TryReinstallReshadeAsVulkanLayer(game);
                        if (!string.IsNullOrWhiteSpace(reshadeMsg))
                            row.StatusText += " " + reshadeMsg;
                        else
                            row.StatusText += " " + config.AutoClearedNote;
                    }
                    successCount++;
                }
                catch (Exception ex)
                {
                    row.StatusText = $"Injection failed: {ex.Message}";
                    failCount++;
                }
            }

            SummaryText = $"Bulk inject finished: {successCount} succeeded, {failCount} failed.";
            Busy = false;
        }
    }
}
