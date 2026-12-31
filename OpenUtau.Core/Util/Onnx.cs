using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public class GpuInfo {
        public int deviceId;
        public string description = "";

        override public string ToString() {
            return $"[{deviceId}] {description}";
        }
    }

    public enum OnnxRunnerChoice {
        Default,
        CPU,
    }

    public readonly record struct OnnxResolvedTarget(string Runner, int DeviceId);

    public class Onnx {
        public const string CpuRunner = "CPU";
        public const string DirectMlRunner = "DirectML";
        public const string CudaRunner = "CUDA";
        public const string WebGpuRunner = "WebGPU";
        public const string NnapiRunner = "NNAPI";

#if ONNXRUNTIME_CUDA
#if ONNXRUNTIME_CUDA_LEGACY
        /// <summary>Legacy CUDA build: read the startup probe cached in OnnxCoreLoader.</summary>
        private static bool cudaAvailable {
            get {
                OnnxCoreLoader.EnsureInitialized();
                return OnnxCoreLoader.CudaStatus.IsAvailable;
            }
        }
#else
        private static bool cudaAvailable = OS.IsWindows()
            ? CudaGpuDetector.IsCudaAvailable(12, 8) && CudaGpuDetector.IsCuDnnAvailable() && CudaGpuDetector.IsCudaRuntimeAvailable()
            : OS.IsLinux() && CudaGpuDetector.IsCudaAvailable() && CudaGpuDetector.IsCuDnnAvailable();
#endif
#else
        private static bool cudaAvailable = OS.IsLinux() && CudaGpuDetector.IsCudaAvailable() && CudaGpuDetector.IsCuDnnAvailable();
#endif

#if !ONNXRUNTIME_CUDA_LEGACY
        private static readonly Dictionary<int, OrtEpDevice> devices = initializeDevices();

        private static Dictionary<int, OrtEpDevice> initializeDevices() {
            var env = OrtEnv.Instance();
            var ortDevices = env.GetEpDevices();

            return ortDevices
                .Where(device => device.EpName.Contains("dml", StringComparison.OrdinalIgnoreCase))
                .Select((device, index) => new { index, device })
                .Where(x => !WindowsGpuDetector.IsIndirectDisplayAdapter(x.device.HardwareDevice.Metadata.Entries))
                .ToDictionary(x => x.index, x => x.device);
        }

        // ---- WebGPU plugin execution provider ----------------------------------
        // The native WebGPU EP ships as a plugin library that has to be registered
        // with OrtEnv before its devices show up in GetEpDevices(). It is only
        // packaged for macOS here, so every other platform reports it unavailable.

        /// <summary>EP name reported by the WebGPU plugin library.</summary>
        private const string WebGpuEpName = "WebGpuExecutionProvider";
        /// <summary>Registration name is arbitrary, only used to unregister.</summary>
        private const string WebGpuRegistrationName = "openutau_webgpu";
        /// <summary>Name of the plugin library inside Microsoft.ML.OnnxRuntime.EP.WebGpu.</summary>
        private const string WebGpuLibraryName = "libonnxruntime_providers_webgpu.dylib";

        /// <summary>Minimum ONNX Runtime the plugin library actually works with. The
        /// package advertises "1.24.4 or later", but its binary is built against ORT
        /// API 30: 1.24.x kills the process natively while an InferenceSession is
        /// created, and 1.26.x rejects the library outright, so both are unusable.</summary>
        private const int WebGpuMinMajor = 1;
        private const int WebGpuMinMinor = 30;

        private static readonly object webGpuLock = new object();
        private static bool webGpuInitialized;
        private static bool webGpuReady;
        private static List<OrtEpDevice> webGpuDevices = new List<OrtEpDevice>();

        private static void EnsureWebGpuInitialized() {
            lock (webGpuLock) {
                if (webGpuInitialized) {
                    return;
                }
                webGpuInitialized = true;
                webGpuReady = RegisterWebGpu();
            }
        }

        private static bool RegisterWebGpu() {
            if (!OS.IsMacOS()) {
                return false;
            }
            try {
                var env = OrtEnv.Instance();
                string version = env.GetVersionString();
                if (!OnnxRuntimeVersion.IsAtLeast(version, WebGpuMinMajor, WebGpuMinMinor)) {
                    Log.Warning("WebGPU runner needs ONNX Runtime {Major}.{Minor} or newer, but {Version} is loaded.",
                        WebGpuMinMajor, WebGpuMinMinor, version);
                    return false;
                }
                var found = env.GetEpDevices()
                    .Where(device => string.Equals(device.EpName, WebGpuEpName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (found.Count == 0) {
                    string? libraryPath = findWebGpuLibrary();
                    if (libraryPath == null) {
                        Log.Information("WebGPU runner is not available: {Library} was not found next to the executable.",
                            WebGpuLibraryName);
                        return false;
                    }
                    env.RegisterExecutionProviderLibrary(WebGpuRegistrationName, libraryPath);
                    found = [.. env.GetEpDevices().Where(device => string.Equals(device.EpName, WebGpuEpName, StringComparison.OrdinalIgnoreCase))];
                    if (found.Count == 0) {
                        Log.Warning("WebGPU runner loaded {Library} but it reported no devices.", libraryPath);
                        return false;
                    }
                }
                webGpuDevices = found;
                Log.Information("WebGPU runner is ready with {Count} device(s).", found.Count);
                for (int i = 0; i < found.Count; i++) {
                    // Logged in full because a second entry can be the same physical GPU
                    // enumerated twice, and picking it aborts the process (see getGpuInfo).
                    Log.Information("WebGPU device {Index}: {Description} [{Metadata}]", i,
                        describe(found[i]),
                        string.Join(", ", found[i].HardwareDevice.Metadata.Entries.Select(entry => $"{entry.Key}={entry.Value}")));
                }
                return true;
            } catch (Exception e) {
                // Registration validates the plugin ABI, so a mismatched core fails
                // here with a managed exception rather than at session creation.
                Log.Error(e, "Failed to register the WebGPU execution provider.");
                return false;
            }
        }

        /// <summary>Locates the plugin library in the places a framework dependent
        /// build, an app bundle or a flat output directory put it.</summary>
        private static string? findWebGpuLibrary() {
            string baseDir = AppContext.BaseDirectory;
            // The package ships the library with a "lib" prefix on macOS; keep the
            // unprefixed name as a fallback so a packaging change does not silently
            // disable the runner.
            string[] names = { WebGpuLibraryName, "onnxruntime_providers_webgpu.dylib" };
            var candidates = names
                .SelectMany(name => new[] {
                    Path.Combine(baseDir, name),
                    Path.Combine(baseDir, "runtimes", "osx-arm64", "native", name),
                    Path.Combine(baseDir, "..", "Resources", name),
                });
            foreach (var candidate in candidates) {
                try {
                    string full = Path.GetFullPath(candidate);
                    if (File.Exists(full)) {
                        return full;
                    }
                } catch (Exception) {
                    // A malformed path is simply not a candidate.
                }
            }
            return null;
        }
#endif

        /// <summary>Whether the WebGPU plugin EP is registered and reported a device.</summary>
        public static bool IsWebGpuAvailable() {
#if ONNXRUNTIME_CUDA_LEGACY
            return false;
#else
            EnsureWebGpuInitialized();
            return webGpuReady;
#endif
        }

        public static List<string> getRunnerOptions() {
            if (OS.IsWindows()) {
#if ONNXRUNTIME_CUDA
#if ONNXRUNTIME_CUDA_LEGACY
                // Legacy CUDA build: when the startup probe says CUDA is usable, empty
                // preferences resolve to CUDA; otherwise the only option is CPU and the
                // preferences page shows why.
                return cudaAvailable
                    ? new List<string> { CudaRunner, CpuRunner }
                    : new List<string> { CpuRunner };
#else
                return cudaAvailable
                    ? new List<string> { CpuRunner, CudaRunner }
                    : new List<string> { CpuRunner };
#endif
#else
                return new List<string> {
                    CpuRunner,
                    DirectMlRunner
                };
#endif
            } else if (OS.IsMacOS()) {
                var options = new List<string> { CpuRunner };
                if (IsWebGpuAvailable()) {
                    options.Add(WebGpuRunner);
                }
                return options;
            } else if (cudaAvailable) {
                return new List<string> {
                    CpuRunner,
                    CudaRunner
                };
            } else if (OS.IsAndroid()) {
                return new List<string> {
                    CpuRunner,
                    NnapiRunner
                };
            }
            return new List<string> {
                CpuRunner
            };
        }

        public static bool BackendSupportsDeviceSelection(string? runner) {
            return runner == DirectMlRunner || runner == CudaRunner || runner == WebGpuRunner;
        }

        public static List<GpuInfo> GetDevices(string? runner) {
            switch (runner) {
                case CudaRunner:
                    return cudaAvailable ? CudaGpuDetector.GetCudaDevices() : new List<GpuInfo>();
#if !ONNXRUNTIME_CUDA_LEGACY
                case DirectMlRunner:
                    // devices already excludes virtual display adapters (upstream #2549), so a
                    // key is the original enumeration index and the numbering may have gaps.
                    return devices
                        .Select(entry => new GpuInfo {
                            deviceId = entry.Key,
                            description = describe(entry.Value),
                        })
                        .ToList();
                case WebGpuRunner:
                    if (!IsWebGpuAvailable()) {
                        return new List<GpuInfo>();
                    }
                    // Every enumerated device is offered. Which index actually works is not
                    // stable across machines (there are reports of the second entry rendering
                    // while the first does not), so the picker must not assume index 0 is the
                    // good one. A device that cannot be used aborts the process inside the
                    // plugin (ep::adapter::CreateTensorFromApiValue -> std::terminate,
                    // microsoft/onnxruntime#33557), which no managed fallback can catch, so
                    // the list is logged in full - see RegisterWebGpu - to make the next
                    // report diagnosable.
                    return webGpuDevices
                        .Select((device, index) => new GpuInfo { deviceId = index, description = describe(device) })
                        .ToList();
#endif
                case NnapiRunner:
                    return OS.IsAndroid()
                        ? new List<GpuInfo> { new GpuInfo { deviceId = 0 } }
                        : new List<GpuInfo>();
                default:
                    return new List<GpuInfo>();
            }
        }

#if !ONNXRUNTIME_CUDA_LEGACY
        private static string describe(OrtEpDevice device) {
            foreach (var item in device.HardwareDevice.Metadata.Entries) {
                if (item.Key.ToLower() == "description") {
                    return $"{item.Value} ({device.HardwareDevice.Type})";
                }
            }
            return $"{device.EpName} {device.HardwareDevice.Vendor} ({device.HardwareDevice.Type})";
        }
#endif

        public static List<GpuInfo> getGpuInfo() {
            if (cudaAvailable) {
                return GetDevices(CudaRunner);
            }
            if (OS.IsAndroid()) {
                return GetDevices(NnapiRunner);
            }
            if (OS.IsMacOS()) {
                return GetDevices(WebGpuRunner);
            }
            return GetDevices(DirectMlRunner);
        }

        private static readonly ConcurrentDictionary<string, byte> loggedUnavailableRunners = new();

        /// <summary>The runner and device a workload asks for, which may not be available.</summary>
        private static (string? runner, int deviceId) GetRequestedTarget(
            string? defaultRunnerPref,
            int defaultDeviceIdPref,
            IReadOnlyDictionary<string, Preferences.OnnxWorkloadConfig>? workloadConfigs,
            string? workloadId,
            OnnxWorkloadDescriptor? descriptor) {
            if (!string.IsNullOrWhiteSpace(workloadId)) {
                string key = workloadId.Trim();
                if (workloadConfigs != null && workloadConfigs.TryGetValue(key, out var cfg) && cfg != null && cfg.Enabled) {
                    return (cfg.Runner, cfg.DeviceId);
                }
                if (descriptor != null && descriptor.DefaultToCpu) {
                    return (CpuRunner, 0);
                }
            }
            return (defaultRunnerPref, defaultDeviceIdPref);
        }

        private static string GetAvailableRunner(IReadOnlyList<string> runnerOptions, string? requestedRunner) {
            string runner = string.IsNullOrEmpty(requestedRunner)
                ? (runnerOptions.Count > 0 ? runnerOptions[0] : CpuRunner)
                : requestedRunner;
            if (runnerOptions.Contains(runner)) {
                return runner;
            }
            // Happens after a runner is dropped, e.g. CoreML on macOS, or while a GPU driver is missing.
            // Logged once, because this runs for every DiffSinger inference.
            if (loggedUnavailableRunners.TryAdd(runner, 0)) {
                Log.Information("Machine learning runner \"{Runner}\" is not available, using CPU.", runner);
            }
            return CpuRunner;
        }

        internal static OnnxResolvedTarget ResolveTarget(
            IReadOnlyList<string> runnerOptions,
            Func<string, IReadOnlyList<GpuInfo>> getDevices,
            string? defaultRunnerPref,
            int defaultDeviceIdPref,
            IReadOnlyDictionary<string, Preferences.OnnxWorkloadConfig>? workloadConfigs,
            string? workloadId,
            OnnxWorkloadDescriptor? descriptor) {
            var (requestedRunner, requestedDeviceId) = GetRequestedTarget(
                defaultRunnerPref, defaultDeviceIdPref, workloadConfigs, workloadId, descriptor);
            string runner = GetAvailableRunner(runnerOptions, requestedRunner);
            if (!BackendSupportsDeviceSelection(runner)) {
                return new OnnxResolvedTarget(runner, 0);
            }
            var availableDevices = getDevices(runner);
            if (availableDevices.Count == 0) {
                return new OnnxResolvedTarget(runner, Math.Max(requestedDeviceId, 0));
            }
            var matched = availableDevices.FirstOrDefault(d => d.deviceId == requestedDeviceId);
            return new OnnxResolvedTarget(runner, matched != null ? matched.deviceId : availableDevices[0].deviceId);
        }

        /// <summary>Like <see cref="ResolveTarget(string)"/>, without asking the driver for its devices.</summary>
        private static string ResolveRunner(string? workloadId) {
            OnnxWorkloadRegistry.TryGet(workloadId, out var descriptor);
            return GetAvailableRunner(getRunnerOptions(), GetRequestedTarget(
                Preferences.Default.OnnxRunner,
                Preferences.Default.OnnxGpu,
                Preferences.Default.OnnxWorkloads,
                workloadId,
                descriptor).runner);
        }

        public static OnnxResolvedTarget ResolveDefaultTarget() {
            return ResolveTarget(
                getRunnerOptions(),
                GetDevices,
                Preferences.Default.OnnxRunner,
                Preferences.Default.OnnxGpu,
                Preferences.Default.OnnxWorkloads,
                workloadId: null,
                descriptor: null);
        }

        public static OnnxResolvedTarget ResolveTarget(string? workloadId) {
            OnnxWorkloadDescriptor? descriptor = null;
            if (!string.IsNullOrWhiteSpace(workloadId)) {
                OnnxWorkloadRegistry.TryGet(workloadId, out descriptor);
            }
            return ResolveTarget(
                getRunnerOptions(),
                GetDevices,
                Preferences.Default.OnnxRunner,
                Preferences.Default.OnnxGpu,
                Preferences.Default.OnnxWorkloads,
                workloadId,
                descriptor);
        }

        private static bool IsAnyDmlConfigured() {
            if (ResolveRunner(null) == DirectMlRunner) {
                return true;
            }
            var configs = Preferences.Default.OnnxWorkloads;
            if (configs != null) {
                foreach (var kvp in configs) {
                    if (kvp.Value != null && kvp.Value.Enabled && kvp.Value.Runner == DirectMlRunner) {
                        return getRunnerOptions().Contains(DirectMlRunner);
                    }
                }
            }
            return false;
        }

        /// <summary>Whether a session created now runs on CPU, and so allows concurrent inference calls.</summary>
        public static bool IsCpuRunner(string? workloadId = null) {
            return ResolveRunner(workloadId) == CpuRunner;
        }

        /// <summary>Serializes DirectML session creation, inference and disposal. The Windows
        /// DirectML build of ONNX Runtime kills the process natively when those overlap, and the
        /// package is frozen at 1.24.4, so the ORT-side fixes will never ship as an upgrade.</summary>
        public static readonly object DmlLock = new object();

        /// <summary>Whether sessions created now run on the DirectML execution provider.</summary>
        public static bool IsDmlRunner(string? workloadId = null) {
            return ResolveRunner(workloadId) == DirectMlRunner;
        }

        public static bool IsCudaRunner(string? workloadId = null) {
            return ResolveRunner(workloadId) == CudaRunner;
        }

        /// <summary>Whether sessions created now run on the WebGPU plugin execution provider.</summary>
        public static bool IsWebGpuRunner(string? workloadId = null) {
            return ResolveRunner(workloadId) == WebGpuRunner;
        }

        private readonly struct DmlScope : IDisposable {
            private readonly bool engaged;
            public DmlScope(bool engaged) { this.engaged = engaged; }
            public void Dispose() {
                if (engaged) {
                    System.Threading.Monitor.Exit(DmlLock);
                }
            }
        }

        private static readonly DmlScope NoDmlScope = new DmlScope(false);

        /// <summary>Set once a DirectML session has been created in this process. Sessions are cached and
        /// stay on DirectML even after the preference moves to CPU, so the lock has to stay
        /// engaged for them; a process that never used DirectML keeps the no-op scope.</summary>
        private static volatile bool dmlInUse;

        /// <summary>Takes <see cref="DmlLock"/> while DirectML session creation, Run or disposal
        /// can happen, which is while the DirectML runner is selected or once a DirectML session
        /// exists. DirectML session creation, Run and disposal must stay inside it.
        /// This deliberately does not cover the WebGPU runner: its reported failure mode is
        /// concurrent Run across sessions (microsoft/onnxruntime#32561), which needs a lock over
        /// every GPU session in the process rather than one provider's lock.</summary>
        public static IDisposable EnterDmlScope() {
            // Lock first, then re-check the runner: a CPU->DirectML switch can land while this
            // thread is waiting on the lock, and a scope handed out as a no-op cannot be upgraded
            // afterwards, which would leave the following DirectML work outside the lock.
            System.Threading.Monitor.Enter(DmlLock);
            try {
                if (!dmlInUse && !IsAnyDmlConfigured()) {
                    System.Threading.Monitor.Exit(DmlLock);
                    return NoDmlScope;
                }
                return new DmlScope(true);
            } catch {
                System.Threading.Monitor.Exit(DmlLock);
                throw;
            }
        }

        /// <summary>The same scope for Run or disposal of sessions that already exist, given the runner
        /// they were created with (the actualRunner of getInferenceSession). Only DirectML sessions need
        /// the lock; a session on another runner must not wait for DirectML work, or hold it up.</summary>
        public static IDisposable EnterSessionScope(string actualRunner) {
            if (actualRunner != DirectMlRunner) {
                return NoDmlScope;
            }
            System.Threading.Monitor.Enter(DmlLock);
            return new DmlScope(true);
        }

        /// <summary>Creates a session with the selected execution provider. A GPU provider
        /// failure falls back to CPU: the DirectML graph compiler rejects some models it cannot
        /// run, and the WebGPU EP can fail to build a pipeline for a model or a device.</summary>
        private static InferenceSession createSession(
            OnnxResolvedTarget target,
            Func<InferenceSession> withProvider,
            Func<InferenceSession> cpu,
            out string actualRunner) {
            switch (target.Runner) {
                case DirectMlRunner:
                    lock (DmlLock) {
                        try {
                            actualRunner = DirectMlRunner;
                            var session = withProvider();
                            // Before releasing the lock: whatever later runs on that session must keep the
                            // lock even if the preference switches to CPU while the session is cached.
                            dmlInUse = true;
                            return session;
                        } catch (Exception e) {
                            Log.Warning(e, "Failed to create a DirectML inference session, falling back to CPU.");
                            actualRunner = CpuRunner;
                            return cpu();
                        }
                    }
                case CudaRunner:
                    try {
                        actualRunner = CudaRunner;
                        return withProvider();
                    } catch (Exception e) {
                        Log.Warning(e, "Failed to create a CUDA inference session, falling back to CPU.");
                        actualRunner = CpuRunner;
                        return cpu();
                    }
                case WebGpuRunner:
                    // The WebGPU EP has no thread safety contract yet (concurrent Run across
                    // sessions crashes natively, microsoft/onnxruntime#32561), so only failures
                    // that surface as managed exceptions can be caught and degraded here.
                    try {
                        actualRunner = WebGpuRunner;
                        return withProvider();
                    } catch (Exception e) {
                        Log.Warning(e, "Failed to create a WebGPU inference session, falling back to CPU.");
                        actualRunner = CpuRunner;
                        return cpu();
                    }
                case NnapiRunner:
                    try {
                        actualRunner = NnapiRunner;
                        return withProvider();
                    } catch (Exception e) {
                        Log.Warning(e, "Failed to create an NNAPI inference session, falling back to CPU.");
                        actualRunner = CpuRunner;
                        return cpu();
                    }
                default:
                    actualRunner = CpuRunner;
                    return cpu();
            }
        }

#if !ONNXRUNTIME_CUDA_LEGACY
        private static OrtEpDevice getWebGpuDevice(int deviceId) {
            EnsureWebGpuInitialized();
            if (webGpuDevices.Count == 0) {
                throw new InvalidOperationException("The WebGPU execution provider has no device.");
            }
            int index = deviceId;
            if (index < 0 || index >= webGpuDevices.Count) {
                index = 0;
            }
            return webGpuDevices[index];
        }
#endif

        private static SessionOptions getBaseSessionOptions(bool allowSpinning) {
            var options = new SessionOptions();
            if (!allowSpinning) {
                options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            }
            return options;
        }

        private static SessionOptions getOnnxSessionOptions(OnnxResolvedTarget target, bool allowSpinning) {
            SessionOptions options = getBaseSessionOptions(allowSpinning);
            switch (target.Runner) {
#if !ONNXRUNTIME_CUDA_LEGACY
                case DirectMlRunner:
                    if (devices.Count == 0) {
                        throw new InvalidOperationException("No DirectML GPU device is available.");
                    }
                    var d = devices.TryGetValue(target.DeviceId, out var selected)
                        ? selected : devices.Values.First();
                    options.AppendExecutionProvider(
                        OrtEnv.Instance(),
                        new List<OrtEpDevice> { d },
                        new Dictionary<string, string> { }
                     );
                    break;
                case WebGpuRunner:
                    options.AppendExecutionProvider(
                        OrtEnv.Instance(),
                        new List<OrtEpDevice> { getWebGpuDevice(target.DeviceId) },
                        new Dictionary<string, string> { }
                     );
                    break;
#endif
                case CudaRunner:
                    options.AppendExecutionProvider_CUDA(
                        CudaGpuDetector.ResolveDeviceId(CudaGpuDetector.GetCudaDevices(), target.DeviceId));
                    break;
                case NnapiRunner:
                    options.AppendExecutionProvider_Nnapi();
                    break;
            }
            return options;
        }

        private static string getCachedModelPath(byte[] model) {
            Directory.CreateDirectory(PathManager.Inst.CachePath);
            string hash = Convert.ToHexString(SHA256.HashData(model));
            string modelPath = Path.Combine(PathManager.Inst.CachePath, $"onnx-{hash}.onnx");
            if (File.Exists(modelPath)) {
                return modelPath;
            }
            string tempPath = $"{modelPath}.{Guid.NewGuid():N}.tmp";
            try {
                File.WriteAllBytes(tempPath, model);
                try {
                    File.Move(tempPath, modelPath, false);
                } catch (IOException) when (File.Exists(modelPath)) {
                }
            } finally {
                if (File.Exists(tempPath)) {
                    File.Delete(tempPath);
                }
            }
            return modelPath;
        }

        public static InferenceSession getInferenceSession(
            byte[] model,
            string workloadId,
            out string actualRunner,
            bool? allowSpinning = null,
            bool defaultToCpu = false) {
            var descriptor = OnnxWorkloadRegistry.GetOrAutoRegister(
                workloadId,
                defaultToCpu: defaultToCpu,
                allowSpinning: allowSpinning ?? false);
            bool spinning = allowSpinning ?? descriptor.AllowSpinning;
            var target = ResolveTarget(descriptor.Id);
            // The usings hold the SessionOptions alive across the native session creation: the
            // binding passes options.Handle as a raw pointer and never looks at options again,
            // so a GC could otherwise finalize the managed options and free the native ones
            // while the native call is still running.
            return createSession(
                target,
                () => {
                    using var options = getOnnxSessionOptions(target, spinning);
                    return target.Runner == CudaRunner
                        ? new InferenceSession(getCachedModelPath(model), options)
                        : new InferenceSession(model, options);
                },
                () => {
                    using var options = getBaseSessionOptions(spinning);
                    return new InferenceSession(model, options);
                },
                out actualRunner);
        }

        public static InferenceSession getInferenceSession(
            byte[] model,
            string workloadId,
            bool? allowSpinning = null,
            bool defaultToCpu = false) {
            return getInferenceSession(model, workloadId, out _, allowSpinning, defaultToCpu);
        }

        public static InferenceSession getInferenceSession(
            string modelPath,
            string workloadId,
            out string actualRunner,
            bool? allowSpinning = null,
            bool defaultToCpu = false) {
            var descriptor = OnnxWorkloadRegistry.GetOrAutoRegister(
                workloadId,
                defaultToCpu: defaultToCpu,
                allowSpinning: allowSpinning ?? false);
            bool spinning = allowSpinning ?? descriptor.AllowSpinning;
            var target = ResolveTarget(descriptor.Id);
            return createSession(
                target,
                () => {
                    using var options = getOnnxSessionOptions(target, spinning);
                    return new InferenceSession(modelPath, options);
                },
                () => {
                    using var options = getBaseSessionOptions(spinning);
                    return new InferenceSession(modelPath, options);
                },
                out actualRunner);
        }

        public static InferenceSession getInferenceSession(
            string modelPath,
            string workloadId,
            bool? allowSpinning = null,
            bool defaultToCpu = false) {
            return getInferenceSession(modelPath, workloadId, out _, allowSpinning, defaultToCpu);
        }

        public static InferenceSession getInferenceSession(byte[] model, OnnxRunnerChoice runnerChoice = OnnxRunnerChoice.Default, bool allowSpinning = false) {
            if (runnerChoice == OnnxRunnerChoice.CPU) {
                using var cpuOptions = getBaseSessionOptions(allowSpinning);
                return new InferenceSession(model, cpuOptions);
            }
            var target = ResolveDefaultTarget();
            return createSession(
                target,
                () => {
                    using var options = getOnnxSessionOptions(target, allowSpinning);
                    return target.Runner == CudaRunner
                        ? new InferenceSession(getCachedModelPath(model), options)
                        : new InferenceSession(model, options);
                },
                () => {
                    using var options = getBaseSessionOptions(allowSpinning);
                    return new InferenceSession(model, options);
                },
                out _);
        }

        public static InferenceSession getInferenceSession(string modelPath, OnnxRunnerChoice runnerChoice = OnnxRunnerChoice.Default, bool allowSpinning = false) {
            if (runnerChoice == OnnxRunnerChoice.CPU) {
                using var cpuOptions = getBaseSessionOptions(allowSpinning);
                return new InferenceSession(modelPath, cpuOptions);
            }
            var target = ResolveDefaultTarget();
            return createSession(
                target,
                () => {
                    using var options = getOnnxSessionOptions(target, allowSpinning);
                    return new InferenceSession(modelPath, options);
                },
                () => {
                    using var options = getBaseSessionOptions(allowSpinning);
                    return new InferenceSession(modelPath, options);
                },
                out _);
        }

        public static void VerifyInputNames(InferenceSession session, IEnumerable<NamedOnnxValue> inputs) {
            var sessionInputNames = session.InputNames.ToHashSet();
            var givenInputNames = inputs.Select(v => v.Name).ToHashSet();
            var missing = sessionInputNames
                .Except(givenInputNames)
                .OrderBy(s => s, StringComparer.InvariantCulture)
                .ToArray();
            if (missing.Length > 0) {
                throw new ArgumentException("Missing input(s) for the inference session: " + string.Join(", ", missing));
            }
            var unexpected = givenInputNames
                .Except(sessionInputNames)
                .OrderBy(s => s, StringComparer.InvariantCulture)
                .ToArray();
            if (unexpected.Length > 0) {
                throw new ArgumentException("Unexpected input(s) for the inference session: " + string.Join(", ", unexpected));
            }
        }
    }
}
