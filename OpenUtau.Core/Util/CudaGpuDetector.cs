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

        [DllImport("nvcuda.dll", EntryPoint = "cuDeviceGetName")]
        private static extern int cuDeviceGetNameWindows(byte[] name, int len, int dev);

        [DllImport("libcuda.so", EntryPoint = "cuDeviceGetName")]
        private static extern int cuDeviceGetNameLinux(byte[] name, int len, int dev);

        // cuDNN
        [DllImport("cudnn64_9.dll", EntryPoint = "cudnnGetVersion", SetLastError = true)]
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

        private static readonly string[] WindowsRuntimeLibraries = {
            "cudart64_12.dll",
            "cublas64_12.dll",
            "cublasLt64_12.dll",
            "cufft64_11.dll",
        };

        public static bool IsDriverVersionSupported(int version, int minMajor, int minMinor) {
            int major = version / 1000;
            int minor = (version % 1000) / 10;
            return major > minMajor || (major == minMajor && minor >= minMinor);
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

                return IsDriverVersionSupported(version, minMajor, minMinor);
            } catch (DllNotFoundException ex) {
                // Not an error: most machines do not have an NVIDIA driver.
                // Same level as a missing runtime library above.
                Log.Warning($"[CUDA DETECTOR] CUDA driver library not found: {ex.Message}");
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

                return major >= 9;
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

