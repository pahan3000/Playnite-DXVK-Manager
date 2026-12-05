using System;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    public class DxvkManagerSettings : ObservableObject
    {
        private string dxvkFolderPath;
        /// <summary>Folder for standard DXVK (doitsujin) — x32/ and x64/.</summary>
        public string DxvkFolderPath
        {
            get => dxvkFolderPath;
            set => SetValue(ref dxvkFolderPath, value);
        }

        private string gplAsyncFolderPath;
        /// <summary>Folder for DXVK gplasync — x32/ and x64/.</summary>
        public string GplAsyncFolderPath
        {
            get => gplAsyncFolderPath;
            set => SetValue(ref gplAsyncFolderPath, value);
        }

        private string lowLatencyFolderPath;
        /// <summary>Folder for DXVK low latency — x32/ and x64/.</summary>
        public string LowLatencyFolderPath
        {
            get => lowLatencyFolderPath;
            set => SetValue(ref lowLatencyFolderPath, value);
        }

        private string d7vkFolderPath;
        /// <summary>Folder for D7VK (ddraw.dll for DirectX 7) — x32/ and x64/.</summary>
        public string D7vkFolderPath
        {
            get => d7vkFolderPath;
            set => SetValue(ref d7vkFolderPath, value);
        }

        private string gplAllFolderPath;
        /// <summary>Folder for DXVK-GPLALL — x32/ and x64/.</summary>
        public string GplAllFolderPath
        {
            get => gplAllFolderPath;
            set => SetValue(ref gplAllFolderPath, value);
        }

        private DxvkVariant defaultVariant = DxvkVariant.Standard;
        /// <summary>Which build is used when a game has no per-game override.</summary>
        public DxvkVariant DefaultVariant
        {
            get => defaultVariant;
            set => SetValue(ref defaultVariant, value);
        }

        private bool injectD3D9 = true;
        public bool InjectD3D9 { get => injectD3D9; set => SetValue(ref injectD3D9, value); }

        private bool injectD3D10Core = true;
        public bool InjectD3D10Core { get => injectD3D10Core; set => SetValue(ref injectD3D10Core, value); }

        private bool injectD3D11 = true;
        public bool InjectD3D11 { get => injectD3D11; set => SetValue(ref injectD3D11, value); }

        private bool injectDxgi = true;
        public bool InjectDxgi { get => injectDxgi; set => SetValue(ref injectDxgi, value); }

        // One switch per DirectX version. Each covers only its own API, for new and already-installed games alike
        // (Easy Anti-Cheat games and games DXVK was removed from are always skipped).
        private bool autoInjectD3D9OnInstall = true;
        public bool AutoInjectD3D9OnInstall { get => autoInjectD3D9OnInstall; set => SetValue(ref autoInjectD3D9OnInstall, value); }

        private bool autoInjectD3D11OnInstall = true;
        public bool AutoInjectD3D11OnInstall { get => autoInjectD3D11OnInstall; set => SetValue(ref autoInjectD3D11OnInstall, value); }

        private bool autoInjectD3D8OnInstall = true;
        /// <summary>Auto-inject Direct3D 8 games (d3d8.dll + d3d9.dll from the selected DXVK build).</summary>
        public bool AutoInjectD3D8OnInstall { get => autoInjectD3D8OnInstall; set => SetValue(ref autoInjectD3D8OnInstall, value); }

        private bool autoInjectD3D7OnInstall = true;
        /// <summary>Auto-inject DirectDraw / Direct3D 7 games (ddraw.dll from D7VK).</summary>
        public bool AutoInjectD3D7OnInstall { get => autoInjectD3D7OnInstall; set => SetValue(ref autoInjectD3D7OnInstall, value); }

        /// <summary>True when any of the auto-inject switches is on.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public bool AnyAutoInjectEnabled => AutoInjectMask != 0;

        /// <summary>The four auto-inject switches as bits (DX7=1, DX8=2, DX9=4, DX10/11=8).</summary>
        [Newtonsoft.Json.JsonIgnore]
        public int AutoInjectMask =>
            (AutoInjectD3D7OnInstall ? 1 : 0) | (AutoInjectD3D8OnInstall ? 2 : 0) |
            (AutoInjectD3D9OnInstall ? 4 : 0) | (AutoInjectD3D11OnInstall ? 8 : 0);

        private bool verboseLogging;
        /// <summary>Write detailed detection / injection steps to Playnite's extensions.log (Settings &gt; Advanced).</summary>
        public bool VerboseLogging { get => verboseLogging; set => SetValue(ref verboseLogging, value); }

        private string playniteMenuHotkey = "None";
        /// <summary>Playnite library shortcut that opens the per-game DXVK panel.</summary>
        public string PlayniteMenuHotkey { get => playniteMenuHotkey; set => SetValue(ref playniteMenuHotkey, value); }

        private string globalSettingsHotkey = "None";
        /// <summary>Playnite library shortcut that opens this plugin's global settings window.</summary>
        public string GlobalSettingsHotkey { get => globalSettingsHotkey; set => SetValue(ref globalSettingsHotkey, value); }

        private bool installUpdatesOnLaunch;
        /// <summary>Update already-installed components at Playnite startup.</summary>
        public bool InstallUpdatesOnLaunch { get => installUpdatesOnLaunch; set => SetValue(ref installUpdatesOnLaunch, value); }

        private bool silentUpdates;
        /// <summary>Install updates found by scheduled checks without a notification.</summary>
        public bool SilentUpdates { get => silentUpdates; set => SetValue(ref silentUpdates, value); }

        private bool autoUpdateInjectedGames = true;
        /// <summary>After DXVK is installed or updated, replace the DLLs in every game it was injected into.</summary>
        public bool AutoUpdateInjectedGames { get => autoUpdateInjectedGames; set => SetValue(ref autoUpdateInjectedGames, value); }

        public enum UpdateCheckFrequency
        {
            Never,
            OnLaunch,
            Weekly,
            Monthly
        }

        private UpdateCheckFrequency updateCheckFrequency = UpdateCheckFrequency.Never;
        /// <summary>How often Playnite should check for a newer DXVK / DXVK gplasync build.</summary>
        public UpdateCheckFrequency UpdateCheck
        {
            get => updateCheckFrequency;
            set => SetValue(ref updateCheckFrequency, value);
        }

        /// <summary>Legacy bool mapped onto <see cref="UpdateCheck"/> for older settings files.</summary>
        public bool AutoUpdateOnLaunch
        {
            get => UpdateCheck == UpdateCheckFrequency.OnLaunch;
            set
            {
                if (value && UpdateCheck == UpdateCheckFrequency.Never)
                    UpdateCheck = UpdateCheckFrequency.OnLaunch;
                else if (!value && UpdateCheck == UpdateCheckFrequency.OnLaunch)
                    UpdateCheck = UpdateCheckFrequency.Never;
            }
        }

        private DateTime? lastUpdateCheckUtc;
        public DateTime? LastUpdateCheckUtc
        {
            get => lastUpdateCheckUtc;
            set => SetValue(ref lastUpdateCheckUtc, value);
        }

        private bool notifyOnInject = true;
        /// <summary>Show a notification when DXVK was injected and checked to be in place.</summary>
        public bool NotifyOnInject { get => notifyOnInject; set => SetValue(ref notifyOnInject, value); }

        private bool notifyOnUpdateAvailable = true;
        /// <summary>Show a notification when a newer DXVK build was installed on an automatic check.</summary>
        public bool NotifyOnUpdateAvailable { get => notifyOnUpdateAvailable; set => SetValue(ref notifyOnUpdateAvailable, value); }

        private string themePreset = "Steam";
        public string ThemePreset
        {
            get => themePreset;
            set => SetValue(ref themePreset,
                string.Equals(value, "Steam Dark", StringComparison.OrdinalIgnoreCase) ? "Steam Dark" :
                string.Equals(value, "Windows 11", StringComparison.OrdinalIgnoreCase) ? "Windows 11" :
                string.Equals(value, "Playnite", StringComparison.OrdinalIgnoreCase) ? "Playnite" : "Steam");
        }

        private bool glassEffect;
        /// <summary>Use the translucent glass treatment in the extension's settings and panels.</summary>
        public bool GlassEffect
        {
            get => glassEffect;
            set => SetValue(ref glassEffect, value);
        }

        private bool showTopPanelIcon = true;
        /// <summary>Show the DXVK top-bar icon in Playnite.</summary>
        public bool ShowTopPanelIcon { get => showTopPanelIcon; set => SetValue(ref showTopPanelIcon, value); }

        /// <summary>All DXVK modules — per-game detection decides which ones to inject.</summary>
        public DxvkModule GetEnabledModuleMask()
        {
            return DxvkModule.D3D9 | DxvkModule.D3D10Core | DxvkModule.D3D11 | DxvkModule.Dxgi;
        }

        public string GetFolderForVariant(DxvkVariant variant)
        {
            if (variant == DxvkVariant.GplAsync)
            {
                if (!string.IsNullOrWhiteSpace(GplAsyncFolderPath))
                    return GplAsyncFolderPath;
                if (!string.IsNullOrWhiteSpace(DxvkFolderPath))
                    return DxvkInstaller.GplAsyncFolderFor(DxvkFolderPath);
                return null;
            }
            if (variant == DxvkVariant.LowLatency)
            {
                if (!string.IsNullOrWhiteSpace(LowLatencyFolderPath))
                    return LowLatencyFolderPath;
                if (!string.IsNullOrWhiteSpace(DxvkFolderPath))
                    return DxvkInstaller.LowLatencyFolderFor(DxvkFolderPath);
                return null;
            }
            if (variant == DxvkVariant.GplAll)
            {
                if (!string.IsNullOrWhiteSpace(GplAllFolderPath))
                    return GplAllFolderPath;
                if (!string.IsNullOrWhiteSpace(DxvkFolderPath))
                    return DxvkInstaller.GplAllFolderFor(DxvkFolderPath);
                return null;
            }
            if (variant == DxvkVariant.D7vk)
            {
                if (!string.IsNullOrWhiteSpace(D7vkFolderPath))
                    return D7vkFolderPath;
                if (!string.IsNullOrWhiteSpace(DxvkFolderPath))
                    return DxvkInstaller.D7vkFolderFor(DxvkFolderPath);
                return null;
            }
            return DxvkFolderPath;
        }

        public DxvkManagerSettings Clone()
        {
            return new DxvkManagerSettings
            {
                DxvkFolderPath = DxvkFolderPath,
                GplAsyncFolderPath = GplAsyncFolderPath,
                LowLatencyFolderPath = LowLatencyFolderPath,
                GplAllFolderPath = GplAllFolderPath,
                D7vkFolderPath = D7vkFolderPath,
                DefaultVariant = DefaultVariant,
                InjectD3D9 = InjectD3D9,
                InjectD3D10Core = InjectD3D10Core,
                InjectD3D11 = InjectD3D11,
                InjectDxgi = InjectDxgi,
                AutoInjectD3D9OnInstall = AutoInjectD3D9OnInstall,
                AutoInjectD3D11OnInstall = AutoInjectD3D11OnInstall,
                AutoInjectD3D8OnInstall = AutoInjectD3D8OnInstall,
                AutoInjectD3D7OnInstall = AutoInjectD3D7OnInstall,
                VerboseLogging = VerboseLogging,
                PlayniteMenuHotkey = PlayniteMenuHotkey,
                GlobalSettingsHotkey = GlobalSettingsHotkey,
                AutoUpdateInjectedGames = AutoUpdateInjectedGames,
                InstallUpdatesOnLaunch = InstallUpdatesOnLaunch,
                SilentUpdates = SilentUpdates,
                UpdateCheck = UpdateCheck,
                LastUpdateCheckUtc = LastUpdateCheckUtc,
                NotifyOnInject = NotifyOnInject,
                NotifyOnUpdateAvailable = NotifyOnUpdateAvailable,
                ShowTopPanelIcon = ShowTopPanelIcon,
                ThemePreset = ThemePreset,
                GlassEffect = GlassEffect
            };
        }

        public void CopyFrom(DxvkManagerSettings other)
        {
            if (other == null) return;
            DxvkFolderPath = other.DxvkFolderPath;
            GplAsyncFolderPath = other.GplAsyncFolderPath;
            LowLatencyFolderPath = other.LowLatencyFolderPath;
            GplAllFolderPath = other.GplAllFolderPath;
            D7vkFolderPath = other.D7vkFolderPath;
            DefaultVariant = other.DefaultVariant;
            InjectD3D9 = other.InjectD3D9;
            InjectD3D10Core = other.InjectD3D10Core;
            InjectD3D11 = other.InjectD3D11;
            InjectDxgi = other.InjectDxgi;
            AutoInjectD3D9OnInstall = other.AutoInjectD3D9OnInstall;
            AutoInjectD3D11OnInstall = other.AutoInjectD3D11OnInstall;
            AutoInjectD3D8OnInstall = other.AutoInjectD3D8OnInstall;
            AutoInjectD3D7OnInstall = other.AutoInjectD3D7OnInstall;
            VerboseLogging = other.VerboseLogging;
            PlayniteMenuHotkey = other.PlayniteMenuHotkey;
            GlobalSettingsHotkey = other.GlobalSettingsHotkey;
            AutoUpdateInjectedGames = other.AutoUpdateInjectedGames;
            InstallUpdatesOnLaunch = other.InstallUpdatesOnLaunch;
            SilentUpdates = other.SilentUpdates;
            UpdateCheck = other.UpdateCheck;
            LastUpdateCheckUtc = other.LastUpdateCheckUtc;
            NotifyOnInject = other.NotifyOnInject;
            NotifyOnUpdateAvailable = other.NotifyOnUpdateAvailable;
            ShowTopPanelIcon = other.ShowTopPanelIcon;
            ThemePreset = other.ThemePreset;
            GlassEffect = other.GlassEffect;
        }
    }
}
