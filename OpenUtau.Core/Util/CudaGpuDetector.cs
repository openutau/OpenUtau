using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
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

        [DllImport("nvcuda.dll", EntryPoint = "cuDeviceComputeCapability")]
        private static extern int cuDeviceComputeCapabilityWindows(out int major, out int minor, int device);

        [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGetName")]
        private static extern int cuDeviceGetNameWindows(byte[] name, int len, int dev);

        [DllImport("libcuda.so", EntryPoint = "cuDeviceGetName")]
        private static extern int cuDeviceGetNameLinux(byte[] name, int len, int dev);

        // The CUDA build runs against the CUDA 11.8 / cuDNN 8 generation (ORT 1.15.1);
        // other builds keep the CUDA 12.8 / cuDNN 9 names (unused there, compiled for
        // symmetry with the Linux probe).
#if ONNXRUNTIME_CUDA
        [DllImport("cudart64_110.dll", EntryPoint = "cudaRuntimeGetVersion")]
#else
        [DllImport("cudart64_12.dll", EntryPoint = "cudaRuntimeGetVersion")]
#endif
        private static extern int cudaRuntimeGetVersionWindows(out int version);

        // cuDNN
#if ONNXRUNTIME_CUDA
        [DllImport("cudnn64_8.dll", EntryPoint = "cudnnGetVersion", SetLastError = true)]
#else
        [DllImport("cudnn64_9.dll", EntryPoint = "cudnnGetVersion", SetLastError = true)]
#endif
        private static extern long cudnnGetVersionWindows();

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

        // CUDA build (ORT 1.15.1): kernels ship for sm_52/60/61/70/75/80, so anything
        // with compute capability 5.2..8.x works and newer GPUs (Hopper/Blackwell)
        // must fall back to CPU - accepting them would end in
        // cudaErrorNoKernelImageForDevice mid-render.
#if ONNXRUNTIME_CUDA
        internal const int WindowsMinCudaRuntimeMajor = 11;
        internal const int WindowsMinCudaRuntimeMinor = 0;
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
#else
        internal const int WindowsMinCudaRuntimeMajor = 12;
        internal const int WindowsMinCudaRuntimeMinor = 8;
        internal const int WindowsMinComputeCapabilityMajor = 7;
        internal const int WindowsMinComputeCapabilityMinor = 5;
        internal const int WindowsMaxComputeCapabilityMajor = int.MaxValue;
        internal const int WindowsMinCuDnnMajor = 9;
        internal static readonly string[] WindowsRuntimeLibraries = {
            "cudart64_12.dll",
            "cublas64_12.dll",
            "cublasLt64_12.dll",
            "cufft64_11.dll",
        };
#endif

        public static bool IsDriverVersionSupported(int version, int minMajor, int minMinor) {
            return IsCudaVersionSupported(version, minMajor, minMinor);
        }

        internal static bool IsCudaVersionSupported(int version, int minMajor, int minMinor) {
            int major = version / 1000;
            int minor = (version % 1000) / 10;
            return major > minMajor || (major == minMajor && minor >= minMinor);
        }

        public static bool IsComputeCapabilitySupported(int major, int minor, int minMajor, int minMinor) {
            return major > minMajor || (major == minMajor && minor >= minMinor);
        }

        /// <summary>Whether the shipped CUDA kernels can run on this compute capability:
        /// at or above the minimum, and not beyond the highest kernel architecture
        /// (a Pascal-only build launching on Blackwell would fail mid-render with
        /// cudaErrorNoKernelImageForDevice instead of a clean CPU fallback).</summary>
        internal static bool IsSupportedWindowsComputeCapability(int major, int minor) {
            return IsComputeCapabilitySupported(
                major, minor, WindowsMinComputeCapabilityMajor, WindowsMinComputeCapabilityMinor)
                && major <= WindowsMaxComputeCapabilityMajor;
        }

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

        public static CudaSupportStatus DetectWindowsCuda() {
            if (!OS.IsWindows()) {
                return CudaSupportStatus.AssessWindowsRequirements(
                    null, null, null, WindowsRuntimeLibraries, Array.Empty<CudaDeviceCapabilities>());
            }

            int? driverVersion = null;
            var devices = new List<CudaDeviceCapabilities>();
            try {
                int initResult = cuInitWindows(0);
                if (initResult != 0) {
                    Log.Warning("[CUDA DETECTOR] CUDA driver initialization failed with code {Result}.", initResult);
                } else if (cuDriverGetVersionWindows(out int version) == 0) {
                    driverVersion = version;
                    if (cuDeviceGetCountWindows(out int count) == 0) {
                        for (int device = 0; device < count; device++) {
                            if (cuDeviceComputeCapabilityWindows(out int major, out int minor, device) != 0) {
                                continue;
                            }
                            var name = new byte[256];
                            string description = cuDeviceGetNameWindows(name, name.Length, device) == 0
                                ? Encoding.ASCII.GetString(name).TrimEnd('\0')
                                : $"NVIDIA device {device}";
                            devices.Add(new CudaDeviceCapabilities(device, description, major, minor));
                        }
                    }
                } else {
                    Log.Warning("[CUDA DETECTOR] CUDA driver version query failed.");
                }
            } catch (DllNotFoundException ex) {
                Log.Information(ex, "[CUDA DETECTOR] NVIDIA driver API is unavailable.");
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
                Log.Information(ex, "[CUDA DETECTOR] CUDA runtime is unavailable.");
            } catch (EntryPointNotFoundException ex) {
                Log.Warning(ex, "[CUDA DETECTOR] CUDA runtime version API is unavailable.");
            } catch (Exception ex) {
                Log.Warning(ex, "[CUDA DETECTOR] Failed to query CUDA runtime version.");
            }

            long? cuDnnVersion = null;
            try {
                cuDnnVersion = cudnnGetVersionWindows();
            } catch (DllNotFoundException ex) {
                Log.Information(ex, "[CUDA DETECTOR] cuDNN is unavailable.");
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

        public static int ResolveDeviceId(IReadOnlyList<GpuInfo> devices, int preferred) {
            if (devices.Count == 0 || devices.Any(device => device.deviceId == preferred)) {
                return Math.Max(preferred, 0);
            }
            return devices[0].deviceId;
        }

        public static bool IsCudaAvailable(int minMajor = 12, int minMinor = 0) {
            if (OS.IsWindows()) {
                var status = DetectWindowsCuda();
                return status.IsAvailable
                    && IsCudaVersionSupported(status.DriverVersion!.Value, minMajor, minMinor);
            }
            try {
                int res = CuInit(0);
                Log.Debug($"[CUDA DETECTOR] cuInit -> {res}");
                if (res != 0) return false;

                res = CuDriverGetVersion(out int version);
                Log.Debug($"[CUDA DETECTOR] cuDriverGetVersion -> {res}, version={version}");
                if (res != 0) return false;

                int major = version / 1000;
                int minor = (version % 1000) / 10;
                Log.Information($"[CUDA DETECTOR] Detected CUDA driver version {major}.{minor}");

                return IsDriverVersionSupported(version, minMajor, minMinor);
            } catch (DllNotFoundException ex) {
                Log.Error($"[CUDA DETECTOR] CUDA driver library not found: {ex.Message}");
                return false;
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in IsCudaAvailable: {ex}");
                return false;
            }
        }

        public static bool IsCuDnnAvailable() {
            try {
                long version = CuDnnGetVersion();
                int major = version >= 10000 ? (int)(version / 10000) : (int)(version / 1000);
                int minor = version >= 10000
                    ? (int)((version / 100) % 100)
                    : (int)((version % 1000) / 100);
                Log.Information($"[CUDA DETECTOR] cuDNN version {major}.{minor} (raw {version})");

                return major >= 9;
            } catch (DllNotFoundException ex) {
                Log.Error($"[CUDA DETECTOR] cuDNN library not found: {ex.Message}");
                return false;
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in IsCuDnnAvailable: {ex}");
                return false;
            }
        }

        public static List<GpuInfo> GetCudaDevices() {
            if (OS.IsWindows()) {
                return DetectWindowsCuda().SupportedDevices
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
    }
}

