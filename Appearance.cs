using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Windows.UI.ViewManagement;
using Forms = System.Windows.Forms;
using DrawingColor = System.Drawing.Color;

namespace MomentumTray
{
    internal sealed class Appearance : IDisposable
    {
        private readonly Window window;
        private readonly UISettings settings = new UISettings();
        private Palette current;

        public event Action<Palette> Changed;

        public Appearance(Window window)
        {
            this.window = window;
            settings.ColorValuesChanged += OnColorsChanged;
            SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        }

        public void Refresh()
        {
            bool light = SystemIsLight();
            Color accent = GetColor(light ? UIColorType.AccentDark1 : UIColorType.AccentLight2);
            bool contrast = SystemParameters.HighContrast;
            if (current != null && current.Light == light && current.Accent == accent && !current.HighContrast && !contrast) return;
            Apply(new Palette(light, accent, contrast));
        }

        internal void Apply(Palette palette)
        {
            current = palette;
            foreach (var entry in palette.Colors)
                window.Resources[entry.Key] = new SolidColorBrush(entry.Value);
            var handler = Changed;
            if (handler != null) handler(palette);
        }

        private Color GetColor(UIColorType type)
        {
            var color = settings.GetColorValue(type);
            return Color.FromRgb(color.R, color.G, color.B);
        }

        private bool SystemIsLight()
        {
            const string personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(personalize))
            {
                object mode = key == null ? null : key.GetValue("SystemUsesLightTheme");
                if (mode is int) return (int)mode != 0;
            }
            return Palette.Luminance(GetColor(UIColorType.Background)) > 0.5;
        }

        private void OnColorsChanged(UISettings sender, object args) { ScheduleRefresh(); }
        private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs args) { ScheduleRefresh(); }

        private void ScheduleRefresh()
        {
            if (!window.Dispatcher.HasShutdownStarted) window.Dispatcher.BeginInvoke((Action)Refresh);
        }

        public void Dispose()
        {
            settings.ColorValuesChanged -= OnColorsChanged;
            SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        }
    }

    internal sealed class Palette
    {
        public readonly bool Light, HighContrast;
        public readonly Color Accent;
        public readonly Dictionary<string, Color> Colors = new Dictionary<string, Color>();

        public Palette(bool light, Color accent, bool highContrast = false)
        {
            Light = light;
            HighContrast = highContrast;
            Accent = accent;
            Set("Panel", 0xf3f3f3, 0x242424);
            Set("Footer", 0xeaeaea, 0x1e1e1e);
            Set("Edge", 0xcacaca, 0x484848);
            Set("Divider", 0xd9d9d9, 0x3b3b3b);
            Set("Surface", 0xf8f8f8, 0x292929);
            Set("Tile", 0xffffff, 0x333333);
            Set("Hover", 0xf1f1f1, 0x3e3e3e);
            Set("Pressed", 0xe8e8e8, 0x2b2b2b);
            Set("Primary", 0x171717, 0xf5f5f5);
            Set("Muted", 0x555555, 0xc5c5c5);
            Set("Track", 0x8a8a8a, 0x9a9a9a);
            Set("Warning", 0x972900, 0xffbd90);
            Set("SwitchFill", 0xe4e4e4, 0x272727);
            Set("SwitchBorder", 0x848484, 0x939393);
            Set("TrayInk", 0x333333, 0xd6d6d6);

            Color ink = ContrastText(accent, Colors["Panel"], light);
            if (highContrast)
            {
                foreach (var key in new[] { "Panel", "Footer", "Surface", "Tile", "SwitchFill" }) Colors[key] = SystemColors.WindowColor;
                foreach (var key in new[] { "Edge", "Divider", "Primary", "Muted", "Track", "Warning", "SwitchBorder", "TrayInk" }) Colors[key] = SystemColors.WindowTextColor;
                Colors["Hover"] = Colors["Pressed"] = SystemColors.WindowColor;
                accent = SystemColors.HighlightColor;
                ink = SystemColors.WindowTextColor;
            }
            Color onAccent = Luminance(accent) >= 0.179 ? ColorsBlack : ColorsWhite;
            Colors["Accent"] = accent;
            Colors["AccentText"] = ink;
            Colors["AccentHover"] = Mix(accent, onAccent, 0.07);
            Colors["AccentPressed"] = Mix(accent, onAccent, 0.15);
            Colors["AccentWash"] = Mix(Colors["Panel"], accent, 0.16);
            Colors["OnAccent"] = highContrast ? SystemColors.HighlightTextColor : onAccent;
        }

        private static readonly Color ColorsBlack = Color.FromRgb(0, 0, 0);
        private static readonly Color ColorsWhite = Color.FromRgb(255, 255, 255);

        private void Set(string name, int light, int dark)
        {
            int hex = Light ? light : dark;
            Colors[name] = Color.FromRgb((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);
        }

        private static Color ContrastText(Color accent, Color background, bool light)
        {
            Color target = light ? ColorsBlack : ColorsWhite;
            for (int step = 0; step < 10; step++)
            {
                double first = Luminance(accent) + 0.05;
                double second = Luminance(background) + 0.05;
                if (Math.Max(first, second) / Math.Min(first, second) >= 4.5) return accent;
                accent = Mix(accent, target, 0.22);
            }
            return target;
        }

        private static Color Mix(Color first, Color second, double fraction)
        {
            double rest = 1 - fraction;
            return Color.FromRgb((byte)Math.Round(first.R * rest + second.R * fraction),
                (byte)Math.Round(first.G * rest + second.G * fraction), (byte)Math.Round(first.B * rest + second.B * fraction));
        }

        internal static double Luminance(Color color)
        {
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }

        private static double Linear(byte channel)
        {
            double normalized = channel / 255.0;
            return normalized <= 0.04045 ? normalized / 12.92 : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }

        public DrawingColor Drawing(string role)
        {
            Color color = Colors[role];
            return DrawingColor.FromArgb(color.R, color.G, color.B);
        }
    }

    internal sealed class MenuColors : Forms.ProfessionalColorTable
    {
        private readonly Palette palette;
        public MenuColors(Palette palette) { this.palette = palette; UseSystemColors = false; }
        public override DrawingColor ToolStripDropDownBackground { get { return palette.Drawing("Surface"); } }
        public override DrawingColor MenuBorder { get { return palette.Drawing("Edge"); } }
        public override DrawingColor MenuItemBorder { get { return palette.Drawing("Hover"); } }
        public override DrawingColor MenuItemSelected { get { return palette.Drawing("Hover"); } }
        public override DrawingColor SeparatorDark { get { return palette.Drawing("Divider"); } }
        public override DrawingColor SeparatorLight { get { return palette.Drawing("Surface"); } }
    }
}
