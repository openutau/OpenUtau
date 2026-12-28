using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using Serilog;
using SharpCompress;
using YamlDotNet.Serialization;

namespace OpenUtau.Core.Ustx {
    public abstract class UPart {
        private Guid id = Guid.NewGuid();
        /// <summary>Stable UUID for this part, saved in the .ustx file.</summary>
        [YamlMember(Order = -1)]
        public Guid Id {
            get => id;
            set => id = value == Guid.Empty ? Guid.NewGuid() : value;
        }
        public string name = "New Part";
        public string comment = string.Empty;
        public int trackNo;
        public int position = 0;

        [YamlIgnore] public virtual string DisplayName { get; }
        [YamlIgnore] public virtual int Duration { set; get; }
        [YamlIgnore] public int End { get { return position + Duration; } }

        public UPart() { }

        public abstract int GetMinDurTick(UProject project);
        public abstract int GetMaxPosiTick(UProject project);

        public abstract UPart Clone();
    }

    public class UVoicePart : UPart {
        public int duration;

        [YamlMember(Order = 100)]
        public SortedSet<UNote> notes = new SortedSet<UNote>();
        [YamlMember(Order = 101)]
        public List<UCurve> curves = new List<UCurve>();
        [YamlMember(Order = 102)]
        public List<UMaskedCurve> maskedCurves = new List<UMaskedCurve>();

        public override string DisplayName => name;
        public override int Duration { get => duration; set => duration = value; }

        public override int GetMinDurTick(UProject project) {
            int endTicks = position + (notes.LastOrDefault()?.End ?? 1);
            project.timeAxis.TickPosToBarBeat(endTicks, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar, beat + 1) - position;
        }
        /// <summary>
        /// Limits a line of curve values from (x0, y0) to (x1, y1) to the ticks of the part, from its
        /// start to its end, cutting the line where it crosses them. False when the line lies wholly
        /// outside the part, where values would have no effect.
        /// </summary>
        public bool ClipToPart(ref int x0, ref double y0, ref int x1, ref double y1) =>
            Doc.PartDoc.ClipToSpan(Duration, ref x0, ref y0, ref x1, ref y1);

        /// <summary>Whether a tick of the part lies within it.</summary>
        public bool ContainsTick(int x) => 0 <= x && x <= Duration;

        public override int GetMaxPosiTick(UProject project) {
            int maxStartTick = position + (notes.FirstOrDefault()?.position ?? Duration);
            project.timeAxis.TickPosToBarBeat(maxStartTick, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar, beat - 1);
        }

        public override UPart Clone() {
            return new UVoicePart() {
                name = name,
                comment = comment,
                trackNo = trackNo,
                position = position,
                notes = new SortedSet<UNote>(notes.Select(note => note.Clone())),
                curves = curves.Select(c => c.Clone()).ToList(),
                maskedCurves = maskedCurves.Select(c => c.Clone()).ToList(),
                Duration = Duration,
            };
        }
    }

    public class UWavePart : UPart {
        string _filePath;

        [YamlIgnore]
        public string FilePath {
            set {
                _filePath = value;
                name = Path.GetFileName(value);
            }
            get { return _filePath; }
        }

        [YamlMember(Order = 100)] public string relativePath;
        [YamlMember(Order = 101)] public double fileDurationMs;
        [YamlMember(Order = 102)] public int skip;
        [YamlMember(Order = 103)] public int trim;
        [YamlMember(Order = 104)] public int fadein;
        [YamlMember(Order = 105)] public int fadeout;

        [YamlIgnore]
        public override string DisplayName => name;
        [YamlIgnore]
        public override int Duration { get; set; }

        public override int GetMinDurTick(UProject project) {
            return project.resolution;
        }

        public override int GetMaxPosiTick(UProject project) {
            return End - project.resolution;
        }

        public override UPart Clone() {
            return new UWavePart() {
                _filePath = _filePath,
                name = name,
                comment = comment,
                trackNo = trackNo,
                position = position,
                relativePath = relativePath,
                fileDurationMs = fileDurationMs,
                skip = skip,
                trim = trim,
                fadein = fadein,
                fadeout = fadeout,
                Duration = Duration,
            };
        }
    }
}
