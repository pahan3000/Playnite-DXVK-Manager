using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Playnite.SDK;
using DxvkManager.Dxvk;

namespace DxvkManager
{
    /// <summary>A dxvk.conf key/value row, retaining its original text until edited.</summary>
    internal sealed class DxvkConfigEntry : INotifyPropertyChanged
    {
        private string key;
        private string value;

        public string Key
        {
            get => key;
            set
            {
                if (string.Equals(key, value, StringComparison.Ordinal)) return;
                key = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Key)));
            }
        }

        public string Value
        {
            get => value;
            set
            {
                if (string.Equals(this.value, value, StringComparison.Ordinal)) return;
                this.value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBooleanValue)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BooleanValue)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowToggle)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowText)));
            }
        }

        private IList<string> choices = new List<string>();

        /// <summary>Fixed values offered in a drop-down (e.g. Auto/True/False); empty for free input and plain switches.</summary>
        public IList<string> Choices => choices;

        /// <summary>What the setting does, from the reference file; empty when unknown.</summary>
        public string Description { get; private set; } = string.Empty;

        public bool ShowChoices => choices.Count > 0;
        public bool ShowToggle => IsBooleanValue && !ShowChoices;
        public bool ShowText => !ShowToggle && !ShowChoices;

        /// <summary>Attaches the documentation of a known option (or clears it when the key is not known).</summary>
        public void ApplyOption(DxvkConfOption option)
        {
            var list = option?.Choices ?? new List<string>();
            var onlyBoolean = list.Count > 0 && list.All(c =>
                string.Equals(c, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c, "false", StringComparison.OrdinalIgnoreCase));
            choices = (list.Count == 0 || onlyBoolean) ? new List<string>() : list;
            Description = option?.Description ?? string.Empty;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Choices)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Description)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowChoices)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowToggle)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowText)));
        }

        public bool IsBooleanValue =>
            string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Value, "false", StringComparison.OrdinalIgnoreCase);

        public bool BooleanValue
        {
            get => string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase);
            set
            {
                if (!IsBooleanValue) return;
                Value = value ? "True" : "False";
            }
        }

        public string OriginalKey { get; }
        public string OriginalValue { get; }
        public string OriginalLine { get; }
        public bool IsNew { get; }

        /// <summary>True when the setting was an active (uncommented) line when the file was loaded.</summary>
        public bool OriginallyEnabled { get; }

        /// <summary>A documented option that has no line in the file yet; it is only written once enabled.</summary>
        public bool IsVirtual { get; }

        private bool isEnabled;

        /// <summary>Active settings are written as "key = value"; inactive ones stay (or become) a "# key = value" comment.</summary>
        public bool IsEnabled
        {
            get => isEnabled;
            set
            {
                if (isEnabled == value) return;
                isEnabled = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public DxvkConfigEntry(string key, string value, string originalLine, bool isNew)
            : this(key, value, originalLine, isNew, true, false)
        {
        }

        public DxvkConfigEntry(string key, string value, string originalLine, bool isNew,
            bool originallyEnabled, bool isVirtual)
        {
            this.key = key ?? string.Empty;
            this.value = value ?? string.Empty;
            OriginalKey = this.key;
            OriginalValue = this.value;
            OriginalLine = originalLine;
            IsNew = isNew;
            OriginallyEnabled = originallyEnabled;
            IsVirtual = isVirtual;
            isEnabled = originallyEnabled;
        }

        /// <summary>The line to write for this setting, or null when it must not appear in the file.</summary>
        public string ToConfigLine()
        {
            var unchanged = !IsNew &&
                string.Equals(Key, OriginalKey, StringComparison.Ordinal) &&
                string.Equals(Value, OriginalValue, StringComparison.Ordinal);

            if (IsEnabled)
            {
                if (unchanged && OriginallyEnabled) return OriginalLine;
                return Key + " = " + Value;
            }

            // A documented option that was never in the file stays out of it while inactive.
            if (IsVirtual && !OriginallyEnabled) return null;
            // An untouched commented-out line is kept exactly as it was.
            if (unchanged && !OriginallyEnabled && OriginalLine != null) return OriginalLine;
            return "# " + Key + " = " + Value;
        }
    }

    /// <summary>
    /// A lightweight visual editor for dxvk.conf. Comments and non-setting lines are
    /// preserved verbatim, including the original newline style.
    /// </summary>
    internal sealed class DxvkConfigEditor
    {
        private sealed class ConfigLine
        {
            public string Raw { get; set; }
            public DxvkConfigEntry Entry { get; set; }
        }

        private sealed class ConfigDocument
        {
            private readonly List<ConfigLine> lines = new List<ConfigLine>();
            private readonly string newline;
            private bool trailingNewline;

            public ObservableCollection<DxvkConfigEntry> Entries { get; } = new ObservableCollection<DxvkConfigEntry>();

            private ConfigDocument(string newline, bool trailingNewline)
            {
                this.newline = newline;
                this.trailingNewline = trailingNewline;
            }

            private static bool TryParseActiveLine(string raw, out string key, out string value)
            {
                key = null;
                value = null;
                var trimmed = raw.Trim();
                var equals = raw.IndexOf('=');
                if (equals > 0 &&
                    !trimmed.StartsWith("#", StringComparison.Ordinal) &&
                    !trimmed.StartsWith(";", StringComparison.Ordinal))
                {
                    var k = raw.Substring(0, equals).Trim();
                    if (k.Length > 0)
                    {
                        key = k;
                        value = raw.Substring(equals + 1).Trim();
                        return true;
                    }
                }
                return false;
            }

            /// <summary>
            /// Loads a dxvk.conf. When <paramref name="catalog"/> is given, every documented option
            /// is listed as a row: active lines as enabled rows, "# key = value" lines as disabled
            /// rows (kept in place), and options missing from the file as disabled rows that are
            /// only written once they are enabled.
            /// </summary>
            public static ConfigDocument Load(string path, IList<DxvkConfOption> catalog = null)
            {
                var text = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
                var newline = text.Contains("\r\n") ? "\r\n" : "\n";
                var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
                var hasTrailingNewline = normalized.EndsWith("\n", StringComparison.Ordinal);
                var document = new ConfigDocument(newline, hasTrailingNewline);

                var sourceLines = normalized.Length == 0 ? new string[0] : normalized.Split('\n');
                var count = sourceLines.Length;
                if (hasTrailingNewline) count--;

                var catalogMap = new Dictionary<string, DxvkConfOption>(StringComparer.OrdinalIgnoreCase);
                if (catalog != null)
                {
                    foreach (var option in catalog)
                        catalogMap[option.Key] = option;
                }

                var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < count; i++)
                {
                    string k, v;
                    if (TryParseActiveLine(sourceLines[i], out k, out v)) activeKeys.Add(k);
                }

                var listed = new HashSet<string>(activeKeys, StringComparer.OrdinalIgnoreCase);

                for (var i = 0; i < count; i++)
                {
                    var raw = sourceLines[i];

                    string key, value;
                    if (TryParseActiveLine(raw, out key, out value))
                    {
                        var entry = new DxvkConfigEntry(key, value, raw, false);
                        document.Entries.Add(entry);
                        document.lines.Add(new ConfigLine { Entry = entry });
                        continue;
                    }

                    DxvkConfOption known;
                    if (catalogMap.Count > 0 &&
                        DxvkConfCatalog.TryParseCommentedOption(raw, out key, out value) &&
                        catalogMap.TryGetValue(key, out known) &&
                        listed.Add(key))
                    {
                        var shown = string.IsNullOrEmpty(value) ? StartValue(known) : value;
                        var entry = new DxvkConfigEntry(key, shown, raw, false, false, false);
                        document.Entries.Add(entry);
                        document.lines.Add(new ConfigLine { Entry = entry });
                        continue;
                    }

                    document.lines.Add(new ConfigLine { Raw = raw });
                }

                // Documented options the file does not mention at all.
                if (catalogMap.Count > 0)
                {
                    foreach (var option in catalog)
                    {
                        if (!listed.Add(option.Key)) continue;
                        var entry = new DxvkConfigEntry(option.Key, StartValue(option), null, false, false, true);
                        document.Entries.Add(entry);
                        document.lines.Add(new ConfigLine { Entry = entry });
                        document.trailingNewline = true;
                    }
                }

                return document;
            }

            public DxvkConfigEntry AddEntry()
            {
                var entry = new DxvkConfigEntry(string.Empty, string.Empty, null, true);
                Entries.Add(entry);
                lines.Add(new ConfigLine { Entry = entry });
                trailingNewline = true;
                return entry;
            }

            public void RemoveEntry(DxvkConfigEntry entry)
            {
                if (entry == null) return;
                Entries.Remove(entry);
                var line = lines.FirstOrDefault(item => ReferenceEquals(item.Entry, entry));
                if (line != null) lines.Remove(line);
            }

            public string ToText()
            {
                var output = lines
                    .Select(line => line.Entry == null
                        ? line.Raw ?? string.Empty
                        : line.Entry.ToConfigLine())
                    .Where(line => line != null)
                    .ToList();
                var text = string.Join(newline, output);
                return trailingNewline && output.Count > 0 ? text + newline : text;
            }
        }

        /// <summary>Orders rows by the build's recommended list, then by their position in the document.</summary>
        private sealed class RecommendedFirstComparer : System.Collections.IComparer
        {
            private readonly Dictionary<string, DxvkConfOption> byKey;
            private readonly IList<DxvkConfigEntry> entries;

            public RecommendedFirstComparer(Dictionary<string, DxvkConfOption> byKey, IList<DxvkConfigEntry> entries)
            {
                this.byKey = byKey;
                this.entries = entries;
            }

            private int RankOf(DxvkConfigEntry entry)
            {
                DxvkConfOption option;
                return byKey.TryGetValue((entry.Key ?? string.Empty).Trim(), out option) ? option.Rank : int.MaxValue;
            }

            public int Compare(object x, object y)
            {
                var a = x as DxvkConfigEntry;
                var b = y as DxvkConfigEntry;
                if (a == null || b == null) return 0;
                var byRank = RankOf(a).CompareTo(RankOf(b));
                return byRank != 0 ? byRank : entries.IndexOf(a).CompareTo(entries.IndexOf(b));
            }
        }

        private readonly DxvkManagerPlugin plugin;
        private readonly string path;
        private readonly ConfigDocument document;
        private readonly string title;
        private readonly DxvkVariant variant;
        private readonly IList<DxvkConfOption> catalog;
        private readonly Dictionary<string, DxvkConfOption> catalogByKey =
            new Dictionary<string, DxvkConfOption>(StringComparer.OrdinalIgnoreCase);
        private TextBlock descriptionText;
        private ComboBox knownOptions;
        private bool resettingKnownOptions;
        private DataGrid entriesGrid;
        private TextBox filterBox;
        private CheckBox enabledOnlyBox;
        private readonly bool showAll;
        private TextBlock statusText;
        private ICollectionView filteredEntries;
        private bool dirty;
        private bool saved;

        private DxvkConfigEditor(DxvkManagerPlugin plugin, string path, string title, ConfigDocument document, DxvkVariant variant)
        {
            this.plugin = plugin;
            this.path = path;
            this.title = title;
            this.document = document;
            this.variant = variant;
            // Every build lists all the options it supports, so the editor is never an empty table.
            showAll = true;
            try { catalog = DxvkConfCatalog.For(variant); }
            catch { catalog = new List<DxvkConfOption>(); }
            foreach (var option in catalog)
                catalogByKey[option.Key] = option;
        }

        public static bool Open(DxvkManagerPlugin plugin, string path, string title, DxvkVariant variant = DxvkVariant.Standard)
        {
            try
            {
                // The editor lists every option the build supports, not just the active ones.
                IList<DxvkConfOption> all = null;
                try { all = DxvkConfCatalog.For(variant); }
                catch { all = null; }
                var document = ConfigDocument.Load(path, all);
                return new DxvkConfigEditor(plugin, path, title, document, variant).Show();
            }
            catch (Exception ex)
            {
                plugin.PlayniteApi.Dialogs.ShowErrorMessage(
                    "Couldn't read dxvk.conf:\n" + ex.Message, "DXVK Manager");
                return false;
            }
        }

        private bool Show()
        {
            var window = plugin.PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = true
            });
            window.Title = title;
            window.Width = 850;
            window.Height = 650;
            window.MinWidth = 760;
            window.MinHeight = 420;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            AppearancePalette.Apply(window, plugin.Settings.Settings.ThemePreset, plugin.Settings.Settings.GlassEffect);
            windowResources = window.Resources;
            window.SetResourceReference(Control.BackgroundProperty, "DxvkBg");
            try { window.Owner = plugin.PlayniteApi.Dialogs.GetCurrentAppWindow(); }
            catch { window.WindowStartupLocation = WindowStartupLocation.CenterScreen; }

            var dock = new DockPanel { Margin = new Thickness(14) };
            var footer = BuildFooter(window);
            DockPanel.SetDock(footer, Dock.Bottom);
            dock.Children.Add(footer);

            var body = new DockPanel();
            DockPanel.SetDock(body, Dock.Top);
            var intro = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            intro.Children.Add(Heading("DXVK config options", 18));
            intro.Children.Add(Muted(showAll
                ? "Every option this DXVK build supports is listed, the most useful ones first. Tick Active to switch a setting on and edit its value; inactive settings stay as # comments in dxvk.conf. True/False values use switches and fixed-value settings use a drop-down. Comments and blank lines are preserved."
                : "Edit dxvk.conf key/value pairs. Use \"Add known option\" to pick a setting this build supports (the most useful ones are listed first); True/False values use switches and fixed-value settings use a drop-down. Comments and blank lines are preserved."));
            DockPanel.SetDock(intro, Dock.Top);
            body.Children.Add(intro);

            var toolbar = BuildToolbar();
            DockPanel.SetDock(toolbar, Dock.Top);
            body.Children.Add(toolbar);

            var descriptionPanel = BuildDescriptionPanel();
            DockPanel.SetDock(descriptionPanel, Dock.Bottom);
            body.Children.Add(descriptionPanel);

            entriesGrid = BuildEntriesGrid();
            body.Children.Add(entriesGrid);
            dock.Children.Add(body);
            window.Content = dock;

            filteredEntries = CollectionViewSource.GetDefaultView(document.Entries);
            filteredEntries.Filter = FilterEntry;
            // The build's most useful options go first; everything else keeps its file order.
            var listView = filteredEntries as ListCollectionView;
            if (listView != null)
                listView.CustomSort = new RecommendedFirstComparer(catalogByKey, document.Entries);
            entriesGrid.ItemsSource = filteredEntries;
            foreach (var entry in document.Entries)
            {
                ApplyCatalog(entry);
                entry.PropertyChanged += EntryChanged;
            }
            entriesGrid.SelectionChanged += (s, e) => UpdateDescription();
            UpdateDescription();

            filterBox.TextChanged += (s, e) => filteredEntries.Refresh();
            entriesGrid.CellEditEnding += (s, e) =>
            {
                if (e.EditAction == DataGridEditAction.Commit)
                    dirty = true;
            };
            entriesGrid.RowEditEnding += (s, e) =>
            {
                if (e.EditAction == DataGridEditAction.Commit)
                    dirty = true;
            };

            window.Closing += (s, e) =>
            {
                if (!dirty || saved) return;
                var answer = MessageBox.Show(window, "Close without saving your changes?",
                    "DXVK Config Editor", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) e.Cancel = true;
            };

            statusText.Text = document.Entries.Count == 0
                ? "No settings yet. Add an option or edit dxvk.conf in a text editor."
                : "Select a row to edit its setting or value. Changes are written only when you press Save.";
            if (showAll) UpdateSummary();

            window.ShowDialog();
            return saved;
        }

        private UIElement BuildFooter(Window window)
        {
            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = true };
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var save = new Button { Content = "Save", MinWidth = 90, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
            var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
            save.Click += (s, e) => Save(window);
            cancel.Click += (s, e) => window.Close();
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Right);
            footer.Children.Add(buttons);
            statusText = Muted(string.Empty);
            statusText.VerticalAlignment = VerticalAlignment.Center;
            footer.Children.Add(statusText);
            return footer;
        }

        private UIElement BuildToolbar()
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var search = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock { Text = "Filter", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "DxvkTextMuted");
            search.Children.Add(label);
            filterBox = new TextBox { MinWidth = 170, MaxWidth = 280, ToolTip = "Filter settings by name or value" };
            search.Children.Add(filterBox);
            enabledOnlyBox = new CheckBox
            {
                Content = "Active only",
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Hide settings that are not active",
                Visibility = showAll ? Visibility.Visible : Visibility.Collapsed
            };
            enabledOnlyBox.SetResourceReference(Control.ForegroundProperty, "DxvkTextMuted");
            enabledOnlyBox.Checked += (s, e) => filteredEntries?.Refresh();
            enabledOnlyBox.Unchecked += (s, e) => filteredEntries?.Refresh();
            search.Children.Add(enabledOnlyBox);
            Grid.SetColumn(search, 0);
            grid.Children.Add(search);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            knownOptions = new ComboBox
            {
                MinWidth = 230,
                IsEditable = true,
                IsReadOnly = true,
                Margin = new Thickness(8, 0, 0, 0),
                ItemsSource = catalog,
                DisplayMemberPath = nameof(DxvkConfOption.Key),
                ToolTip = "Pick a documented dxvk.conf setting to add it with its default value",
                IsEnabled = catalog.Count > 0
            };
            ResetKnownOptions();
            knownOptions.SelectionChanged += (s, e) =>
            {
                if (resettingKnownOptions) return;
                var option = knownOptions.SelectedItem as DxvkConfOption;
                if (option == null) return;
                AddKnown(option);
                ResetKnownOptions();
            };
            var add = new Button { Content = "Add custom", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
            var remove = new Button { Content = "Remove selected", MinWidth = 110, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
            if (showAll) remove.ToolTip = "Custom settings are removed; documented settings are switched off (commented out) instead.";
            add.Click += (s, e) => AddEntry();
            remove.Click += (s, e) => RemoveSelected();
            actions.Children.Add(knownOptions);
            actions.Children.Add(add);
            actions.Children.Add(remove);
            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);
            return grid;
        }

        private DataGrid BuildEntriesGrid()
        {
            var grid = new DataGrid
            {
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                CanUserReorderColumns = false,
                SelectionMode = DataGridSelectionMode.Single,
                SelectionUnit = DataGridSelectionUnit.FullRow,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                MinHeight = 220,
                RowHeight = 34,
                AlternationCount = 2
            };
            grid.SetResourceReference(Control.BackgroundProperty, "DxvkPanelBg");
            grid.SetResourceReference(Control.ForegroundProperty, "DxvkText");
            grid.SetResourceReference(Control.BorderBrushProperty, "DxvkBorder");
            grid.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "DxvkBorder");

            var key = new DataGridTextColumn
            {
                Header = "Setting",
                Binding = new Binding(nameof(DxvkConfigEntry.Key))
                {
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                },
                Width = new DataGridLength(2, DataGridLengthUnitType.Star)
            };
            var value = new DataGridTemplateColumn
            {
                Header = "Value",
                CellTemplate = CreateValueTemplate(),
                Width = new DataGridLength(3, DataGridLengthUnitType.Star)
            };
            if (showAll)
            {
                var activeBox = new FrameworkElementFactory(typeof(CheckBox));
                activeBox.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                activeBox.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
                activeBox.SetValue(ToolTipService.ToolTipProperty, "Active: written to dxvk.conf. Unticked: kept as a # comment.");
                activeBox.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(DxvkConfigEntry.IsEnabled))
                {
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                });
                grid.Columns.Add(new DataGridTemplateColumn
                {
                    Header = "Active",
                    CellTemplate = new DataTemplate { DataType = typeof(DxvkConfigEntry), VisualTree = activeBox },
                    Width = new DataGridLength(64)
                });
            }
            grid.Columns.Add(key);
            grid.Columns.Add(value);
            return grid;
        }

        private DataTemplate CreateValueTemplate()
        {
            var root = new FrameworkElementFactory(typeof(Grid));

            var text = new FrameworkElementFactory(typeof(TextBox));
            text.SetValue(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center);
            text.SetBinding(TextBox.TextProperty, new Binding(nameof(DxvkConfigEntry.Value))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            text.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(DxvkConfigEntry.ShowText))
            {
                Converter = new BoolToVisibilityConverter()
            });
            text.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(DxvkConfigEntry.IsEnabled)));
            root.AppendChild(text);

            var combo = new FrameworkElementFactory(typeof(ComboBox));
            combo.SetValue(ComboBox.IsEditableProperty, true);
            combo.SetValue(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center);
            combo.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(DxvkConfigEntry.Choices)));
            combo.SetBinding(ComboBox.TextProperty, new Binding(nameof(DxvkConfigEntry.Value))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            combo.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(DxvkConfigEntry.ShowChoices))
            {
                Converter = new BoolToVisibilityConverter()
            });
            combo.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(DxvkConfigEntry.IsEnabled)));
            root.AppendChild(combo);

            var toggle = new FrameworkElementFactory(typeof(ToggleButton));
            toggle.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            toggle.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            toggle.SetValue(ToggleButton.StyleProperty, CreateSwitchStyle());
            toggle.SetValue(ToolTipService.ToolTipProperty, "Toggle this setting");
            toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(DxvkConfigEntry.BooleanValue))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            toggle.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(DxvkConfigEntry.ShowToggle))
            {
                Converter = new BoolToVisibilityConverter()
            });
            toggle.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(DxvkConfigEntry.IsEnabled)));
            root.AppendChild(toggle);

            return new DataTemplate
            {
                DataType = typeof(DxvkConfigEntry),
                VisualTree = root
            };
        }

        private Style CreateSwitchStyle()
        {
            var style = new Style(typeof(ToggleButton));
            style.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
            style.Setters.Add(new Setter(Control.FocusableProperty, false));
            style.Setters.Add(new Setter(FrameworkElement.WidthProperty, 42d));
            style.Setters.Add(new Setter(FrameworkElement.HeightProperty, 22d));

            var trackOff = GetBrush("SwitchTrackOffBrush", Color.FromRgb(0x3D, 0x41, 0x49));
            var trackOn = GetBrush("SwitchTrackOnBrush", Color.FromRgb(0x1A, 0x9F, 0xFF));
            var trackBorder = GetBrush("SwitchTrackBorderBrush", Colors.Transparent);
            var thumbOff = GetBrush("SwitchThumbBrush", Color.FromRgb(0xF5, 0xF6, 0xF7));
            var thumbOn = GetBrush("SwitchThumbOnBrush", Color.FromRgb(0xF5, 0xF6, 0xF7));
            var thumbSize = GetDouble("SwitchThumbSize", 16);
            var leftMargin = GetThickness("SwitchThumbLeftMargin", new Thickness(2, 0, 0, 0));
            var rightMargin = GetThickness("SwitchThumbRightMargin", new Thickness(0, 0, 2, 0));

            var template = new ControlTemplate(typeof(ToggleButton));
            var root = new FrameworkElementFactory(typeof(Grid));
            var track = new FrameworkElementFactory(typeof(Border), "Track");
            track.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
            track.SetValue(Border.BackgroundProperty, trackOff);
            track.SetValue(Border.BorderBrushProperty, trackBorder);
            track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            root.AppendChild(track);

            var thumb = new FrameworkElementFactory(typeof(Ellipse), "Thumb");
            thumb.SetValue(FrameworkElement.WidthProperty, thumbSize);
            thumb.SetValue(FrameworkElement.HeightProperty, thumbSize);
            thumb.SetValue(Shape.FillProperty, thumbOff);
            thumb.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            thumb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            thumb.SetValue(FrameworkElement.MarginProperty, leftMargin);
            root.AppendChild(thumb);
            template.VisualTree = root;

            var checkedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            checkedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, trackOn, "Track"));
            checkedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, trackOn, "Track"));
            checkedTrigger.Setters.Add(new Setter(Shape.FillProperty, thumbOn, "Thumb"));
            checkedTrigger.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right, "Thumb"));
            checkedTrigger.Setters.Add(new Setter(FrameworkElement.MarginProperty, rightMargin, "Thumb"));
            template.Triggers.Add(checkedTrigger);

            var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabledTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
            template.Triggers.Add(disabledTrigger);

            style.Setters.Add(new Setter(Control.TemplateProperty, template));
            return style;
        }

        private Brush GetBrush(string key, Color fallback)
        {
            var brush = windowResources?[key] as Brush;
            if (brush != null) return brush;
            var result = new SolidColorBrush(fallback);
            result.Freeze();
            return result;
        }

        private ResourceDictionary windowResources;

        private double GetDouble(string key, double fallback)
        {
            return windowResources != null && windowResources.Contains(key) && windowResources[key] is double value
                ? value
                : fallback;
        }

        private Thickness GetThickness(string key, Thickness fallback)
        {
            return windowResources != null && windowResources.Contains(key) && windowResources[key] is Thickness value
                ? value
                : fallback;
        }

        private bool FilterEntry(object item)
        {
            var entry = item as DxvkConfigEntry;
            if (entry == null) return false;
            if (enabledOnlyBox != null && enabledOnlyBox.IsChecked == true && !entry.IsEnabled) return false;
            var query = (filterBox?.Text ?? string.Empty).Trim();
            return query.Length == 0 ||
                   entry.Key.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   entry.Value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private UIElement BuildDescriptionPanel()
        {
            descriptionText = new TextBlock { TextWrapping = TextWrapping.Wrap };
            descriptionText.SetResourceReference(TextBlock.ForegroundProperty, "DxvkTextMuted");
            var scroll = new ScrollViewer
            {
                Content = descriptionText,
                MaxHeight = 110,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 8, 0, 0)
            };
            return scroll;
        }

        private void ResetKnownOptions()
        {
            if (knownOptions == null) return;
            resettingKnownOptions = true;
            try
            {
                knownOptions.SelectedIndex = -1;
                knownOptions.Text = "Add known option…";
            }
            finally { resettingKnownOptions = false; }
        }

        private void ApplyCatalog(DxvkConfigEntry entry)
        {
            DxvkConfOption option;
            catalogByKey.TryGetValue((entry.Key ?? string.Empty).Trim(), out option);
            entry.ApplyOption(option);
        }

        private void UpdateDescription()
        {
            if (descriptionText == null) return;
            var entry = entriesGrid?.SelectedItem as DxvkConfigEntry;
            if (entry == null)
            {
                descriptionText.Text = catalog.Count > 0
                    ? "Select a setting to see what it does."
                    : string.Empty;
                return;
            }

            DxvkConfOption option;
            catalogByKey.TryGetValue((entry.Key ?? string.Empty).Trim(), out option);
            if (option == null || string.IsNullOrWhiteSpace(option.Description))
            {
                descriptionText.Text = string.IsNullOrWhiteSpace(entry.Key)
                    ? "Type a setting name, or use \"Add known option\"."
                    : entry.Key + ": not in the documented list (custom setting).";
                return;
            }

            var text = option.Key + (option.IsRecommended ? "  (recommended for this build)" : string.Empty) + "\n" + option.Description;
            if (!string.IsNullOrEmpty(option.DefaultValue))
                text += "\n\nDefault: " + option.DefaultValue;
            descriptionText.Text = text;
        }

        private void UpdateSummary()
        {
            if (statusText == null) return;
            var active = document.Entries.Count(entry => entry.IsEnabled);
            statusText.Text = active + " of " + document.Entries.Count +
                              " settings active. Changes are written only when you press Save.";
        }

        private static string StartValue(DxvkConfOption option)
        {
            if (string.Equals(option.Key, "dxvk.framePace", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(option.DefaultValue))
                return "low-latency";
            if (!string.IsNullOrEmpty(option.DefaultValue)) return option.DefaultValue;
            return option.Choices != null && option.Choices.Count > 0 ? option.Choices[0] : string.Empty;
        }

        private void AddKnown(DxvkConfOption option)
        {
            filterBox.Clear();
            var existing = document.Entries.FirstOrDefault(e =>
                string.Equals(e.Key, option.Key, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                var wasInactive = !existing.IsEnabled;
                if (wasInactive)
                {
                    existing.IsEnabled = true;
                    dirty = true;
                }
                filteredEntries.Refresh();
                entriesGrid.SelectedItem = existing;
                entriesGrid.ScrollIntoView(existing);
                statusText.Text = wasInactive
                    ? "Enabled " + option.Key + ". Press Save to write it."
                    : option.Key + " is already in the file.";
                return;
            }

            var entry = document.AddEntry();
            entry.Key = option.Key;
            entry.Value = StartValue(option);
            ApplyCatalog(entry);
            entry.PropertyChanged += EntryChanged;
            filteredEntries.Refresh();
            entriesGrid.SelectedItem = entry;
            entriesGrid.ScrollIntoView(entry);
            dirty = true;
            statusText.Text = "Added " + option.Key + ". Press Save to write it.";
        }

        private void AddEntry()
        {
            filterBox.Clear();
            var entry = document.AddEntry();
            entry.PropertyChanged += EntryChanged;
            filteredEntries.Refresh();
            entriesGrid.SelectedItem = entry;
            entriesGrid.ScrollIntoView(entry);
            dirty = true;
            entriesGrid.Dispatcher.BeginInvoke(new Action(() =>
            {
                entriesGrid.CurrentCell = new DataGridCellInfo(entry, entriesGrid.Columns[0]);
                entriesGrid.BeginEdit();
            }), DispatcherPriority.Background);
        }

        private void RemoveSelected()
        {
            var entry = entriesGrid.SelectedItem as DxvkConfigEntry;
            if (entry == null) return;

            if (showAll && catalogByKey.ContainsKey((entry.Key ?? string.Empty).Trim()))
            {
                if (entry.IsEnabled)
                {
                    entry.IsEnabled = false;
                    dirty = true;
                    statusText.Text = entry.Key + " switched off. Press Save to write it as a # comment.";
                }
                else
                {
                    statusText.Text = entry.Key + " is already inactive.";
                }
                return;
            }

            entry.PropertyChanged -= EntryChanged;
            document.RemoveEntry(entry);
            filteredEntries.Refresh();
            dirty = true;
        }

        private void EntryChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DxvkConfigEntry.Key) ||
                e.PropertyName == nameof(DxvkConfigEntry.Value))
                dirty = true;

            if (e.PropertyName == nameof(DxvkConfigEntry.IsEnabled))
            {
                dirty = true;
                if (showAll) UpdateSummary();
            }

            if (e.PropertyName == nameof(DxvkConfigEntry.Key))
            {
                var entry = sender as DxvkConfigEntry;
                if (entry != null)
                {
                    ApplyCatalog(entry);
                    UpdateDescription();
                }
            }
        }

        private void Save(Window window)
        {
            try
            {
                entriesGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                entriesGrid.CommitEdit(DataGridEditingUnit.Row, true);

                var invalid = document.Entries.FirstOrDefault(entry =>
                    string.IsNullOrWhiteSpace(entry.Key) ||
                    entry.Key.Any(char.IsWhiteSpace) ||
                    entry.Key.IndexOf('=') >= 0 ||
                    entry.Key.IndexOf('#') >= 0);
                if (invalid != null)
                {
                    statusText.Text = "Each setting needs a non-empty key without spaces, '=' or '#'.";
                    entriesGrid.SelectedItem = invalid;
                    entriesGrid.ScrollIntoView(invalid);
                    return;
                }

                var backup = path + ".dxvk-editor.bak";
                if (File.Exists(path) && !File.Exists(backup))
                    File.Copy(path, backup);

                var directory = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllText(path, document.ToText(), new UTF8Encoding(false));
                saved = true;
                dirty = false;
                window.Close();
            }
            catch (Exception ex)
            {
                statusText.Text = "Couldn't save dxvk.conf: " + ex.Message;
            }
        }

        private TextBlock Heading(string text, double size)
        {
            var block = new TextBlock
            {
                Text = text,
                FontSize = size,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 5)
            };
            block.SetResourceReference(TextBlock.ForegroundProperty, "DxvkText");
            return block;
        }

        private TextBlock Muted(string text)
        {
            var block = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            };
            block.SetResourceReference(TextBlock.ForegroundProperty, "DxvkTextMuted");
            return block;
        }
    }
}