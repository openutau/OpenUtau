using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Utilities;

namespace OpenUtau.App.Controls {
    static class TextLayoutCache {
        private static FontFamily? kanaFont;
        private static FontFamily? cachedUiFontFamily;
        private static readonly Dictionary<Tuple<string, IBrush, double, bool, bool, FontFamily>, TextLayout> cache
            = new Dictionary<Tuple<string, IBrush, double, bool, bool, FontFamily>, TextLayout>();

        public static void SetLanguage(string language) {
            kanaFont = OperatingSystem.IsWindows() && language == "zh-CN"
                ? new FontFamily("Microsoft YaHei UI")
                : null;
            Clear();
        }

        public static void Clear() {
            cache.Clear();
            cachedUiFontFamily = null;
        }

        public static TextLayout Get(string text, IBrush brush, double fontSize, bool bold = false, bool useUiFont = true) {
            var fontFamily = GetUiFontFamily(useUiFont);
            var key = Tuple.Create(text, brush, fontSize, bold, useUiFont, fontFamily);
            if (!cache.TryGetValue(key, out var textLayout)) {
                var fontWeight = bold ? FontWeight.Bold : FontWeight.Normal;
                textLayout = new TextLayout(
                    text,
                    new Typeface(fontFamily, weight: fontWeight),
                    fontSize,
                    brush,
                    TextAlignment.Left,
                    TextWrapping.NoWrap,
                    textStyleOverrides: !useUiFont && kanaFont != null
                        ? GetKanaStyles(text, kanaFont, fontWeight, fontSize, brush)
                        : null);
                cache.Add(key, textLayout);
            }
            return textLayout;
        }

        // A fallback family list can still reuse Avalonia's cached script font.
        // Set the primary typeface only on kana, preserving Latin text in mixed aliases.
        private static List<ValueSpan<TextRunProperties>>? GetKanaStyles(
                string text, FontFamily family, FontWeight weight, double size, IBrush brush) {
            static bool IsKana(char c) => c is >= '\u3041' and <= '\u30ff'
                or >= '\u31f0' and <= '\u31ff' or >= '\uff66' and <= '\uff9f';

            List<ValueSpan<TextRunProperties>>? spans = null;
            TextRunProperties? style = null;
            for (int i = 0; i < text.Length; i++) {
                if (!IsKana(text[i])) {
                    continue;
                }
                int start = i;
                while (i + 1 < text.Length && IsKana(text[i + 1])) {
                    i++;
                }
                style ??= new GenericTextRunProperties(new Typeface(family, weight: weight), size, null, brush);
                spans ??= new();
                spans.Add(new ValueSpan<TextRunProperties>(start, i - start + 1, style));
            }
            return spans;
        }

        private static FontFamily GetUiFontFamily(bool useUiFont) {
            if (!useUiFont) {
                return FontFamily.Default;
            }
            if (cachedUiFontFamily == null) {
                cachedUiFontFamily =
                    Application.Current?.Resources.TryGetResource(
                        "ui.fontfamily", ThemeVariant.Default, out var resource) == true
                    && resource is FontFamily fontFamily
                        ? fontFamily
                        : FontFamily.Default;
            }
            return cachedUiFontFamily;
        }
    }
}
