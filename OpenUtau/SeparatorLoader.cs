using OpenUtau.Core;
using OpenUtau.Core.Analysis;

namespace OpenUtau.App {
    /// <summary>
    /// Loads <c>.oudep</c> entry points that ship a stem separator, such as a vocal remover
    /// used as the first step of audio to notes. The entry point is a manifest, not code:
    /// the tool itself is an executable the package runs.
    /// </summary>
    public class SeparatorLoader : IOudepLoader {
        /// <summary>Loader name a package declares in its <c>oudep.yaml</c> entry point.</summary>
        public const string LoaderName = "StemSeparator";

        public void Load(string packagePath, OudepMetadata metadata, OudepEntrypoint entrypoint) {
            var tool = StemSeparatorRegistry.Load(packagePath, metadata.id, entrypoint.path);
            if (tool != null) {
                StemSeparatorRegistry.Register(tool);
            }
        }
    }
}
