using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public class SingerManager : SingletonBase<SingerManager> {
        public Dictionary<string, USinger> Singers { get; private set; } = new Dictionary<string, USinger>();
        public Dictionary<USingerType, List<USinger>> SingerGroups { get; private set; } = new Dictionary<USingerType, List<USinger>>();

        private readonly ConcurrentQueue<USinger> reloadQueue = new ConcurrentQueue<USinger>();
        private CancellationTokenSource reloadCancellation;

        private HashSet<USinger> singersUsed = new HashSet<USinger>();

        public void Initialize() {
            SearchAllSingers();
        }

        public void SearchAllSingers() {
            Log.Information("Searching singers.");
            Directory.CreateDirectory(PathManager.Inst.SingersPath);
            var stopWatch = Stopwatch.StartNew();
            var oldSingers = Singers.Values.ToList();
            var found = ClassicSingerLoader.FindAllSingers()
                .Concat(Vogen.VogenSingerLoader.FindAllSingers())
                .ToList();
            // Singers with the same id are equal (see USinger.Equals), so this keeps the first.
            var singers = found.Distinct();
            Singers = singers
                .ToLookup(s => s.Id)
                .ToDictionary(g => g.Key, g => g.First());
            SingerGroups = singers
                .GroupBy(s => s.SingerType)
                .ToDictionary(s => s.Key, s => s.LocalizedOrderBy(singer => singer.LocalizedName).ToList());
            foreach (var old in oldSingers) {
                (old as IDisposable)?.Dispose();
            }
            stopWatch.Stop();
            Log.Information($"Search all singers: {stopWatch.Elapsed}");
            // The id is the folder path relative to its singers root, so same-named
            // folders under different roots collide and only the first one is used.
            foreach (var duplicates in found.GroupBy(s => s.Id).Where(g => g.Count() > 1)) {
                DocManager.Inst.ExecuteCmd(new WarningNotification(
                    $"singers.duplicate:{duplicates.Key}",
                    "warnings.singers.duplicate",
                    "warnings.singers.duplicate.detail",
                    duplicates.Key,
                    duplicates.First().Location,
                    string.Join("\n", duplicates.Skip(1).Select(s => s.Location))));
            }
        }

        public USinger GetSinger(string name) {
            Log.Information($"Attach singer to track: {name}");
            name = name.Replace("%VOICE%", "");
            if (Singers.ContainsKey(name)) {
                return Singers[name];
            }
            return null;
        }

        public void ScheduleReload(USinger singer) {
            reloadQueue.Enqueue(singer);
            ScheduleReload();
        }

        private void ScheduleReload() {
            var cts = Execution.WorkLanes.SwapCancellation(ref reloadCancellation);
            _ = ScheduleReloadAsync(cts.Token);
        }

        private async Task ScheduleReloadAsync(CancellationToken ct) {
            try {
                await Task.Delay(200, ct).ConfigureAwait(false);
                await Execution.AppSession.Current.Lanes.Io.RunAsync(Refresh, ct).ConfigureAwait(false);
            } catch (OperationCanceledException) {
            }
        }

        private void Refresh() {
            var singers = new HashSet<USinger>();
            while (reloadQueue.TryDequeue(out USinger singer)) {
                singers.Add(singer);
            }
            foreach (var singer in singers) {
                Log.Information($"Reloading {singer.Id}");
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Reloading {singer.Id}"));
                int retries = 5;
                while (retries > 0) {
                    retries--;
                    try {
                        singer.Reload();
                        break;
                    } catch (Exception e) {
                        if (retries == 0) {
                            Log.Error(e, $"Failed to reload {singer.Id}");
                        } else {
                            Log.Error(e, $"Retrying reload {singer.Id}");
                            Thread.Sleep(200);
                        }
                    }
                }
                Log.Information($"Reloaded {singer.Id}");
                DocManager.Inst.Post(new ProgressBarNotification(0, $"Reloaded {singer.Id}"));
                DocManager.Inst.Post(new OtoChangedNotification(external: true));
            }
        }

        //Check which singers are in use and free memory for those that are not.
        //UI thread only: it mutates the singer map the UI reads.
        public void ReleaseSingersNotInUse(UProject project) {
            Execution.ThreadGuard.AssertUi();
            var singersInUse = new HashSet<USinger>();
            foreach (var track in project.tracks) {
                var singer = track.Singer;
                if (singer != null && singer.Found && !singersInUse.Contains(singer)) {
                    singersInUse.Add(singer);
                }
            }
            ReleaseSingersNotInSet(singersInUse);
        }

        public void ReleaseSingersNotInUse(Doc.ProjectDoc doc) {
            Execution.ThreadGuard.AssertUi();
            var singersInUse = new HashSet<USinger>();
            for (int i = 0; i < doc.Tracks.Length; i++) {
                var singerId = doc.Tracks[i].SingerId;
                if (!string.IsNullOrEmpty(singerId)) {
                    var singer = GetSinger(singerId);
                    if (singer != null && singer.Found) {
                        singersInUse.Add(singer);
                    }
                }
            }
            ReleaseSingersNotInSet(singersInUse);
        }

        private void ReleaseSingersNotInSet(HashSet<USinger> singersInUse) {
            foreach (var singer in singersUsed) {
                if (!singersInUse.Contains(singer)) {
                    singer.FreeMemory();
                }
            }
            singersUsed = singersInUse;
        }
    }
}
