using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using Serilog;

namespace OpenUtau.App.Controls {
    /// <summary>Sent when the piano roll background image or its opacity changes.</summary>
    class PianoRollBgChangedEvent { }

    /// <summary>
    /// Draws the user's chosen image behind the notes area of the piano roll.
    /// The image path and opacity come from Preferences.
    /// </summary>
    class PianoRollBackgroundImage : Control {
        private static Bitmap? bitmap;
        private static string loadedPath = string.Empty;

        public static bool HasImage {
            get {
                EnsureLoaded();
                return bitmap != null;
            }
        }

        public static double ImageOpacity => Math.Clamp(Preferences.Default.PianoRollBgOpacity, 0.0, 1.0);

        private static void EnsureLoaded() {
            var path = Preferences.Default.PianoRollBgImage ?? string.Empty;
            if (path == loadedPath) {
                return;
            }
            loadedPath = path;
            bitmap = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) {
                return;
            }
            try {
                bitmap = new Bitmap(path);
            } catch (Exception e) {
                Log.Error(e, "Failed to load piano roll background image.");
                bitmap = null;
            }
        }

        public PianoRollBackgroundImage() {
            IsHitTestVisible = false;
            MessageBus.Current.Listen<PianoRollBgChangedEvent>()
                .Subscribe(e => InvalidateVisual());
        }

        public override void Render(DrawingContext context) {
            EnsureLoaded();
            if (bitmap == null || Bounds.Width <= 0 || Bounds.Height <= 0) {
                return;
            }
            var dest = new Rect(0, 0, Bounds.Width, Bounds.Height);
            var size = bitmap.Size;
            // Fill the area keeping the aspect ratio (crop the overflow, centered).
            double scale = Math.Max(dest.Width / size.Width, dest.Height / size.Height);
            double srcW = dest.Width / scale;
            double srcH = dest.Height / scale;
            var src = new Rect((size.Width - srcW) / 2, (size.Height - srcH) / 2, srcW, srcH);
            using (context.PushClip(dest))
            using (context.PushOpacity(ImageOpacity)) {
                context.DrawImage(bitmap, src, dest);
            }
        }
    }
}
