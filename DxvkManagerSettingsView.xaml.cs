using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    public partial class DxvkManagerSettingsView : UserControl
    {
        public DxvkManagerSettingsView()
        {
            InitializeComponent();
            Loaded += (_, __) => AttachAppearance();
            Unloaded += (_, __) => DetachAppearance();
            DataContextChanged += (_, __) => { if (IsLoaded) AttachAppearance(); };
        }

        private DxvkManagerSettings appearanceSettings;
        private DxvkManagerSettingsViewModel appearanceVm;
        private void AttachAppearance()
        {
            DetachAppearance();
            appearanceVm = Vm;
            if (appearanceVm != null) appearanceVm.PropertyChanged += ViewModelChanged;
            appearanceSettings = appearanceVm?.Settings;
            if (appearanceSettings != null) appearanceSettings.PropertyChanged += AppearanceChanged;
            AppearancePalette.Apply(this, appearanceSettings?.ThemePreset, appearanceSettings?.GlassEffect == true);
            EnsureBuildTabSelected();
        }
        private void DetachAppearance()
        {
            if (appearanceVm != null) appearanceVm.PropertyChanged -= ViewModelChanged;
            if (appearanceSettings != null) appearanceSettings.PropertyChanged -= AppearanceChanged;
            appearanceVm = null;
            appearanceSettings = null;
        }
        private void ViewModelChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(DxvkManagerSettingsViewModel.Settings)) AttachAppearance();
            if (e.PropertyName == nameof(DxvkManagerSettingsViewModel.StandardBuildInstalled) ||
                e.PropertyName == nameof(DxvkManagerSettingsViewModel.GplAsyncBuildInstalled) ||
                e.PropertyName == nameof(DxvkManagerSettingsViewModel.LowLatencyBuildInstalled) ||
                e.PropertyName == nameof(DxvkManagerSettingsViewModel.GplAllBuildInstalled) ||
                e.PropertyName == nameof(DxvkManagerSettingsViewModel.NoInstalledBuilds))
                EnsureBuildTabSelected();
        }

        /// <summary>
        /// The build tabs are only shown for installed builds; the General tab is always there and,
        /// once chosen, stays selected. When the selected build tab is not (or no longer) installed —
        /// first open, or after a build was removed — move to the default build's tab if it is
        /// installed, otherwise to the first installed one, otherwise to General.
        /// </summary>
        private void EnsureBuildTabSelected()
        {
            var vm = Vm;
            if (vm == null) return;
            if (CfgTabGeneral.IsChecked == true) return;

            var tabs = new[]
            {
                new { Tab = CfgTabDxvk, Variant = DxvkVariant.Standard, Installed = vm.StandardBuildInstalled },
                new { Tab = CfgTabGplAsync, Variant = DxvkVariant.GplAsync, Installed = vm.GplAsyncBuildInstalled },
                new { Tab = CfgTabLowLatency, Variant = DxvkVariant.LowLatency, Installed = vm.LowLatencyBuildInstalled },
                new { Tab = CfgTabGplAll, Variant = DxvkVariant.GplAll, Installed = vm.GplAllBuildInstalled },
            };

            var current = tabs.FirstOrDefault(t => t.Tab.IsChecked == true);
            if (current != null && current.Installed) return;

            var preferred = vm.Settings == null
                ? null
                : tabs.FirstOrDefault(t => t.Installed && t.Variant == vm.Settings.DefaultVariant);
            var pick = preferred ?? tabs.FirstOrDefault(t => t.Installed);
            if (pick != null) pick.Tab.IsChecked = true;
            else CfgTabGeneral.IsChecked = true;
        }
        private void AppearanceChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(DxvkManagerSettings.ThemePreset) ||
                e.PropertyName == nameof(DxvkManagerSettings.GlassEffect))
                AppearancePalette.Apply(this, appearanceSettings?.ThemePreset, appearanceSettings?.GlassEffect == true);
        }

        private DxvkManagerSettingsViewModel Vm => DataContext as DxvkManagerSettingsViewModel;

        private void CapturePlayniteHotkey_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = Vm;
            if (vm?.Settings == null || !PlayniteHotkey.TryCapture(e, out var binding)) return;
            vm.Settings.PlayniteMenuHotkey = binding;
            e.Handled = true;
        }

        private void ClearPlayniteHotkey_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm?.Settings != null) vm.Settings.PlayniteMenuHotkey = "None";
        }

        private void CaptureGlobalSettingsHotkey_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = Vm;
            if (vm?.Settings == null || !PlayniteHotkey.TryCapture(e, out var binding)) return;
            vm.Settings.GlobalSettingsHotkey = binding;
            e.Handled = true;
        }

        private void ClearGlobalSettingsHotkey_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm?.Settings != null) vm.Settings.GlobalSettingsHotkey = "None";
        }

        private void OpenDownloadPage_Click(object sender, RoutedEventArgs e)
        {
            var url = (sender as Button)?.Tag as string;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Host, "gitlab.com", StringComparison.OrdinalIgnoreCase)))
                return;

            try
            {
                Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the project page:\n" + ex.Message, "DXVK Manager");
            }
        }
    }
}
