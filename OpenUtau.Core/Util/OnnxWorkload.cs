using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Serilog;

namespace OpenUtau.Core {
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
    public sealed class OnnxWorkloadAttribute : Attribute {
        public string Id { get; }
        public string? DisplayNameKey { get; set; }
        public string FallbackName { get; set; }
        /// <summary>
        /// When true, this workload defaults to CPU whenever its override switch is Off
        /// (instead of inheriting the global Default row). Turn the switch On to select
        /// a custom backend and device.
        /// </summary>
        public bool DefaultToCpu { get; set; }
        public bool AllowSpinning { get; set; }

        public OnnxWorkloadAttribute(string id, string fallbackName = "") {
            if (string.IsNullOrWhiteSpace(id)) {
                throw new ArgumentException("ONNX workload id must not be empty.", nameof(id));
            }
            Id = id.Trim();
            FallbackName = string.IsNullOrWhiteSpace(fallbackName) ? Id : fallbackName;
        }

        public OnnxWorkloadDescriptor ToDescriptor() {
            return new OnnxWorkloadDescriptor(
                Id: Id,
                FallbackName: string.IsNullOrWhiteSpace(FallbackName) ? Id : FallbackName,
                DisplayNameKey: string.IsNullOrWhiteSpace(DisplayNameKey) ? null : DisplayNameKey,
                DefaultToCpu: DefaultToCpu,
                AllowSpinning: AllowSpinning);
        }
    }

    public sealed record OnnxWorkloadDescriptor(
        string Id,
        string FallbackName,
        string? DisplayNameKey = null,
        bool DefaultToCpu = false,
        bool AllowSpinning = false);

    public static class OnnxWorkloadRegistry {
        private static readonly ConcurrentDictionary<string, OnnxWorkloadDescriptor> descriptors =
            new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<Assembly, byte> scannedAssemblies = new();
        private static readonly object coreInitLock = new();
        private static volatile bool coreRegistered;
        private static bool skipCoreAutoScanForTesting;

        public static event Action? WorkloadsChanged;

        public static void EnsureCoreRegistered() {
            if (coreRegistered || skipCoreAutoScanForTesting) {
                return;
            }
            lock (coreInitLock) {
                if (coreRegistered || skipCoreAutoScanForTesting) {
                    return;
                }
                RegisterAssembly(typeof(Onnx).Assembly);
                // Last: other threads skip the lock once this is set, and must then find every workload.
                coreRegistered = true;
            }
        }

        public static void RegisterAssembly(Assembly assembly) {
            if (assembly == null || !scannedAssemblies.TryAdd(assembly, 0)) {
                return;
            }
            try {
                foreach (var attr in assembly.GetCustomAttributes<OnnxWorkloadAttribute>()) {
                    Register(attr.ToDescriptor());
                }
            } catch (Exception e) {
                Log.Warning(e, "Failed to read assembly-level OnnxWorkloadAttribute from {Assembly}.", assembly.FullName);
            }

            Type?[] types;
            try {
                types = assembly.GetTypes();
            } catch (ReflectionTypeLoadException ex) {
                types = ex.Types;
            } catch (Exception e) {
                Log.Warning(e, "Failed to enumerate types for ONNX workload registration in {Assembly}.", assembly.FullName);
                return;
            }

            foreach (var type in types) {
                if (type == null) {
                    continue;
                }
                try {
                    foreach (var attr in type.GetCustomAttributes<OnnxWorkloadAttribute>(inherit: false)) {
                        Register(attr.ToDescriptor());
                    }
                } catch (Exception e) {
                    Log.Warning(e, "Failed to read OnnxWorkloadAttribute from {Type}.", type.FullName);
                }
            }
        }

        public static OnnxWorkloadDescriptor Register(OnnxWorkloadDescriptor descriptor) {
            if (descriptor == null) {
                throw new ArgumentNullException(nameof(descriptor));
            }
            if (string.IsNullOrWhiteSpace(descriptor.Id)) {
                throw new ArgumentException("ONNX workload id must not be empty.", nameof(descriptor));
            }
            var normalized = descriptor with {
                Id = descriptor.Id.Trim(),
                FallbackName = string.IsNullOrWhiteSpace(descriptor.FallbackName)
                    ? descriptor.Id.Trim()
                    : descriptor.FallbackName,
                DisplayNameKey = string.IsNullOrWhiteSpace(descriptor.DisplayNameKey)
                    ? null
                    : descriptor.DisplayNameKey,
            };
            bool added = descriptors.TryAdd(normalized.Id, normalized);
            if (added) {
                WorkloadsChanged?.Invoke();
                return normalized;
            }
            return descriptors[normalized.Id];
        }

        public static OnnxWorkloadDescriptor GetOrAutoRegister(
            string workloadId,
            bool defaultToCpu = false,
            bool allowSpinning = false) {
            EnsureCoreRegistered();
            string id = workloadId.Trim();
            if (descriptors.TryGetValue(id, out var existing)) {
                return existing;
            }
            return Register(new OnnxWorkloadDescriptor(
                Id: id,
                FallbackName: id,
                DefaultToCpu: defaultToCpu,
                AllowSpinning: allowSpinning));
        }

        public static bool TryGet(string? workloadId, out OnnxWorkloadDescriptor? descriptor) {
            EnsureCoreRegistered();
            if (string.IsNullOrWhiteSpace(workloadId)) {
                descriptor = null;
                return false;
            }
            return descriptors.TryGetValue(workloadId.Trim(), out descriptor);
        }

        public static IReadOnlyList<OnnxWorkloadDescriptor> GetAll() {
            EnsureCoreRegistered();
            return descriptors.Values
                .OrderBy(d => d.FallbackName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .ToList();
        }

        internal static void ResetForTesting(bool skipCoreAutoScan = false) {
            lock (coreInitLock) {
                descriptors.Clear();
                scannedAssemblies.Clear();
                coreRegistered = false;
                skipCoreAutoScanForTesting = skipCoreAutoScan;
            }
        }
    }
}
