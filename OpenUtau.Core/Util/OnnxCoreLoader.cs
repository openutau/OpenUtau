using System;
using System.Runtime.InteropServices;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    /// <summary>Runs the CUDA environment detection once at startup and caches the
    /// structured result for the preferences UI and the runner resolution.
    ///
    /// Only the OnnxRuntimeProvider=CUDA build has a CUDA core, so on other builds this
    /// class is a no-op (IsCudaBuild is false and the cached status stays unavailable).
    /// Detection uses raw P/Invoke (nvcuda / cudart / cudnn) and never touches ONNX
    /// Runtime, which keeps it safe to run before any ORT type is initialized.
    ///
    /// The CUDA native files ship in the application root exactly like the official ORT
    /// GPU layout, so the managed bindings resolve them through the default loader
    /// search and no manual preloading is needed.</summary>
    public static class OnnxCoreLoader {
        private static readonly object gate = new object();
        private static bool initialized;

        /// <summary>Whether this build ships the CUDA core (OnnxRuntimeProvider=CUDA).</summary>
        public static bool IsCudaBuild {
#if ONNXRUNTIME_CUDA
            get => true;
#else
            get => false;
#endif
        }

        public static CudaSupportStatus CudaStatus { get; private set; } =
            CudaSupportStatus.AssessWindowsRequirements(
                null, null, null, Array.Empty<string>(), Array.Empty<CudaDeviceCapabilities>());

        public static void Initialize() {
            lock (gate) {
                if (initialized) {
                    return;
                }
                initialized = true;
                if (!IsCudaBuild) {
                    return;
                }
                if (!OS.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) {
                    CudaStatus = CudaStatus.WithIssue(
                        CudaUnavailableReason.CoreFilesMissing,
                        "The CUDA execution provider is only available in the Windows x64 build.");
                    Log.Information("[ONNX CORE] CUDA is unavailable for this process architecture.");
                    return;
                }
                CudaStatus = CudaGpuDetector.DetectWindowsCuda();
            }
        }

        public static void EnsureInitialized() {
            if (!initialized) {
                Initialize();
            }
        }
    }
}
