using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.DawIntegration {
    /// <summary>
    /// The wire form of a track's id (API.md §6.3): the track's entity UUID in "D" form. Plugins
    /// treat it as an opaque string.
    /// </summary>
    public static class DawTrackIds {
        public static string Of(UTrack track) => track.Id.ToString("D");
        public static string Of(Doc.TrackDoc track) => track.Id.ToString("D");
    }

    /// <summary>
    /// Published when DawManager marks the project as having unsaved changes because a 1.3
    /// plugin was told track ids the saved file does not have. Not an undoable edit, so without
    /// it nothing would refresh the window title's modified marker.
    /// </summary>
    public class DawTrackIdsUnsavedNotification : UNotification {
        public override string ToString() => "DAW track ids not saved";
    }

    /// <summary>
    /// Answers whether ids are in a project's saved file. Track ids of a project saved before
    /// ids existed are made up anew at every open, as are the ids of imported tracks until the
    /// project is saved; a plugin that remembered them would lose its track at the next open.
    /// The file is read again only when its size or write time changes, and only the UUIDs it
    /// contains are kept.
    /// </summary>
    public class DawSavedIdsCheck {
        private static readonly Regex UuidPattern = new Regex(
            "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private readonly object cacheLock = new object();
        private string? cachedPath;
        private DateTime cachedWriteTime;
        private long cachedLength = -1;
        private HashSet<string> cachedIds = new HashSet<string>();

        /// <summary>
        /// True when every id occurs in the file at <paramref name="path"/>, false when one does
        /// not or the file does not exist, and null when the file could not be read (for
        /// example while it is being saved): the answer is then unknown.
        /// </summary>
        public bool? AllSaved(string path, IReadOnlyCollection<string> ids) {
            if (ids.Count == 0) {
                return true;
            }
            var saved = Read(path);
            if (saved == null) {
                return null;
            }
            return ids.All(id => saved.Contains(id.ToLowerInvariant()));
        }

        private HashSet<string>? Read(string path) {
            try {
                var info = new FileInfo(path);
                if (!info.Exists) {
                    return new HashSet<string>();
                }
                lock (cacheLock) {
                    if (path == cachedPath && info.LastWriteTimeUtc == cachedWriteTime
                        && info.Length == cachedLength) {
                        return cachedIds;
                    }
                }
                DateTime writeTime = info.LastWriteTimeUtc;
                long length = info.Length;
                byte[] bytes;
                // Shared for writing and deleting, so a save that starts meanwhile never fails
                // because of this read.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var copy = new MemoryStream()) {
                    stream.CopyTo(copy);
                    bytes = copy.ToArray();
                }
                info.Refresh();
                if (!info.Exists || info.LastWriteTimeUtc != writeTime || info.Length != length
                    || bytes.Length != length) {
                    // Written to while being read: the text may be torn.
                    return null;
                }
                string text = Encoding.UTF8.GetString(bytes);
                var ids = new HashSet<string>(
                    UuidPattern.Matches(text).Select(m => m.Value.ToLowerInvariant()));
                lock (cacheLock) {
                    cachedPath = path;
                    cachedWriteTime = writeTime;
                    cachedLength = length;
                    cachedIds = ids;
                }
                return ids;
            } catch (Exception) {
                // Advisory only: whatever went wrong, it must not stop the stream.
                return null;
            }
        }
    }
}
