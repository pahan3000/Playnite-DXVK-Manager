using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Playnite.SDK;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    public class VariantOption
    {
        public string Label { get; set; }
        public DxvkVariant Variant { get; set; }
    }

    /// <summary>Progress of a download/install for one DXVK build, bound by the settings page.</summary>
    public class InstallState : ObservableObject
    {
        private bool busy;
        public bool Busy { get => busy; set => SetValue(ref busy, value); }

        private double progress;
        /// <summary>0–100.</summary>
        public double Progress { get => progress; set => SetValue(ref progress, value); }
    }

    public class DxvkManagerSettingsViewModel : ObservableObject, ISettings
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly DxvkManagerPlugin plugin;

        public InstallState DxvkInstall { get; } = new InstallState();
        public InstallState GplAsyncInstall { get; } = new InstallState();
        public InstallState LowLatencyInstall { get; } = new InstallState();
        public InstallState GplAllInstall { get; } = new InstallState();
        public InstallState D7vkInstall { get; } = new InstallState();

        private InstallState StateFor(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync: return GplAsyncInstall;
                case DxvkVariant.LowLatency: return LowLatencyInstall;
                case DxvkVariant.GplAll: return GplAllInstall;
                case DxvkVariant.D7vk: return D7vkInstall;
                default: return DxvkInstall;
            }
        }
        private DxvkManagerSettings editingBackup;

        private DxvkManagerSettings settings;
        public DxvkManagerSettings Settings
        {
            get => settings;
            set => SetValue(ref settings, value);
        }

        /// <summary>
        /// Display path for the standard DXVK install (saved path, or extension data /DXVK).
        /// </summary>
        public string DisplayDxvkFolderPath
        {
            get
            {
                var path = Settings?.DxvkFolderPath;
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
                return DxvkInstaller.DefaultFolder(DxvkVariant.Standard, plugin.GetPluginUserDataPath());
            }
        }

        /// <summary>
        /// Display path for DXVK gplasync (saved path, or extension data /DXVK/DXVK gplasync).
        /// </summary>
        public string EffectiveGplAsyncFolderPath
        {
            get
            {
                var path = Settings?.GetFolderForVariant(DxvkVariant.GplAsync);
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
                return DxvkInstaller.DefaultFolder(DxvkVariant.GplAsync, plugin.GetPluginUserDataPath());
            }
        }

        /// <summary>
        /// Display path for DXVK low latency (saved path, or extension data /DXVK/DXVK low latency).
        /// </summary>
        public string EffectiveLowLatencyFolderPath
        {
            get
            {
                var path = Settings?.GetFolderForVariant(DxvkVariant.LowLatency);
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
                return DxvkInstaller.DefaultFolder(DxvkVariant.LowLatency, plugin.GetPluginUserDataPath());
            }
        }

        /// <summary>
        /// Display path for GPLAsync Low Latency (Recommended) (saved path, or extension data /DXVK/DXVK gplall).
        /// </summary>
        public string EffectiveGplAllFolderPath
        {
            get
            {
                var path = Settings?.GetFolderForVariant(DxvkVariant.GplAll);
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
                return DxvkInstaller.DefaultFolder(DxvkVariant.GplAll, plugin.GetPluginUserDataPath());
            }
        }

        /// <summary>Display path for D7VK (saved path, or extension data /DXVK/D7VK).</summary>
        public string EffectiveD7vkFolderPath
        {
            get
            {
                var path = Settings?.GetFolderForVariant(DxvkVariant.D7vk);
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
                return DxvkInstaller.DefaultFolder(DxvkVariant.D7vk, plugin.GetPluginUserDataPath());
            }
        }

        public List<VariantOption> VariantOptions { get; } = new List<VariantOption>
        {
            new VariantOption { Label = "DXVK (standard)", Variant = DxvkVariant.Standard },
            new VariantOption { Label = "DXVK gplasync", Variant = DxvkVariant.GplAsync },
            new VariantOption { Label = "DXVK low latency", Variant = DxvkVariant.LowLatency },
            new VariantOption { Label = "GPLAsync Low Latency (Recommended)", Variant = DxvkVariant.GplAll },
        };

        /// <summary>
        /// Builds offered as the default: the installed ones (plus the current default, marked
        /// "not installed", if it was removed). Rebuilt by <see cref="RefreshFolderStatus"/>.
        /// </summary>
        public ObservableCollection<VariantOption> InstalledVariantOptions { get; } =
            new ObservableCollection<VariantOption>();

        public bool IsBuildInstalled(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync: return GplAsyncBuildInstalled;
                case DxvkVariant.LowLatency: return LowLatencyBuildInstalled;
                case DxvkVariant.GplAll: return GplAllBuildInstalled;
                case DxvkVariant.D7vk: return D7vkBuildInstalled;
                default: return StandardBuildInstalled;
            }
        }

        private void RebuildInstalledVariantOptions()
        {
            var wanted = new List<VariantOption>();
            foreach (var option in VariantOptions)
            {
                if (IsBuildInstalled(option.Variant))
                    wanted.Add(option);
                else if (Settings != null && option.Variant == Settings.DefaultVariant)
                    wanted.Add(new VariantOption { Label = option.Label + " (not installed)", Variant = option.Variant });
            }

            InstalledVariantOptions.Clear();
            foreach (var option in wanted)
                InstalledVariantOptions.Add(option);
            OnPropertyChanged(nameof(SelectedDefaultVariant));
        }

        public VariantOption SelectedDefaultVariant
        {
            get => InstalledVariantOptions.FirstOrDefault(v => v.Variant == Settings.DefaultVariant);
            set
            {
                if (value == null) return;
                Settings.DefaultVariant = value.Variant;
                OnPropertyChanged(nameof(SelectedDefaultVariant));
                RefreshGlobalButtonLabels();
            }
        }

        private string dxvkFolderStatusText;
        public string DxvkFolderStatusText
        {
            get => dxvkFolderStatusText;
            set => SetValue(ref dxvkFolderStatusText, value);
        }

        private string gplAsyncFolderStatusText;
        public string GplAsyncFolderStatusText
        {
            get => gplAsyncFolderStatusText;
            set => SetValue(ref gplAsyncFolderStatusText, value);
        }

        private string dxvkInstallButtonText = "Install";
        public string DxvkInstallButtonText
        {
            get => dxvkInstallButtonText;
            set
            {
                if (SetValue(ref dxvkInstallButtonText, value))
                    OnPropertyChanged(nameof(StandardBuildInstalled));
            }
        }
        public bool StandardBuildInstalled => string.Equals(DxvkInstallButtonText, "Update", StringComparison.OrdinalIgnoreCase);

        private string gplAsyncInstallButtonText = "Install";
        public string GplAsyncInstallButtonText
        {
            get => gplAsyncInstallButtonText;
            set
            {
                if (SetValue(ref gplAsyncInstallButtonText, value))
                    OnPropertyChanged(nameof(GplAsyncBuildInstalled));
            }
        }
        public bool GplAsyncBuildInstalled => string.Equals(GplAsyncInstallButtonText, "Update", StringComparison.OrdinalIgnoreCase);

        private string lowLatencyFolderStatusText;
        public string LowLatencyFolderStatusText
        {
            get => lowLatencyFolderStatusText;
            set => SetValue(ref lowLatencyFolderStatusText, value);
        }

        private bool lowLatencyBuildInstalled;
        public bool LowLatencyBuildInstalled
        {
            get => lowLatencyBuildInstalled;
            private set => SetValue(ref lowLatencyBuildInstalled, value);
        }

        private string gplAllFolderStatusText;
        public string GplAllFolderStatusText
        {
            get => gplAllFolderStatusText;
            set => SetValue(ref gplAllFolderStatusText, value);
        }

        private bool gplAllBuildInstalled;
        public bool GplAllBuildInstalled
        {
            get => gplAllBuildInstalled;
            private set => SetValue(ref gplAllBuildInstalled, value);
        }

        private string d7vkFolderStatusText;
        public string D7vkFolderStatusText
        {
            get => d7vkFolderStatusText;
            set => SetValue(ref d7vkFolderStatusText, value);
        }

        private bool d7vkBuildInstalled;
        public bool D7vkBuildInstalled
        {
            get => d7vkBuildInstalled;
            private set => SetValue(ref d7vkBuildInstalled, value);
        }

        private string dxvkUseAsGlobalButtonText = "Use as global";
        public string DxvkUseAsGlobalButtonText
        {
            get => dxvkUseAsGlobalButtonText;
            set => SetValue(ref dxvkUseAsGlobalButtonText, value);
        }

        private string gplAsyncUseAsGlobalButtonText = "Use as global";
        public string GplAsyncUseAsGlobalButtonText
        {
            get => gplAsyncUseAsGlobalButtonText;
            set => SetValue(ref gplAsyncUseAsGlobalButtonText, value);
        }

        public DxvkManagerSettingsViewModel(DxvkManagerPlugin plugin)
        {
            this.plugin = plugin;
            var saved = plugin.LoadPluginSettings<DxvkManagerSettings>();
            Settings = saved ?? new DxvkManagerSettings();
            // The unified selector no longer offers scheduled silent installs.
            // Keep their saved check cadence, but make those modes check-only.
            if (Settings.SilentUpdates && Settings.UpdateCheck != DxvkManagerSettings.UpdateCheckFrequency.OnLaunch)
                Settings.SilentUpdates = false;
            // Migrate: old single path → standard
            if (string.IsNullOrEmpty(Settings.DxvkFolderPath) && !string.IsNullOrEmpty(saved?.DxvkFolderPath))
                Settings.DxvkFolderPath = saved.DxvkFolderPath;
            MigrateLegacyBuildFolders();
            MigrateStandardIntoDedicatedFolder();
            RefreshFolderStatus();
        }

        /// <summary>
        /// Older versions kept the standard build directly in {data}/DXVK, with gplasync nested inside it.
        /// The standard build now has its own folder, {data}/DXVK/DXVK, next to {data}/DXVK/DXVK gplasync.
        /// Moves the files over (the gplasync folder is already in the right place) and repoints the setting.
        /// Safe to run on every start; a folder the user picked themselves is never touched.
        /// </summary>
        private void MigrateStandardIntoDedicatedFolder()
        {
            try
            {
                var pluginData = plugin.GetPluginUserDataPath();
                if (string.IsNullOrWhiteSpace(pluginData)) return;

                var root = Path.Combine(pluginData, "DXVK");
                var dedicated = DxvkInstaller.DefaultFolder(DxvkVariant.Standard, pluginData);
                var usesDefault = string.IsNullOrWhiteSpace(Settings.DxvkFolderPath) ||
                                  PathsEqual(Settings.DxvkFolderPath, root);
                if (!usesDefault) return;

                if (Directory.Exists(root) &&
                    DxvkLocalSource.TryValidate(root, out _) &&
                    !DxvkLocalSource.TryValidate(dedicated, out _))
                {
                    Directory.CreateDirectory(dedicated);
                    foreach (var entry in Directory.GetFileSystemEntries(root))
                    {
                        var name = Path.GetFileName(entry);
                        if (string.Equals(name, "DXVK gplasync", StringComparison.OrdinalIgnoreCase) ||
                            PathsEqual(entry, dedicated))
                            continue;

                        var dest = Path.Combine(dedicated, name);
                        if (Directory.Exists(entry))
                        {
                            if (!Directory.Exists(dest)) Directory.Move(entry, dest);
                        }
                        else if (!File.Exists(dest))
                        {
                            File.Move(entry, dest);
                        }
                    }
                }

                if (PathsEqual(Settings.DxvkFolderPath, root))
                {
                    Settings.DxvkFolderPath = dedicated;
                    try { plugin.SavePluginSettings(Settings); }
                    catch (Exception ex) { logger.Warn(ex, "DXVK Manager: couldn't save settings after moving the standard build"); }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "DXVK Manager: could not move the standard build into its own folder");
            }
        }

        private void MigrateLegacyBuildFolders()
        {
            var pluginData = plugin.GetPluginUserDataPath();
            if (string.IsNullOrWhiteSpace(pluginData)) return;

            var oldStandard = Path.Combine(pluginData, "dxvk");
            var standard = Path.Combine(pluginData, "DXVK");
            NormalizeDefaultFolderCase(oldStandard, standard);
            if (PathsEqual(Settings.DxvkFolderPath, oldStandard))
                Settings.DxvkFolderPath = standard;

            var standardIsDefault = string.IsNullOrWhiteSpace(Settings.DxvkFolderPath) ||
                                    PathsEqual(Settings.DxvkFolderPath, standard);
            var standardFolder = string.IsNullOrWhiteSpace(Settings.DxvkFolderPath)
                ? standard
                : Settings.DxvkFolderPath;
            var oldGplAsync = Path.Combine(standardFolder, "gplasync");
            var newGplAsync = Path.Combine(standardFolder, "DXVK gplasync");
            var oldDefaultGplAsync = Path.Combine(oldStandard, "gplasync");
            var configuredPath = Settings.GplAsyncFolderPath;
            var isLegacyPath = PathsEqual(configuredPath, oldGplAsync) ||
                               (standardIsDefault && PathsEqual(configuredPath, oldDefaultGplAsync));
            var wasUsingDefault = string.IsNullOrWhiteSpace(configuredPath) &&
                                   (Directory.Exists(oldGplAsync) ||
                                    (standardIsDefault && Directory.Exists(oldDefaultGplAsync)));
            if (!isLegacyPath && !wasUsingDefault) return;

            try
            {
                if (Directory.Exists(oldGplAsync) && !Directory.Exists(newGplAsync))
                {
                    Directory.Move(oldGplAsync, newGplAsync);
                    Settings.GplAsyncFolderPath = newGplAsync;
                }
                else if (!Directory.Exists(oldGplAsync))
                {
                    Settings.GplAsyncFolderPath = newGplAsync;
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "DXVK Manager: could not migrate the old gplasync folder");
            }
        }

        private static bool PathsEqual(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
            try
            {
                var a = Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var b = Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void NormalizeDefaultFolderCase(string oldPath, string newPath)
        {
            if (string.Equals(oldPath, newPath, StringComparison.Ordinal) ||
                !PathsEqual(oldPath, newPath) ||
                !Directory.Exists(oldPath))
                return;

            var tempPath = oldPath + ".rename-" + Guid.NewGuid().ToString("N");
            try
            {
                Directory.Move(oldPath, tempPath);
                Directory.Move(tempPath, newPath);
            }
            catch (Exception ex)
            {
                try
                {
                    if (Directory.Exists(tempPath) && !Directory.Exists(oldPath))
                        Directory.Move(tempPath, oldPath);
                }
                catch { }
                logger.Warn(ex, "DXVK Manager: could not normalize the DXVK folder name");
            }
        }

        /// <summary>Set by the last install: did it put new files on disk, and the sentence describing the outcome.</summary>
        public bool LastInstallChanged { get; private set; }
        public string LastInstallSummary { get; private set; }

        private bool hasAvailableUpdates;
        public bool HasAvailableUpdates
        {
            get => hasAvailableUpdates;
            set => SetValue(ref hasAvailableUpdates, value);
        }

        public List<string> AutomaticUpdateChoices { get; } = new List<string>
        {
            "Check on launch",
            "Check weekly",
            "Check monthly",
            "Check and install on launch",
            "Never"
        };

        public string SelectedAutomaticUpdate
        {
            get
            {
                if (Settings.SilentUpdates)
                {
                    if (Settings.UpdateCheck == DxvkManagerSettings.UpdateCheckFrequency.OnLaunch)
                        return "Check and install on launch";
                }

                if (Settings.InstallUpdatesOnLaunch) return "Check and install on launch";
                switch (Settings.UpdateCheck)
                {
                    case DxvkManagerSettings.UpdateCheckFrequency.OnLaunch: return "Check on launch";
                    case DxvkManagerSettings.UpdateCheckFrequency.Weekly: return "Check weekly";
                    case DxvkManagerSettings.UpdateCheckFrequency.Monthly: return "Check monthly";
                    default: return "Never";
                }
            }
            set
            {
                var choice = value ?? "Never";
                var install = choice.StartsWith("Check and install", StringComparison.OrdinalIgnoreCase);
                DxvkManagerSettings.UpdateCheckFrequency frequency;
                if (choice.IndexOf("weekly", StringComparison.OrdinalIgnoreCase) >= 0)
                    frequency = DxvkManagerSettings.UpdateCheckFrequency.Weekly;
                else if (choice.IndexOf("monthly", StringComparison.OrdinalIgnoreCase) >= 0)
                    frequency = DxvkManagerSettings.UpdateCheckFrequency.Monthly;
                else if (choice.IndexOf("launch", StringComparison.OrdinalIgnoreCase) >= 0)
                    frequency = DxvkManagerSettings.UpdateCheckFrequency.OnLaunch;
                else
                    frequency = DxvkManagerSettings.UpdateCheckFrequency.Never;

                Settings.UpdateCheck = frequency;
                Settings.InstallUpdatesOnLaunch = false;
                Settings.SilentUpdates = install;
                Settings.AutoUpdateInjectedGames = install;
                OnPropertyChanged(nameof(SelectedAutomaticUpdate));
            }
        }

        private string updateStatusText;
        public string UpdateStatusText
        {
            get => updateStatusText;
            set => SetValue(ref updateStatusText, value);
        }

        public ICommand CheckManagedUpdatesCommand => new RelayCommand(async () =>
        {
            HasAvailableUpdates = false;
            UpdateStatusText = "Checking installed components…";
            var result = await plugin.RunManagedUpdatesAsync(false);
            HasAvailableUpdates = ContainsConfirmedUpdate(result);
            UpdateStatusText = string.IsNullOrWhiteSpace(result) ? "No updates found." : result;
        });
        public ICommand UpdateManagedComponentsCommand => new RelayCommand(async () =>
        {
            if (!HasAvailableUpdates) return;
            HasAvailableUpdates = false;
            Settings.AutoUpdateInjectedGames = true;
            UpdateStatusText = "Updating installed components…";
            var result = await plugin.RunManagedUpdatesAsync(true);
            UpdateStatusText = string.IsNullOrWhiteSpace(result) ? "No updates needed." : result;
        });

        private static bool ContainsConfirmedUpdate(string summary)
        {
            return !string.IsNullOrWhiteSpace(summary) &&
                summary.IndexOf("update available:", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public ICommand UpdateInjectedGamesCommand => new RelayCommand(() =>
        {
            UpdateStatusText = plugin.UpdateInjectedGames(DxvkVariant.Standard) + " " + plugin.UpdateInjectedGames(DxvkVariant.GplAsync) + " " + plugin.UpdateInjectedGames(DxvkVariant.LowLatency) + " " + plugin.UpdateInjectedGames(DxvkVariant.GplAll) + " " + plugin.UpdateInjectedGames(DxvkVariant.D7vk);
        });

        /// <summary>Opens the folder holding Playnite's logs, with extensions.log selected when it exists.</summary>
        public ICommand OpenLogCommand => new RelayCommand(() =>
        {
            try
            {
                var dir = plugin.PlayniteApi?.Paths?.ConfigurationPath;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                var log = Path.Combine(dir, "extensions.log");
                System.Diagnostics.Process.Start("explorer.exe", File.Exists(log) ? "/select,\"" + log + "\"" : "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "DXVK Manager: could not open the Playnite log folder");
            }
        });

        // ---- Download / install progress (shared by both builds, like ReShade Manager) ----------
        private bool actionBusy;
        public bool ActionBusy
        {
            get => actionBusy;
            private set
            {
                if (SetValue(ref actionBusy, value))
                {
                    OnPropertyChanged(nameof(ActionIdle));
                    OnPropertyChanged(nameof(ProgressVisibility));
                }
            }
        }

        public bool ActionIdle => !ActionBusy;

        public Visibility ProgressVisibility => ActionBusy ? Visibility.Visible : Visibility.Collapsed;

        private string actionStatusText;
        public string ActionStatusText
        {
            get => actionStatusText;
            set => SetValue(ref actionStatusText, value);
        }

        private double progressValue;
        public double ProgressValue
        {
            get => progressValue;
            set => SetValue(ref progressValue, value);
        }

        private bool progressIndeterminate = true;
        public bool ProgressIndeterminate
        {
            get => progressIndeterminate;
            set => SetValue(ref progressIndeterminate, value);
        }

        public string StandardBuildVersionText =>
            StandardBuildInstalled ? DxvkLocalSource.GetDisplayLabel(DisplayDxvkFolderPath) : null;
        public string GplAsyncBuildVersionText =>
            GplAsyncBuildInstalled ? DxvkLocalSource.GetDisplayLabel(EffectiveGplAsyncFolderPath) : null;
        public string LowLatencyBuildVersionText =>
            LowLatencyBuildInstalled ? DxvkLocalSource.GetDisplayLabel(EffectiveLowLatencyFolderPath) : null;
        public string GplAllBuildVersionText =>
            GplAllBuildInstalled ? DxvkLocalSource.GetDisplayLabel(EffectiveGplAllFolderPath) : null;
        public string D7vkBuildVersionText =>
            D7vkBuildInstalled ? DxvkLocalSource.GetDisplayLabel(EffectiveD7vkFolderPath) : null;
        public bool NothingInstalledAtAll => NoInstalledBuilds && !D7vkBuildInstalled;
        public bool NoInstalledBuilds => !(StandardBuildInstalled || GplAsyncBuildInstalled || LowLatencyBuildInstalled || GplAllBuildInstalled);

        public ICommand DownloadLatestCommand =>
            new RelayCommand(async () => await DownloadAsync(DxvkVariant.Standard));
        public ICommand DownloadLatestGplAsyncCommand =>
            new RelayCommand(async () => await DownloadAsync(DxvkVariant.GplAsync));

        public ICommand DownloadLatestLowLatencyCommand =>
            new RelayCommand(async () => await DownloadAsync(DxvkVariant.LowLatency));
        public ICommand DownloadLatestGplAllCommand =>
            new RelayCommand(async () => await DownloadAsync(DxvkVariant.GplAll));
        public ICommand DownloadLatestD7vkCommand =>
            new RelayCommand(async () => await DownloadAsync(DxvkVariant.D7vk));

        public ICommand RemoveStandardBuildCommand => new RelayCommand(() => RemoveBuild(DxvkVariant.Standard));
        public ICommand RemoveGplAsyncBuildCommand => new RelayCommand(() => RemoveBuild(DxvkVariant.GplAsync));
        public ICommand RemoveLowLatencyBuildCommand => new RelayCommand(() => RemoveBuild(DxvkVariant.LowLatency));
        public ICommand RemoveGplAllBuildCommand => new RelayCommand(() => RemoveBuild(DxvkVariant.GplAll));
        public ICommand RemoveD7vkBuildCommand => new RelayCommand(() => RemoveBuild(DxvkVariant.D7vk));
        public ICommand OpenD7vkFolderCommand => new RelayCommand(() => OpenFolder(EffectiveD7vkFolderPath));

        /// <summary>Downloads and installs the newest build inside Playnite, showing status and progress on the page.</summary>
        private async Task DownloadAsync(DxvkVariant variant)
        {
            if (ActionBusy) return;
            ActionBusy = true;
            ProgressValue = 0;
            ProgressIndeterminate = true;
            ActionStatusText = "Checking for the latest release…";
            try
            {
                await InstallLatestAsync(variant, persist: false,
                    onStatus: text => ActionStatusText = text,
                    onProgress: percent =>
                    {
                        ProgressIndeterminate = false;
                        ProgressValue = percent;
                    });
            }
            catch (Exception ex)
            {
                ActionStatusText = "Failed: " + ex.Message;
            }
            finally
            {
                ActionBusy = false;
                RefreshFolderStatus();
            }
        }

        /// <summary>
        /// Removes an installed build after confirmation. Only the build itself (x32, x64 and the version
        /// marker) is deleted: dxvk.conf stays, and the gplasync folder that sits inside the standard
        /// folder by default is left alone. A folder the user pointed at by hand (not created by this
        /// extension) is never deleted from.
        /// </summary>
        private void RemoveBuild(DxvkVariant variant)
        {
            var name = DxvkInstaller.VariantName(variant);
            var installed = variant == DxvkVariant.GplAsync ? GplAsyncBuildInstalled
                          : variant == DxvkVariant.LowLatency ? LowLatencyBuildInstalled
                          : variant == DxvkVariant.GplAll ? GplAllBuildInstalled
                          : variant == DxvkVariant.D7vk ? D7vkBuildInstalled
                          : StandardBuildInstalled;
            if (ActionBusy || !installed) return;

            var answer = MessageBox.Show(
                "Remove the installed " + name + " build?\n\nGames it was already injected into keep their DLLs until you remove DXVK from them.",
                "DXVK Manager",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            try
            {
                var folder = variant == DxvkVariant.GplAsync ? EffectiveGplAsyncFolderPath
                           : variant == DxvkVariant.LowLatency ? EffectiveLowLatencyFolderPath
                           : variant == DxvkVariant.GplAll ? EffectiveGplAllFolderPath
                           : variant == DxvkVariant.D7vk ? EffectiveD7vkFolderPath
                           : DisplayDxvkFolderPath;
                if (!IsManagedFolder(folder))
                {
                    ActionStatusText = name + " is in a folder you picked yourself, so it was not deleted. Remove it from " + folder + " manually.";
                    return;
                }

                foreach (var sub in new[] { "x32", "x64" })
                {
                    var dir = Path.Combine(folder, sub);
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                }
                var marker = Path.Combine(folder, DxvkLocalSource.VersionMarkerFileName);
                if (File.Exists(marker)) File.Delete(marker);

                ActionStatusText = name + " removed.";
                RefreshFolderStatus();
            }
            catch (Exception ex)
            {
                logger.Error(ex, "DXVK Manager: remove failed");
                ActionStatusText = "Failed to remove " + name + ": " + ex.Message;
            }
        }

        /// <summary>True for a build this extension installed: it wrote a version marker, or it lives under the extension data folder.</summary>
        private bool IsManagedFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            if (DxvkLocalSource.ReadVersionMarker(folder) != null) return true;
            try
            {
                var data = Path.GetFullPath(plugin.GetPluginUserDataPath())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return Path.GetFullPath(folder).StartsWith(data, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public ICommand BrowseDxvkFolderCommand => new RelayCommand(BrowseDxvk);
        public ICommand BrowseGplAsyncFolderCommand => new RelayCommand(BrowseGplAsync);
        public ICommand OpenDxvkFolderCommand => new RelayCommand(() => OpenFolder(DisplayDxvkFolderPath));
        public ICommand OpenGplAsyncFolderCommand => new RelayCommand(() => OpenFolder(EffectiveGplAsyncFolderPath));
        public ICommand UseDxvkAsGlobalCommand => new RelayCommand(UseDxvkAsGlobal);
        public ICommand UseGplAsyncAsGlobalCommand => new RelayCommand(UseGplAsyncAsGlobal);
        public string StandardDxvkConfPath => ConfPathFor(DxvkVariant.Standard);
        public string GplAsyncDxvkConfPath => ConfPathFor(DxvkVariant.GplAsync);
        public string LowLatencyDxvkConfPath => ConfPathFor(DxvkVariant.LowLatency);
        public string GplAllDxvkConfPath => ConfPathFor(DxvkVariant.GplAll);

        public ICommand OpenLowLatencyFolderCommand => new RelayCommand(() => OpenFolder(EffectiveLowLatencyFolderPath));
        public ICommand OpenGplAllFolderCommand => new RelayCommand(() => OpenFolder(EffectiveGplAllFolderPath));

        public ICommand EditStandardDxvkConfCommand =>
            new RelayCommand(() => EditVariantDxvkConf(DxvkVariant.Standard));
        public ICommand EditStandardDxvkConfValuesCommand =>
            new RelayCommand(() => EditVariantDxvkConfValues(DxvkVariant.Standard));
        public ICommand OpenStandardDxvkConfFolderCommand =>
            new RelayCommand(() => OpenVariantDxvkConfFolder(DxvkVariant.Standard));
        public ICommand ResetStandardDxvkConfCommand =>
            new RelayCommand(() => ResetVariantDxvkConf(DxvkVariant.Standard));

        public ICommand EditGplAsyncDxvkConfCommand =>
            new RelayCommand(() => EditVariantDxvkConf(DxvkVariant.GplAsync));
        public ICommand EditGplAsyncDxvkConfValuesCommand =>
            new RelayCommand(() => EditVariantDxvkConfValues(DxvkVariant.GplAsync));
        public ICommand OpenGplAsyncDxvkConfFolderCommand =>
            new RelayCommand(() => OpenVariantDxvkConfFolder(DxvkVariant.GplAsync));
        public ICommand ResetGplAsyncDxvkConfCommand =>
            new RelayCommand(() => ResetVariantDxvkConf(DxvkVariant.GplAsync));

        public ICommand EditLowLatencyDxvkConfCommand =>
            new RelayCommand(() => EditVariantDxvkConf(DxvkVariant.LowLatency));
        public ICommand EditLowLatencyDxvkConfValuesCommand =>
            new RelayCommand(() => EditVariantDxvkConfValues(DxvkVariant.LowLatency));
        public ICommand OpenLowLatencyDxvkConfFolderCommand =>
            new RelayCommand(() => OpenVariantDxvkConfFolder(DxvkVariant.LowLatency));
        public ICommand ResetLowLatencyDxvkConfCommand =>
            new RelayCommand(() => ResetVariantDxvkConf(DxvkVariant.LowLatency));

        public ICommand EditGplAllDxvkConfCommand =>
            new RelayCommand(() => EditVariantDxvkConf(DxvkVariant.GplAll));
        public ICommand EditGplAllDxvkConfValuesCommand =>
            new RelayCommand(() => EditVariantDxvkConfValues(DxvkVariant.GplAll));
        public ICommand OpenGplAllDxvkConfFolderCommand =>
            new RelayCommand(() => OpenVariantDxvkConfFolder(DxvkVariant.GplAll));
        public ICommand ResetGplAllDxvkConfCommand =>
            new RelayCommand(() => ResetVariantDxvkConf(DxvkVariant.GplAll));

        /// <summary>Folder the given build lives in (the saved path, or the default under extension data).</summary>
        private string FolderFor(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync: return EffectiveGplAsyncFolderPath;
                case DxvkVariant.LowLatency: return EffectiveLowLatencyFolderPath;
                case DxvkVariant.GplAll: return EffectiveGplAllFolderPath;
                case DxvkVariant.D7vk: return EffectiveD7vkFolderPath;
                default: return DisplayDxvkFolderPath;
            }
        }

        private string ConfPathFor(DxvkVariant variant)
        {
            var folder = FolderFor(variant);
            return string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder, DxvkConf.FileName);
        }

        private static string ConfLabelFor(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync: return "DXVK gplasync";
                case DxvkVariant.LowLatency: return "DXVK low latency";
                case DxvkVariant.GplAll: return "GPLAsync Low Latency (Recommended)";
                default: return "Standard DXVK";
            }
        }

        private void NotifyConfPathChanged(DxvkVariant variant)
        {
            switch (variant)
            {
                case DxvkVariant.GplAsync: OnPropertyChanged(nameof(GplAsyncDxvkConfPath)); break;
                case DxvkVariant.LowLatency: OnPropertyChanged(nameof(LowLatencyDxvkConfPath)); break;
                case DxvkVariant.GplAll: OnPropertyChanged(nameof(GplAllDxvkConfPath)); break;
                default: OnPropertyChanged(nameof(StandardDxvkConfPath)); break;
            }
        }

        private void EditVariantDxvkConfValues(DxvkVariant variant)
        {
            try
            {
                var path = DxvkConf.EnsureVariantConfig(FolderFor(variant), variant);
                DxvkConfigEditor.Open(plugin, path, "DXVK Config Editor — " + ConfLabelFor(variant), variant);
                NotifyConfPathChanged(variant);
            }
            catch (Exception ex)
            {
                plugin.PlayniteApi.Dialogs.ShowErrorMessage(
                    "Could not edit dxvk.conf:\n" + ex.Message, "DXVK Manager");
            }
        }

        private void EditVariantDxvkConf(DxvkVariant variant)
        {
            try
            {
                var path = DxvkConf.EnsureVariantConfig(FolderFor(variant), variant);
                DxvkConf.OpenInEditor(path);
                NotifyConfPathChanged(variant);
            }
            catch (Exception ex)
            {
                plugin.PlayniteApi.Dialogs.ShowErrorMessage(
                    "Could not open dxvk.conf:\n" + ex.Message, "DXVK Manager");
            }
        }

        private void OpenVariantDxvkConfFolder(DxvkVariant variant)
        {
            try
            {
                var path = DxvkConf.EnsureVariantConfig(FolderFor(variant), variant);
                DxvkConf.OpenContainingFolder(path);
            }
            catch (Exception ex)
            {
                plugin.PlayniteApi.Dialogs.ShowErrorMessage(
                    "Could not open dxvk.conf folder:\n" + ex.Message, "DXVK Manager");
            }
        }

        private void ResetVariantDxvkConf(DxvkVariant variant)
        {
            var answer = MessageBox.Show(
                "Reset the " + ConfLabelFor(variant) + " config to its defaults?\n\n" +
                "The current file is kept as dxvk.conf.reset.bak. Games it was already copied into keep their own copy until you inject them again.",
                "DXVK Manager", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            try
            {
                DxvkConf.ResetVariantConfig(FolderFor(variant), variant);
                NotifyConfPathChanged(variant);
                ActionStatusText = ConfLabelFor(variant) + " config reset to defaults.";
            }
            catch (Exception ex)
            {
                plugin.PlayniteApi.Dialogs.ShowErrorMessage(
                    "Could not reset dxvk.conf:\n" + ex.Message, "DXVK Manager");
            }
        }

        private static void OpenFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (!Directory.Exists(path))
                {
                    var parent = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                        path = parent;
                    else
                        return;
                }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        public IPlayniteAPI GetPlayniteApi() => plugin.PlayniteApi;
        public void RefreshFolderStatusPublic() => RefreshFolderStatus();

        private void BrowseDxvk()
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;
            Settings.DxvkFolderPath = selected;
            // Keep DXVK gplasync in its named subfolder under the standard DXVK folder.
            Settings.GplAsyncFolderPath = Path.Combine(selected, "DXVK gplasync");
            OnPropertyChanged(nameof(EffectiveGplAsyncFolderPath));
            OnPropertyChanged(nameof(StandardDxvkConfPath));
            OnPropertyChanged(nameof(GplAsyncDxvkConfPath));
            RefreshFolderStatus();
        }

        private void BrowseGplAsync()
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;
            Settings.GplAsyncFolderPath = selected;
            OnPropertyChanged(nameof(GplAsyncDxvkConfPath));
            RefreshFolderStatus();
        }

        private void UseDxvkAsGlobal()
        {
            Settings.DefaultVariant = DxvkVariant.Standard;
            OnPropertyChanged(nameof(SelectedDefaultVariant));
            RefreshGlobalButtonLabels();
        }

        private void UseGplAsyncAsGlobal()
        {
            Settings.DefaultVariant = DxvkVariant.GplAsync;
            OnPropertyChanged(nameof(SelectedDefaultVariant));
            RefreshGlobalButtonLabels();
        }

        private void RefreshGlobalButtonLabels()
        {
            var isStd = Settings.DefaultVariant == DxvkVariant.Standard;
            DxvkUseAsGlobalButtonText = isStd ? "Global ✓" : "Use as global";
            GplAsyncUseAsGlobalButtonText = isStd ? "Use as global" : "Global ✓";
        }

        private void RefreshFolderStatus()
        {
            // Always resolve (empty path → plugin default under user data) so a build installed
            // into the default location shows as installed even when the path field is blank.
            OnPropertyChanged(nameof(DisplayDxvkFolderPath));
            OnPropertyChanged(nameof(EffectiveGplAsyncFolderPath));
            OnPropertyChanged(nameof(EffectiveLowLatencyFolderPath));
            OnPropertyChanged(nameof(EffectiveGplAllFolderPath));
            OnPropertyChanged(nameof(EffectiveD7vkFolderPath));
            OnPropertyChanged(nameof(StandardDxvkConfPath));
            OnPropertyChanged(nameof(GplAsyncDxvkConfPath));
            OnPropertyChanged(nameof(LowLatencyDxvkConfPath));
            OnPropertyChanged(nameof(GplAllDxvkConfPath));

            var dxvkPath = DisplayDxvkFolderPath;
            if (string.IsNullOrEmpty(dxvkPath) || !Directory.Exists(dxvkPath))
            {
                DxvkFolderStatusText = "DXVK: not installed.";
                DxvkInstallButtonText = "Install";
            }
            else if (DxvkLocalSource.TryValidate(dxvkPath, out var err1))
            {
                DxvkFolderStatusText = "DXVK: installed. " + DescribeValidFolder(dxvkPath);
                DxvkInstallButtonText = "Update";
            }
            else
            {
                DxvkFolderStatusText = "DXVK: not installed. " + err1;
                DxvkInstallButtonText = "Install";
            }

            var gplPath = EffectiveGplAsyncFolderPath;
            if (string.IsNullOrEmpty(gplPath) || !Directory.Exists(gplPath))
            {
                GplAsyncFolderStatusText = "DXVK gplasync: not installed.";
                GplAsyncInstallButtonText = "Install";
            }
            else if (DxvkLocalSource.TryValidate(gplPath, out var err2))
            {
                GplAsyncFolderStatusText = "DXVK gplasync: installed. " + DescribeValidFolder(gplPath);
                GplAsyncInstallButtonText = "Update";
            }
            else
            {
                GplAsyncFolderStatusText = "DXVK gplasync: not installed. " + err2;
                GplAsyncInstallButtonText = "Install";
            }

            var llPath = EffectiveLowLatencyFolderPath;
            if (string.IsNullOrEmpty(llPath) || !Directory.Exists(llPath))
            {
                LowLatencyFolderStatusText = "DXVK low latency: not installed.";
                LowLatencyBuildInstalled = false;
            }
            else if (DxvkLocalSource.TryValidate(llPath, out var err3))
            {
                LowLatencyFolderStatusText = "DXVK low latency: installed. " + DescribeValidFolder(llPath);
                LowLatencyBuildInstalled = true;
            }
            else
            {
                LowLatencyFolderStatusText = "DXVK low latency: not installed. " + err3;
                LowLatencyBuildInstalled = false;
            }

            var gaPath = EffectiveGplAllFolderPath;
            if (string.IsNullOrEmpty(gaPath) || !Directory.Exists(gaPath))
            {
                GplAllFolderStatusText = "GPLAsync Low Latency (Recommended): not installed.";
                GplAllBuildInstalled = false;
            }
            else if (DxvkLocalSource.TryValidate(gaPath, out var err4))
            {
                GplAllFolderStatusText = "GPLAsync Low Latency (Recommended): installed. " + DescribeValidFolder(gaPath);
                GplAllBuildInstalled = true;
            }
            else
            {
                GplAllFolderStatusText = "GPLAsync Low Latency (Recommended): not installed. " + err4;
                GplAllBuildInstalled = false;
            }

            var d7Path = EffectiveD7vkFolderPath;
            if (string.IsNullOrEmpty(d7Path) || !Directory.Exists(d7Path))
            {
                D7vkFolderStatusText = "D7VK: not installed.";
                D7vkBuildInstalled = false;
            }
            else if (DxvkLocalSource.TryValidate(d7Path, out var err5))
            {
                D7vkFolderStatusText = "D7VK: installed. " + DescribeValidFolder(d7Path);
                D7vkBuildInstalled = true;
            }
            else
            {
                D7vkFolderStatusText = "D7VK: not installed. " + err5;
                D7vkBuildInstalled = false;
            }

            RefreshGlobalButtonLabels();
            OnPropertyChanged(nameof(D7vkBuildVersionText));
            OnPropertyChanged(nameof(LowLatencyBuildVersionText));
            OnPropertyChanged(nameof(GplAllBuildVersionText));
            OnPropertyChanged(nameof(StandardBuildVersionText));
            OnPropertyChanged(nameof(GplAsyncBuildVersionText));
            OnPropertyChanged(nameof(NoInstalledBuilds));
            OnPropertyChanged(nameof(NothingInstalledAtAll));
            RebuildInstalledVariantOptions();
        }

        private static string DescribeValidFolder(string folder)
        {
            var version = DxvkLocalSource.ReadVersionMarker(folder);
            return version == null
                ? "Looks good — x32/x64 found."
                : "Looks good — x32/x64 found. Installed: " + version;
        }

        private void SetFolderStatus(DxvkVariant variant, string text)
        {
            if (variant == DxvkVariant.GplAsync) GplAsyncFolderStatusText = text;
            else if (variant == DxvkVariant.LowLatency) LowLatencyFolderStatusText = text;
            else if (variant == DxvkVariant.GplAll) GplAllFolderStatusText = text;
            else if (variant == DxvkVariant.D7vk) D7vkFolderStatusText = text;
            else DxvkFolderStatusText = text;
        }

        private void ApplyInstalledFolder(DxvkVariant variant, string folder, bool persist)
        {
            if (variant == DxvkVariant.GplAsync)
            {
                Settings.GplAsyncFolderPath = folder;
            }
            else if (variant == DxvkVariant.LowLatency)
            {
                Settings.LowLatencyFolderPath = folder;
            }
            else if (variant == DxvkVariant.GplAll)
            {
                Settings.GplAllFolderPath = folder;
            }
            else if (variant == DxvkVariant.D7vk)
            {
                Settings.D7vkFolderPath = folder;
            }
            else
            {
                Settings.DxvkFolderPath = folder;
                // Keep its named subfolder under the standard build when using the old default layout.
                if (string.IsNullOrWhiteSpace(Settings.GplAsyncFolderPath) ||
                    PathsEqual(Settings.GplAsyncFolderPath, Path.Combine(folder, "gplasync")))
                {
                    Settings.GplAsyncFolderPath = DxvkInstaller.GplAsyncFolderFor(folder);
                }
            }
            OnPropertyChanged(nameof(DisplayDxvkFolderPath));
            OnPropertyChanged(nameof(EffectiveGplAsyncFolderPath));
            OnPropertyChanged(nameof(EffectiveLowLatencyFolderPath));
            OnPropertyChanged(nameof(EffectiveGplAllFolderPath));
            OnPropertyChanged(nameof(EffectiveD7vkFolderPath));
            if (variant != DxvkVariant.D7vk) // D7VK is just ddraw.dll: it has no dxvk.conf of its own
                DxvkConf.EnsureVariantConfig(folder, variant);
            OnPropertyChanged(nameof(StandardDxvkConfPath));
            OnPropertyChanged(nameof(GplAsyncDxvkConfPath));
            OnPropertyChanged(nameof(LowLatencyDxvkConfPath));
            OnPropertyChanged(nameof(GplAllDxvkConfPath));

            // Inside the F9 dialog the normal OK/Cancel flow saves settings (EndEdit). Outside it
            // (the per-game window) nothing else would, so persist right away.
            if (persist)
            {
                try { plugin.SavePluginSettings(Settings); }
                catch (Exception ex) { logger.Warn(ex, "DXVK Manager: couldn't save settings after install"); }
            }
            RefreshFolderStatus();
        }

        private static string DescribeFailure(Exception ex)
        {
            var root = ex.GetBaseException();
            var text = root.Message;
            if (root is System.Net.Http.HttpRequestException || root is System.Net.WebException ||
                root is TaskCanceledException || root is System.Net.Sockets.SocketException)
                text += " — check your internet connection, or use \"From file…\" with an archive you've downloaded.";
            return text;
        }

        /// <summary>
        /// Downloads the newest release of <paramref name="variant"/> and installs it, silently:
        /// no browser, no file or folder dialogs. When no folder is configured it goes into the
        /// plugin's own data folder. <paramref name="persist"/>: save settings immediately (true
        /// outside the F9 dialog, where nothing else would).
        /// </summary>
        public async Task<bool> InstallLatestAsync(DxvkVariant variant, bool persist, Action<string> onStatus = null, Action<double> onProgress = null)
        {
            var state = StateFor(variant);
            if (state.Busy) return false;

            void Say(string text)
            {
                SetFolderStatus(variant, text);
                onStatus?.Invoke(text);
            }

            state.Busy = true;
            state.Progress = 0;
            try
            {
                var target = DxvkInstaller.ResolveTargetFolder(
                    variant, Settings.GetFolderForVariant(variant), plugin.GetPluginUserDataPath());

                var result = await DxvkInstaller.InstallLatestAsync(
                    variant, target,
                    new Progress<string>(Say),
                    new Progress<double>(p => { state.Progress = p * 100; onProgress?.Invoke(p * 100); }));

                ApplyInstalledFolder(variant, target, persist);

                LastInstallChanged = !result.AlreadyUpToDate;
                if (result.AlreadyUpToDate)
                {
                    LastInstallSummary = $"Already up to date ({result.Label}).";
                }
                else
                {
                    var tail = " Re-inject a game to switch it to this version.";
                    if (Settings.AutoUpdateInjectedGames)
                    {
                        Say("Installed " + result.Label + ". Updating the games it is injected into…");
                        tail = " " + plugin.UpdateInjectedGames(variant);
                    }
                    LastInstallSummary = $"Installed {result.Label}" + (result.ChecksumVerified ? " (checksum verified)." : ".") + tail;
                }
                Say(LastInstallSummary);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error(ex, "DXVK Manager: install/update failed");
                Say("Install failed: " + DescribeFailure(ex));
                return false;
            }
            finally
            {
                state.Busy = false;
            }
        }

        /// <summary>Installs from a DXVK archive (.zip or .tar.gz) the user already has — works offline.</summary>
        public async Task<bool> InstallFromFileAsync(DxvkVariant variant, bool persist, Action<string> onStatus = null)
        {
            var state = StateFor(variant);
            if (state.Busy) return false;

            var archive = plugin.PlayniteApi.Dialogs.SelectFile("DXVK release archive|*.zip;*.tar.gz;*.tgz;*.7z|All files|*.*");
            if (string.IsNullOrEmpty(archive) || !File.Exists(archive)) return false;

            void Say(string text)
            {
                SetFolderStatus(variant, text);
                onStatus?.Invoke(text);
            }

            state.Busy = true;
            state.Progress = 0;
            try
            {
                var target = DxvkInstaller.ResolveTargetFolder(
                    variant, Settings.GetFolderForVariant(variant), plugin.GetPluginUserDataPath());

                Say("Installing from " + Path.GetFileName(archive) + "…");
                await Task.Run(() => DxvkInstaller.InstallFromArchive(archive, target));

                ApplyInstalledFolder(variant, target, persist);

                var installedLabel = DxvkLocalSource.ReadVersionMarker(target) ?? Path.GetFileName(archive);
                var fileTail = " Re-inject a game to switch it to this version.";
                if (Settings.AutoUpdateInjectedGames)
                {
                    Say("Installed " + installedLabel + ". Updating the games it is injected into…");
                    fileTail = " " + plugin.UpdateInjectedGames(variant);
                }
                LastInstallChanged = true;
                LastInstallSummary = "Installed " + installedLabel + "." + fileTail;
                Say(LastInstallSummary);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error(ex, "DXVK Manager: install from file failed");
                Say("Install failed: " + DescribeFailure(ex));
                return false;
            }
            finally
            {
                state.Busy = false;
            }
        }

        public void BeginEdit() => editingBackup = Settings.Clone();

        public void CancelEdit()
        {
            if (editingBackup != null)
            {
                Settings.CopyFrom(editingBackup);
                RefreshFolderStatus();
                OnPropertyChanged(nameof(SelectedDefaultVariant));
            }
        }

        public void EndEdit()
        {
            var before = editingBackup?.AutoInjectMask ?? 0;
            plugin.SavePluginSettings(Settings);
            // Turning a DirectX switch on also covers the games that are already installed.
            if ((Settings.AutoInjectMask & ~before) != 0) plugin.StartAutoInjectSweep(0);
        }

        public bool VerifySettings(out List<string> errors)
        {
            // DXVK builds are optional. A missing, empty, or stale install folder must not
            // block Playnite's shared Add-ons settings save when the user changes an
            // unrelated extension. Installation/injection commands validate the build at
            // the point where it is actually needed; this view reports absent builds in status.
            errors = new List<string>();
            RefreshFolderStatus();
            return true;
        }
    }
}
