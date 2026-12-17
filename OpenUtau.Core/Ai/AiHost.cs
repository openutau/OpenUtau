using System;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Ai {
    /// <summary>
    /// Everything the AI tools need from their surroundings. The tools themselves only ever read
    /// an immutable <see cref="ProjectDoc"/> and hand a pure reducer back to the host, so the same
    /// tool set runs inside the app (where each call becomes one undoable edit) and in the command
    /// line tool (where the reducer is applied to the in-memory document and saved to disk).
    /// </summary>
    public interface IAiHost {
        /// <summary>The current document. Read it, never mutate through it.</summary>
        ProjectDoc Doc { get; }

        /// <summary>Whether the host keeps a history the tools may walk.</summary>
        bool CanUndo { get; }
        bool CanRedo { get; }

        /// <summary>
        /// Applies a reducer as one user-visible edit. Returns false when the reducer was a no-op.
        /// The host is responsible for threading, undo and republishing.
        /// </summary>
        bool Apply(Func<ProjectDoc, ProjectDoc> reducer, string operation);

        bool Undo();
        bool Redo();

        /// <summary>Persists the project if the host has a file. True when it did.</summary>
        bool Save();

        /// <summary>"OpenUtau" for the app, "openutau-cli" for the command line tool.</summary>
        string Name { get; }
    }

    /// <summary>
    /// In-memory host: one document, no history. Used by the CLI (which saves the file itself)
    /// and by the tests. Singers are not resolved here, because a headless process has no singer
    /// manager; tools that need one say so instead of guessing.
    /// </summary>
    public sealed class MemoryAiHost : IAiHost {
        ProjectDoc doc;

        public MemoryAiHost(ProjectDoc doc) {
            this.doc = doc ?? throw new ArgumentNullException(nameof(doc));
        }

        public MemoryAiHost(UProject project) {
            ArgumentNullException.ThrowIfNull(project);
            doc = MutableProjectBridge.FromMutable(project);
            Project = project;
        }

        public ProjectDoc Doc => doc;

        /// <summary>The mutable project the document was loaded from, when there was one.</summary>
        public UProject? Project { get; private set; }

        public bool Changed { get; private set; }

        public bool CanUndo => false;
        public bool CanRedo => false;

        public string Name => "openutau-cli";

        public bool Apply(Func<ProjectDoc, ProjectDoc> reducer, string operation) {
            ArgumentNullException.ThrowIfNull(reducer);
            var next = reducer(doc);
            if (ReferenceEquals(next, doc)) {
                return false;
            }
            doc = next;
            Changed = true;
            return true;
        }

        public bool Undo() => false;
        public bool Redo() => false;

        public bool Save() => false;

        /// <summary>Rebuilds the mutable project from the edited document, for saving.</summary>
        public UProject ToProject() => MutableProjectBridge.ToMutable(doc);

        /// <summary>Replaces the document, for hosts that reload a file between requests.</summary>
        public void Replace(ProjectDoc next, UProject? project = null) {
            doc = next ?? throw new ArgumentNullException(nameof(next));
            Project = project;
            Changed = false;
        }
    }
}
