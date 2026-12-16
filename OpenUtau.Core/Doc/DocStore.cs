using System;
using System.Threading;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Doc {
    /// <summary>
    /// Atomic pairing of an immutable <see cref="ProjectDoc"/> and the monotonic
    /// publish sequence (<see cref="ProjectSession.StateVersion"/>) at which it was published.
    /// </summary>
    public sealed class PublishedDoc {
        public long Version { get; }
        public ProjectDoc Doc { get; }

        public PublishedDoc(long version, ProjectDoc doc) {
            Version = version;
            Doc = doc ?? throw new ArgumentNullException(nameof(doc));
        }
    }

    /// <summary>
    /// Session-scoped upstream store for the immutable <see cref="ProjectDoc"/>.
    /// Writers publish new immutable snapshots on the UI thread; readers on any
    /// execution lane read <see cref="Current"/> lock-free in a single atomic load.
    /// </summary>
    public sealed class DocStore {
        private readonly ProjectSession session;
        private PublishedDoc current;

        public DocStore(ProjectSession session) {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
            current = new PublishedDoc(0, ProjectDoc.Empty);
        }

        public PublishedDoc Current => Volatile.Read(ref current);
        public ProjectDoc Doc => Current.Doc;
        public long Version => Current.Version;

        /// <summary>
        /// Returns the current published <see cref="ProjectDoc"/> if it corresponds to
        /// <paramref name="project"/> (active in <see cref="DocManager"/> with matching id).
        /// </summary>
        public bool TryGetForProject(UProject? project, out ProjectDoc doc) {
            if (project != null && ReferenceEquals(project, DocManager.Inst.Project)) {
                var currentDoc = Doc;
                if (currentDoc.Id == project.Id) {
                    doc = currentDoc;
                    return true;
                }
            }
            doc = null!;
            return false;
        }

        /// <summary>
        /// Publishes a new immutable <see cref="ProjectDoc"/> snapshot, bumps the session's
        /// monotonic <see cref="ProjectSession.StateVersion"/>, and notifies subscribers.
        /// </summary>
        public PublishedDoc Publish(ProjectDoc doc) {
            ArgumentNullException.ThrowIfNull(doc);
            long version = session.NextStateVersion();
            var published = new PublishedDoc(version, doc);
            Volatile.Write(ref current, published);
            session.EmitStateChanged(version);
            return published;
        }

        /// <summary>
        /// Incrementally projects a mutable <see cref="UProject"/> against the previous
        /// snapshot (reusing unchanged subtrees) and publishes it.
        /// </summary>
        public PublishedDoc PublishFromMutable(UProject project) {
            ArgumentNullException.ThrowIfNull(project);
            var prev = Volatile.Read(ref current);
            var nextDoc = MutableProjectBridge.FromMutable(project, prev.Doc);
            return Publish(nextDoc);
        }
    }
}
