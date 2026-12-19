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

        // cuDNN
#if ONNXRUNTIME_CUDA_LEGACY
        [DllImport("cudnn64_8.dll", EntryPoint = "cudnnGetVersion", SetLastError = true)]
#else
        [DllImport("cudnn64_9.dll", EntryPoint = "cudnnGetVersion", SetLastError = true)]
#endif
        private static extern long cudnnGetVersionWindows();

#if ONNXRUNTIME_CUDA_LEGACY
        [DllImport("cudart64_110.dll", EntryPoint = "cudaRuntimeGetVersion")]
#else
        [DllImport("cudart64_12.dll", EntryPoint = "cudaRuntimeGetVersion")]
#endif
        private static extern int cudaRuntimeGetVersionWindows(out int version);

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
        private const int WindowsMinCudaRuntimeMajor = 11;
        private const int WindowsMinCudaRuntimeMinor = 0;
        private const int WindowsMinComputeCapabilityMajor = 5;
        private const int WindowsMinComputeCapabilityMinor = 2;
        private static readonly string[] WindowsRuntimeLibraries = {
            "cudart64_110.dll",
            "cublas64_11.dll",
            "cublasLt64_11.dll",
            "cufft64_10.dll",
        };
#else
        private const int WindowsMinCudaRuntimeMajor = 12;
        private const int WindowsMinCudaRuntimeMinor = 8;
#if WINDOWS && ONNXRUNTIME_CUDA
        private const int WindowsMinComputeCapabilityMajor = 7;
        private const int WindowsMinComputeCapabilityMinor = 5;
#else
        private const int WindowsMinComputeCapabilityMajor = 0;
        private const int WindowsMinComputeCapabilityMinor = 0;
#endif
        private static readonly string[] WindowsRuntimeLibraries = {
            "cudart64_12.dll",
            "cublas64_12.dll",
            "cublasLt64_12.dll",
            "cufft64_11.dll",
        };
#endif

        internal static (int Major, int Minor) WindowsComputeCapabilityMinimum =>
            (WindowsMinComputeCapabilityMajor, WindowsMinComputeCapabilityMinor);

        internal static (int Major, int Minor) WindowsCudaRuntimeMinimum =>
            (WindowsMinCudaRuntimeMajor, WindowsMinCudaRuntimeMinor);

        public static bool IsDriverVersionSupported(int version, int minMajor, int minMinor) {
            return IsCudaVersionSupported(version, minMajor, minMinor);
        }

        public static bool IsCudaRuntimeVersionSupported(int version, int minMajor, int minMinor) {
            return IsCudaVersionSupported(version, minMajor, minMinor);
        }

        private static bool IsCudaVersionSupported(int version, int minMajor, int minMinor) {
            int major = version / 1000;
            int minor = (version % 1000) / 10;
            return major > minMajor || (major == minMajor && minor >= minMinor);
        }

        public static bool IsComputeCapabilitySupported(int major, int minor, int minMajor, int minMinor) {
            return major > minMajor || (major == minMajor && minor >= minMinor);
        }

        internal static bool IsSupportedWindowsComputeCapability(int major, int minor) {
            return IsComputeCapabilitySupported(
                major, minor, WindowsMinComputeCapabilityMajor, WindowsMinComputeCapabilityMinor);
        }

        private static bool IsCudaDeviceSupported(int device) {
            if (!OS.IsWindows()) {
                return true;
            }
            int res = cuDeviceComputeCapabilityWindows(out int major, out int minor, device);
            if (res != 0) {
                Log.Warning("[CUDA DETECTOR] Failed to query compute capability for device {Device}: {Result}.",
                    device, res);
                return false;
            }
            bool supported = IsSupportedWindowsComputeCapability(major, minor);
            Log.Information("[CUDA DETECTOR] Device {Device} compute capability {Major}.{Minor}: {Supported}.",
                device, major, minor, supported ? "supported" : "not supported by this build");
            return supported;
        }

        public static bool IsCudaRuntimeAvailable() {
            if (!OS.IsWindows()) {
                return true;
            }
            try {
                foreach (var library in WindowsRuntimeLibraries) {
                    if (!NativeLibrary.TryLoad(library, out var handle)) {
                        Log.Warning($"[CUDA DETECTOR] CUDA runtime library {library} not found, install the matching CUDA Toolkit and add it to PATH");
                        return false;
                    }
                    NativeLibrary.Free(handle);
                }
                int res = cudaRuntimeGetVersionWindows(out int version);
                Log.Information($"[CUDA DETECTOR] CUDA runtime query -> {res}, version={version}");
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

        public static int ResolveDeviceId(IReadOnlyList<GpuInfo> devices, int preferred) {
            if (devices.Count == 0 || devices.Any(device => device.deviceId == preferred)) {
                return Math.Max(preferred, 0);
            }
            return devices[0].deviceId;
        }

        public static bool IsCudaAvailable(int minMajor = 12, int minMinor = 0) {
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

                if (!IsDriverVersionSupported(version, minMajor, minMinor)) {
                    return false;
                }
                if (OS.IsWindows()) {
                    res = CuDeviceGetCount(out int count);
                    if (res != 0 || count == 0) {
                        Log.Warning("[CUDA DETECTOR] No CUDA devices were found.");
                        return false;
                    }
                    for (int i = 0; i < count; i++) {
                        if (IsCudaDeviceSupported(i)) {
                            return true;
                        }
                    }
                    return false;
                }
                return true;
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
                int major = (int)(version / 1000);
                int minor = (int)((version % 1000) / 100);
                Log.Information($"[CUDA DETECTOR] cuDNN version {major}.{minor} (raw {version})");

#if ONNXRUNTIME_CUDA_LEGACY
                return major == 8;
#else
                return major >= 9;
#endif
            } catch (DllNotFoundException ex) {
                Log.Error($"[CUDA DETECTOR] cuDNN library not found: {ex.Message}");
                return false;
            } catch (Exception ex) {
                Log.Error($"[CUDA DETECTOR] Exception in IsCuDnnAvailable: {ex}");
                return false;
            }
        }

        public static List<GpuInfo> GetCudaDevices() {
            var list = new List<GpuInfo>();
            try {
                int res = CuDeviceGetCount(out int count);
                Log.Debug($"[CUDA DETECTOR] cuDeviceGetCount -> {res}, count={count}");
                if (res != 0) return list;

                for (int i = 0; i < count; i++) {
                    var nameBytes = new byte[256];
                    res = CuDeviceGetName(nameBytes, nameBytes.Length, i);
                    Log.Debug($"[CUDA DETECTOR] cuDeviceGetName(dev={i}) -> {res}");
                    if (res == 0 && IsCudaDeviceSupported(i)) {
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

