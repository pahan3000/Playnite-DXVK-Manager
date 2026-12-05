using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    /// <summary>
    /// The plugin Playnite loads (extension.yaml's Module: DxvkManager.dll points here).
    /// Provides:
    ///  - A settings page under Playnite's Add-ons settings (F9).
    ///  - A topbar icon button that opens the DXVK panel for whichever game is
    ///    currently selected in the library (not the global settings page).
    ///  - A per-game right-click menu item for manual Detect/Inject/Remove.
    ///  - A main-menu "Scan library" action that checks every installed game for
    ///    DXVK compatibility in one pass and lets you bulk-inject the results.
    /// </summary>
    public class DxvkManagerPlugin : GenericPlugin
    {
        public override Guid Id { get; } = Guid.Parse("d3434642-aab1-4800-b66f-4f7503b029bb");

        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly DxvkInjectionService injection = new DxvkInjectionService();
        private readonly ConcurrentDictionary<Guid, byte> autoInjectPending = new ConcurrentDictionary<Guid, byte>();
        /// <summary>
        /// Games already evaluated for auto-injection (key: id + install folder), remembered between runs so the
        /// startup sweep and routine database updates don't re-scan games that were already decided.
        /// </summary>
        private readonly ConcurrentDictionary<string, byte> autoInjectChecked = new ConcurrentDictionary<string, byte>();
        private readonly object autoInjectCheckedLock = new object();
        private int autoInjectSweepRunning;

        private string AutoInjectCheckedPath => Path.Combine(GetPluginUserDataPath(), "auto-inject-checked.json");

        private void LoadAutoInjectChecked()
        {
            try
            {
                if (!File.Exists(AutoInjectCheckedPath)) return;
                var keys = Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(AutoInjectCheckedPath));
                if (keys != null) foreach (var key in keys) autoInjectChecked.TryAdd(key, 0);
            }
            catch (Exception ex) { logger.Warn(ex, "DXVK Manager: could not read the auto-inject history"); }
        }

        private void SaveAutoInjectChecked()
        {
            try
            {
                lock (autoInjectCheckedLock)
                {
                    Directory.CreateDirectory(GetPluginUserDataPath());
                    File.WriteAllText(AutoInjectCheckedPath, Newtonsoft.Json.JsonConvert.SerializeObject(autoInjectChecked.Keys.ToList()));
                }
            }
            catch (Exception ex) { logger.Warn(ex, "DXVK Manager: could not save the auto-inject history"); }
        }

        /// <summary>Prevents the same key press from firing twice (PreProcessInput can run more than once).</summary>
        private bool hotkeyHandling;

        public DxvkManagerSettingsViewModel Settings { get; }
        public DxvkGameConfigStore ConfigStore { get; }

        public DxvkManagerPlugin(IPlayniteAPI api) : base(api)
        {
            Settings = new DxvkManagerSettingsViewModel(this);
            ConfigStore = new DxvkGameConfigStore(GetPluginUserDataPath());
            LoadAutoInjectChecked();

            DxvkLog.Enabled = Settings.Settings.VerboseLogging;
            Settings.Settings.PropertyChanged += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(DxvkManagerSettings.VerboseLogging))
                {
                    DxvkLog.Enabled = Settings.Settings.VerboseLogging;
                    if (DxvkLog.Enabled) DxvkLog.Verbose("verbose logging enabled");
                }
            };

            Properties = new GenericPluginProperties
            {
                HasSettings = true
            };
        }

        // ---- Notifications ---------------------------------------------------------------------

        internal void NotifyInfo(string id, string text)
        {
            try { PlayniteApi.Notifications.Add(id, text, NotificationType.Info); }
            catch { /* notifications are optional */ }
        }

        internal void NotifyError(string id, string text)
        {
            try { PlayniteApi.Notifications.Add(id, text, NotificationType.Error); }
            catch { }
        }

        /// <summary>
        /// Asks the companion ReShade Manager plugin to re-install ReShade as a Vulkan layer
        /// for this game (after DXVK has taken the proxy-DLL names). Uses reflection so the
        /// two extensions stay independent assemblies. Returns the status message from ReShade
        /// Manager, or null when the plugin is not loaded / the call is unavailable.
        /// </summary>
        internal string TryReinstallReshadeAsVulkanLayer(Game game)
        {
            if (game == null) return null;
            try
            {
                var reshadeId = Guid.Parse("a1b2c3d4-e5f6-7890-abcd-ef1234567890");
                var plugin = PlayniteApi.Addons.Plugins
                    .FirstOrDefault(p => p != null && p.Id == reshadeId);
                if (plugin == null)
                    return null; // ReShade Manager not installed / not loaded

                var method = plugin.GetType().GetMethod(
                    "TryConvertGameToVulkanLayer",
                    new[] { typeof(Game) });
                if (method == null)
                    return null; // older ReShade Manager without the interop method

                var result = method.Invoke(plugin, new object[] { game }) as string;
                return result;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "DXVK Manager: could not ask ReShade Manager to convert to Vulkan layer");
                return "Could not reach ReShade Manager: " + ex.Message;
            }
        }

        // ---- Keeping injected games current ----------------------------------------------------

        /// <summary>
        /// Replaces the DXVK DLLs in every game that was injected with <paramref name="variant"/>, using the build
        /// currently installed for that variant. Files that are not DXVK any more are never touched.
        /// </summary>
        public string UpdateInjectedGames(DxvkVariant variant)
        {
            var name = DxvkInstaller.VariantName(variant);
            var folder = Settings.Settings.GetFolderForVariant(variant);
            string error;
            if (string.IsNullOrEmpty(folder) || !DxvkLocalSource.TryValidate(folder, out error))
                return "No usable " + name + " build is set up, so no games were updated.";

            var label = DxvkLocalSource.GetDisplayLabel(folder) ?? name;
            int total = 0, updated = 0;
            var failures = new List<string>();

            foreach (var pair in ConfigStore.LoadAll())
            {
                var cfg = pair.Value;
                if (cfg == null || !cfg.Enabled) continue;
                // D7VK supplies ddraw.dll, so it also updates games that run another build for their other DLLs.
                var usesD7vkDll = variant == DxvkVariant.D7vk && (cfg.ActiveModules & DxvkModule.DDraw) != 0;
                if (cfg.Variant != variant && !usesD7vkDll) continue;
                total++;

                var game = PlayniteApi.Database.Games.Get(pair.Key);
                try
                {
                    if (injection.RefreshInjectedGame(cfg, folder, label, usesD7vkDll && cfg.Variant != DxvkVariant.D7vk))
                    {
                        ConfigStore.Save(pair.Key, cfg);
                        updated++;
                    }
                }
                catch (Exception ex)
                {
                    failures.Add((game?.Name ?? pair.Key.ToString()) + ": " + ex.Message);
                    logger.Warn("DXVK Manager: could not update DXVK in '" + (game?.Name ?? pair.Key.ToString()) + "': " + ex.Message);
                }
            }

            if (total == 0) return "No games use " + name + ".";
            var text = $"Updated {name} in {updated} of {total} injected game(s).";
            if (failures.Count > 0) text += " Failed (is the game running?): " + string.Join("; ", failures) + ".";
            return text;
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            base.OnApplicationStarted(args);
            PlayniteApi.Database.Games.ItemCollectionChanged += Games_ItemCollectionChanged;
            PlayniteApi.Database.Games.ItemUpdated += Games_ItemUpdated;
            try { InputManager.Current.PreProcessInput += OnPreProcessInput; } catch (Exception ex) { logger.Warn(ex, "DXVK Manager: could not register Playnite shortcut"); }
            // Games that are already installed are covered too: look at the whole library shortly after startup.
            StartAutoInjectSweep(20000);
            var silentUpdates = Settings.Settings.SilentUpdates;
            if (silentUpdates
                ? !ShouldCheckForUpdateNow()
                : (!Settings.Settings.InstallUpdatesOnLaunch && !ShouldCheckForUpdateNow()))
                return;

            Application.Current?.Dispatcher?.BeginInvoke(new Action(async () =>
            {
                if (silentUpdates)
                {
                    var done = await RunManagedUpdatesAsync(true);
                    if (!string.IsNullOrWhiteSpace(done))
                        logger.Info("DXVK Manager silent update: " + done);
                    return;
                }

                // Startup checks are quiet: announce only a found or installed update.
                var summary = await RunManagedUpdatesAsync(Settings.Settings.InstallUpdatesOnLaunch);
                if (Settings.Settings.NotifyOnUpdateAvailable && HasActualUpdate(summary))
                    NotifyInfo("dxvk-manager-update-check", summary);
            }));
        }

        private Window openGameSettingsWindow;
        private Guid? openGameSettingsGameId;
        private Window openGlobalSettingsWindow;

        private readonly System.Threading.SemaphoreSlim updateGate = new System.Threading.SemaphoreSlim(1, 1);
        private static bool HasActualUpdate(string summary)
        {
            if (string.IsNullOrWhiteSpace(summary)) return false;
            foreach (var raw in summary.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.StartsWith("No installed", StringComparison.OrdinalIgnoreCase) ||
                    line.IndexOf("up to date", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (line.IndexOf("update available", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("installed version unknown", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf(" installed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        internal async Task<string> RunManagedUpdatesAsync(bool install)
        {
            if (!await updateGate.WaitAsync(0)) return "An update check is already running.";
            try
            {
                var lines = new List<string>();
                var visitedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool failed = false;
                foreach (var variant in new[] { DxvkVariant.Standard, DxvkVariant.GplAsync, DxvkVariant.LowLatency, DxvkVariant.GplAll, DxvkVariant.D7vk })
                {
                    var folder = Settings.Settings.GetFolderForVariant(variant);
                    if (string.IsNullOrWhiteSpace(folder)) folder = DxvkInstaller.DefaultFolder(variant, GetPluginUserDataPath());
                    if (!DxvkLocalSource.TryValidate(folder, out _)) continue;
                    if (!new[] { "x32", "x64" }.Any(arch => new[] { "d3d9.dll", "d3d10core.dll", "d3d11.dll", "dxgi.dll", "ddraw.dll" }.Any(dll => File.Exists(Path.Combine(folder, arch, dll))))) continue;
                    var name = DxvkInstaller.VariantName(variant);
                    if (!visitedFolders.Add(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    { failed = true; lines.Add(name + ": update failed: multiple builds share the same folder."); continue; }
                    try
                    {
                        var latest = await DxvkInstaller.GetLatestReleaseAsync(variant);
                        var current = DxvkLocalSource.ReadVersionMarker(folder);
                        if (string.Equals(current, latest.Label, StringComparison.OrdinalIgnoreCase))
                        {
                            // Already current: keep the update summary silent.
                        }
                        else if (!install)
                            lines.Add(name + (string.IsNullOrWhiteSpace(current) ? ": installed version unknown; latest is " : ": update available: ") + latest.Label + ".");
                        else
                        {
                            var ok = await Settings.InstallLatestAsync(variant, true);
                            lines.Add(name + ": " + (ok ? Settings.LastInstallSummary : "update failed; see the Downloads section for details."));
                            if (!ok) failed = true;
                        }
                    }
                    catch (Exception ex) { failed = true; lines.Add(name + ": check/update failed: " + ex.Message); }
                }
                if (!failed) { Settings.Settings.LastUpdateCheckUtc = DateTime.UtcNow; SavePluginSettings(Settings.Settings); }
                return string.Join("\n", lines);
            }
            finally { updateGate.Release(); }
        }

        private bool ShouldCheckForUpdateNow()
        {
            var s = Settings?.Settings;
            if (s == null) return false;
            switch (s.UpdateCheck)
            {
                case DxvkManagerSettings.UpdateCheckFrequency.Never:
                    return false;
                case DxvkManagerSettings.UpdateCheckFrequency.OnLaunch:
                    return true;
                case DxvkManagerSettings.UpdateCheckFrequency.Weekly:
                    return !s.LastUpdateCheckUtc.HasValue ||
                           (DateTime.UtcNow - s.LastUpdateCheckUtc.Value) >= TimeSpan.FromDays(7);
                case DxvkManagerSettings.UpdateCheckFrequency.Monthly:
                    return !s.LastUpdateCheckUtc.HasValue ||
                           (DateTime.UtcNow - s.LastUpdateCheckUtc.Value) >= TimeSpan.FromDays(30);
                default:
                    return false;
            }
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            try
            {
                PlayniteApi.Database.Games.ItemCollectionChanged -= Games_ItemCollectionChanged;
                PlayniteApi.Database.Games.ItemUpdated -= Games_ItemUpdated;
                InputManager.Current.PreProcessInput -= OnPreProcessInput;
            }
            catch { }
            base.OnApplicationStopped(args);
        }

        private void OnPreProcessInput(object sender, PreProcessInputEventArgs e)
        {
            if (hotkeyHandling) return;

            var keyEvent = e?.StagingItem?.Input as KeyEventArgs;
            if (keyEvent == null) return;
            // Playnite Fullscreen turns controller buttons into synthetic key events, and unmapped buttons
            // arrive as Key.None. Reading IsDown/IsRepeat on those makes WPF validate the key and throw
            // InvalidEnumArgumentException, which Playnite reports as a crash. Ignore them.
            try
            {
                var rawKey = keyEvent.Key == Key.System ? keyEvent.SystemKey : keyEvent.Key;
                if (rawKey == Key.None) return;
                if (keyEvent.IsRepeat || !keyEvent.IsDown) return;
            }
            catch { return; }
            if (keyEvent.RoutedEvent != null && keyEvent.RoutedEvent != Keyboard.KeyDownEvent && keyEvent.RoutedEvent != Keyboard.PreviewKeyDownEvent)
                return;

            var focused = Keyboard.FocusedElement;
            var focusedElement = focused as FrameworkElement;
            // Let hotkey-capture boxes receive their own key presses. For normal controls,
            // still allow modified shortcuts (Ctrl/Alt/Win) and function keys to toggle the window.
            if (focusedElement != null &&
                (focusedElement.Name == "PlayniteMenuHotkeyCapture" ||
                 focusedElement.Name == "GlobalSettingsHotkeyCapture")) return;
            if (focused is TextBoxBase || focused is PasswordBox || focused is ComboBox)
            {
                var modifiers = Keyboard.Modifiers;
                var key = keyEvent.Key == Key.System ? keyEvent.SystemKey : keyEvent.Key;
                bool modified = (modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0;
                bool functionKey = (int)key >= (int)Key.F1 && (int)key <= (int)Key.F24;
                if (!modified && !functionKey) return;
            }

            var settings = Settings.Settings;
            if (settings == null) return;

            var gameHotkey = settings.PlayniteMenuHotkey;
            var settingsHotkey = settings.GlobalSettingsHotkey;
            var isGameHotkey = !string.IsNullOrWhiteSpace(gameHotkey)
                && !string.Equals(gameHotkey, "None", StringComparison.OrdinalIgnoreCase)
                && PlayniteHotkey.Matches(gameHotkey, keyEvent);
            var isSettingsHotkey = !string.IsNullOrWhiteSpace(settingsHotkey)
                && !string.Equals(settingsHotkey, "None", StringComparison.OrdinalIgnoreCase)
                && PlayniteHotkey.Matches(settingsHotkey, keyEvent);

            if (!isGameHotkey && !isSettingsHotkey) return;

            keyEvent.Handled = true;
            hotkeyHandling = true;
            try
            {
                if (isSettingsHotkey)
                {
                    try { OpenGlobalSettingsWindow(); }
                    catch (Exception ex) { logger.Error(ex, "DXVK Manager: global settings shortcut failed"); }
                    return;
                }

                // The shortcut toggles: while the panel is open it closes it, whichever game is selected.
                if (CloseOpenGameWindow()) return;

                var game = PlayniteApi.MainView.SelectedGames?.FirstOrDefault();
                if (game == null) return;
                try { OpenGameDxvkWindow(game); }
                catch (Exception ex) { logger.Error(ex, "DXVK Manager: Playnite shortcut failed"); }
            }
            finally
            {
                Application.Current?.Dispatcher?.BeginInvoke(new Action(() => hotkeyHandling = false),
                    System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private bool CloseOpenGameWindow()
        {
            var window = openGameSettingsWindow;
            if (window == null) return false;
            try
            {
                if (window.IsVisible)
                {
                    window.Close();
                    return true;
                }
            }
            catch { }
            openGameSettingsWindow = null;
            openGameSettingsGameId = null;
            return false;
        }

        private void Games_ItemCollectionChanged(object sender, ItemCollectionChangedEventArgs<Game> e)
        {
            if (!Settings.Settings.AnyAutoInjectEnabled) return;
            foreach (var game in e?.AddedItems ?? Enumerable.Empty<Game>()) ScheduleAutoInject(game);
        }

        public override void OnGameInstalled(OnGameInstalledEventArgs args)
        {
            if (args?.Game != null) ScheduleAutoInject(args.Game, true);
        }

        private void Games_ItemUpdated(object sender, ItemUpdatedEventArgs<Game> e)
        {
            if (!Settings.Settings.AnyAutoInjectEnabled) return;
            if (e?.UpdatedItems != null)
                foreach (var item in e.UpdatedItems)
                    if (item?.NewData != null) ScheduleAutoInject(item.NewData);
        }

        private void ScheduleAutoInject(Game game, bool force = false)
        {
            if (game == null || !autoInjectPending.TryAdd(game.Id, 0)) return;
            DxvkLog.Verbose($"auto-inject scheduled for '{game.Name}' (checks again in 30 s)");
            _ = Task.Run(async () =>
            {
                try
                {
                    // Match ReShade Manager's install grace period so importers and
                    // other add-ons can finish setting up the game's install path.
                    await Task.Delay(30000).ConfigureAwait(false);
                    var current = PlayniteApi.Database.Games.Get(game.Id);
                    if (current == null) return;
                    var operation = Application.Current.Dispatcher.InvokeAsync(() => AutoInjectGameAsync(current, force));
                    await operation.Task.Unwrap();
                }
                catch (Exception ex) { logger.Warn(ex, "DXVK Manager: automatic injection scheduling failed"); }
                finally { autoInjectPending.TryRemove(game.Id, out _); }
            });
        }

        /// <summary>
        /// Goes through every installed game in the library and auto-injects where allowed. Runs shortly after
        /// Playnite starts and right after the switch is turned on. Games decided before are skipped quickly.
        /// </summary>
        internal void StartAutoInjectSweep(int delayMs)
        {
            if (Settings?.Settings == null || !Settings.Settings.AnyAutoInjectEnabled) return;
            if (System.Threading.Interlocked.Exchange(ref autoInjectSweepRunning, 1) == 1) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (delayMs > 0) await Task.Delay(delayMs).ConfigureAwait(false);
                    var ids = PlayniteApi.Database.Games
                        .Where(g => g != null && g.IsInstalled && !string.IsNullOrWhiteSpace(g.InstallDirectory))
                        .Select(g => g.Id)
                        .ToList();
                    DxvkLog.Verbose($"auto-inject library sweep: {ids.Count} installed game(s)");

                    foreach (var id in ids)
                    {
                        if (!Settings.Settings.AnyAutoInjectEnabled) break;
                        if (!autoInjectPending.TryAdd(id, 0)) continue;
                        try
                        {
                            var game = PlayniteApi.Database.Games.Get(id);
                            if (game == null) continue;
                            var operation = Application.Current.Dispatcher.InvokeAsync(() => AutoInjectGameAsync(game, false));
                            await operation.Task.Unwrap().ConfigureAwait(false);
                        }
                        catch (Exception ex) { logger.Warn(ex, "DXVK Manager: library sweep failed for a game"); }
                        finally { autoInjectPending.TryRemove(id, out _); }
                        await Task.Delay(100).ConfigureAwait(false); // keep Playnite responsive
                    }
                }
                catch (Exception ex) { logger.Warn(ex, "DXVK Manager: auto-inject library sweep failed"); }
                finally { System.Threading.Interlocked.Exchange(ref autoInjectSweepRunning, 0); }
            });
        }

        /// <summary>Must run on the UI thread. Applies every auto-inject rule to one game.</summary>
        private async Task AutoInjectGameAsync(Game current, bool force)
        {
            try
            {
                var s = Settings.Settings;
                if (s == null || !s.AnyAutoInjectEnabled || string.IsNullOrWhiteSpace(current.InstallDirectory))
                    return;
                if (current.GameActions != null && current.GameActions.Any(a => a.Type == GameActionType.Emulator))
                {
                    DxvkLog.Verbose($"auto-inject skipped for '{current.Name}': emulator game");
                    return;
                }
                if (current.Platforms != null && current.Platforms.Count > 0 && !current.Platforms.Any(p =>
                    string.Equals(p?.SpecificationId, "pc_windows", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p?.Name, "Windows", StringComparison.OrdinalIgnoreCase) ||
                    (p?.Name ?? string.Empty).StartsWith("PC (Windows)", StringComparison.OrdinalIgnoreCase)))
                {
                    DxvkLog.Verbose($"auto-inject skipped for '{current.Name}': not a Windows PC game");
                    return;
                }

                var existing = ConfigStore.Load(current.Id);
                if (existing?.Enabled == true || existing?.AutoInjectDisabled == true)
                {
                    DxvkLog.Verbose($"auto-inject skipped for '{current.Name}': " +
                        (existing.Enabled ? "DXVK already injected" : "DXVK was removed by the user"));
                    return;
                }

                // Each game is decided once (a fresh install always gets a new look).
                // The switch combination is part of the key, so changing a switch re-evaluates the games it affects.
                var checkedKey = current.Id + "|" + current.InstallDirectory + "|" + s.AutoInjectMask;
                if (force) autoInjectChecked.TryRemove(checkedKey, out _);
                if (autoInjectChecked.ContainsKey(checkedKey)) return;

                var vm = new GameSettingsViewModel(this, current);
                var conclusive = await vm.AutoInjectAsync();
                if (conclusive && autoInjectChecked.TryAdd(checkedKey, 0))
                    SaveAutoInjectChecked();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "DXVK Manager: automatic injection failed for " + current.Name);
            }
        }

        public void OpenGlobalSettingsWindow()
        {
            if (openGlobalSettingsWindow != null)
            {
                try
                {
                    if (openGlobalSettingsWindow.IsVisible)
                    {
                        openGlobalSettingsWindow.Close();
                        return;
                    }
                }
                catch { }
                openGlobalSettingsWindow = null;
            }

            Settings.BeginEdit();
            var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = true
            });
            window.Title = "DXVK Manager — Settings";
            window.Width = 760;
            window.Height = 820;
            window.MinWidth = 620;
            window.MinHeight = 520;
            window.ResizeMode = ResizeMode.CanResize;
            AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            window.SetResourceReference(Control.BackgroundProperty, "DxvkBg");
            System.ComponentModel.PropertyChangedEventHandler appearanceChanged = (sender, args) =>
            {
                if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(DxvkManagerSettings.ThemePreset) ||
                    args.PropertyName == nameof(DxvkManagerSettings.GlassEffect))
                    AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            };
            Settings.Settings.PropertyChanged += appearanceChanged;
            window.AllowsTransparency = false;
            WindowEscapeClose.Attach(window);
            var dock = new DockPanel();
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(10)
            };
            var save = new Button { Content = "Save", MinWidth = 90, Margin = new Thickness(4) };
            var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(4) };
            save.Click += (s, e) => { Settings.EndEdit(); window.DialogResult = true; window.Close(); };
            cancel.Click += (s, e) => { Settings.CancelEdit(); window.DialogResult = false; window.Close(); };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom);
            dock.Children.Add(buttons);
            var settingsView = new DxvkManagerSettingsView { DataContext = Settings };
            var buttonStyle = settingsView.TryFindResource("GlobalSettingsButton") as Style;
            if (buttonStyle != null)
            {
                save.Style = buttonStyle;
                save.SetResourceReference(Control.BackgroundProperty, "UiPrimary");
                save.SetResourceReference(Control.ForegroundProperty, "UiPrimaryText");
                cancel.Style = buttonStyle;
            }
            dock.Children.Add(settingsView);
            window.Content = dock;
            openGlobalSettingsWindow = window;
            window.Closed += (_, __) =>
            {
                if (ReferenceEquals(openGlobalSettingsWindow, window)) openGlobalSettingsWindow = null;
            };
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Loaded += (_, __) =>
            {
                try
                {
                    var work = SystemParameters.WorkArea;
                    window.Left = work.Left + Math.Max(0, (work.Width - window.ActualWidth) / 2);
                    window.Top = work.Top + Math.Max(0, (work.Height - window.ActualHeight) / 2);
                }
                catch { }
            };
            try { window.ShowDialog(); }
            finally { Settings.Settings.PropertyChanged -= appearanceChanged; }
            if (window.DialogResult != true) Settings.CancelEdit();
        }

        public override ISettings GetSettings(bool firstRunSettings) => Settings;

        public override UserControl GetSettingsView(bool firstRunSettings) => new DxvkManagerSettingsView();

        // ---------------------------------------------------------------
        // Topbar icon — now opens the per-game DXVK panel for whatever
        // game is currently selected in the library, instead of jumping to
        // the global (F9) settings page.
        // ---------------------------------------------------------------
        public override IEnumerable<TopPanelItem> GetTopPanelItems()
        {
            if (Settings?.Settings?.ShowTopPanelIcon == false)
                yield break;

            yield return new TopPanelItem
            {
                Icon = BuildTopPanelIcon(),
                Title = "DXVK Manager — manage DXVK for the selected game",
                Activated = () =>
                {
                    try
                    {
                        var game = PlayniteApi.MainView.SelectedGames?.FirstOrDefault();
                        if (game == null)
                        {
                            PlayniteApi.Dialogs.ShowMessage(
                                "Select a game in your library first, then click this icon to " +
                                "detect, inject, or remove DXVK for it.",
                                "DXVK Manager");
                            return;
                        }

                        OpenGameDxvkWindow(game);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "DXVK Manager: topbar icon action failed");
                        SafeShowError("Couldn't open the DXVK panel for the selected game.", ex);
                    }
                }
            };
        }

        /// <summary>
        /// Small self-drawn "DX / VK" badge (DirectX blue over Vulkan red) so the
        /// topbar icon reads as DXVK at a glance instead of a generic gear.
        /// </summary>
        private static FrameworkElement BuildTopPanelIcon()
        {
            var badge = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x26)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x58, 0x58, 0x60)),
                BorderThickness = new Thickness(1),
                SnapsToDevicePixels = true
            };

            var stack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            stack.Children.Add(new TextBlock
            {
                Text = "DX",
                FontSize = 8,
                FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Segoe UI"),
                Foreground = new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), // DirectX-ish blue
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, -1)
            });
            stack.Children.Add(new TextBlock
            {
                Text = "VK",
                FontSize = 8,
                FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Segoe UI"),
                Foreground = new SolidColorBrush(Color.FromRgb(0xE4, 0x3A, 0x3A)), // Vulkan-ish red
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 1)
            });

            badge.Child = stack;
            return badge;
        }

        // ---------------------------------------------------------------
        // Per-game context menu
        // ---------------------------------------------------------------
        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            yield return new GameMenuItem
            {
                Description = "Manage DXVK",
                MenuSection = "DXVK Manager",
                Action = a =>
                {
                    // Every path out of this delegate must be caught: Playnite invokes
                    // GameMenuItem.Action directly from the UI dispatcher with nothing
                    // guarding it, so an uncaught exception here (e.g. from opening the
                    // window) takes the whole app down instead of just this feature.
                    try
                    {
                        var game = a.Games?.FirstOrDefault();
                        if (game == null) return;

                        OpenGameDxvkWindow(game);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "DXVK Manager: game menu action failed");
                        SafeShowError("Couldn't open the DXVK panel for this game.", ex);
                    }
                }
            };
        }

        // ---------------------------------------------------------------
        // Main menu — library-wide scan
        // ---------------------------------------------------------------
        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem
            {
                Description = "Open global settings",
                MenuSection = "DXVK Manager",
                Action = a => OpenGlobalSettingsWindow()
            };
            yield return new MainMenuItem
            {
                Description = "Scan library for DXVK-compatible games...",
                MenuSection = "@DXVK Manager",
                Action = a =>
                {
                    try
                    {
                        var vm = new DxvkScanViewModel(this);
                        var window = new DxvkScanWindow
                        {
                            DataContext = vm
                        };
                        AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
                        AttachOwner(window);
                        window.ShowDialog();
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "DXVK Manager: library scan window failed to open");
                        SafeShowError("Couldn't open the DXVK library scan window.", ex);
                    }
                }
            };
        }

        /// <summary>
        /// Shared by the topbar icon and the game context menu: opens the per-game
        /// Detect/Inject/Remove window for a single game. Uses Playnite's own
        /// CreateWindow instead of a raw custom-chrome Window — it gets native title bar/theme integration for
        /// free and CreateWindow's owner handling is what Playnite itself manages, so this
        /// also sidesteps the fullscreen-mode null-owner crash the old AttachOwner() hack
        /// worked around by hand.
        /// </summary>
        private void OpenGameDxvkWindow(Game game)
        {
            if (game == null) return;

            // Match ReShade Manager: invoking the panel again for the same game toggles it closed.
            if (openGameSettingsWindow != null && openGameSettingsGameId == game.Id)
            {
                try
                {
                    if (openGameSettingsWindow.IsVisible)
                    {
                        openGameSettingsWindow.Close();
                        return;
                    }
                }
                catch { }
                openGameSettingsWindow = null;
                openGameSettingsGameId = null;
            }

            var vm = new GameSettingsViewModel(this, game);
            var view = new GameSettingsView { DataContext = vm };

            var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = false
            });

            window.Title = $"DXVK Manager — {game.Name}";
            window.Content = view;
            AppearancePalette.Apply(view, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            window.SetResourceReference(Control.BackgroundProperty, "DxvkBg");
            System.ComponentModel.PropertyChangedEventHandler gameAppearanceChanged = (sender, args) =>
            {
                if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(DxvkManagerSettings.ThemePreset) ||
                    args.PropertyName == nameof(DxvkManagerSettings.GlassEffect))
                {
                    AppearancePalette.Apply(view, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
                    AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
                }
            };
            Settings.Settings.PropertyChanged += gameAppearanceChanged;
            window.Width = 520;
            window.MinWidth = 520;
            window.SizeToContent = SizeToContent.Height;
            window.ResizeMode = ResizeMode.NoResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;

            try
            {
                window.Owner = PlayniteApi.Dialogs.GetCurrentAppWindow();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "DXVK Manager: could not resolve current app window");
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            vm.CloseRequested = () => window.Close();
            WindowEscapeClose.Attach(window);

            // Show the window immediately. Detect() can take several seconds on large
            // game EXEs (it may scan up to several MB looking for embedded API strings),
            // so running it before ShowDialog made the panel feel frozen for ~5s.
            vm.StatusText = "Detecting…";
            vm.DetectedApiText = "Detecting…";
            vm.DetectedArchitectureText = "Detecting…";

            openGameSettingsWindow = window;
            openGameSettingsGameId = game.Id;
            window.Closed += (_, __) =>
            {
                if (ReferenceEquals(openGameSettingsWindow, window))
                {
                    openGameSettingsWindow = null;
                    openGameSettingsGameId = null;
                }
            };

            window.Loaded += (_, __) =>
            {
                try
                {
                    vm.Detect();
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "DXVK Manager: Detect() failed on window open");
                    vm.StatusText = $"Couldn't check DXVK status for this game: {ex.Message}";
                }
            };

            try { window.ShowDialog(); }
            finally
            {
                Settings.Settings.PropertyChanged -= gameAppearanceChanged;
                if (ReferenceEquals(openGameSettingsWindow, window))
                {
                    openGameSettingsWindow = null;
                    openGameSettingsGameId = null;
                }
            }
        }

        /// <summary>
        /// Sets Window.Owner defensively. Still used by the library scan window
        /// (DxvkScanWindow), which is a plain Window rather than a CreateWindow-hosted
        /// UserControl. GetCurrentAppWindow() can return null in some Playnite modes
        /// (e.g. fullscreen), and a Window with WindowStartupLocation set to CenterOwner
        /// but a null Owner throws InvalidOperationException the moment ShowDialog() is
        /// called. Falling back to CenterScreen avoids it.
        /// </summary>
        private void AttachOwner(Window window)
        {
            Window owner = null;
            try
            {
                owner = PlayniteApi.Dialogs.GetCurrentAppWindow();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "DXVK Manager: could not resolve current app window");
            }

            if (owner != null)
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
        }

        private void SafeShowError(string message, Exception ex)
        {
            try
            {
                PlayniteApi.Dialogs.ShowErrorMessage($"{message}\n\n{ex.Message}", "DXVK Manager");
            }
            catch
            {
                // If even the error dialog can't be shown, swallow it — logging above
                // already captured the details, and this must never throw further.
            }
        }

        /// <summary>
        /// Modules for everything the exe was found to use — the primary API plus any
        /// <see cref="DxvkDetectionResult.AlsoApis"/> (e.g. a D3D9+D3D11 exe gets d3d9, d3d11 and dxgi).
        /// </summary>
        internal static DxvkModule ModulesForDetection(DxvkDetectionResult detection)
        {
            var modules = ModulesForApi(detection.Api);
            foreach (var also in detection.AlsoApis)
                modules |= ModulesForApi(also);
            return modules;
        }

        internal static DxvkModule ModulesForApi(DxvkApiVersion api)
        {
            switch (api)
            {
                case DxvkApiVersion.D3D7: return DxvkModule.DDraw;
                case DxvkApiVersion.D3D8: return DxvkModule.D3D8 | DxvkModule.D3D9; // d3d8.dll is a wrapper over d3d9.dll
                case DxvkApiVersion.D3D9: return DxvkModule.D3D9;
                case DxvkApiVersion.D3D10: return DxvkModule.D3D10Core | DxvkModule.Dxgi;
                case DxvkApiVersion.D3D11: return DxvkModule.D3D11 | DxvkModule.Dxgi;
                default: return DxvkModule.None; // D3D12 or Unknown — leave it alone
            }
        }
    }
}
