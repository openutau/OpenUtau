using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Serilog;

namespace OpenUtau.Core.Util {
    public static class CudaGpuDetector {
        // CUDA driver API
        [DllImport("nvcuda.dll", EntryPoint = "cuInit")]
        private static extern int cuInitWindows(uint flags);

        [DllImport("libcuda.so", EntryPoint = "cuInit")]
        private static extern int cuInitLinux(uint flags);

        [DllImport("nvcuda.dll", EntryPoint = "cuDriverGetVersion")]
        private static extern int cuDriverGetVersionWindows(out int driverVersion);

        [DllImport("libcuda.so", EntryPoint = "cuDriverGetVersion")]
        private static extern int cuDriverGetVersionLinux(out int driverVersion);

        [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGetCount")]
        private static extern int cuDeviceGetCountWindows(out int count);

        [DllImport("libcuda.so", EntryPoint = "cuDeviceGetCount")]
        private static extern int cuDeviceGetCountLinux(out int count);

#if ONNXRUNTIME_CUDA_LEGACY
        [DllImport("nvcuda.dll", EntryPoint = "cuDeviceComputeCapability")]
        private static extern int cuDeviceComputeCapabilityWindows(out int major, out int minor, int device);
#endif

        [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGetName")]
        private static extern int cuDeviceGetNameWindows(byte[] name, int len, int dev);

        [DllImport("libcuda.so", EntryPoint = "cuDeviceGetName")]
        private static extern int cuDeviceGetNameLinux(byte[] name, int len, int dev);

        // cuDNN
#if ONNXRUNTIME_CUDA_LEGACY
        [DllImport("cudnn64_8.dll", EntryPoint = "cudnnGetVersion", SetLastError = true)]
#else
        [DllImport("cudnn64_9.dll", EntryPoint = "cudnnGetVersion", SetLastError = true)]
#endif
        private static extern long cudnnGetVersionWindows();

#if ONNXRUNTIME_CUDA_LEGACY
        [DllImport("cudart64_110.dll", EntryPoint = "cudaRuntimeGetVersion")]
        private static extern int cudaRuntimeGetVersionWindows(out int version);
#endif

        [DllImport("libcudnn.so", EntryPoint = "cudnnGetVersion", SetLastError = true)]
        private static extern long cudnnGetVersionLinux();

        private static int CuInit(uint flags) => OS.IsWindows() ? cuInitWindows(flags) : cuInitLinux(flags);

        private static int CuDriverGetVersion(out int version) => OS.IsWindows()
            ? cuDriverGetVersionWindows(out version)
            : cuDriverGetVersionLinux(out version);

        private static int CuDeviceGetCount(out int count) => OS.IsWindows()
            ? cuDeviceGetCountWindows(out count)
            : cuDeviceGetCountLinux(out count);

        private static int CuDeviceGetName(byte[] name, int len, int device) => OS.IsWindows()
            ? cuDeviceGetNameWindows(name, len, device)
            : cuDeviceGetNameLinux(name, len, device);

        private static long CuDnnGetVersion() => OS.IsWindows() ? cudnnGetVersionWindows() : cudnnGetVersionLinux();

#if ONNXRUNTIME_CUDA_LEGACY
        // ORT 1.15.1 (CUDA 11.8 build) ships kernels for sm_52/60/61/70/75/80, so Maxwell
        // 5.2 through Ada 8.9 work. GPUs beyond Ada (Hopper/Blackwell) have no kernel in
        // this binary and must fall back to CPU instead of failing mid-render with
        // cudaErrorNoKernelImageForDevice.
        internal const int WindowsMinCudaRuntimeMajor = 11;
        internal const int WindowsMinCudaRuntimeMinor = 8;
        internal const int WindowsMinComputeCapabilityMajor = 5;
        internal const int WindowsMinComputeCapabilityMinor = 2;
        internal const int WindowsMaxComputeCapabilityMajor = 8;
        internal const int WindowsMinCuDnnMajor = 8;
        internal static readonly string[] WindowsRuntimeLibraries = {
            "cudart64_110.dll",
            "cublas64_11.dll",
            "cublasLt64_11.dll",
            "cufft64_10.dll",
        };

        internal static (int Major, int Minor) WindowsComputeCapabilityMinimum =>
            (WindowsMinComputeCapabilityMajor, WindowsMinComputeCapabilityMinor);

        internal static (int Major, int Minor) WindowsCudaRuntimeMinimum =>
            (WindowsMinCudaRuntimeMajor, WindowsMinCudaRuntimeMinor);

        internal static bool IsCudaRuntimeVersionSupported(int version, int minMajor, int minMinor) {
            int major = version / 1000;
            int minor = (version % 1000) / 10;
            return major > minMajor || (major == minMajor && minor >= minMinor);
        }

        internal static bool IsComputeCapabilitySupported(int major, int minor, int minMajor, int minMinor) {
            return major > minMajor || (major == minMajor && minor >= minMinor);
        }

        /// <summary>Whether the shipped CUDA kernels can run on this compute capability:
        /// at or above the minimum, and not beyond the highest kernel architecture.</summary>
        internal static bool IsSupportedWindowsComputeCapability(int major, int minor) {
            return IsComputeCapabilitySupported(
                major, minor, WindowsMinComputeCapabilityMajor, WindowsMinComputeCapabilityMinor)
                && major <= WindowsMaxComputeCapabilityMajor;
        }

        internal static int GetCuDnnMajorVersion(long version) =>
            version >= 10000 ? (int)(version / 10000) : (int)(version / 1000);
#else
        private static readonly string[] WindowsRuntimeLibraries = {
            "cudart64_12.dll",
            "cublas64_12.dll",
            "cublasLt64_12.dll",
            "cufft64_11.dll",
        };
#endif

        public static bool IsDriverVersionSupported(int version, int minMajor, int minMinor) {
            int major = version / 1000;
            int minor = (version % 1000) / 10;
            return major > minMajor || (major == minMajor && minor >= minMinor);
        }

#if ONNXRUNTIME_CUDA_LEGACY
        public static bool IsCudaRuntimeAvailable() {
            if (!OS.IsWindows()) {
                return true;
            }
            try {
                foreach (var library in WindowsRuntimeLibraries) {
                    if (!NativeLibrary.TryLoad(library, out var handle)) {
                        Log.Warning($"[CUDA DETECTOR] CUDA runtime library {library} not found, install the matching CUDA 11.8 Toolkit and add it to PATH");
                        return false;
                    }
                    NativeLibrary.Free(handle);
                }
                int res = cudaRuntimeGetVersionWindows(out int version);
                Log.Debug($"[CUDA DETECTOR] CUDA runtime query -> {res}, version={version}");
                if (res != 0 || !IsCudaRuntimeVersionSupported(
                    version, WindowsMinCudaRuntimeMajor, WindowsMinCudaRuntimeMinor)) {
                    Log.Warning("[CUDA DETECTOR] CUDA runtime {Version} does not meet the required {Major}.{Minor}.",
                        version, WindowsMinCudaRuntimeMajor, WindowsMinCudaRuntimeMinor);
                    return false;
                }
                return true;
            } catch (DllNotFoundException ex) {
                Log.Warning(ex, "[CUDA DETECTOR] CUDA runtime library is unavailable.");
                return false;
            } catch (EntryPointNotFoundException ex) {
                Log.Warning(ex, "[CUDA DETECTOR] CUDA runtime does not expose a version query.");
                return false;
            } catch (Exception ex) {
                Log.Error(ex, "[CUDA DETECTOR] Failed to validate CUDA runtime.");
                return false;
            }
        }

        /// <summary>Probes the Windows CUDA environment once and returns the structured
        /// result: driver support, runtime libraries and version, cuDNN version, and the
        /// compute capability range of every NVIDIA device.</summary>
        public static CudaSupportStatus DetectWindowsCuda() {
            if (!OS.IsWindows()) {
                return CudaSupportStatus.AssessWindowsRequirements(
                    null, null, null, WindowsRuntimeLibraries, Array.Empty<CudaDeviceCapabilities>());
            }

            int? driverVersion = null;
            var devices = new List<CudaDeviceCapabilities>();
            try {
                int initResult = CuInit(0);
                if (initResult != 0) {
                    Log.Warning("[CUDA DETECTOR] CUDA driver initialization failed with code {Result}.", initResult);
                } else if (CuDriverGetVersion(out int version) == 0) {
                    driverVersion = version;
                    Log.Information($"[CUDA DETECTOR] Detected CUDA driver version {version / 1000}.{(version % 1000) / 10}");
                    if (CuDeviceGetCount(out int count) == 0) {
                        for (int device = 0; device < count; device++) {
                            if (cuDeviceComputeCapabilityWindows(out int major, out int minor, device) != 0) {
                                Log.Warning("[CUDA DETECTOR] Failed to query compute capability for device {Device}.", device);
                                continue;
                            }
                            var name = new byte[256];
                            string description = CuDeviceGetName(name, name.Length, device) == 0
                                ? Encoding.ASCII.GetString(name).TrimEnd('\0')
                                : $"NVIDIA device {device}";
                            devices.Add(new CudaDeviceCapabilities(device, description, major, minor));
                        }
                    }
                } else {
                    Log.Warning("[CUDA DETECTOR] CUDA driver version query failed.");
                }
            } catch (DllNotFoundException ex) {
                // Not an error: most machines do not have an NVIDIA driver.
                // Same level as a missing runtime library.
                Log.Warning($"[CUDA DETECTOR] CUDA driver library not found: {ex.Message}");
            } catch (Exception ex) {
                Log.Warning(ex, "[CUDA DETECTOR] Failed to query NVIDIA driver and devices.");
            }

            var missingLibraries = new List<string>();
            foreach (var library in WindowsRuntimeLibraries) {
                try {
                    if (!NativeLibrary.TryLoad(library, out var handle)) {
                        missingLibraries.Add(library);
                        continue;
                    }
                    NativeLibrary.Free(handle);
                } catch (BadImageFormatException ex) {
                    Log.Warning(ex, "[CUDA DETECTOR] CUDA runtime library {Library} has an incompatible architecture.", library);
                    missingLibraries.Add(library);
                }
            }

            int? runtimeVersion = null;
            try {
                if (cudaRuntimeGetVersionWindows(out int version) == 0) {
                    runtimeVersion = version;
                }
            } catch (DllNotFoundException ex) {
                Log.Warning($"[CUDA DETECTOR] CUDA runtime library is unavailable: {ex.Message}");
            } catch (EntryPointNotFoundException ex) {
                Log.Warning(ex, "[CUDA DETECTOR] CUDA runtime version API is unavailable.");
            } catch (Exception ex) {
                Log.Warning(ex, "[CUDA DETECTOR] Failed to query CUDA runtime version.");
            }

            long? cuDnnVersion = null;
            try {
                cuDnnVersion = cudnnGetVersionWindows();
            } catch (DllNotFoundException ex) {
                Log.Warning($"[CUDA DETECTOR] cuDNN library not found: {ex.Message}");
            } catch (EntryPointNotFoundException ex) {
                Log.Warning(ex, "[CUDA DETECTOR] cuDNN version API is unavailable.");
            } catch (Exception ex) {
                Log.Warning(ex, "[CUDA DETECTOR] Failed to query cuDNN version.");
            }

            var status = CudaSupportStatus.AssessWindowsRequirements(
                driverVersion, runtimeVersion, cuDnnVersion, missingLibraries, devices);
            Log.Information("[CUDA DETECTOR] {Status}", status.GetSummary());
            return status;
        }
#else
        public static bool IsCudaRuntimeAvailable() {
            if (!OS.IsWindows()) {
                return true;
            }
            foreach (var library in WindowsRuntimeLibraries) {
                if (!NativeLibrary.TryLoad(library, out var handle)) {
                    Log.Warning($"[CUDA DETECTOR] CUDA runtime library {library} not found, install the CUDA Toolkit and add it to PATH");
                    return false;
                }
                NativeLibrary.Free(handle);
            }
            return true;
        }
#endif

        public static int ResolveDeviceId(IReadOnlyList<GpuInfo> devices, int preferred) {
            if (devices.Count == 0 || devices.Any(device => device.deviceId == preferred)) {
                return Math.Max(preferred, 0);
            }
            return devices[0].deviceId;
        }

#if ONNXRUNTIME_CUDA_LEGACY
        public static bool IsCudaAvailable(int minMajor = 12, int minMinor = 0) {
            // The legacy build's requirements are pinned by its constants and enforced
            // by the startup probe; the upstream minMajor/minMinor arguments describe
            // the modern CUDA 12.8 stack and do not apply here.
            OnnxCoreLoader.EnsureInitialized();
            return OnnxCoreLoader.CudaStatus.IsAvailable;
        }
#else
        /// <summary>
        /// What this machine offers for CUDA, answered once and kept.
        /// </summary>
        public sealed record CudaStatus(
            bool DriverPresent,
            int DriverVersion,
            bool CuDnnPresent,
            long CuDnnVersion,
            IReadOnlyList<GpuInfo> Devices);

        static readonly Lazy<CudaStatus> status = new(ProbeAll, LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>
        /// The single probe, run on first touch. Each question below is a native call into a
        /// library that may not be installed, and the loader searches for it on every call, so
        /// the answers are kept instead of being asked again: the runner setup asks for the
        /// driver, cuDNN and the devices back to back on the same path.
        /// </summary>
        public static CudaStatus Status => status.Value;

        static CudaStatus ProbeAll() {
            var (driverPresent, driverVersion) = ProbeDriver();
            var (cuDnnPresent, cuDnnVersion) = ProbeCuDnn();
            // Asking the driver for its devices only means anything once it has answered.
            var devices = driverPresent ? ProbeDevices() : Array.Empty<GpuInfo>();
            if (driverPresent) {
                string cuDnn = cuDnnPresent
                    ? $"{cuDnnVersion / 1000}.{(cuDnnVersion % 1000) / 100}"
                    : "none";
                Log.Information($"[CUDA DETECTOR] Driver {driverVersion / 1000}.{(driverVersion % 1000) / 10}, " +
                    $"cuDNN {cuDnn}, {devices.Count} device(s)");
            }
            return new CudaStatus(driverPresent, driverVersion, cuDnnPresent, cuDnnVersion, devices);
        }

        static (bool present, int version) ProbeDriver() {
            try {
                int res = CuInit(0);
                Log.Debug($"[CUDA DETECTOR] cuInit -> {res}");
                if (res != 0) return (false, 0);

                res = CuDriverGetVersion(out int version);
                Log.Debug($"[CUDA DETECTOR] cuDriverGetVersion -> {res}, version={version}");
                if (res != 0) return (false, 0);

                return (true, version);
            } catch (DllNotFoundException ex) {
                // Not an error: most machines do not have an NVIDIA driver.
                // Same level as a missing runtime library above.
                Log.Warning($"[CUDA DETECTOR] CUDA driver library not found: {ex.Message}");
                return (false, 0);
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in the CUDA driver probe: {ex}");
                return (false, 0);
            }
        }

        static (bool present, long version) ProbeCuDnn() {
            try {
                long version = CuDnnGetVersion();
                return (true, version);
            } catch (DllNotFoundException ex) {
                // Optional dependency, shipped separately: absent is the normal case.
                Log.Warning($"[CUDA DETECTOR] cuDNN library not found: {ex.Message}");
                return (false, 0);
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in the cuDNN probe: {ex}");
                return (false, 0);
            }
        }

        static IReadOnlyList<GpuInfo> ProbeDevices() {
            var list = new List<GpuInfo>();
            try {
                int res = CuDeviceGetCount(out int count);
                Log.Debug($"[CUDA DETECTOR] cuDeviceGetCount -> {res}, count={count}");
                if (res != 0) return list;

                for (int i = 0; i < count; i++) {
                    var nameBytes = new byte[256];
                    res = CuDeviceGetName(nameBytes, nameBytes.Length, i);
                    Log.Debug($"[CUDA DETECTOR] cuDeviceGetName(dev={i}) -> {res}");
                    if (res == 0) {
                        string name = Encoding.ASCII.GetString(nameBytes).TrimEnd('\0');
                        Log.Debug($"[CUDA DETECTOR] Device {i}: {name}");
                        list.Add(new GpuInfo {
                            deviceId = i,
                            description = name
                        });
                    }
                }
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in GetCudaDevices: {ex}");
            }
            return list;
        }

        public static bool IsCudaAvailable(int minMajor = 12, int minMinor = 0) {
            return Status.DriverPresent && IsDriverVersionSupported(Status.DriverVersion, minMajor, minMinor);
        }
#endif

#if ONNXRUNTIME_CUDA_LEGACY
        public static bool IsCuDnnAvailable() {
            try {
                long version = CuDnnGetVersion();
                int major = (int)(version / 1000);
                int minor = (int)((version % 1000) / 100);
                Log.Information($"[CUDA DETECTOR] cuDNN version {major}.{minor} (raw {version})");
                return major >= 8;
            } catch (DllNotFoundException ex) {
                // Optional dependency, shipped separately: absent is the normal case.
                Log.Warning($"[CUDA DETECTOR] cuDNN library not found: {ex.Message}");
                return false;
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in IsCuDnnAvailable: {ex}");
                return false;
            }
        }

        public static List<GpuInfo> GetCudaDevices() {
            if (OS.IsWindows()) {
                OnnxCoreLoader.EnsureInitialized();
                return OnnxCoreLoader.CudaStatus.SupportedDevices
                    .Select(device => new GpuInfo {
                        deviceId = device.DeviceId,
                        description = device.Name,
                    })
                    .ToList();
            }
            var list = new List<GpuInfo>();
            try {
                int res = CuDeviceGetCount(out int count);
                Log.Debug($"[CUDA DETECTOR] cuDeviceGetCount -> {res}, count={count}");
                if (res != 0) return list;

                for (int i = 0; i < count; i++) {
                    var nameBytes = new byte[256];
                    res = CuDeviceGetName(nameBytes, nameBytes.Length, i);
                    Log.Debug($"[CUDA DETECTOR] cuDeviceGetName(dev={i}) -> {res}");
                    if (res == 0) {
                        string name = Encoding.ASCII.GetString(nameBytes).TrimEnd('\0');
                        Log.Debug($"[CUDA DETECTOR] Device {i}: {name}");
                        list.Add(new GpuInfo {
                            deviceId = i,
                            description = name
                        });
                    }
                }
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in GetCudaDevices: {ex}");
            }
            return list;
        }
#else
        public static bool IsCuDnnAvailable() {
            return Status.CuDnnPresent && Status.CuDnnVersion / 1000 >= 9;
        }

        public static List<GpuInfo> GetCudaDevices() {
            return new List<GpuInfo>(Status.Devices);
        }
#endif
    }
}
