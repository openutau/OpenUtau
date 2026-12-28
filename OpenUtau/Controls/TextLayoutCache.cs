using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Styling;
using Avalonia.Utilities;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Controls {
    static class TextLayoutCache {
        // Excluded from the cache key; SetLanguage must Clear() whenever this changes.
        private static FontFamily? cjkFont;
        private static FontFamily? cachedUiFontFamily;
        private static readonly Dictionary<Tuple<string, IBrush, double, bool, bool, FontFamily>, TextLayout> cache
            = new Dictionary<Tuple<string, IBrush, double, bool, bool, FontFamily>, TextLayout>();

        public static void SetLanguage(IResourceProvider? languageResources) {
            cjkFont = ResolveCjkFont(languageResources);
            Clear();
        }

        private static FontFamily? ResolveCjkFont(IResourceProvider? languageResources) {
            if (!OS.IsWindows() || languageResources == null) {
                return null;
            }
            if (!languageResources.TryGetResource("ui.fontfamily", ThemeVariant.Default, out var resource)
                || resource is not FontFamily uiFont) {
                return null;
            }
            foreach (var name in uiFont.FamilyNames) {
                var candidate = new FontFamily(name);
                if (FontManager.Current.TryGetGlyphTypeface(new Typeface(candidate), out var glyphTypeface)
                    && glyphTypeface.SupportsScript(Script.Hiragana)
                    && glyphTypeface.SupportsScript(Script.Katakana)
                    && glyphTypeface.SupportsScript(Script.Han)
                    && glyphTypeface.CharacterToGlyphMap.TryGetGlyph('中', out _)
                    && glyphTypeface.CharacterToGlyphMap.TryGetGlyph('さ', out _)
                    && glyphTypeface.CharacterToGlyphMap.TryGetGlyph('ア', out _)) {
                    return candidate;
                }
            }
            return null;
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
                    textStyleOverrides: !useUiFont && cjkFont != null
                        ? GetCjkStyles(text, cjkFont, fontWeight, fontSize, brush)
                        : null);
                cache.Add(key, textLayout);
            }
            return textLayout;
        }

        // A fallback family list can still reuse Avalonia's cached script font.
        // Set the primary typeface on kana and Han runs together so mixed CJK lyrics
        // stay consistent while Latin text and pitch suffixes keep the default typeface.
        private static List<ValueSpan<TextRunProperties>>? GetCjkStyles(
                string text, FontFamily family, FontWeight weight, double size, IBrush brush) {
            static bool IsCjk(char c) => c is >= '\u3041' and <= '\u30ff'
                or >= '\u31f0' and <= '\u31ff'
                or >= '\uff66' and <= '\uff9f'
                or '\u3005' or '\u303b' or '\u303c'
                or >= '\u3400' and <= '\u4dbf'
                or >= '\u4e00' and <= '\u9fff'
                or >= '\uf900' and <= '\ufaff';

            List<ValueSpan<TextRunProperties>>? spans = null;
            TextRunProperties? style = null;
            for (int i = 0; i < text.Length; i++) {
                if (!IsCjk(text[i])) {
                    continue;
                }
                int start = i;
                while (i + 1 < text.Length && IsCjk(text[i + 1])) {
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
