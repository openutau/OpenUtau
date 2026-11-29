using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Colors;
public class CustomTheme {
    public static Dictionary<string, string> Themes = [];
    static HashSet<string> LocalThemes = [];
    static HashSet<string> PackageThemes = [];
    public static ThemeYaml Default;

    public static bool IsPackageTheme(string themeName) => PackageThemes.Contains(themeName);

    public static void MarkPackageTheme(string themeName) => PackageThemes.Add(themeName);

    internal static void ClearPackageThemes() {
        foreach (var key in PackageThemes) Themes.Remove(key);
        PackageThemes.Clear();
    }

    static CustomTheme() {
        Default = new ThemeYaml();
        ListThemes();
    }

    public static void Load(string themeName) {
        if (!string.IsNullOrEmpty(themeName) && Themes.TryGetValue(themeName, out var themePath) && File.Exists(themePath)) {
            try {
                Default = Yaml.DefaultDeserializer.Deserialize<ThemeYaml>(File.ReadAllText(themePath, Encoding.UTF8));
                return;
            } catch (Exception e) {
                Log.Error(e, $"Failed to parse yaml in {themePath}");
            }
        }

        Preferences.Default.ThemeName = "Light";
        Default = new ThemeYaml();
    }

    public static void ListThemes() {
        foreach (var key in LocalThemes) Themes.Remove(key);
        LocalThemes.Clear();
        Directory.CreateDirectory(PathManager.Inst.ThemesPath);
        foreach (var item in Directory.EnumerateFiles(PathManager.Inst.ThemesPath, "*.yaml")) {
            try {
                string baseName = Yaml.DefaultDeserializer.Deserialize<ThemeYaml>(File.ReadAllText(item, Encoding.UTF8)).Name;
                string themeName = baseName;
                int dupIter = 1;
                while (Themes.ContainsKey(themeName)) {
                    themeName = $"{baseName} ({dupIter})";
                    dupIter++;
                }
                Themes.Add(themeName, item);
                LocalThemes.Add(themeName);
            } catch (Exception e) {
                Log.Error(e, $"Failed to parse yaml in {item}");
            }
        }
    }

    public static void ApplyTheme(string themeName) {
        Load(themeName);

        if (Application.Current != null) {
            Application.Current.Resources["IsDarkMode"] = Default.IsDarkMode;
            Application.Current.Resources["ThemeTransparencyLevelHint"] = ParseTransparency(Default.Transparency);
            SetResourceColor("BackgroundColor", Default.BackgroundColor);
            SetResourceColor("BackgroundColorPointerOver", Default.BackgroundColorPointerOver);
            SetResourceColor("BackgroundColorPressed", Default.BackgroundColorPressed);
            SetResourceColor("BackgroundColorDisabled", Default.BackgroundColorDisabled);

            SetResourceColor("ForegroundColor", Default.ForegroundColor);
            SetResourceColor("ForegroundColorPointerOver", Default.ForegroundColorPointerOver);
            SetResourceColor("ForegroundColorPressed", Default.ForegroundColorPressed);
            SetResourceColor("ForegroundColorDisabled", Default.ForegroundColorDisabled);

            SetResourceColor("BorderColor", Default.BorderColor);
            SetResourceColor("BorderColorPointerOver", Default.BorderColorPointerOver);

            SetResourceColor("SystemAccentColor", Default.SystemAccentColor);
            SetResourceColor("SystemAccentColorLight1", Default.SystemAccentColorLight1);
            SetResourceColor("SystemAccentColorDark1", Default.SystemAccentColorDark1);

            SetResourceColor("NeutralAccentColor", Default.NeutralAccentColor);
            SetResourceColor("NeutralAccentColorPointerOver", Default.NeutralAccentColorPointerOver);
            SetResourceColor("AccentColor1", Default.AccentColor1);
            SetResourceColor("AccentColor2", Default.AccentColor2);
            SetResourceColor("AccentColor3", Default.AccentColor3);

            SetResourceColor("TickLineColor", Default.TickLineColor);
            SetResourceColor("BarNumberColor", Default.BarNumberColor);
            SetResourceColor("FinalPitchColor", Default.FinalPitchColor);
            SetResourceColor("TrackBackgroundAltColor", Default.TrackBackgroundAltColor);

            SetResourceColor("WarningColor", Default.WarningColor);

            SetResourceColor("WhiteKeyColorLeft", Default.WhiteKeyColorLeft);
            SetResourceColor("WhiteKeyColorRight", Default.WhiteKeyColorRight);
            SetResourceColor("WhiteKeyNameColor", Default.WhiteKeyNameColor);

            SetResourceColor("CenterKeyColorLeft", Default.CenterKeyColorLeft);
            SetResourceColor("CenterKeyColorRight", Default.CenterKeyColorRight);
            SetResourceColor("CenterKeyNameColor", Default.CenterKeyNameColor);

            SetResourceColor("BlackKeyColorLeft", Default.BlackKeyColorLeft);
            SetResourceColor("BlackKeyColorRight", Default.BlackKeyColorRight);
            SetResourceColor("BlackKeyNameColor", Default.BlackKeyNameColor);
        }
    }
    
    private static readonly IReadOnlyList<WindowTransparencyLevel> NoneHint = new[] { WindowTransparencyLevel.None };
    private static readonly IReadOnlyList<WindowTransparencyLevel> TransparentHint = new[] { WindowTransparencyLevel.Transparent };
    private static readonly IReadOnlyList<WindowTransparencyLevel> BlurHint = new[] { WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent };
    private static readonly IReadOnlyList<WindowTransparencyLevel> AcrylicHint = new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Transparent };
    private static readonly IReadOnlyList<WindowTransparencyLevel> MicaHint = new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.Transparent };

    public static IReadOnlyList<WindowTransparencyLevel> ParseTransparency(string? value) {
        switch ((value ?? "").Trim().ToLowerInvariant()) {
            case "transparent":
                return TransparentHint;
            case "":
                if (HasTransparentColors(Default)) {
                    return TransparentHint;
                }
                return NoneHint;
            case "blur":
                return BlurHint;
            case "acrylicblur":
                return AcrylicHint;
            case "mica":
                return MicaHint;
            case "none":
                return NoneHint;
            default:
                Log.Error($"Unknown TransparencyLevel \"{value}\" in {Default.Name} custom theme");
                return TransparentHint;
        }
    }

    private static bool HasTransparentColors(ThemeYaml theme) {
        string[] colors = [
            theme.BackgroundColor,
            theme.TrackBackgroundAltColor,
        ];
        foreach (var c in colors) {
            if (Color.TryParse(c, out var color) && color.A < 255) {
                return true;
            }
        }
        return false;
    }
    
    private static void SetResourceColor(string res, string colorStr) {
        if (Color.TryParse(colorStr, out var color)) {
            Application.Current!.Resources[res] = color;
        } else {
            Log.Error($"Failed to parse color \"{colorStr}\" in {Default.Name} custom theme");
        }
    }

    [Serializable]
    public class ThemeYaml {
        public string Name = "Custom YAML";

        public bool IsDarkMode = false;
        public string Transparency = "Transparent";
        public string BackgroundColor = "#FFFFFF";
        public string BackgroundColorPointerOver = "#F0F0F0";
        public string BackgroundColorPressed = "#E0E0E0";
        public string BackgroundColorDisabled = "#D0D0D0";

        public string ForegroundColor = "#000000";
        public string ForegroundColorPointerOver = "#000000";
        public string ForegroundColorPressed = "#202020";
        public string ForegroundColorDisabled = "#808080";

        public string BorderColor = "#707070";
        public string BorderColorPointerOver = "#B0B0B0";

        public string SystemAccentColor = "#4EA6EA";
        public string SystemAccentColorLight1 = "#90CAF9";
        public string SystemAccentColorDark1 = "#1E88E5";

        public string NeutralAccentColor = "#ADA1B3";
        public string NeutralAccentColorPointerOver = "#948A99";
        public string AccentColor1 = "#4EA6EA";
        public string AccentColor2 = "#FF679D";
        public string AccentColor3 = "#E62E6E";

        public string TickLineColor = "#AFA3B5";
        public string BarNumberColor = "#AFA3B5";
        public string FinalPitchColor = "#C0C0C0";
        public string TrackBackgroundAltColor = "#F0F0F0";

        private string? _warningColor;
        public string WarningColor {
            get => _warningColor ?? (IsDarkMode ? "#433519" : "#FFF4CE");
            set => _warningColor = value;
        }

        public string WhiteKeyColorLeft = "Transparent";
        public string WhiteKeyColorRight = "Transparent";
        public string WhiteKeyNameColor = "#FF347c";

        public string CenterKeyColorLeft = "#FFDDE6";
        public string CenterKeyColorRight = "#FFCEDC";
        public string CenterKeyNameColor = "#FF347C";

        public string BlackKeyColorLeft = "#FF71A3";
        public string BlackKeyColorRight = "#FF347C";
        public string BlackKeyNameColor = "#FFFFFF";
    }
}

