using System;
using System.IO;
using System.Linq;

namespace OpenUtau.Core.Ai {
    /// <summary>
    /// What the machine can plausibly run. Only memory is probed, because it is the one
    /// figure available on every platform without native calls; the recommendation is
    /// deliberately conservative, since a model that barely fits is slower than a smaller one.
    /// </summary>
    public class AiHardware {
        /// <summary>Physical memory in GB, best effort.</summary>
        public double MemoryGb { get; private set; }
        public int Cores { get; private set; }
        /// <summary>True when the memory figure came from the OS rather than an estimate.</summary>
        public bool MemoryIsMeasured { get; private set; }

        public static AiHardware Probe() {
            var hardware = new AiHardware { Cores = Environment.ProcessorCount };
            var bytes = ReadTotalMemoryBytes();
            if (bytes > 0) {
                hardware.MemoryGb = Math.Round(bytes / 1024d / 1024d / 1024d, 1);
                hardware.MemoryIsMeasured = true;
            } else {
                // GC's view is a lower bound (it honours container limits) but better than 0.
                hardware.MemoryGb = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024d / 1024d / 1024d, 1);
            }
            return hardware;
        }

        static long ReadTotalMemoryBytes() {
            try {
                if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo")) {
                    foreach (var line in File.ReadLines("/proc/meminfo")) {
                        if (!line.StartsWith("MemTotal:", StringComparison.Ordinal)) continue;
                        var kb = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Skip(1).FirstOrDefault();
                        if (long.TryParse(kb, out var value)) {
                            return value * 1024;
                        }
                    }
                }
            } catch (Exception) {
                // Fall through to the GC estimate.
            }
            return 0;
        }

        /// <summary>
        /// Memory a model may use before it becomes unpleasant: leaving headroom keeps the
        /// OS and OpenUtau itself responsive while a 7B model is loading.
        /// </summary>
        public double UsableMemoryGb => Math.Max(1, MemoryGb * 0.8);

        public AiModelInfo Recommend() => Recommend(UsableMemoryGb);

        /// <summary>
        /// The largest model that fits, preferring a general chat family over a reasoning one
        /// of the same size: reasoning tokens are mostly wasted on "fix this lyric line".
        /// </summary>
        public static AiModelInfo Recommend(double usableMemoryGb) {
            var fitting = AiCatalog.FittingLocally(usableMemoryGb);
            if (fitting.Count == 0) {
                return AiCatalog.LocalModels.OrderBy(m => m.MinMemoryGb).First();
            }
            var largest = fitting.Max(m => m.Parameters);
            var sameSize = fitting.Where(m => m.Parameters >= largest * 0.95).ToList();
            return sameSize.FirstOrDefault(m => m.Family == "Qwen") ?? sameSize.First();
        }

        /// <summary>Human readable explanation, shown next to the recommended model.</summary>
        public string Explain(AiModelInfo model) {
            var memory = MemoryIsMeasured ? $"{MemoryGb:0.#} GB" : $"about {MemoryGb:0.#} GB";
            return $"{Cores} cores, {memory} memory. {model.DisplayName} needs {model.MinMemoryGb:0.#} GB " +
                $"and downloads {model.DownloadGb:0.#} GB.";
        }
    }
}
