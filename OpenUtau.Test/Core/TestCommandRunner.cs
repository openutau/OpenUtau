using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Test.Core {
    internal static class TestCommandRunner {
        public static (ProjectDoc before, ProjectDoc after) Apply(UProject project, DocEditCommand cmd) {
            var before = MutableProjectBridge.FromMutable(project);
            var after = cmd.Reduce(before);
            if (!ReferenceEquals(before, after)) {
                MutableProjectBridge.ApplyToMutable(project, before, after);
            }
            return (before, after);
        }

        public static void Revert(UProject project, (ProjectDoc before, ProjectDoc after) step) {
            if (!ReferenceEquals(step.before, step.after)) {
                MutableProjectBridge.ApplyToMutable(project, step.after, step.before);
            }
        }
    }
}
