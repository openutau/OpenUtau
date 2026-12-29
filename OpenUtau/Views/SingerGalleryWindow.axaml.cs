using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.App.Views {
    /// <summary>One entry of the singer gallery: name and avatar of a singer.</summary>
    public class SingerCard {
        public USinger Singer { get; }
        public string Name => Singer.Name;
        public Bitmap? Avatar { get; }

        public SingerCard(USinger singer) {
            Singer = singer;
            Avatar = SingerGalleryWindow.LoadAvatar(singer);
        }
    }

    public partial class SingerGalleryWindow : Window {
        private static readonly Regex UrlRegex =
            new Regex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private const int MaxReadmeChars = 20000;

        public SingerGalleryWindow() {
            InitializeComponent();
            SingerList.ItemsSource = SingerManager.Inst.SingerGroups.Values
                .SelectMany(list => list)
                .Where(singer => singer.Found)
                .OrderBy(singer => singer.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(singer => new SingerCard(singer))
                .ToList();
        }

        /// <summary>
        /// Loads the singer image. The image named by "image:" in character.yaml or "image=" in
        /// character.txt is used first (yaml wins, txt is the fallback). Singers that are not loaded
        /// yet (classic UTAU and ENUNU are loaded lazily) have no AvatarData, so the avatar file
        /// itself is read when needed.
        /// </summary>
        public static Bitmap? LoadAvatar(USinger singer) {
            if (!singer.Found) {
                return null;
            }
            string? imagePath = OpenUtau.Classic.SingerImageResolver.Resolve(singer.Location);
            if (imagePath == null && !string.IsNullOrEmpty(singer.Avatar) && File.Exists(singer.Avatar)) {
                imagePath = singer.Avatar;
            }
            if (imagePath != null) {
                try {
                    using (var stream = File.OpenRead(imagePath)) {
                        return new Bitmap(stream);
                    }
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load singer image {imagePath}.");
                }
            }
            if (singer.AvatarData == null) {
                return null;
            }
            try {
                using (var stream = new MemoryStream(singer.AvatarData)) {
                    return new Bitmap(stream);
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to load singer avatar.");
                return null;
            }
        }

        void OnSingerSelected(object? sender, SelectionChangedEventArgs e) {
            if (SingerList.SelectedItem is not SingerCard card) {
                PlaceholderText.IsVisible = true;
                DetailPanel.IsVisible = false;
                return;
            }
            PlaceholderText.IsVisible = false;
            DetailPanel.IsVisible = true;
            DetailName.Text = card.Name;
            DetailImage.Source = card.Avatar;
            DetailImageBorder.IsVisible = card.Avatar != null;
            ShowDescription(ReadReadme(card.Singer));
        }

        private static string? ReadReadme(USinger singer) {
            try {
                var dir = singer.Location;
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
                    return null;
                }
                var file = new DirectoryInfo(dir)
                    .EnumerateFiles("readme.txt", new EnumerationOptions {
                        MatchCasing = MatchCasing.CaseInsensitive,
                    })
                    .FirstOrDefault();
                if (file == null) {
                    return null;
                }
                var text = File.ReadAllText(file.FullName, singer.TextFileEncoding).Trim();
                if (text.Length == 0) {
                    return null;
                }
                return text.Length > MaxReadmeChars ? text.Substring(0, MaxReadmeChars) + "..." : text;
            } catch (Exception e) {
                Log.Error(e, "Failed to read singer readme.");
                return null;
            }
        }

        /// <summary>Shows the readme text, turning http(s) addresses into clickable blue links.</summary>
        private void ShowDescription(string? text) {
            var inlines = DetailDescription.Inlines ??= new InlineCollection();
            inlines.Clear();
            if (text == null) {
                inlines.Add(new Run(ThemeManager.GetString("singergallery.nodescription")));
                return;
            }
            int last = 0;
            foreach (Match match in UrlRegex.Matches(text)) {
                // Trailing punctuation usually belongs to the sentence, not to the address.
                string url = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}');
                if (match.Index < last || url.Length == 0) {
                    continue;
                }
                if (match.Index > last) {
                    inlines.Add(new Run(text.Substring(last, match.Index - last)));
                }
                inlines.Add(new InlineUIContainer { Child = CreateLink(url) });
                last = match.Index + url.Length;
            }
            if (last < text.Length) {
                inlines.Add(new Run(text.Substring(last)));
            }
        }

        private static TextBlock CreateLink(string url) {
            var link = new TextBlock {
                Text = url,
                Foreground = new SolidColorBrush(Color.Parse("#3B82F6")),
                TextDecorations = TextDecorations.Underline,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                MaxWidth = 300,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(link, url);
            link.PointerPressed += (sender, args) => {
                if (args.GetCurrentPoint(link).Properties.IsLeftButtonPressed) {
                    OpenLink(url);
                    args.Handled = true;
                }
            };
            return link;
        }

        private static void OpenLink(string url) {
            try {
                // Only plain web addresses are opened, never files or other schemes.
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) {
                    OS.OpenWeb(uri.AbsoluteUri);
                }
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }
    }
}
