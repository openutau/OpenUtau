using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Doc {
    public sealed record SubbankSnapshot(
        string Color,
        string Prefix,
        string Suffix,
        ImmutableArray<int> Tones);

    public sealed record OtoSnapshot(
        string Alias,
        string Phonetic,
        string Set,
        string File,
        string DisplayFile,
        double Offset,
        double Consonant,
        double Cutoff,
        double Preutter,
        double Overlap,
        ImmutableArray<string> SubbankColors);

    /// <summary>
    /// Immutable snapshot of a <see cref="USinger"/> voicebank (metadata, subbanks, oto table).
    /// Safe for lock-free reads from any execution lane; reloading a voicebank or editing
    /// <c>oto.ini</c> publishes a new instance so memoized work graph nodes automatically invalidate
    /// via <see cref="object.ReferenceEquals"/>.
    /// </summary>
    public sealed class SingerSnapshot {
        public string Id { get; }
        public string Name { get; }
        public USingerType SingerType { get; }
        public string BasePath { get; }
        public string Location { get; }
        public string DefaultPhonemizer { get; }
        public bool Found { get; }
        public bool Loaded { get; }
        public ImmutableArray<SubbankSnapshot> Subbanks { get; }
        public ImmutableArray<OtoSnapshot> Otos { get; }
        private readonly ImmutableDictionary<string, OtoSnapshot> otosByAlias;

        public SingerSnapshot(
                string id,
                string name,
                USingerType singerType,
                string basePath,
                string location,
                string defaultPhonemizer,
                bool found,
                bool loaded,
                ImmutableArray<SubbankSnapshot> subbanks,
                ImmutableArray<OtoSnapshot> otos) {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            SingerType = singerType;
            BasePath = basePath ?? string.Empty;
            Location = location ?? string.Empty;
            DefaultPhonemizer = defaultPhonemizer ?? string.Empty;
            Found = found;
            Loaded = loaded;
            Subbanks = subbanks.IsDefault ? ImmutableArray<SubbankSnapshot>.Empty : subbanks;
            Otos = otos.IsDefault ? ImmutableArray<OtoSnapshot>.Empty : otos;

            var builder = ImmutableDictionary.CreateBuilder<string, OtoSnapshot>();
            for (int i = 0; i < Otos.Length; i++) {
                var oto = Otos[i];
                if (!string.IsNullOrEmpty(oto.Alias) && !builder.ContainsKey(oto.Alias)) {
                    builder[oto.Alias] = oto;
                }
            }
            otosByAlias = builder.ToImmutable();
        }

        public bool TryGetOto(string alias, [NotNullWhen(true)] out OtoSnapshot? oto) {
            return otosByAlias.TryGetValue(alias, out oto);
        }

        public static SingerSnapshot Empty(string id) => new SingerSnapshot(
            id: id,
            name: string.Empty,
            singerType: USingerType.Classic,
            basePath: string.Empty,
            location: string.Empty,
            defaultPhonemizer: string.Empty,
            found: false,
            loaded: false,
            subbanks: ImmutableArray<SubbankSnapshot>.Empty,
            otos: ImmutableArray<OtoSnapshot>.Empty);

        public static SingerSnapshot FromSinger(USinger singer) {
            ArgumentNullException.ThrowIfNull(singer);

            var subbankList = singer.Subbanks;
            var subbankBuilder = ImmutableArray.CreateBuilder<SubbankSnapshot>(subbankList?.Count ?? 0);
            if (subbankList != null) {
                for (int i = 0; i < subbankList.Count; i++) {
                    var sb = subbankList[i];
                    var tones = sb.toneSet != null && sb.toneSet.Count > 0
                        ? ImmutableArray.CreateRange(sb.toneSet)
                        : ImmutableArray<int>.Empty;
                    subbankBuilder.Add(new SubbankSnapshot(
                        sb.Color ?? string.Empty,
                        sb.Prefix ?? string.Empty,
                        sb.Suffix ?? string.Empty,
                        tones));
                }
            }

            var otoList = singer.Otos;
            var otoBuilder = ImmutableArray.CreateBuilder<OtoSnapshot>(otoList?.Count ?? 0);
            if (otoList != null) {
                for (int i = 0; i < otoList.Count; i++) {
                    var o = otoList[i];
                    ImmutableArray<string> colors;
                    if (o.Subbanks != null && o.Subbanks.Length > 0) {
                        var colorBuilder = ImmutableArray.CreateBuilder<string>(o.Subbanks.Length);
                        for (int j = 0; j < o.Subbanks.Length; j++) {
                            colorBuilder.Add(o.Subbanks[j].Color ?? string.Empty);
                        }
                        colors = colorBuilder.MoveToImmutable();
                    } else {
                        colors = ImmutableArray<string>.Empty;
                    }
                    otoBuilder.Add(new OtoSnapshot(
                        o.Alias ?? string.Empty,
                        o.Phonetic ?? string.Empty,
                        o.Set ?? string.Empty,
                        o.File ?? string.Empty,
                        o.DisplayFile ?? string.Empty,
                        o.Offset,
                        o.Consonant,
                        o.Cutoff,
                        o.Preutter,
                        o.Overlap,
                        colors));
                }
            }

            return new SingerSnapshot(
                singer.Id ?? string.Empty,
                singer.Name ?? string.Empty,
                singer.SingerType,
                singer.BasePath ?? string.Empty,
                singer.Location ?? string.Empty,
                singer.DefaultPhonemizer ?? string.Empty,
                singer.Found,
                singer.Loaded,
                subbankBuilder.MoveToImmutable(),
                otoBuilder.MoveToImmutable());
        }
    }

    /// <summary>
    /// Thread-safe registry of immutable <see cref="SingerSnapshot"/> instances.
    /// Publishing a reloaded or edited singer replaces its entry atomically.
    /// </summary>
    public sealed class SingerSnapshotStore {
        private readonly ConcurrentDictionary<string, SingerSnapshot> snapshots =
            new ConcurrentDictionary<string, SingerSnapshot>(StringComparer.Ordinal);

        public bool TryGet(string singerId, [NotNullWhen(true)] out SingerSnapshot? snapshot) {
            if (string.IsNullOrEmpty(singerId)) {
                snapshot = null;
                return false;
            }
            return snapshots.TryGetValue(singerId, out snapshot);
        }

        public SingerSnapshot Publish(USinger singer) {
            ArgumentNullException.ThrowIfNull(singer);
            var snapshot = SingerSnapshot.FromSinger(singer);
            if (!string.IsNullOrEmpty(snapshot.Id)) {
                snapshots[snapshot.Id] = snapshot;
            }
            return snapshot;
        }

        public SingerSnapshot GetOrCapture(USinger singer) {
            ArgumentNullException.ThrowIfNull(singer);
            if (!string.IsNullOrEmpty(singer.Id) && snapshots.TryGetValue(singer.Id, out var existing)) {
                if (existing.Found == singer.Found && existing.Loaded == singer.Loaded) {
                    return existing;
                }
            }
            return Publish(singer);
        }

        public void Invalidate(string singerId) {
            if (!string.IsNullOrEmpty(singerId)) {
                snapshots.TryRemove(singerId, out _);
            }
        }

        public void Clear() {
            snapshots.Clear();
        }
    }
}
