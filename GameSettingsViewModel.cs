using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Playnite.SDK;
using Playnite.SDK.Models;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    /// <summary>
    /// One entry in the "DirectX version" fallback picker — a fixed API+architecture
    /// combo the user can force when PE-based auto-detection can't run (packed/obfuscated
    /// exe) or guesses wrong. The first entry (Api/Architecture both Unknown) is "Auto-detect",
    /// which clears any override and goes back to reading the exe's PE header.
    /// </summary>
    public class DxvkVersionPreset
    {
        public string Label { get; set; }
        public DxvkApiVersion Api { get; set; }
        public GameArchitecture Architecture { get; set; }

        public override string ToString() => Label; // ComboBox falls back to this without a DisplayMemberPath.
    }

    /// <summary>
    /// Backs the per-game DXVK window opened from the game right-click menu.
    /// Reads the DXVK folder from the plugin's global settings (F9) — there's no
    /// per-game download/version picker anymore, just Detect / Inject / Remove
    /// against whatever folder is configured globally.
    /// </summary>
    public class GameSettingsViewModel : ObservableObject
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly DxvkManagerPlugin plugin;
        private readonly DxvkInjectionService injection = new DxvkInjectionService();

        public IPlayniteAPI PlayniteApi => plugin.PlayniteApi;
        public DxvkManagerSettings PluginSettings => plugin.Settings.Settings;
        public Game SelectedGame { get; }

        private DxvkGameConfig dxvkConfig;
        public DxvkGameConfig DxvkConfig
        {
            get => dxvkConfig;
            set
            {
                if (SetValue(ref dxvkConfig, value))
                {
                    OnPropertyChanged(nameof(DxvkD3D9Enabled));
                    OnPropertyChanged(nameof(DxvkD3D10CoreEnabled));
                    OnPropertyChanged(nameof(DxvkD3D11Enabled));
                    OnPropertyChanged(nameof(DxvkDxgiEnabled));
                    OnPropertyChanged(nameof(SelectedPreset));
                    OnPropertyChanged(nameof(InjectButtonVisibility));
                    OnPropertyChanged(nameof(RemoveButtonVisibility));
                }
            }
        }

        private bool busy;
        public bool Busy { get => busy; set => SetValue(ref busy, value); }

        public System.Windows.Visibility InjectButtonVisibility =>
            DxvkConfig?.Enabled == true
                ? System.Windows.Visibility.Collapsed
                : System.Windows.Visibility.Visible;

        public System.Windows.Visibility RemoveButtonVisibility =>
            DxvkConfig?.Enabled == true
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        private string statusText;
        public string StatusText { get => statusText; set => SetValue(ref statusText, value); }

        private string detectedApiText = "Not detected yet.";
        public string DetectedApiText { get => detectedApiText; set => SetValue(ref detectedApiText, value); }

        private string detectionDetailsText;
        /// <summary>Which exe was inspected and the evidence behind the detected API, one line each.</summary>
        public string DetectionDetailsText { get => detectionDetailsText; set => SetValue(ref detectionDetailsText, value); }

        private string detectedArchitectureText = "Not detected yet.";
        public string DetectedArchitectureText { get => detectedArchitectureText; set => SetValue(ref detectedArchitectureText, value); }

        private DxvkModule lastDetectedModules;

        public List<VariantOption> VariantOptions { get; } = new List<VariantOption>
        {
            new VariantOption { Label = "DXVK (standard)", Variant = DxvkVariant.Standard },
            new VariantOption { Label = "DXVK gplasync", Variant = DxvkVariant.GplAsync },
            new VariantOption { Label = "DXVK low latency", Variant = DxvkVariant.LowLatency },
            new VariantOption { Label = "GPLAsync Low Latency (Recommended)", Variant = DxvkVariant.GplAll },
        };

        private VariantOption selectedVariant;
        public VariantOption SelectedVariant
        {
            get
            {
                if (selectedVariant == null)
                {
                    var v = DxvkConfig?.Variant ?? plugin.Settings.Settings.DefaultVariant;
                    selectedVariant = VariantOptions.Find(o => o.Variant == v) ?? VariantOptions[0];
                }
                return selectedVariant;
            }
            set
            {
                if (value == null) return;
                selectedVariant = value;
                OnPropertyChanged(nameof(SelectedVariant));
                OnPropertyChanged(nameof(SelectedVariantPath));
                OnPropertyChanged(nameof(DxvkFolderPath));
                if (DxvkConfig != null)
                {
                    // Already injected with another build: swap the DLLs right away.
                    if (DxvkConfig.Enabled && DxvkConfig.Variant != value.Variant)
                    {
                        _ = SwitchInjectedVariantAsync(value);
                        return;
                    }
                    DxvkConfig.Variant = value.Variant;
                    try { plugin.ConfigStore.Save(SelectedGame.Id, DxvkConfig); } catch { }
                }
            }
        }

        private void RevertVariantSelection(DxvkVariant previous)
        {
            selectedVariant = VariantOptions.Find(o => o.Variant == previous) ?? VariantOptions[0];
            OnPropertyChanged(nameof(SelectedVariant));
            OnPropertyChanged(nameof(SelectedVariantPath));
            OnPropertyChanged(nameof(DxvkFolderPath));
        }

        /// <summary>
        /// Changing the build of a game that already has DXVK: removes the previous build's DLLs and puts the
        /// new build's in straight away, so no separate re-inject is needed. The old DLLs are only removed once
        /// the new build is known to be installed; otherwise the selection goes back and nothing changes.
        /// </summary>
        private async Task SwitchInjectedVariantAsync(VariantOption target)
        {
            var previous = DxvkConfig.Variant;
            if (Busy)
            {
                StatusText = "Wait for the current action to finish before changing the build.";
                RevertVariantSelection(previous);
                return;
            }

            var folder = plugin.Settings.Settings.GetFolderForVariant(target.Variant);
            string folderErr = null;
            if (string.IsNullOrEmpty(folder) || !DxvkLocalSource.TryValidate(folder, out folderErr))
            {
                StatusText = (folderErr ?? target.Label + " is not installed.") + " The current build stays in place.";
                RevertVariantSelection(previous);
                return;
            }

            var gameDir = DxvkConfig.InjectedDirectory;
            if (string.IsNullOrEmpty(gameDir)) gameDir = ResolveConfDirectory();
            if (string.IsNullOrEmpty(gameDir))
            {
                StatusText = "Couldn't find the folder DXVK was injected into.";
                RevertVariantSelection(previous);
                return;
            }

            List<string> warnings;
            try
            {
                var config = DxvkConfig;
                warnings = await Task.Run(() => injection.Remove(gameDir, config));
            }
            catch (Exception ex)
            {
                StatusText = $"Couldn't remove the previous DXVK build: {ex.Message}";
                RevertVariantSelection(previous);
                return;
            }

            DxvkConfig.Variant = target.Variant;
            try { plugin.ConfigStore.Save(SelectedGame.Id, DxvkConfig); } catch { }
            OnPropertyChanged(nameof(InjectButtonVisibility));
            OnPropertyChanged(nameof(RemoveButtonVisibility));

            await InjectAsync();
            if (warnings.Count > 0) StatusText += " " + string.Join(" ", warnings);
        }

        public string SelectedVariantPath
        {
            get
            {
                var folder = plugin.Settings.Settings.GetFolderForVariant(SelectedVariant?.Variant ?? DxvkVariant.Standard);
                return string.IsNullOrEmpty(folder) ? "(folder not configured — open Add-ons settings)" : folder;
            }
        }

        public string DxvkFolderPath =>
            plugin.Settings.Settings.GetFolderForVariant(SelectedVariant?.Variant ?? plugin.Settings.Settings.DefaultVariant);

        /// <summary>
        /// Fallback presets for when PE-based auto-detection can't run at all (packed/
        /// obfuscated exe) or guesses wrong. "Auto-detect" clears any override. The rest are
        /// fixed DX9/10/11 x86/x64 combos — DX12 isn't offered since DXVK doesn't apply to it.
        /// </summary>
        public static readonly List<DxvkVersionPreset> VersionPresets = new List<DxvkVersionPreset>
        {
            new DxvkVersionPreset { Label = "Auto-detect", Api = DxvkApiVersion.Unknown, Architecture = GameArchitecture.Unknown },
            new DxvkVersionPreset { Label = "Direct3D 7 / DirectDraw (32-bit)", Api = DxvkApiVersion.D3D7, Architecture = GameArchitecture.X86 },
            new DxvkVersionPreset { Label = "Direct3D 8 (32-bit)", Api = DxvkApiVersion.D3D8, Architecture = GameArchitecture.X86 },
            new DxvkVersionPreset { Label = "Direct3D 9 (32-bit)", Api = DxvkApiVersion.D3D9, Architecture = GameArchitecture.X86 },
            new DxvkVersionPreset { Label = "Direct3D 9 (64-bit)", Api = DxvkApiVersion.D3D9, Architecture = GameArchitecture.X64 },
            new DxvkVersionPreset { Label = "Direct3D 10 (32-bit)", Api = DxvkApiVersion.D3D10, Architecture = GameArchitecture.X86 },
            new DxvkVersionPreset { Label = "Direct3D 10 (64-bit)", Api = DxvkApiVersion.D3D10, Architecture = GameArchitecture.X64 },
            new DxvkVersionPreset { Label = "Direct3D 11 (32-bit)", Api = DxvkApiVersion.D3D11, Architecture = GameArchitecture.X86 },
            new DxvkVersionPreset { Label = "Direct3D 11 (64-bit)", Api = DxvkApiVersion.D3D11, Architecture = GameArchitecture.X64 },
        };

        /// <summary>Instance wrapper so XAML's plain {Binding} (no x:Static) can use it as an ItemsSource.</summary>
        public List<DxvkVersionPreset> VersionPresetOptions => VersionPresets;

        /// <summary>
        /// Currently-selected preset, derived from DxvkConfig's ManualApiVersion/ManualArchitecture
        /// so it survives reopening the window. Picking anything other than "Auto-detect" stores
        /// the override on the config and immediately re-runs Detect() so the UI (detected text,
        /// module toggles) reflects the forced values without needing a real exe to read.
        /// </summary>
        public DxvkVersionPreset SelectedPreset
        {
            get
            {
                if (DxvkConfig == null) return VersionPresets[0];
                return VersionPresets.FirstOrDefault(p =>
                    p.Api == DxvkConfig.ManualApiVersion && p.Architecture == DxvkConfig.ManualArchitecture)
                    ?? VersionPresets[0];
            }
            set
            {
                if (value == null) return;

                DxvkConfig = DxvkConfig ?? new DxvkGameConfig
                {
                    ActiveModules = plugin.Settings.Settings.GetEnabledModuleMask(),
                    Variant = plugin.Settings.Settings.DefaultVariant
                };

                // Remember whether DXVK is already in the game and whether the preset really changes,
                // so a change can be applied to the injected DLLs straight away.
                bool reinject = DxvkConfig.Enabled &&
                    (DxvkConfig.ManualApiVersion != value.Api || DxvkConfig.ManualArchitecture != value.Architecture);

                DxvkConfig.ManualApiVersion = value.Api;
                DxvkConfig.ManualArchitecture = value.Architecture;
                OnPropertyChanged(nameof(SelectedPreset));

                if (SelectedGame != null)
                {
                    try
                    {
                        plugin.ConfigStore.Save(SelectedGame.Id, DxvkConfig);
                    }
                    catch (Exception ex)
                    {
                        StatusText = $"Couldn't save the DirectX version override: {ex.Message}";
                    }
                }

                if (reinject) _ = ReinjectAsync(true);
                else Detect();
            }
        }

        private bool reinjectRunning, reinjectQueued;

        /// <summary>
        /// Applies a changed preset or module selection to a game that already has DXVK, in this order:
        /// first all of DXVK's previous DLLs are removed, then only the ones the new setup needs are injected.
        /// Changes made while it is busy are folded into one more pass instead of racing each other.
        /// (This is not a user removal, so auto-inject stays allowed for the game.)
        /// </summary>
        private async Task ReinjectAsync(bool fromPreset)
        {
            if (reinjectRunning) { reinjectQueued = true; return; }
            reinjectRunning = true;
            try
            {
                do
                {
                    reinjectQueued = false;
                    await ReinjectOnceAsync(fromPreset);
                } while (reinjectQueued);
            }
            catch (Exception ex)
            {
                // Runs in the background: without this a failure would vanish without a trace.
                DxvkLog.Verbose("re-inject failed: " + ex);
                StatusText = $"Re-injecting DXVK failed: {ex.Message}";
                Busy = false;
            }
            finally { reinjectRunning = false; }
        }

        private async Task ReinjectOnceAsync(bool fromPreset)
        {
            if (Busy)
            {
                StatusText = "Another action is running - DXVK was not re-injected yet.";
                return;
            }

            var config = DxvkConfig;
            if (config == null || !config.Enabled) return;

            var gameDir = config.InjectedDirectory;
            if (string.IsNullOrEmpty(gameDir)) gameDir = ResolveConfDirectory();
            if (string.IsNullOrEmpty(gameDir))
            {
                StatusText = "Couldn't find the folder DXVK was injected into.";
                return;
            }

            // A manual preset names its modules itself; Auto-detect has to look at the game, which is only
            // reliable once the old DXVK DLLs are gone (they would otherwise be mistaken for the game's own).
            var manualPreset = fromPreset && config.ManualApiVersion != DxvkApiVersion.Unknown;
            var modules = manualPreset ? DxvkManagerPlugin.ModulesForApi(config.ManualApiVersion) : config.ActiveModules;
            if (!fromPreset && modules == DxvkModule.None)
            {
                StatusText = "Select at least one module - the current DLLs stay in place.";
                return;
            }

            // 1) remove the previous DXVK DLLs first
            List<string> warnings;
            List<string> before;
            try
            {
                before = await Task.Run(() => injection.FindDxvkDlls(gameDir));
                warnings = await Task.Run(() => injection.Remove(gameDir, config));
                plugin.ConfigStore.Save(SelectedGame.Id, config); // now recorded as not injected
            }
            catch (Exception ex)
            {
                StatusText = $"Couldn't remove the previous DXVK DLLs: {ex.Message}";
                return;
            }

            var leftover = await Task.Run(() => injection.FindDxvkDlls(gameDir));
            DxvkLog.Verbose($"re-inject '{SelectedGame.Name}': in {gameDir} removed [{string.Join(", ", before.Except(leftover))}], " +
                $"still there [{string.Join(", ", leftover)}]");
            if (leftover.Count > 0)
            {
                StatusText = "Couldn't remove " + string.Join(", ", leftover) + " (in use? close the game and try again) - nothing was injected.";
                return;
            }

            // 2) re-detect on the clean folder (refreshes the texts, and for Auto-detect decides the modules)
            if (fromPreset)
            {
                await DetectAsync(true);
                config = DxvkConfig ?? config;
                if (!manualPreset) modules = config.ActiveModules;
            }

            if (modules == DxvkModule.None)
            {
                StatusText = "The previous DXVK DLLs were removed; nothing DXVK-compatible was detected to inject.";
                OnPropertyChanged(nameof(InjectButtonVisibility));
                OnPropertyChanged(nameof(RemoveButtonVisibility));
                return;
            }

            // 3) inject only what the new setup needs
            config.ActiveModules = modules;
            DxvkConfig = config;
            try { plugin.ConfigStore.Save(SelectedGame.Id, config); } catch { }
            OnPropertyChanged(nameof(DxvkD3D9Enabled));
            OnPropertyChanged(nameof(DxvkD3D10CoreEnabled));
            OnPropertyChanged(nameof(DxvkD3D11Enabled));
            OnPropertyChanged(nameof(DxvkDxgiEnabled));
            OnPropertyChanged(nameof(InjectButtonVisibility));
            OnPropertyChanged(nameof(RemoveButtonVisibility));

            await InjectAsync();

            var now = await Task.Run(() => injection.FindDxvkDlls(gameDir));
            StatusText += $" Removed: {(before.Count > 0 ? string.Join(", ", before) : "nothing")}. Injected: {(now.Count > 0 ? string.Join(", ", now) : "nothing")}.";
            if (warnings.Count > 0) StatusText += " " + string.Join(" ", warnings);
        }

        public bool DxvkD3D9Enabled
        {
            get => DxvkConfig != null && (DxvkConfig.ActiveModules & DxvkModule.D3D9) != 0;
            set => ToggleModule(DxvkModule.D3D9, value);
        }

        public bool DxvkD3D10CoreEnabled
        {
            get => DxvkConfig != null && (DxvkConfig.ActiveModules & DxvkModule.D3D10Core) != 0;
            set => ToggleModule(DxvkModule.D3D10Core, value);
        }

        public bool DxvkD3D11Enabled
        {
            get => DxvkConfig != null && (DxvkConfig.ActiveModules & DxvkModule.D3D11) != 0;
            set => ToggleModule(DxvkModule.D3D11, value);
        }

        public bool DxvkDxgiEnabled
        {
            get => DxvkConfig != null && (DxvkConfig.ActiveModules & DxvkModule.Dxgi) != 0;
            set => ToggleModule(DxvkModule.Dxgi, value);
        }

        public GameSettingsViewModel(DxvkManagerPlugin plugin, Game game)
        {
            this.plugin = plugin;
            SelectedGame = game;
        }

        private void ToggleModule(DxvkModule module, bool enabled)
        {
            if (DxvkConfig == null) return;

            DxvkConfig.ActiveModules = enabled
                ? DxvkConfig.ActiveModules | module
                : DxvkConfig.ActiveModules & ~module;

            OnPropertyChanged(nameof(DxvkD3D9Enabled));
            OnPropertyChanged(nameof(DxvkD3D10CoreEnabled));
            OnPropertyChanged(nameof(DxvkD3D11Enabled));
            OnPropertyChanged(nameof(DxvkDxgiEnabled));

            // Already injected — re-inject immediately so flipping a checkbox takes
            // effect without a separate apply step.
            if (DxvkConfig.Enabled)
            {
                _ = ReinjectAsync(false);
            }
        }

        public ICommand InjectCommand => new RelayCommand(async () => await InjectAsync());
        public ICommand RemoveCommand => new RelayCommand(async () => await RemoveAsync());
        public ICommand DetectCommand => new RelayCommand(() => { _ = DetectAsync(true); });
        public ICommand BrowseExeCommand => new RelayCommand(BrowseExe);
        public ICommand CloseCommand => new RelayCommand(() => CloseRequested?.Invoke());
        public ICommand OpenGlobalSettingsCommand => new RelayCommand(() => plugin.OpenGlobalSettingsWindow());
        public ICommand EditGameDxvkConfCommand => new RelayCommand(EditGameDxvkConf);
        public ICommand EditGameDxvkConfValuesCommand => new RelayCommand(EditGameDxvkConfValues);
        public ICommand ResetGameDxvkConfCommand => new RelayCommand(ResetGameDxvkConf);
        public ICommand OpenGameDxvkConfFolderCommand => new RelayCommand(OpenGameDxvkConfFolder);

        /// <summary>
        /// Opens an existing non-empty per-game config, or otherwise the selected DXVK
        /// variant's shared config. Never creates a placeholder in the game folder.
        /// </summary>
        private void EditGameDxvkConf()
        {
            var dir = ResolveConfDirectory();
            if (string.IsNullOrWhiteSpace(dir))
            {
                StatusText = "Select a game with a known install folder first.";
                return;
            }
            try
            {
                var path = ResolveEditableConfPath(dir, out var isPerGame);
                DxvkConf.OpenInEditor(path);
                StatusText = (isPerGame ? "Opened per-game config: " : "Opened variant config: ") + path;
            }
            catch (Exception ex)
            {
                StatusText = "Could not open dxvk.conf: " + ex.Message;
            }
        }

        /// <summary>Opens the visual config editor on the same file Edit dxvk.conf would open, for the selected build.</summary>
        private void EditGameDxvkConfValues()
        {
            var dir = ResolveConfDirectory();
            if (string.IsNullOrWhiteSpace(dir))
            {
                StatusText = "Select a game with a known install folder first.";
                return;
            }
            try
            {
                var path = ResolveEditableConfPath(dir, out var isPerGame);
                var variant = SelectedVariant?.Variant
                    ?? DxvkConfig?.Variant
                    ?? plugin.Settings.Settings.DefaultVariant;
                var title = "DXVK Config Editor — " + (SelectedVariant?.Label ?? variant.ToString()) +
                            (isPerGame ? " (this game)" : " (shared config)");
                if (DxvkConfigEditor.Open(plugin, path, title, variant))
                    StatusText = (isPerGame ? "Saved per-game config: " : "Saved variant config: ") + path;
            }
            catch (Exception ex)
            {
                StatusText = "Could not edit dxvk.conf: " + ex.Message;
            }
        }

        /// <summary>
        /// Puts the game's dxvk.conf back to the selected build's defaults. The current file is
        /// kept as dxvk.conf.reset.bak.
        /// </summary>
        private void ResetGameDxvkConf()
        {
            var dir = ResolveConfDirectory();
            if (string.IsNullOrWhiteSpace(dir))
            {
                StatusText = "Select a game with a known install folder first.";
                return;
            }
            try
            {
                var path = ResolveEditableConfPath(dir, out var isPerGame);
                var variant = SelectedVariant?.Variant
                    ?? DxvkConfig?.Variant
                    ?? plugin.Settings.Settings.DefaultVariant;

                if (System.Windows.MessageBox.Show(
                        "Reset this game's dxvk.conf to the defaults?\n\nThe current file is kept as dxvk.conf.reset.bak.",
                        "DXVK Manager",
                        System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes)
                    return;

                if (File.Exists(path))
                    File.Copy(path, path + ".reset.bak", overwrite: true);
                File.WriteAllText(path, DxvkConf.GetDefaultContents(variant), new System.Text.UTF8Encoding(false));
                if (DxvkConf.IsGtaIvTitle(SelectedGame?.Name) || DxvkConf.IsEflcTitle(SelectedGame?.Name))
                    DxvkConf.ApplyKnownGameProfile(SelectedGame.Name, dir);
                StatusText = "Config reset to defaults.";
            }
            catch (Exception ex)
            {
                StatusText = "Could not reset dxvk.conf: " + ex.Message;
            }
        }

        private void OpenGameDxvkConfFolder()
        {
            var dir = ResolveConfDirectory();
            if (string.IsNullOrWhiteSpace(dir))
            {
                StatusText = "Select a game with a known install folder first.";
                return;
            }
            try
            {
                var path = ResolveEditableConfPath(dir, out _);
                DxvkConf.OpenContainingFolder(path);
            }
            catch (Exception ex)
            {
                StatusText = "Could not open folder: " + ex.Message;
            }
        }

        /// <summary>The game's own dxvk.conf, created from the selected build's config when the game has none yet.</summary>
        private string ResolveEditableConfPath(string gameDirectory, out bool isPerGame)
        {
            isPerGame = true;
            var gamePath = DxvkConf.GamePath(gameDirectory);
            if (File.Exists(gamePath)) return gamePath;

            var variant = SelectedVariant?.Variant
                ?? DxvkConfig?.Variant
                ?? plugin.Settings.Settings.DefaultVariant;
            var folder = plugin.Settings.Settings.GetFolderForVariant(variant);
            if (string.IsNullOrWhiteSpace(folder))
                folder = DxvkInstaller.DefaultFolder(variant, plugin.GetPluginUserDataPath());
            DxvkConf.PrepareGameConfig(SelectedGame?.Name, gameDirectory, folder, variant);
            return gamePath;
        }

        private string ResolveConfDirectory()
        {
            if (!string.IsNullOrWhiteSpace(DxvkConfig?.InjectedDirectory) &&
                Directory.Exists(DxvkConfig.InjectedDirectory))
                return DxvkConfig.InjectedDirectory;

            if (SelectedGame != null)
            {
                var exe = ResolveExePath(SelectedGame);
                if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                    return Path.GetDirectoryName(exe);
            }

            if (!string.IsNullOrWhiteSpace(SelectedGame?.InstallDirectory) &&
                Directory.Exists(SelectedGame.InstallDirectory))
                return SelectedGame.InstallDirectory;

            return null;
        }

        /// <summary>
        /// Set by whoever hosts this view model's window (OpenGameDxvkWindow) so the
        /// Close button — a plain UserControl, with no Window of its own — can ask its
        /// host window to close itself.
        /// </summary>
        public Action CloseRequested { get; set; }

        /// <summary>
        /// Lets the user point Detect/Inject at the correct exe when auto-detection guessed
        /// wrong — common for multi-exe titles (separate DX9/DX11/DX12 builds, a launcher plus
        /// the real game exe, etc.) where the folder scan can't tell which one Playnite actually
        /// runs. The choice is remembered per game via DxvkGameConfig.ManualExePath.
        /// </summary>
        private void BrowseExe()
        {
            if (SelectedGame == null) return;

            string picked;
            try
            {
                picked = PlayniteApi.Dialogs.SelectFile("Executable|*.exe");
            }
            catch (Exception ex)
            {
                StatusText = $"Couldn't open the file picker: {ex.Message}";
                return;
            }

            if (string.IsNullOrEmpty(picked)) return; // user cancelled

            DxvkConfig = DxvkConfig ?? new DxvkGameConfig
            {
                ActiveModules = plugin.Settings.Settings.GetEnabledModuleMask(),
                    Variant = plugin.Settings.Settings.DefaultVariant
            };
            DxvkConfig.ManualExePath = picked;

            try
            {
                plugin.ConfigStore.Save(SelectedGame.Id, DxvkConfig);
            }
            catch (Exception ex)
            {
                StatusText = $"Couldn't save the manual exe choice: {ex.Message}";
            }

            Detect();
        }

        private int detectGeneration;

        /// <summary>Starts detection without blocking the caller (the window opens at once, the result fills in a moment later).</summary>
        public void Detect()
        {
            _ = DetectAsync(false);
        }

        /// <summary>
        /// Everything that touches the disk (finding the exe, reading its import table, scanning it and the game's DLLs) runs on a worker
        /// thread; only the property updates happen on the UI thread. Running it inside the window's Loaded event used to freeze the panel
        /// for seconds on games with big executables. <paramref name="forceRefresh"/> skips the cached result (Detect button).
        /// </summary>
        public async Task DetectAsync(bool forceRefresh)
        {
            if (SelectedGame == null) return;
            var generation = System.Threading.Interlocked.Increment(ref detectGeneration);
            lastDetectedModules = DxvkModule.None;

            var game = SelectedGame;
            var gameDir = game.InstallDirectory;
            if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir))
            {
                StatusText = "Game install directory not found.";
                DetectedApiText = "Unknown (install directory not found).";
                DetectedArchitectureText = "Unknown.";
                return;
            }

            DxvkGameConfig existingConfig;
            try
            {
                existingConfig = plugin.ConfigStore.Load(game.Id);
            }
            catch (Exception ex)
            {
                // Never let a config-store failure (corrupt file, missing dependency,
                // permissions, etc.) escape uncaught here — an exception thrown from a
                // Command handler propagates through WPF's dispatcher and crashes the
                // whole Playnite process, not just this window.
                StatusText = $"Couldn't check DXVK status for this game: {ex.Message}";
                DetectedApiText = "Unknown (couldn't read saved config).";
                DetectedArchitectureText = "Unknown.";
                existingConfig = null;
            }

            DxvkConfig = existingConfig ?? new DxvkGameConfig
            {
                ActiveModules = plugin.Settings.Settings.GetEnabledModuleMask(),
                    Variant = plugin.Settings.Settings.DefaultVariant
            };

            var manualExe = DxvkConfig?.ManualExePath;
            bool exeFromManualOverride = !string.IsNullOrEmpty(manualExe) && File.Exists(manualExe);

            // A manual preset (see SelectedPreset) overrides PE-based auto-detection entirely —
            // it's the fallback for exes auto-detection can't read at all (packed/obfuscated,
            // or no exe resolvable yet) as well as for exes it reads wrong. No exe needs to
            // exist for this branch: the user is telling us the API/architecture directly.
            if (DxvkConfig.ManualApiVersion != DxvkApiVersion.Unknown)
            {
                var api = DxvkConfig.ManualApiVersion;
                var arch = DxvkConfig.ManualArchitecture;
                lastDetectedModules = DxvkManagerPlugin.ModulesForApi(api);

                DetectedApiText = DescribeApi(api) + " [manual preset]";
                DetectionDetailsText = "Using the manual preset above — the exe isn't inspected.";
                DetectedArchitectureText = (arch == GameArchitecture.X64 ? "64-bit" : "32-bit") + " [manual preset]";

                // Same "only while not yet Enabled" rule as the auto-detect path below, so we
                // don't stomp on module toggles made after DXVK was actually injected.
                if (!DxvkConfig.Enabled)
                {
                    DxvkConfig.ActiveModules = DxvkManagerPlugin.ModulesForApi(api)
                        & (plugin.Settings.Settings.GetEnabledModuleMask() | DxvkModule.D3D8 | DxvkModule.DDraw);
                    OnPropertyChanged(nameof(DxvkD3D9Enabled));
                    OnPropertyChanged(nameof(DxvkD3D10CoreEnabled));
                    OnPropertyChanged(nameof(DxvkD3D11Enabled));
                    OnPropertyChanged(nameof(DxvkDxgiEnabled));
                }

                StatusText = DxvkConfig.Enabled
                    ? $"DXVK ({DxvkConfig.InstalledVersion}) active — modules: {DescribeModules(DxvkConfig.ActiveModules)}."
                    : "DXVK not installed for this game.";
                return;
            }

            DetectedApiText = "Detecting…";
            DetectedArchitectureText = "Detecting…";

            var launchArguments = GetLaunchArguments(game);
            var gameName = game.Name;

            string exePath = null;
            bool exeFromPlayAction = false;
            string resolveError = null;
            string detectError = null;
            DxvkDetectionResult detection = null;
            var detectedArch = GameArchitecture.Unknown;

            await Task.Run(() =>
            {
                try
                {
                    if (exeFromManualOverride)
                    {
                        exePath = manualExe;
                    }
                    else
                    {
                        bool fromPlayAction;
                        exePath = ResolveExePath(game, out fromPlayAction);
                        exeFromPlayAction = fromPlayAction;
                    }
                }
                catch (Exception ex)
                {
                    resolveError = ex.Message;
                }

                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    try
                    {
                        detection = injection.Detect(exePath, launchArguments, gameName, !forceRefresh);
                        detectedArch = injection.DetectArchitecture(exePath);
                    }
                    catch (Exception ex)
                    {
                        detectError = ex.Message;
                    }
                }
            });

            // A newer Detect() started while this one was scanning (preset change, Browse...): its result wins.
            if (generation != detectGeneration) return;

            if (resolveError != null)
            {
                DetectedApiText = $"Unknown ({resolveError})";
                DetectedArchitectureText = "Unknown.";
            }
            else if (detectError != null)
            {
                DetectedApiText = $"Detection failed: {detectError}";
                DetectedArchitectureText = "Unknown.";
            }
            else if (detection != null)
            {
                try
                {
                    var api = detection.Api;
                    lastDetectedModules = DxvkManagerPlugin.ModulesForDetection(detection);
                    DetectionDetailsText = BuildDetectionDetails(exePath, detection);
                    logger.Info($"DXVK Manager: detect '{game.Name}' → {exePath} → {api}" +
                        (detection.AlsoApis.Count > 0 ? " + " + string.Join("/", detection.AlsoApis) : "") +
                        " | " + string.Join(" | ", detection.Evidence));

                    string guessNote;
                    if (exeFromManualOverride)
                    {
                        guessNote = " [manually selected exe]";
                    }
                    else if (!exeFromPlayAction)
                    {
                        // No real Play Action to trust (common for Steam imports, whose Play
                        // Action is a "steam://rungameid/..." link, not a file) — say so, since
                        // the exe was guessed from the install folder and could be wrong for
                        // titles with multiple executables. Use "Browse..." to fix it.
                        guessNote = $" [guessed exe: {Path.GetFileName(exePath)} — no usable play action, use Browse... if this is wrong]";
                    }
                    else if (api != DxvkApiVersion.Unknown && !detection.FromImportTable && !detection.FromHint)
                    {
                        // The exe's import table gave us nothing usable (dynamic loading, an
                        // anti-tamper wrapper, etc.) — this API came from weaker hints (embedded
                        // strings, sibling DLLs, the filename), so say so.
                        guessNote = " [weak evidence — not from the exe's import table, verify this is right]";
                    }
                    else
                    {
                        guessNote = "";
                    }

                    DetectedApiText = DescribeDetection(detection) + guessNote;
                    DetectedArchitectureText = detectedArch == GameArchitecture.Unknown
                        ? "Unknown (couldn't read the exe's PE header) — use the DirectX version preset below to force it."
                        : (detectedArch == GameArchitecture.X64 ? "64-bit" : "32-bit");

                    // Re-derive modules from the detected API every time, as long as DXVK
                    // isn't actually injected yet for this game. A DxvkGameConfig can exist
                    // here without ever having been injected (e.g. Browse for exe... creates
                    // one up front with the default "all modules" mask before Detect ever
                    // runs) — in that case existingConfig != null but the modules still need
                    // narrowing to whatever this specific exe's API calls for. Once it's
                    // actually Enabled we stop, so we don't stomp on toggles made afterward.
                    if (!DxvkConfig.Enabled && api != DxvkApiVersion.Unknown)
                    {
                        DxvkConfig.ActiveModules = DxvkManagerPlugin.ModulesForDetection(detection)
                            & (plugin.Settings.Settings.GetEnabledModuleMask() | DxvkModule.D3D8 | DxvkModule.DDraw);
                        OnPropertyChanged(nameof(DxvkD3D9Enabled));
                        OnPropertyChanged(nameof(DxvkD3D10CoreEnabled));
                        OnPropertyChanged(nameof(DxvkD3D11Enabled));
                        OnPropertyChanged(nameof(DxvkDxgiEnabled));
                    }
                }
                catch (Exception ex)
                {
                    DetectedApiText = $"Detection failed: {ex.Message}";
                    DetectedArchitectureText = "Unknown.";
                }
            }
            else
            {
                DetectedApiText = "Executable not found — set a play action for this game first, " +
                    "or use the DirectX version preset below to configure this game without one.";
                DetectedArchitectureText = "Unknown.";
            }

            StatusText = DxvkConfig.Enabled
                ? $"DXVK ({DxvkConfig.InstalledVersion}) active — modules: {DescribeModules(DxvkConfig.ActiveModules)}."
                : "DXVK not installed for this game.";
        }

        private static string ShortApiName(DxvkApiVersion api)
        {
            switch (api)
            {
                case DxvkApiVersion.D3D7: return "Direct3D 7";
                case DxvkApiVersion.D3D8: return "Direct3D 8";
                case DxvkApiVersion.D3D9: return "Direct3D 9";
                case DxvkApiVersion.D3D10: return "Direct3D 10";
                case DxvkApiVersion.D3D11: return "Direct3D 11";
                default: return api.ToString();
            }
        }

        private static string DescribeDetection(DxvkDetectionResult detection)
        {
            var text = DescribeApi(detection.Api);
            if (detection.AlsoApis.Count > 0)
                text += " (also uses " + string.Join(" and ", detection.AlsoApis.Select(ShortApiName)) +
                        " — modules for all of them will be injected)";
            return text;
        }

        /// <summary>The arguments of the game's play action (-vulkan, -dx12 ...), which can name the graphics API outright. Null when there are none.</summary>
        internal static string GetLaunchArguments(Game game)
        {
            try
            {
                var action = game?.GameActions?.FirstOrDefault(a => a != null && a.IsPlayAction && a.Type != GameActionType.Emulator);
                if (action == null) return null;
                return ((action.Arguments ?? string.Empty) + " " + (action.AdditionalArguments ?? string.Empty)).Trim();
            }
            catch { return null; }
        }

        private string BuildDetectionDetails(string exePath, DxvkDetectionResult detection)
        {
            var shown = exePath;
            var root = SelectedGame?.InstallDirectory;
            if (!string.IsNullOrEmpty(root) && exePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                shown = exePath.Substring(root.Length).TrimStart('\\', '/');

            var lines = new List<string> { "Exe: " + shown };
            lines.AddRange(detection.Evidence.Take(6).Select(e => "• " + e));
            return string.Join("\n", lines);
        }

        private static string DescribeApi(DxvkApiVersion api)
        {
            switch (api)
            {
                case DxvkApiVersion.D3D7: return "Direct3D 7 / DirectDraw (needs D7VK)";
                case DxvkApiVersion.D3D8: return "Direct3D 8";
                case DxvkApiVersion.D3D9: return "Direct3D 9";
                case DxvkApiVersion.D3D10: return "Direct3D 10 / 10.1";
                case DxvkApiVersion.D3D11: return "Direct3D 11";
                case DxvkApiVersion.D3D12: return "Direct3D 12 — DXVK doesn't apply to this game.";
                case DxvkApiVersion.OpenGL: return "OpenGL — DXVK doesn't apply to this game.";
                case DxvkApiVersion.Vulkan: return "Vulkan (already native) — DXVK doesn't apply to this game.";
                default: return "Not detected (dynamically loaded, or a non-Direct3D game).";
            }
        }

        private static string DescribeModules(DxvkModule modules)
        {
            if (modules == DxvkModule.None) return "none";
            var names = new System.Collections.Generic.List<string>();
            if ((modules & DxvkModule.DDraw) != 0) names.Add("ddraw (D7VK)");
            if ((modules & DxvkModule.D3D8) != 0) names.Add("d3d8");
            if ((modules & DxvkModule.D3D9) != 0) names.Add("d3d9");
            if ((modules & DxvkModule.D3D10Core) != 0) names.Add("d3d10core");
            if ((modules & DxvkModule.D3D11) != 0) names.Add("d3d11");
            if ((modules & DxvkModule.Dxgi) != 0) names.Add("dxgi");
            return string.Join(", ", names);
        }

        /// <summary>
        /// Auto-injects DXVK into the game when allowed. Returns true when the game has been evaluated for good
        /// (injected, Easy Anti-Cheat, or nothing DXVK-compatible found) and false when it should be tried again later.
        /// </summary>
        internal async Task<bool> AutoInjectAsync()
        {
            if (SelectedGame == null || Busy) return false;

            var settings = plugin.Settings.Settings;
            if (settings == null || !settings.AnyAutoInjectEnabled)
                return false;

            var existing = plugin.ConfigStore.Load(SelectedGame.Id);
            if (existing?.Enabled == true || existing?.AutoInjectDisabled == true) return true;

            // Easy Anti-Cheat games are never injected automatically.
            string exeDirectory = null;
            try { exeDirectory = Path.GetDirectoryName(ResolveExePath(SelectedGame)); } catch { }
            string eacEvidence;
            if (AntiCheatDetector.TryDetectEasyAntiCheat(SelectedGame, exeDirectory, out eacEvidence))
            {
                DxvkLog.Verbose($"auto-inject skipped for '{SelectedGame.Name}': Easy Anti-Cheat ({eacEvidence})");
                return true;
            }

            await DetectAsync(false);
            var config = DxvkConfig;
            if (config == null) return false;

            var detectedModules = lastDetectedModules & (settings.GetEnabledModuleMask() | DxvkModule.D3D8 | DxvkModule.DDraw);
            DxvkLog.Verbose($"auto-inject '{SelectedGame.Name}': detected modules = {DescribeModules(detectedModules)}; " +
                $"switches: DX7={settings.AutoInjectD3D7OnInstall}, DX8={settings.AutoInjectD3D8OnInstall}, " +
                $"DX9={settings.AutoInjectD3D9OnInstall}, DX10/11={settings.AutoInjectD3D11OnInstall}");

            // DirectX 7 needs D7VK's ddraw.dll; without it installed there is nothing to auto-inject for that part.
            var d7vkFolderForAuto = settings.GetFolderForVariant(DxvkVariant.D7vk);
            if (!DxvkLocalSource.TryValidate(d7vkFolderForAuto, out _))
                detectedModules &= ~DxvkModule.DDraw;

            // Each switch only covers its own API. A Direct3D 8 game is detected as d3d8 + d3d9 (d3d8.dll runs
            // on top of d3d9.dll), so it follows the DirectX 8 switch and not the DirectX 9 one.
            bool isD3D8 = (detectedModules & DxvkModule.D3D8) != 0;
            var modules = DxvkModule.None;
            if (settings.AutoInjectD3D7OnInstall)
                modules |= detectedModules & DxvkModule.DDraw;
            if (settings.AutoInjectD3D8OnInstall && isD3D8)
                modules |= detectedModules & (DxvkModule.D3D8 | DxvkModule.D3D9);
            if (settings.AutoInjectD3D9OnInstall && !isD3D8)
                modules |= detectedModules & DxvkModule.D3D9;
            if (settings.AutoInjectD3D11OnInstall)
                modules |= detectedModules & (DxvkModule.D3D10Core | DxvkModule.D3D11 | DxvkModule.Dxgi);
            if (modules == DxvkModule.None)
            {
                // Direct3D 12 / unknown games, or an API whose switch is off. Final until the switches change.
                DxvkLog.Verbose($"auto-inject skipped for '{SelectedGame.Name}': nothing detected matches an enabled switch");
                return true;
            }

            DxvkLog.Verbose($"auto-inject '{SelectedGame.Name}': injecting {DescribeModules(modules)}");
            config.ActiveModules = modules;
            OnPropertyChanged(nameof(DxvkD3D9Enabled));
            OnPropertyChanged(nameof(DxvkD3D10CoreEnabled));
            OnPropertyChanged(nameof(DxvkD3D11Enabled));
            OnPropertyChanged(nameof(DxvkDxgiEnabled));
            await InjectAsync();
            // A failed injection (e.g. no DXVK build installed yet) is retried next time.
            return DxvkConfig?.Enabled == true;
        }

        public async Task InjectAsync()
        {
            if (SelectedGame == null || Busy) return;

            var settings = plugin.Settings.Settings;
            var earlyVariant = SelectedVariant?.Variant ?? settings.DefaultVariant;
            // A game that only needs ddraw.dll (DirectX 7) takes everything from D7VK, not from a DXVK build.
            if ((DxvkConfig?.ActiveModules ?? DxvkModule.None) == DxvkModule.DDraw) earlyVariant = DxvkVariant.D7vk;
            var earlyFolder = settings.GetFolderForVariant(earlyVariant);
            string folderError = null;
            if (string.IsNullOrEmpty(earlyFolder) || !DxvkLocalSource.TryValidate(earlyFolder, out folderError))
            {
                StatusText = folderError ?? "Configure the selected DXVK build under Add-ons → DXVK Manager.";
                return;
            }

            var installDir = SelectedGame.InstallDirectory;
            if (string.IsNullOrEmpty(installDir) || !Directory.Exists(installDir))
            {
                StatusText = "Game install directory not found.";
                return;
            }

            string exePath;
            if (!string.IsNullOrEmpty(DxvkConfig?.ManualExePath) && File.Exists(DxvkConfig.ManualExePath))
            {
                exePath = DxvkConfig.ManualExePath;
            }
            else
            {
                try
                {
                    exePath = ResolveExePath(SelectedGame);
                }
                catch (Exception ex)
                {
                    StatusText = $"Couldn't resolve the game's executable: {ex.Message}";
                    return;
                }
            }

            // DXVK's dlls need to sit next to the actual exe, not the top-level install
            // folder — plenty of titles put the real binary in a subfolder (e.g.
            // Binaries\x64, Bin64, etc.), and dropping the dlls in InstallDirectory instead
            // does nothing because Windows only searches the loading exe's own directory.
            var gameDir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(gameDir))
            {
                StatusText = "Couldn't determine the executable's folder.";
                return;
            }

            var modules = DxvkConfig?.ActiveModules ?? settings.GetEnabledModuleMask();

            Busy = true;
            StatusText = "Installing DXVK...";

            try
            {
                // A manual DirectX-version preset carries an architecture too — honor it
                // instead of requiring the exe's PE header to be readable. This is what makes
                // the preset a real fallback: a packed/obfuscated exe (or one this build's PE
                // reader chokes on) can still be injected once the user picks "DX11 (64-bit)"
                // etc. by hand.
                GameArchitecture arch;
                if (DxvkConfig != null && DxvkConfig.ManualArchitecture != GameArchitecture.Unknown)
                {
                    arch = DxvkConfig.ManualArchitecture;
                }
                else
                {
                    arch = await Task.Run(() => injection.DetectArchitecture(exePath));
                    if (arch == GameArchitecture.Unknown)
                    {
                        StatusText = "Could not determine game architecture from exe — " +
                            "pick a DirectX version preset below to set it manually.";
                        return;
                    }
                }

                var variant = SelectedVariant?.Variant ?? settings.DefaultVariant;
                if (modules == DxvkModule.DDraw) variant = DxvkVariant.D7vk;
                var folder = settings.GetFolderForVariant(variant);
                var d7vkFolder = settings.GetFolderForVariant(DxvkVariant.D7vk);
                string folderErr = null;
                if (string.IsNullOrEmpty(folder) || !DxvkLocalSource.TryValidate(folder, out folderErr))
                {
                    StatusText = folderErr ?? "Configure the selected DXVK build under Add-ons → DXVK Manager.";
                    return;
                }
                var label = DxvkLocalSource.GetDisplayLabel(folder)
                    ?? DxvkInstaller.VariantName(variant);

                DxvkLog.Verbose($"inject '{SelectedGame.Name}': exe={exePath}, folder={gameDir}, arch={arch}, " +
                    $"build={label} ({variant}) from {folder}, modules={DescribeModules(modules)}");

                var previousManualExePath = DxvkConfig?.ManualExePath;
                var previousManualApiVersion = DxvkConfig?.ManualApiVersion ?? DxvkApiVersion.Unknown;
                var previousManualArchitecture = DxvkConfig?.ManualArchitecture ?? GameArchitecture.Unknown;

                var newConfig = await Task.Run(() => injection.Inject(
                    gameDir, folder, arch, modules, variant, label, SelectedGame.Name, d7vkFolder));
                newConfig.ManualExePath = previousManualExePath;
                newConfig.ManualApiVersion = previousManualApiVersion;
                newConfig.ManualArchitecture = previousManualArchitecture;
                DxvkConfig = newConfig;

                plugin.ConfigStore.Save(SelectedGame.Id, DxvkConfig);

                StatusText = $"DXVK ({label}) injected ({arch}).";
                if (!string.IsNullOrWhiteSpace(DxvkConfig.ConfigProfileStatus))
                    StatusText += " " + DxvkConfig.ConfigProfileStatus;

                // When we had to clear ReShade's proxy DLLs, automatically re-install ReShade
                // as a Vulkan layer via the companion ReShade Manager plugin (no user click).
                if (!string.IsNullOrWhiteSpace(DxvkConfig.AutoClearedNote))
                {
                    var reshadeMsg = plugin.TryReinstallReshadeAsVulkanLayer(SelectedGame);
                    if (!string.IsNullOrWhiteSpace(reshadeMsg))
                        StatusText += " " + reshadeMsg;
                    else
                        StatusText += " " + DxvkConfig.AutoClearedNote;
                }

                // Check that the files are really there (and are DXVK) before saying so.
                var problem = injection.Verify(DxvkConfig, folder, arch, d7vkFolder);
                DxvkLog.Verbose($"inject '{SelectedGame.Name}': " + (problem == null ? "verified, all DLLs in place" : "check failed: " + problem));
                if (problem != null)
                {
                    StatusText = "DXVK was copied, but the check failed: " + problem;
                    plugin.NotifyError("dxvk-manager-inject-" + SelectedGame.Id, $"DXVK for {SelectedGame.Name}: {problem}");
                }
                else if (settings.NotifyOnInject)
                {
                    plugin.NotifyInfo("dxvk-manager-inject-" + SelectedGame.Id, StatusText);
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Injection failed: {ex.Message}";
                logger.Warn(ex, $"DXVK Manager: injection failed for '{SelectedGame.Name}'");
            }
            finally
            {
                Busy = false;
            }
        }

        private async Task RemoveAsync()
        {
            if (SelectedGame == null || DxvkConfig == null || !DxvkConfig.Enabled || Busy) return;

            var gameDir = DxvkConfig.InjectedDirectory;
            if (string.IsNullOrEmpty(gameDir))
            {
                // Config predates InjectedDirectory being tracked — best effort: re-resolve
                // the exe the same way Inject would today.
                try
                {
                    var exePath = !string.IsNullOrEmpty(DxvkConfig.ManualExePath) && File.Exists(DxvkConfig.ManualExePath)
                        ? DxvkConfig.ManualExePath
                        : ResolveExePath(SelectedGame);
                    gameDir = Path.GetDirectoryName(exePath);
                }
                catch
                {
                    gameDir = SelectedGame.InstallDirectory;
                }
            }
            if (string.IsNullOrEmpty(gameDir)) return;

            Busy = true;
            try
            {
                // Flag first: once the user removes DXVK, it must never be auto-injected again,
                // even if the removal below only half succeeds.
                DxvkConfig.AutoInjectDisabled = true;
                var warnings = await Task.Run(() => injection.Remove(gameDir, DxvkConfig));
                DxvkConfig.AutoInjectDisabled = true;
                plugin.ConfigStore.Save(SelectedGame.Id, DxvkConfig);
                OnPropertyChanged(nameof(InjectButtonVisibility));
                OnPropertyChanged(nameof(RemoveButtonVisibility));
                StatusText = "DXVK removed." + (warnings.Count > 0 ? " " + string.Join(" ", warnings) : string.Empty);
            }
            catch (Exception ex)
            {
                try { plugin.ConfigStore.Save(SelectedGame.Id, DxvkConfig); } catch { }
                StatusText = $"Removal failed: {ex.Message}";
            }
            finally
            {
                Busy = false;
            }
        }

        /// <summary>
        /// Resolves a game's exe: prefer its Play Action, but fall back to scanning the
        /// install folder when the Play Action is missing or isn't a real file path.
        /// Shared with the plugin's auto-inject path and the library scan.
        /// </summary>
        /// <remarks>
        /// Library plugins commonly hand Playnite a launcher URI as the Play Action
        /// instead of a real exe path — Steam's own plugin does this for every game
        /// (Path = "steam://rungameid/&lt;appid&gt;"), so without this fallback almost no
        /// Steam-imported title would ever resolve here without a manual Play Action edit.
        /// </remarks>
        public static string ResolveExePath(Game game)
        {
            return ResolveExePath(game, out _);
        }

        /// <summary>Same as <see cref="ResolveExePath(Game)"/> but also reports whether the
        /// result came from the game's own Play Action (true) or was guessed by scanning the
        /// install folder (false) — callers can use this to warn the user it might be wrong.</summary>
        public static string ResolveExePath(Game game, out bool fromPlayAction)
        {
            fromPlayAction = false;

            var playAction = game?.GameActions?.FirstOrDefault(a => a.IsPlayAction);
            if (playAction != null && !string.IsNullOrEmpty(playAction.Path) && IsFilePath(playAction.Path))
            {
                var path = playAction.Path;
                if (!Path.IsPathRooted(path))
                    path = Path.Combine(game.InstallDirectory ?? "", path);

                if (File.Exists(path))
                {
                    fromPlayAction = true;
                    return path;
                }
            }

            // No usable Play Action (missing, empty, a launcher URI like steam://, or pointing
            // at a file that isn't actually there) — guess from the install folder instead.
            var guessed = TryAutoDetectExe(game);
            if (!string.IsNullOrEmpty(guessed))
                return guessed;

            if (playAction == null || string.IsNullOrEmpty(playAction.Path))
                throw new InvalidOperationException(
                    "No play action found for this game, and no exe could be found in its install folder.");

            throw new InvalidOperationException(
                "This game's play action doesn't point to a real exe (likely a launcher link, e.g. Steam), " +
                "and no exe could be found in its install folder.");
        }

        /// <summary>True for an ordinary file path; false for launcher URIs like
        /// "steam://rungameid/12345" or "com.epicgames.launcher://apps/...".</summary>
        private static bool IsFilePath(string path) => !path.Contains("://");

        private static readonly string[] ExeNameBlacklist =
        {
            "unins", "redist", "vcredist", "vc_redist", "dotnetfx", "directx", "dxsetup",
            "dxwebsetup", "setup", "crashpad", "crashhandler", "crashreporter",
            "crashreportclient", "unrealcefsubprocess",
            "easyanticheat", "eac_launcher", "battleye", "oalinst", "vulkanrt",
            "prereq", "helper", "updater", "installer", "benchmark",
            "wmp", "wmplayer", "quicktime", "notification_helper", "unitycrash",
            "patch", "download", "register", "support", "splash", "bootstrap",
        };

        private static readonly string[] DirBlacklist =
        {
            "_commonredist", "commonredist", "redist", "easyanticheat", "battleye",
            "__installer", "miles", "support",
        };

        /// <summary>
        /// Best-effort guess at a game's main exe when there's no usable Play Action.
        /// Not perfect for multi-exe titles, but gets most single-exe (and most Steam)
        /// games working without any manual configuration.
        /// </summary>
        public static string TryAutoDetectExe(Game game)
        {
            var dir = game?.InstallDirectory;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return null;

            List<string> candidates;
            try
            {
                candidates = Directory.EnumerateFiles(dir, "*.exe", SearchOption.AllDirectories)
                    .Where(p => !IsBlacklisted(p))
                    .ToList();
            }
            catch (Exception)
            {
                // Locked folder, permissions, reparse point loop, etc. — just give up
                // gracefully, the caller already has a clear error message for this case.
                return null;
            }

            if (candidates.Count == 0)
                return null;

            // Prefer an exe whose filename loosely matches the game's title in Playnite.
            // Titles that ship separate DX9/DX10/DX11/DX12 builds (e.g. "*_DX9.exe",
            // "*_DX11.exe") commonly have more than one exe that matches by name — among
            // those, prefer whichever one actually reports a recognizable DirectX version
            // from its own PE headers instead of just picking the shallowest/largest, since
            // a name match alone doesn't tell us which build Playnite is actually meant to run.
            var normalizedName = Normalize(game.Name);
            List<string> nameMatches = null;
            if (!string.IsNullOrEmpty(normalizedName))
            {
                nameMatches = candidates
                    .Where(p =>
                    {
                        var n = Normalize(Path.GetFileNameWithoutExtension(p));
                        return n.Length > 0 && (n.Contains(normalizedName) || normalizedName.Contains(n));
                    })
                    .OrderBy(p => RelativeDepth(p, dir))
                    .ToList();
            }

            var pool = nameMatches != null && nameMatches.Count > 0 ? nameMatches : candidates;

            if (pool.Count > 1)
            {
                // Several exes import a graphics API (launcher + game, DX9/DX11 builds, …): prefer the
                // largest — launchers and stubs are small, the real game binary is not.
                var withDetectedApi = pool
                    .Where(HasDetectableDirectXVersion)
                    .OrderByDescending(p =>
                    {
                        try { return new FileInfo(p).Length; } catch { return 0L; }
                    })
                    .FirstOrDefault();
                if (withDetectedApi != null)
                    return withDetectedApi;
            }

            if (nameMatches != null && nameMatches.Count > 0)
                return nameMatches[0];

            // Otherwise: shallowest path first (top-level exes are more likely to be the
            // real game than something nested in a bin/tools/plugins subfolder), then
            // largest file (launcher stubs tend to be small).
            return candidates
                .OrderBy(p => RelativeDepth(p, dir))
                .ThenByDescending(p =>
                {
                    try { return new FileInfo(p).Length; } catch { return 0L; }
                })
                .FirstOrDefault();
        }

        private static bool HasDetectableDirectXVersion(string exePath)
        {
            try
            {
                return new DxvkInjectionService().DetectedFromImportTable(exePath);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsBlacklisted(string filePath)
        {
            var fileName = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
            if (ExeNameBlacklist.Any(fileName.Contains))
                return true;

            var dirName = (Path.GetDirectoryName(filePath) ?? "").ToLowerInvariant();
            return DirBlacklist.Any(dirName.Contains);
        }

        private static int RelativeDepth(string filePath, string rootDir)
        {
            var rel = filePath.Length > rootDir.Length ? filePath.Substring(rootDir.Length) : "";
            return rel.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);
        }

        private static string Normalize(string s) =>
            new string((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }
}
