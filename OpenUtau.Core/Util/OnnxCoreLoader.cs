using System;
using System.Runtime.InteropServices;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    /// <summary>Runs the legacy CUDA environment detection once at startup and caches
    /// the structured result for the preferences UI and the runner resolution.
    ///
    /// Only the legacy CUDA build (OnnxRuntimeProvider=CUDA11) uses this probe; every
    /// other build keeps the upstream direct checks, so this class is a no-op there
    /// (IsLegacyCudaBuild is false and the cached status only says the provider is not
    /// part of this build).
    /// Detection uses raw P/Invoke (nvcuda / cudart / cudnn) and never touches ONNX
    /// Runtime, which keeps it safe to run before any ORT type is initialized.
    ///
    /// The CUDA native files ship in the application root exactly like the official ORT
    /// GPU layout, so the managed bindings resolve them through the default loader
    /// search and no manual preloading is needed.</summary>
    public static class OnnxCoreLoader {
        private static readonly Lazy<CudaSupportStatus> cudaStatus =
            new Lazy<CudaSupportStatus>(Probe);

        /// <summary>Whether this build ships the legacy CUDA core (OnnxRuntimeProvider=CUDA11).</summary>
        public static bool IsLegacyCudaBuild {
#if ONNXRUNTIME_CUDA_LEGACY
            get => true;
#else
            get => false;
#endif
        }

        public static CudaSupportStatus CudaStatus => cudaStatus.Value;

        /// <summary>Starts the probe at startup on the legacy CUDA build; no-op elsewhere.</summary>
        public static void Initialize() {
            if (IsLegacyCudaBuild) {
                _ = cudaStatus.Value;
            }
        }

        public static void EnsureInitialized() {
            _ = cudaStatus.Value;
        }

        private static CudaSupportStatus Probe() {
            if (!IsLegacyCudaBuild) {
                return CudaSupportStatus.Unavailable(
                    CudaUnavailableReason.CoreFilesMissing,
                    "This build does not include the legacy CUDA execution provider.");
            }
            if (!OS.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) {
                Log.Information("[ONNX CORE] CUDA is unavailable for this process architecture.");
                return CudaSupportStatus.Unavailable(
                    CudaUnavailableReason.CoreFilesMissing,
                    "The CUDA execution provider is only available in the Windows x64 build.");
            }
#if ONNXRUNTIME_CUDA_LEGACY
            try {
                return CudaGpuDetector.DetectWindowsCuda();
            } catch (Exception ex) {
                Log.Error(ex, "[ONNX CORE] CUDA probe failed.");
                return CudaSupportStatus.Unavailable(
                    CudaUnavailableReason.CoreLoadFailed,
                    $"CUDA detection failed: {ex.Message}");
            }
#else
            return CudaSupportStatus.Unavailable(
                CudaUnavailableReason.CoreFilesMissing,
                "This build does not include the legacy CUDA execution provider.");
#endif
        }
    }
}
