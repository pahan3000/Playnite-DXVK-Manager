using System;
using System.Windows;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Windows.Threading;
using System.Windows.Media;

namespace DxvkManager
{
    /// <summary>Local extension colors. Never changes Playnite's application resources or fonts.</summary>
    internal static class AppearancePalette
    {
        private static readonly ConditionalWeakTable<FrameworkElement, AccentWatcher> watchers =
            new ConditionalWeakTable<FrameworkElement, AccentWatcher>();

        internal static void Apply(FrameworkElement target, string preset, bool glass = false)
        {
            bool windows = string.Equals(preset, "Windows 11", StringComparison.OrdinalIgnoreCase);
            bool steamDark = string.Equals(preset, "Steam Dark", StringComparison.OrdinalIgnoreCase);
            bool playnite = string.Equals(preset, "Playnite", StringComparison.OrdinalIgnoreCase);
            PlaynitePalette pp = playnite ? ReadPlayniteTheme() : null;
            target.Resources["Windows11Only"] = windows ? Visibility.Visible : Visibility.Collapsed;
            target.Resources["SteamOnly"] = windows ? Visibility.Collapsed : Visibility.Visible;
            target.Resources["UiEmphasisFontWeight"] = FontWeights.Normal;
            target.Resources["GameContentMaxWidth"] = windows ? double.PositiveInfinity : 560d;
            Set(target, "DxvkBg", windows ? "#FF202020" : "#FF171D25");
            Set(target, "DxvkPanelBg", windows ? "#FF2B2B2B" : "#FF23262E");
            Set(target, "DxvkBorder", windows ? "#FF3F3F3F" : "#FF3D4450");
            Set(target, "DxvkBorderHover", windows ? "#FF484848" : "#FF434953");
            Set(target, "DxvkText", windows ? "#FFF1F1F1" : "#FFDCDEDF");
            Set(target, "DxvkTextMuted", windows ? "#FFC6C6C6" : "#FFB8BCBF");
            Set(target, "DxvkAccent", windows ? "#FF4CC2FF" : "#FF4A9EFF");
            Set(target, "DxvkAccentHover", windows ? "#FF80D3FF" : "#FF6BB0FF");
            Set(target, "DxvkAccentPress", windows ? "#FF32ACEA" : "#FF2E7AD1");
            Set(target, "DxvkAccentSoft", windows ? "#FF303030" : "#FF1A2A40");
            Set(target, "DxvkControlBg", windows ? "#FF373737" : "#FF2A2D34");
            Set(target, "DxvkControlHover", windows ? "#FF414141" : "#FF3D4450");
            Set(target, "UiCard", windows ? "#FF2B2B2B" : "#FF23262E");
            Set(target, "UiCardHover", windows ? "#FF333333" : "#FF3D4450");
            Set(target, "UiHeaderHover", windows ? "#FF333333" : "#FF303641");
            Set(target, "UiExpandedHeader", windows ? "#FF303030" : "#FF344252");
            Set(target, "ComboBorderHover", windows ? "#FF5A5A5A" : "#FF535B68");
            Set(target, "ComboSelectedBg", windows ? "#FF414141" : "#FF314B68");
            Set(target, "UiBorder", windows ? "#FF303030" : "#FF23262E");
            Set(target, "UiBorderHover", windows ? "#FF454545" : "#FF434953");
            Set(target, "UiDivider", windows ? "#FF383838" : "#FF3D4450");
            Set(target, "UiAccent", windows ? "#FF4CC2FF" : "#FF4A9EFF");
            Set(target, "UiButton", windows ? "#FF373737" : "#FF2F333B");
            target.Resources["UiButtonCornerRadius"] = new CornerRadius(windows ? 4 : 2);
            target.Resources["UiGameButtonCornerRadius"] = new CornerRadius(windows ? 4 : 7);
            target.Resources["UiSectionCornerRadius"] = new CornerRadius(windows ? 4 : 7);
            target.Resources["UiSectionHeaderCornerRadius"] = new CornerRadius(windows ? 4 : 7, windows ? 4 : 7, 0, 0);
            target.Resources["UiSectionContentCornerRadius"] = new CornerRadius(0, 0, windows ? 4 : 7, windows ? 4 : 7);
            target.Resources["SwitchThumbSize"] = windows ? 12d : 16d;
            target.Resources["SwitchThumbLeftMargin"] = windows ? new Thickness(4, 0, 0, 0) : new Thickness(2, 0, 0, 0);
            target.Resources["SwitchThumbRightMargin"] = windows ? new Thickness(0, 0, 4, 0) : new Thickness(0, 0, 2, 0);
            target.Resources["GameSwitchThumbLeftMargin"] = windows ? new Thickness(4, 0, 0, 0) : new Thickness(3, 0, 0, 0);
            target.Resources["GameSwitchThumbRightMargin"] = windows ? new Thickness(0, 0, 4, 0) : new Thickness(0, 0, 3, 0);
            Set(target, "UiPrimary", windows ? "#FF4CC2FF" : "#FF2F65A0");
            Set(target, "UiPrimaryText", windows ? "#FF101010" : "#FFF1F4FA");
            Set(target, "SwitchTrackOffBrush", windows ? "#FF202020" : "#FF3D4149");
            Set(target, "SwitchTrackBorderBrush", windows ? "#FF8C8C8C" : "#003D4149");
            Set(target, "UiStatusBg", windows ? "#FF2B2B2B" : "#FF1E2A3A");
            Set(target, "SwitchTrackOnBrush", windows ? "#FF4CC2FF" : "#FF1A9FFF");
            Set(target, "SwitchThumbBrush", windows ? "#FFCFCFCF" : "#FFF5F6F7");
            Set(target, "SwitchThumbOnBrush", windows ? "#FF000000" : "#FFF5F6F7");
            Set(target, "GameSwitchTrackOff", windows ? "#FF202020" : "#FF303037");
            Set(target, "GameSwitchTrackBorder", windows ? "#FF8C8C8C" : "#FF3A3A42");
            Set(target, "GameSwitchThumb", windows ? "#FFCFCFCF" : "#FFE9E9EC");
            Set(target, "GameSwitchThumbOn", windows ? "#FF000000" : "#FFE9E9EC");

            // Steam Dark preserves the Steam layout, blue accents and typography. The
            // supplied swatch is the window/content background; surfaces remain distinct.
            if (steamDark)
            {
                Set(target, "DxvkBg", "#FF16181D");
                Set(target, "DxvkPanelBg", "#FF202329");
                Set(target, "DxvkBorder", "#FF393D46");
                Set(target, "DxvkBorderHover", "#FF4A505A");
                Set(target, "DxvkControlBg", "#FF292C33");
                Set(target, "DxvkControlHover", "#FF373C45");
                Set(target, "UiCard", "#FF202329");
                Set(target, "UiCardHover", "#FF363C45");
                Set(target, "UiHeaderHover", "#FF2D323A");
                Set(target, "UiExpandedHeader", "#FF303E4D");
                Set(target, "UiBorder", "#FF202329");
                Set(target, "UiBorderHover", "#FF424953");
                Set(target, "UiDivider", "#FF3A4049");
                Set(target, "UiButton", "#FF2D3139");
                Set(target, "UiStatusBg", "#FF1C2633");
            }

            // "Playnite" follows the colors of the theme Playnite itself is running (read once
            // here, never written back), so the extension matches whatever theme is active.
            if (playnite)
            {
                Color bgC = pp.Bg, tx = pp.Text, panel = pp.Panel, border = pp.Border, accent = pp.Accent;
                Color primary = Mix(accent, Colors.Black, 0.30);
                Set(target, "DxvkBg", bgC);
                Set(target, "DxvkPanelBg", panel);
                Set(target, "DxvkBorder", border);
                Set(target, "DxvkBorderHover", Mix(border, tx, 0.15));
                Set(target, "DxvkText", tx);
                Set(target, "DxvkTextMuted", pp.Muted);
                Set(target, "DxvkAccent", accent);
                Set(target, "DxvkAccentHover", Mix(accent, Colors.White, 0.15));
                Set(target, "DxvkAccentPress", Mix(accent, Colors.Black, 0.15));
                Set(target, "DxvkAccentSoft", Mix(bgC, accent, 0.18));
                Set(target, "DxvkControlBg", Mix(panel, tx, 0.06));
                Set(target, "DxvkControlHover", Mix(panel, tx, 0.14));
                Set(target, "UiCard", panel);
                Set(target, "UiCardHover", Mix(panel, tx, 0.10));
                Set(target, "UiHeaderHover", Mix(panel, tx, 0.08));
                Set(target, "UiExpandedHeader", Mix(panel, accent, 0.22));
                Set(target, "ComboBorderHover", Mix(border, tx, 0.25));
                Set(target, "ComboSelectedBg", Mix(panel, accent, 0.30));
                Set(target, "UiBorder", panel);
                Set(target, "UiBorderHover", Mix(border, tx, 0.10));
                Set(target, "UiDivider", border);
                Set(target, "UiAccent", accent);
                Set(target, "UiButton", Mix(panel, tx, 0.08));
                Set(target, "UiPrimary", primary);
                Set(target, "UiPrimaryText", ContrastText(primary));
                Set(target, "UiStatusBg", Mix(bgC, accent, 0.10));
                Set(target, "SwitchTrackOffBrush", Mix(bgC, tx, 0.18));
                Set(target, "SwitchTrackBorderBrush", Color.FromArgb(0, border.R, border.G, border.B));
                Set(target, "SwitchTrackOnBrush", accent);
                Set(target, "SwitchThumbBrush", Mix(tx, bgC, 0.05));
                Set(target, "SwitchThumbOnBrush", ContrastText(accent));
                Set(target, "GameSwitchTrackOff", Mix(bgC, tx, 0.16));
                Set(target, "GameSwitchTrackBorder", Mix(bgC, tx, 0.24));
                Set(target, "GameSwitchThumb", Mix(tx, bgC, 0.08));
                Set(target, "GameSwitchThumbOn", ContrastText(accent));
            }

            // Dropdowns stay opaque and use a compact surface, even with glass enabled.
            if (playnite) Set(target, "UiPopupBg", Mix(pp.Bg, pp.Text, 0.08));
            else Set(target, "UiPopupBg", windows ? "#FF2B2B2B" : steamDark ? "#FF202329" : "#FF23262E");

            // Match the overlay's glass treatment: tinted backdrop, translucent cards,
            // a soft diagonal sheen, and a subtle specular rim. Popups remain opaque.
            if (glass)
            {
                Color bg = windows ? Color.FromRgb(0x20, 0x20, 0x20)
                         : playnite ? pp.Bg
                         : steamDark ? Color.FromRgb(0x16, 0x18, 0x1D)
                         : Color.FromRgb(0x17, 0x1D, 0x25);
                Color glow = windows ? GetWindowsAccent() : playnite ? pp.Accent : Color.FromRgb(0x4A, 0x9E, 0xFF);
                Func<byte, Color> white = alpha => Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF);

                SetBrush(target, "DxvkBg", Diagonal(
                    Stop(Mix(bg, glow, 0.14), 0.0), Stop(Mix(bg, glow, 0.05), 0.5), Stop(Mix(bg, Colors.Black, 0.10), 1.0)));

                var card = Diagonal(Stop(white(0x24), 0.0), Stop(white(0x14), 0.5), Stop(white(0x0E), 1.0));
                SetBrush(target, "DxvkPanelBg", card);
                SetBrush(target, "UiCard", card);
                SetBrush(target, "UiStatusBg", Diagonal(Stop(white(0x1C), 0.0), Stop(white(0x10), 1.0)));
                SetBrush(target, "UiCardHover", Diagonal(Stop(white(0x30), 0.0), Stop(white(0x1E), 1.0)));
                SetBrush(target, "UiHeaderHover", Diagonal(Stop(white(0x2C), 0.0), Stop(white(0x1A), 1.0)));
                SetBrush(target, "UiExpandedHeader", Diagonal(Stop(white(0x34), 0.0), Stop(white(0x22), 1.0)));

                var control = Vertical(Stop(white(0x28), 0.0), Stop(white(0x16), 1.0));
                var controlHover = Vertical(Stop(white(0x38), 0.0), Stop(white(0x2A), 1.0));
                SetBrush(target, "DxvkControlBg", control);
                SetBrush(target, "UiButton", control);
                SetBrush(target, "DxvkControlHover", controlHover);

                var rim = Diagonal(Stop(white(0x58), 0.0), Stop(white(0x20), 0.35), Stop(white(0x16), 0.7), Stop(white(0x3A), 1.0));
                var rimHover = Diagonal(Stop(white(0x88), 0.0), Stop(white(0x3C), 0.4), Stop(white(0x30), 0.7), Stop(white(0x60), 1.0));
                SetBrush(target, "DxvkBorder", rim);
                SetBrush(target, "UiBorder", rim);
                SetBrush(target, "DxvkBorderHover", rimHover);
                SetBrush(target, "UiBorderHover", rimHover);
                SetBrush(target, "ComboBorderHover", rimHover);
                Set(target, "UiDivider", white(0x1E));

                Color popup = windows ? Color.FromRgb(0x2B, 0x2B, 0x2B)
                            : playnite ? Mix(pp.Bg, pp.Text, 0.08)
                            : steamDark ? Color.FromRgb(0x20, 0x23, 0x29)
                            : Color.FromRgb(0x23, 0x26, 0x2E);
                Set(target, "ComboSelectedBg", Mix(popup, glow, 0.24));
            }

            // The watcher is scoped to the individual view/window; it never modifies
            // Playnite's resources and does not run while the element is unloaded.
            var watcher = watchers.GetValue(target, element => new AccentWatcher(element));
            watcher.SetEnabled(windows);
        }

        private sealed class AccentWatcher
        {
            private readonly FrameworkElement target;
            private readonly DispatcherTimer timer;
            private bool enabled;
            private Color? lastAccent;

            internal AccentWatcher(FrameworkElement target)
            {
                this.target = target;
                timer = new DispatcherTimer(DispatcherPriority.Background, target.Dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(2)
                };
                timer.Tick += (_, __) => Refresh();
                target.Loaded += (_, __) => { if (enabled) { Refresh(); timer.Start(); } };
                target.Unloaded += (_, __) => timer.Stop();
            }

            internal void SetEnabled(bool value)
            {
                enabled = value;
                lastAccent = null; // Apply() may have just reset these resources.
                if (!enabled) { timer.Stop(); return; }
                Refresh();
                if (target.IsLoaded) timer.Start();
            }

            private void Refresh()
            {
                if (!enabled) return;
                var accent = GetWindowsAccent();
                if (lastAccent.HasValue && lastAccent.Value == accent) return;
                lastAccent = accent;
                var text = ContrastText(accent);
                Set(target, "DxvkAccent", accent);
                Set(target, "DxvkAccentHover", Mix(accent, Colors.White, 0.15));
                Set(target, "DxvkAccentPress", Mix(accent, Colors.Black, 0.15));
                Set(target, "UiAccent", accent);
                Set(target, "UiPrimary", accent);
                Set(target, "UiPrimaryText", text);
                Set(target, "SwitchTrackOnBrush", accent);
                Set(target, "SwitchThumbOnBrush", text);
                Set(target, "GameSwitchThumbOn", text);
            }
        }

        // UISettings returns the actual Windows accent (including automatic wallpaper
        // accents). Reflection keeps the .NET Framework Playnite add-on free of WinRT
        // compile-time dependencies; the WPF system color is a safe fallback.
        private static object uiSettings;
        private static MethodInfo getColorValue;
        private static object accentKind;
        private static bool attemptedUiSettings;

        private static Color GetWindowsAccent()
        {
            try
            {
                if (!attemptedUiSettings)
                {
                    attemptedUiSettings = true;
                    var settingsType = Type.GetType("Windows.UI.ViewManagement.UISettings, Windows, ContentType=WindowsRuntime");
                    var colorType = Type.GetType("Windows.UI.ViewManagement.UIColorType, Windows, ContentType=WindowsRuntime");
                    if (settingsType != null && colorType != null)
                    {
                        uiSettings = Activator.CreateInstance(settingsType);
                        getColorValue = settingsType.GetMethod("GetColorValue", new[] { colorType });
                        accentKind = Enum.Parse(colorType, "Accent");
                    }
                }
                if (uiSettings != null && getColorValue != null && accentKind != null)
                {
                    var value = getColorValue.Invoke(uiSettings, new[] { accentKind });
                    if (value != null)
                        return Color.FromRgb(ColorChannel(value, "R"), ColorChannel(value, "G"), ColorChannel(value, "B"));
                }
            }
            catch { /* use WPF's system color below */ }
            try
            {
                var color = SystemParameters.WindowGlassColor;
                return Color.FromRgb(color.R, color.G, color.B);
            }
            catch { return Color.FromRgb(0x4C, 0xC2, 0xFF); }
        }

        private static byte ColorChannel(object value, string name)
        {
            var type = value.GetType();
            var property = type.GetProperty(name);
            if (property != null) return Convert.ToByte(property.GetValue(value, null));
            var field = type.GetField(name);
            if (field == null) throw new InvalidOperationException("Windows accent color is unavailable.");
            return Convert.ToByte(field.GetValue(value));
        }

        private sealed class PlaynitePalette
        {
            internal Color Bg, Panel, Border, Text, Muted, Accent;
        }

        // Same sources the overlay's "Follow Playnite" preset uses, in the same order.
        private static readonly string[] PlaynitePanelKeys =
            { "PopupBackgroundBrush", "WindowBackgroundBrush", "ControlBackgroundBrush", "MainBackgroundBrush", "NormalBrush" };
        private static readonly string[] PlayniteAccentKeys =
            { "HighlightGlyphBrush", "AccentBrush", "HighlightBrush", "GlyphBrush" };

        private static double SimpleLuma(Color c) { return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0; }

        /// <summary>
        /// Reads the running Playnite theme (read-only) and turns it into a DARK palette, the way the overlay does:
        /// the theme's panel color is clamped dark enough for light text instead of trusting whichever brush
        /// happens to be the window background (which is white in some themes and left dark text on a white window).
        /// </summary>
        private static PlaynitePalette ReadPlayniteTheme()
        {
            Color panelSrc = FindThemeColor(PlaynitePanelKeys) ?? Color.FromRgb(0x20, 0x23, 0x29);
            double l = SimpleLuma(panelSrc);
            if (l > 0.22)
            {
                double k = 0.22 / l;
                panelSrc = Color.FromRgb((byte)(panelSrc.R * k), (byte)(panelSrc.G * k), (byte)(panelSrc.B * k));
            }

            Color text = Color.FromRgb(0xEE, 0xEF, 0xF1);
            Color bg = Mix(panelSrc, Colors.Black, 0.20);
            Color panel = Mix(panelSrc, Colors.White, 0.04);
            Color border = Mix(panelSrc, Colors.White, 0.14);
            Color muted = Mix(text, panelSrc, 0.30);

            // Prefer a colored brush for the accent; a grey glyph color would make every control look flat.
            Color accent = Color.FromRgb(0x4A, 0x9E, 0xFF);
            Color? first = null;
            foreach (var key in PlayniteAccentKeys)
            {
                var c = FindThemeColor(key);
                if (!c.HasValue) continue;
                if (!first.HasValue) first = c;
                var v = c.Value;
                if (Math.Max(v.R, Math.Max(v.G, v.B)) - Math.Min(v.R, Math.Min(v.G, v.B)) > 40) { first = c; break; }
            }
            if (first.HasValue)
            {
                var v = first.Value;
                double al = SimpleLuma(v);
                if (al < 0.35)
                {
                    if (al < 0.01) v = accent;
                    else
                    {
                        double k = 0.35 / al;
                        v = Color.FromRgb((byte)Math.Min(255, v.R * k), (byte)Math.Min(255, v.G * k), (byte)Math.Min(255, v.B * k));
                    }
                }
                accent = v;
            }

            return new PlaynitePalette { Bg = bg, Panel = panel, Border = border, Text = text, Muted = muted, Accent = accent };
        }

        private static Color? FindThemeColor(params string[] keys)
        {
            foreach (var key in keys)
            {
                try
                {
                    var resource = Application.Current?.TryFindResource(key);
                    if (resource is SolidColorBrush brush) return Color.FromRgb(brush.Color.R, brush.Color.G, brush.Color.B);
                    if (resource is Color color) return Color.FromRgb(color.R, color.G, color.B);
                }
                catch { /* try the next key */ }
            }
            return null;
        }

        private static double Luminance(Color color)
        {
            double Linear(byte c)
            {
                var v = c / 255.0;
                return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }

        private static Color Mix(Color color, Color other, double amount)
        {
            byte Blend(byte a, byte b) => (byte)Math.Round(a * (1 - amount) + b * amount);
            return Color.FromRgb(Blend(color.R, other.R), Blend(color.G, other.G), Blend(color.B, other.B));
        }

        private static Color ContrastText(Color color)
        {
            double Linear(byte c)
            {
                var v = c / 255.0;
                return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }
            var luminance = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
            return luminance > 0.179 ? Colors.Black : Colors.White;
        }

        private static GradientStop Stop(Color color, double offset) { return new GradientStop(color, offset); }

        private static Brush Diagonal(params GradientStop[] stops)
        {
            return new LinearGradientBrush(new GradientStopCollection(stops), new Point(0, 0), new Point(1, 1));
        }

        private static Brush Vertical(params GradientStop[] stops)
        {
            return new LinearGradientBrush(new GradientStopCollection(stops), new Point(0, 0), new Point(0, 1));
        }

        private static void SetBrush(FrameworkElement target, string key, Brush brush)
        {
            if (brush.CanFreeze) brush.Freeze();
            target.Resources[key] = brush;
        }

        private static void Set(FrameworkElement target, string key, Color value)
        {
            var brush = new SolidColorBrush(value);
            brush.Freeze();
            target.Resources[key] = brush;
        }

        private static void Set(FrameworkElement target, string key, string value)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
            brush.Freeze();
            target.Resources[key] = brush;
        }
    }
}
