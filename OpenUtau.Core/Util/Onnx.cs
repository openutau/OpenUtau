using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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

    public class Onnx {

        private static readonly Lazy<bool> linuxCudaAvailable = new(() =>
            OS.IsLinux() && CudaGpuDetector.IsCudaAvailable() && CudaGpuDetector.IsCuDnnAvailable());
#if !ONNXRUNTIME_CUDA
        private static readonly Lazy<Dictionary<int, OrtEpDevice>> devices = new(initializeDevices);
#endif

        /// <summary>Whether a CUDA execution provider can be used right now. Windows CUDA
        /// builds read the startup detection cached in OnnxCoreLoader; Linux keeps the
        /// upstream direct probe for Gpu.Linux.</summary>
        private static bool CudaAvailable {
            get {
                if (OS.IsWindows()) {
#if ONNXRUNTIME_CUDA
                    OnnxCoreLoader.EnsureInitialized();
                    return OnnxCoreLoader.CudaStatus.IsAvailable;
#else
                    return false;
#endif
                }
                return linuxCudaAvailable.Value;
            }
        }

#if !ONNXRUNTIME_CUDA
        private static Dictionary<int, OrtEpDevice> initializeDevices() {
            var env = OrtEnv.Instance();
            var ortDevices = env.GetEpDevices();

            return ortDevices
                .Where(device => device.EpName.Contains("dml", StringComparison.OrdinalIgnoreCase))
                .Select((device, index) => new { index, device })
                .Where(x => !WindowsGpuDetector.IsIndirectDisplayAdapter(x.device.HardwareDevice.Metadata.Entries))
                .ToDictionary(x => x.index, x => x.device);
        }
#endif

#if !ONNXRUNTIME_CUDA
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
#if !ONNXRUNTIME_CUDA
            EnsureWebGpuInitialized();
            return webGpuReady;
#else
            return false;
#endif
        }

        public static List<string> getRunnerOptions() {
            if (OS.IsWindows()) {
#if ONNXRUNTIME_CUDA
                // The CUDA artifact exists precisely because the user wants CUDA; empty
                // preferences resolve to it, and the preferences UI shows the detection
                // summary when the environment falls short (the runner then runs on CPU).
                return new List<string> { "CUDA", "CPU" };
#else
                return new List<string> { "DirectML", "CPU" };
#endif
            }
#if !ONNXRUNTIME_CUDA
            else if (OS.IsMacOS()) {
                var options = new List<string> { "CPU" };
                if (IsWebGpuAvailable()) {
                    options.Add("WebGPU");
                }
                return options;
            }
#endif
            else if (linuxCudaAvailable.Value) {
                return new List<string> {
                "CPU",
                "CUDA"
                };
            } else if (OS.IsAndroid()) {
                return new List<string> {
                "CPU",
                "NNAPI"
                };
            }
            return new List<string> {
                "CPU"
            };
        }

#if !ONNXRUNTIME_CUDA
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
            if (OS.IsWindows() && IsCudaRunner()) {
                return OnnxCoreLoader.CudaStatus.SupportedDevices
                    .Select(device => new GpuInfo {
                        deviceId = device.DeviceId,
                        description = device.Name,
                    })
                    .ToList();
            }

            if (OS.IsLinux() && linuxCudaAvailable.Value) {
                return CudaGpuDetector.GetCudaDevices();
            }

            if (OS.IsAndroid()) {
                return new List<GpuInfo>{new GpuInfo {
                    deviceId = 0, // eliminate exception of taking OnnxGpuOptions[0]
                }};
            }

#if !ONNXRUNTIME_CUDA
            if (OS.IsMacOS()) {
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
            }

            List<GpuInfo> gpuList = new List<GpuInfo>();
            // devices already excludes virtual display adapters (upstream #2549), so a
            // key is the original enumeration index and the numbering may have gaps.
            foreach (var entry in devices.Value) {
                gpuList.Add(new GpuInfo {
                    deviceId = entry.Key,
                    description = describe(entry.Value),
                });
            }
            return gpuList;
#else
            return new List<GpuInfo>();
#endif
        }

        /// <summary>The runner the preference resolves to, always one of <see cref="getRunnerOptions"/>.</summary>
        private static string getRunner() {
            string runner = Preferences.Default.OnnxRunner;
#if ONNXRUNTIME_CUDA
            if (OS.IsWindows()) {
                if (runner == "CPU") {
                    return "CPU";
                }
                // Empty (the default) and "CUDA" both resolve to CUDA while the environment
                // supports it, and to CPU otherwise (the startup log carries the reason).
                return CudaAvailable ? "CUDA" : "CPU";
            }
#endif

            List<string> runnerOptions = getRunnerOptions();
            if (String.IsNullOrEmpty(runner) || runner == "Auto") {
                runner = runnerOptions[0];
            }
            if (!runnerOptions.Contains(runner)) {
                // Happens after a runner is dropped, e.g. CoreML on macOS.
                Log.Information("Machine learning runner \"{Runner}\" is no longer available, using CPU.", runner);
                runner = "CPU";
            }
            return runner;
        }

        /// <summary>Whether a session created now runs on CPU, and so allows concurrent inference calls.</summary>
        public static bool IsCpuRunner() {
            return getRunner() == "CPU";
        }

        /// <summary>Serializes DirectML session creation, inference and disposal. The Windows
        /// DirectML build of ONNX Runtime kills the process natively when those overlap, and the
        /// package is frozen at 1.24.4, so the ORT-side fixes will never ship as an upgrade.</summary>
        public static readonly object DmlLock = new object();

        /// <summary>Whether sessions created now run on the DirectML execution provider.</summary>
        public static bool IsDmlRunner() {
            return getRunner() == "DirectML";
        }

        public static bool IsCudaRunner() {
            return getRunner() == "CUDA";
        }

        /// <summary>Whether sessions created now run on the WebGPU plugin execution provider.</summary>
        public static bool IsWebGpuRunner() {
#if !ONNXRUNTIME_CUDA
            return getRunner() == "WebGPU";
#else
            return false;
#endif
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

        /// <summary>Set when DirectML is or was in use in this process. Sessions are cached and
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
                if (!IsDmlRunner() && !dmlInUse) {
                    System.Threading.Monitor.Exit(DmlLock);
                    return NoDmlScope;
                }
                dmlInUse = true;
                return new DmlScope(true);
            } catch {
                System.Threading.Monitor.Exit(DmlLock);
                throw;
            }
        }

        /// <summary>Creates a session with the selected execution provider. A GPU provider
        /// failure falls back to CPU: the DirectML graph compiler rejects some models it cannot
        /// run, and the WebGPU EP can fail to build a pipeline for a model or a device.</summary>
        private static InferenceSession createSession(Func<InferenceSession> withProvider, Func<InferenceSession> cpu) {
            if (IsDmlRunner()) {
                // Before creating: whatever later runs on that session must keep the lock even if the
                // preference switches to CPU while the session is cached.
                dmlInUse = true;
                lock (DmlLock) {
                    try {
                        return withProvider();
                    } catch (Exception e) {
                        Log.Warning(e, "Failed to create a DirectML inference session, falling back to CPU.");
                        return cpu();
                    }
                }
            }
            if (IsCudaRunner()) {
                try {
                    return withProvider();
                } catch (Exception e) {
                    Log.Warning(e, "Failed to create a CUDA inference session, falling back to CPU.");
                    return cpu();
                }
            }
            if (IsWebGpuRunner()) {
                // The WebGPU EP has no thread safety contract yet (concurrent Run across
                // sessions crashes natively, microsoft/onnxruntime#32561), so only failures
                // that surface as managed exceptions can be caught and degraded here.
                try {
                    return withProvider();
                } catch (Exception e) {
                    Log.Warning(e, "Failed to create a WebGPU inference session, falling back to CPU.");
                    return cpu();
                }
            }
            return withProvider();
        }

#if !ONNXRUNTIME_CUDA
        private static OrtEpDevice getWebGpuDevice() {
            EnsureWebGpuInitialized();
            if (webGpuDevices.Count == 0) {
                throw new InvalidOperationException("The WebGPU execution provider has no device.");
            }
            int index = Preferences.Default.OnnxGpu;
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

        private static SessionOptions getOnnxSessionOptions(bool allowSpinning) {
            SessionOptions options = getBaseSessionOptions(allowSpinning);
            string runner = getRunner();
            switch (runner) {
#if !ONNXRUNTIME_CUDA
                case "DirectML":
                    var d = devices.Value.TryGetValue(Preferences.Default.OnnxGpu, out var selected)
                        ? selected : devices.Value.Values.First();
                    options.AppendExecutionProvider(
                        OrtEnv.Instance(),
                        new List<OrtEpDevice> { d },
                        new Dictionary<string, string> { }
                     );
                    break;
                case "WebGPU":
                    options.AppendExecutionProvider(
                        OrtEnv.Instance(),
                        new List<OrtEpDevice> { getWebGpuDevice() },
                        new Dictionary<string, string> { }
                     );
                    break;
#endif
                case "CUDA":
                {
                    var cudaDevices = OS.IsWindows()
                        ? OnnxCoreLoader.CudaStatus.SupportedDevices
                            .Select(device => new GpuInfo {
                                deviceId = device.DeviceId,
                                description = device.Name,
                            })
                            .ToList()
                        : CudaGpuDetector.GetCudaDevices();
                    options.AppendExecutionProvider_CUDA(
                        CudaGpuDetector.ResolveDeviceId(cudaDevices, Preferences.Default.OnnxGpu));
                    break;
                }
                case "NNAPI":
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

        public static InferenceSession getInferenceSession(byte[] model, OnnxRunnerChoice runnerChoice = OnnxRunnerChoice.Default, bool allowSpinning = false) {
            if (runnerChoice == OnnxRunnerChoice.CPU) {
                using var cpuOptions = getBaseSessionOptions(allowSpinning);
                return new InferenceSession(model, cpuOptions);
            }
            // The usings hold the SessionOptions alive across the native session creation: the
            // binding passes options.Handle as a raw pointer and never looks at options again,
            // so a GC could otherwise finalize the managed options and free the native ones
            // while the native call is still running.
            return createSession(
                () => {
                    using var options = getOnnxSessionOptions(allowSpinning);
                    return IsCudaRunner()
                        ? new InferenceSession(getCachedModelPath(model), options)
                        : new InferenceSession(model, options);
                },
                () => {
                    using var options = getBaseSessionOptions(allowSpinning);
                    return new InferenceSession(model, options);
                });
        }

        public static InferenceSession getInferenceSession(string modelPath, OnnxRunnerChoice runnerChoice = OnnxRunnerChoice.Default, bool allowSpinning = false) {
            if (runnerChoice == OnnxRunnerChoice.CPU) {
                using var cpuOptions = getBaseSessionOptions(allowSpinning);
                return new InferenceSession(modelPath, cpuOptions);
            }
            return createSession(
                () => {
                    using var options = getOnnxSessionOptions(allowSpinning);
                    return new InferenceSession(modelPath, options);
                },
                () => {
                    using var options = getBaseSessionOptions(allowSpinning);
                    return new InferenceSession(modelPath, options);
                });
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
