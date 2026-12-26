using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core.Util {
    public enum CudaUnavailableReason {
        DriverUnavailable,
        DriverTooOld,
        RuntimeLibraryMissing,
        RuntimeUnavailable,
        RuntimeTooOld,
        CuDnnUnavailable,
        CuDnnTooOld,
        NoNvidiaDevices,
        NoSupportedDevices,
        CoreFilesMissing,
        CoreLoadFailed,
    }

    public sealed record CudaDeviceCapabilities(
        int DeviceId,
        string Name,
        int ComputeCapabilityMajor,
        int ComputeCapabilityMinor);

    public sealed record CudaSupportIssue(CudaUnavailableReason Reason, string Detail);

    public sealed class CudaSupportStatus {
        public int? DriverVersion { get; }
        public int? RuntimeVersion { get; }
        public long? CuDnnVersion { get; }
        public IReadOnlyList<CudaDeviceCapabilities> Devices { get; }
        public IReadOnlyList<CudaSupportIssue> Issues { get; }
        public bool IsAvailable => Issues.Count == 0;
        public IReadOnlyList<CudaDeviceCapabilities> SupportedDevices => Devices
            .Where(device => CudaGpuDetector.IsSupportedWindowsComputeCapability(
                device.ComputeCapabilityMajor,
                device.ComputeCapabilityMinor))
            .ToArray();

        internal CudaSupportStatus(
            int? driverVersion,
            int? runtimeVersion,
            long? cuDnnVersion,
            IReadOnlyList<CudaDeviceCapabilities> devices,
            IReadOnlyList<CudaSupportIssue> issues) {
            DriverVersion = driverVersion;
            RuntimeVersion = runtimeVersion;
            CuDnnVersion = cuDnnVersion;
            Devices = devices;
            Issues = issues;
        }

        public string GetSummary() {
            var details = new List<string>();
            if (Devices.Count > 0) {
                details.Add("GPU: " + string.Join(", ", Devices.Select(device =>
                    $"{device.Name} (SM {device.ComputeCapabilityMajor}.{device.ComputeCapabilityMinor})")));
            }
            if (DriverVersion.HasValue) {
                details.Add($"driver CUDA support {FormatCudaVersion(DriverVersion.Value)}");
            }
            if (RuntimeVersion.HasValue) {
                details.Add($"CUDA runtime {FormatCudaVersion(RuntimeVersion.Value)}");
            }
            if (CuDnnVersion.HasValue) {
                details.Add($"cuDNN {FormatCuDnnVersion(CuDnnVersion.Value)}");
            }
            if (Issues.Count > 0) {
                details.Add("Unavailable: " + string.Join("; ", Issues.Select(issue => issue.Detail)));
            } else {
                details.Add("CUDA is available");
            }
            return string.Join(". ", details) + ".";
        }

        internal CudaSupportStatus WithIssue(CudaUnavailableReason reason, string detail) {
            var issues = new List<CudaSupportIssue>(Issues) {
                new CudaSupportIssue(reason, detail),
            };
            return new CudaSupportStatus(DriverVersion, RuntimeVersion, CuDnnVersion, Devices, issues);
        }

        internal static CudaSupportStatus Unavailable(CudaUnavailableReason reason, string detail) {
            return new CudaSupportStatus(
                null, null, null,
                Array.Empty<CudaDeviceCapabilities>(),
                new[] { new CudaSupportIssue(reason, detail) });
        }

        internal static CudaSupportStatus AssessWindowsRequirements(
            int? driverVersion,
            int? runtimeVersion,
            long? cuDnnVersion,
            IReadOnlyList<string> missingRuntimeLibraries,
            IReadOnlyList<CudaDeviceCapabilities> devices) {
            var issues = new List<CudaSupportIssue>();
            if (!driverVersion.HasValue) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.DriverUnavailable,
                    "NVIDIA driver API could not be queried."));
            } else if (!CudaGpuDetector.IsCudaVersionSupported(
                driverVersion.Value,
                CudaGpuDetector.WindowsMinCudaRuntimeMajor,
                CudaGpuDetector.WindowsMinCudaRuntimeMinor)) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.DriverTooOld,
                    $"NVIDIA driver supports CUDA {FormatCudaVersion(driverVersion.Value)}; CUDA {CudaGpuDetector.WindowsMinCudaRuntimeMajor}.{CudaGpuDetector.WindowsMinCudaRuntimeMinor} or newer is required."));
            }
            if (missingRuntimeLibraries.Count > 0) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.RuntimeLibraryMissing,
                    "Missing CUDA runtime libraries: " + string.Join(", ", missingRuntimeLibraries) + "."));
            }
            if (!runtimeVersion.HasValue) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.RuntimeUnavailable,
                    "CUDA runtime version could not be queried."));
            } else if (!CudaGpuDetector.IsCudaVersionSupported(
                runtimeVersion.Value,
                CudaGpuDetector.WindowsMinCudaRuntimeMajor,
                CudaGpuDetector.WindowsMinCudaRuntimeMinor)) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.RuntimeTooOld,
                    $"CUDA runtime {FormatCudaVersion(runtimeVersion.Value)} is installed; CUDA {CudaGpuDetector.WindowsMinCudaRuntimeMajor}.{CudaGpuDetector.WindowsMinCudaRuntimeMinor} or newer is required."));
            }
            if (!cuDnnVersion.HasValue) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.CuDnnUnavailable,
                    $"cuDNN {CudaGpuDetector.WindowsMinCuDnnMajor} could not be loaded."));
            } else if (CudaGpuDetector.GetCuDnnMajorVersion(cuDnnVersion.Value) < CudaGpuDetector.WindowsMinCuDnnMajor) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.CuDnnTooOld,
                    $"cuDNN {CudaGpuDetector.GetCuDnnMajorVersion(cuDnnVersion.Value)} is installed; cuDNN {CudaGpuDetector.WindowsMinCuDnnMajor} or newer is required."));
            }
            if (devices.Count == 0) {
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.NoNvidiaDevices,
                    "No NVIDIA CUDA device was found."));
            } else if (!devices.Any(device => CudaGpuDetector.IsSupportedWindowsComputeCapability(
                device.ComputeCapabilityMajor,
                device.ComputeCapabilityMinor))) {
                string range = CudaGpuDetector.WindowsMaxComputeCapabilityMajor == int.MaxValue
                    ? $"{CudaGpuDetector.WindowsMinComputeCapabilityMajor}.{CudaGpuDetector.WindowsMinComputeCapabilityMinor} or newer"
                    : $"{CudaGpuDetector.WindowsMinComputeCapabilityMajor}.{CudaGpuDetector.WindowsMinComputeCapabilityMinor} to {CudaGpuDetector.WindowsMaxComputeCapabilityMajor}.x";
                issues.Add(new CudaSupportIssue(
                    CudaUnavailableReason.NoSupportedDevices,
                    $"No GPU with a supported compute capability ({range}) was found."));
            }
            return new CudaSupportStatus(driverVersion, runtimeVersion, cuDnnVersion, devices, issues);
        }

        private static string FormatCudaVersion(int version) =>
            $"{version / 1000}.{(version % 1000) / 10}";

        private static string FormatCuDnnVersion(long version) {
            if (version >= 10000) {
                return $"{version / 10000}.{(version / 100) % 100}.{version % 100}";
            }
            return $"{version / 1000}.{(version % 1000) / 100}.{version % 100}";
        }
    }
}
