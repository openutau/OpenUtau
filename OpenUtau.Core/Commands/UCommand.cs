using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core {
    public abstract class UCommand {
        public virtual bool Silent => false;
        public virtual ValidateOptions ValidateOptions => default;
        /// <summary>
        /// The blast radius of this command, driving fine-grained snapshot
        /// invalidation. The default is conservative: project-wide.
        /// </summary>
        public virtual Pipeline.ImpactSet Impact => Pipeline.ImpactSet.All;
        public abstract void Execute();
        public virtual void Unexecute() { }
        public virtual bool CanMerge(IList<UCommand> commands) => false;
        public virtual UCommand Merge(IList<UCommand> commands) => throw new NotImplementedException();
        public abstract override string ToString();
    }

    /// <summary>
    /// A command whose authoritative mutation is a pure <see cref="Doc.ProjectDoc"/> transform.
    /// <see cref="DocManager"/> executes <see cref="Reduce"/> against <see cref="Doc.DocStore"/>,
    /// syncs the live mutable <see cref="Ustx.UProject"/> via <see cref="Doc.MutableProjectBridge.ApplyToMutable"/>,
    /// and handles undo/redo by restoring snapshots from <see cref="Doc.DocUndoStack"/>.
    /// </summary>
    public abstract class DocEditCommand : UCommand {
        private Doc.ProjectDoc? standaloneBefore;
        private Doc.ProjectDoc? standaloneAfter;
        private Ustx.UProject? standaloneProject;

        public abstract Doc.ProjectDoc Reduce(Doc.ProjectDoc doc);

        protected virtual Ustx.UProject? TargetProject => null;
        protected virtual Ustx.UPart? TargetPart => null;

        /// <summary>
        /// Fallback for callers/tests that invoke <c>Execute()</c> directly outside <see cref="DocManager"/>.
        /// </summary>
        public override void Execute() {
            var project = TargetProject;
            var part = TargetPart;
            if (part != null && (project == null || !project.parts.Contains(part))) {
                project = new Ustx.UProject();
                project.parts.Add(part);
            }
            if (project == null) {
                throw new InvalidOperationException($"{GetType().Name} must be executed via DocManager.");
            }
            standaloneProject = project;
            standaloneBefore = Doc.MutableProjectBridge.FromMutable(project);
            standaloneAfter = Reduce(standaloneBefore);
            if (!ReferenceEquals(standaloneBefore, standaloneAfter)) {
                Doc.MutableProjectBridge.ApplyToMutable(project, standaloneBefore, standaloneAfter);
            }
        }

        /// <summary>
        /// Fallback for tests that invoke <c>Unexecute()</c> directly outside <see cref="DocManager"/>.
        /// </summary>
        public override void Unexecute() {
            if (standaloneProject != null && standaloneBefore != null && standaloneAfter != null &&
                !ReferenceEquals(standaloneBefore, standaloneAfter)) {
                Doc.MutableProjectBridge.ApplyToMutable(standaloneProject, standaloneAfter, standaloneBefore);
            }
        }
    }

    public class UCommandGroup {
        public string? NameKey;
        public bool DeferValidate;
        public bool HasDirectDocEdits;
        public List<UCommand> Commands;
        public UCommandGroup(string? nameKey, bool deferValidate) {
            NameKey = nameKey;
            DeferValidate = deferValidate;
            Commands = new List<UCommand>();
        }
        public void Merge() {
            if (Commands.Count > 0 && Commands.Last().CanMerge(Commands)) {
                var merged = Commands.Last().Merge(Commands);
                Commands.Clear();
                Commands.Add(merged);
            }
        }
        public override string ToString() { return Commands.Count == 0 ? "No op" : Commands.First().ToString(); }
    }

    public interface ICmdSubscriber {
        void OnNext(UCommand cmd, bool isUndo);
    }
}
