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

        public static bool IsCuDnnAvailable() {
            return Status.CuDnnPresent && Status.CuDnnVersion / 1000 >= 9;
        }

        public static List<GpuInfo> GetCudaDevices() {
            return new List<GpuInfo>(Status.Devices);
        }
    }
}
