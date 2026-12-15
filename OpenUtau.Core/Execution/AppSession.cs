using System;

namespace OpenUtau.Core.Execution {
    /// <summary>
    /// Process-wide host for the active <see cref="ProjectSession"/>.
    /// Legacy <c>.Inst</c> singletons delegate here as thin facades while new code
    /// and tests construct isolated <see cref="ProjectSession"/> instances directly.
    /// </summary>
    public static class AppSession {
        private static readonly Lazy<ProjectSession> current = new Lazy<ProjectSession>(
            () => new ProjectSession(),
            isThreadSafe: true);

        public static ProjectSession Current => current.Value;

        public static void Shutdown() {
            if (current.IsValueCreated) {
                current.Value.Dispose();
            }
        }
    }
}
