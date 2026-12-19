using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public enum OnnxCoreKind {
        DirectML,
        CUDA,
    }

    public static class OnnxCoreLoader {
        private static readonly object gate = new object();
        private static readonly List<IntPtr> nativeHandles = new List<IntPtr>();
        private static bool initialized;

        public static OnnxCoreKind ActiveCore { get; private set; } = OnnxCoreKind.DirectML;
        public static CudaSupportStatus CudaStatus { get; private set; } =
            CudaSupportStatus.AssessWindowsRequirements(
                null, null, null, Array.Empty<string>(), Array.Empty<CudaDeviceCapabilities>());

        public static void Initialize() {
            lock (gate) {
                if (initialized) {
                    return;
                }

                if (!OS.IsWindows()) {
                    initialized = true;
                    return;
                }

                if (RuntimeInformation.ProcessArchitecture != Architecture.X64) {
                    CudaStatus = CudaSupportStatus.AssessWindowsRequirements(
                        null, null, null, Array.Empty<string>(), Array.Empty<CudaDeviceCapabilities>())
                        .WithIssue(CudaUnavailableReason.CoreFilesMissing,
                            "The CUDA core is available only in the Windows x64 build.");
                    Log.Information("[ONNX CORE] CUDA is unavailable for this process architecture.");
                    initialized = true;
                    return;
                }

                CudaStatus = CudaGpuDetector.DetectWindowsCuda();
                string requestedRunner = Preferences.Default.OnnxRunner;
                if (ResolveCore(requestedRunner, CudaStatus.IsAvailable) == OnnxCoreKind.CUDA) {
                    try {
                        LoadCudaCore();
                        ActiveCore = OnnxCoreKind.CUDA;
                        Log.Information("[ONNX CORE] Loaded CUDA 12.8 ONNX Runtime core.");
                    } catch (Exception ex) {
                        ReleaseCudaCore();
                        CudaStatus = CudaStatus.WithIssue(
                            CudaUnavailableReason.CoreLoadFailed,
                            $"CUDA core could not be loaded: {ex.Message}");
                            Log.Warning(ex, "[ONNX CORE] Failed to load CUDA core; using DirectML. {Status}",
                                CudaStatus.GetSummary());
                    }
                } else if (requestedRunner == "CUDA") {
                    Log.Information("[ONNX CORE] CUDA was requested but is unavailable; using DirectML. {Status}",
                        CudaStatus.GetSummary());
                }

                ActiveCore = ActiveCore == OnnxCoreKind.CUDA
                    ? OnnxCoreKind.CUDA
                    : OnnxCoreKind.DirectML;
                initialized = true;
            }
        }

        public static void EnsureInitialized() {
            if (!initialized) {
                Initialize();
            }
        }

        public static bool IsRestartRequired(string requestedRunner) {
            EnsureInitialized();
            if (requestedRunner == "CPU") {
                return false;
            }
            return ResolveCore(requestedRunner, CudaStatus.IsAvailable) != ActiveCore;
        }

        internal static OnnxCoreKind ResolveCore(string requestedRunner, bool cudaAvailable) {
            return requestedRunner switch {
                "CUDA" when cudaAvailable => OnnxCoreKind.CUDA,
                "Auto" or "" when cudaAvailable => OnnxCoreKind.CUDA,
                _ => OnnxCoreKind.DirectML,
            };
        }

        // Only the core is preloaded here. The provider DLLs (onnxruntime_providers_shared.dll
        // and onnxruntime_providers_cuda.dll) must be loaded BY the core after an ORT
        // environment exists: preloading them earlier fails with ERROR_DLL_INIT_FAILED
        // (0x8007045A), verified on hardware. The core resolves them through the default
        // loader search, so they ship in the application root next to the DirectML core.
        // Preloading the core itself is what binds the managed bindings' P/Invoke of
        // "onnxruntime.dll" to the CUDA core instead of the DirectML one.
        private static void LoadCudaCore() {
            string path = Path.Combine(AppContext.BaseDirectory, "cuda12", "onnxruntime.dll");
            if (!File.Exists(path)) {
                throw new FileNotFoundException("CUDA ONNX Runtime core file was not found.", path);
            }
            nativeHandles.Add(NativeLibrary.Load(path));
        }

        private static void ReleaseCudaCore() {
            for (int i = nativeHandles.Count - 1; i >= 0; i--) {
                try {
                    NativeLibrary.Free(nativeHandles[i]);
                } catch (Exception ex) {
                    Log.Warning(ex, "[ONNX CORE] Failed to release a partially loaded CUDA library.");
                }
            }
            nativeHandles.Clear();
        }
    }
}
