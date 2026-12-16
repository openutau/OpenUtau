using System;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.ViewModels {
    public class TimeAxisChangedEvent { }
    public class PlaybackViewModel : ViewModelBase, ICmdSubscriber {
        Core.Doc.ProjectDoc Doc => DocManager.Inst.ProjectDoc;
        public int BeatPerBar => Doc.TimeAxis.TimeSignatures[0].BeatPerBar;
        public int BeatUnit => Doc.TimeAxis.TimeSignatures[0].BeatUnit;
        public double Bpm => Doc.TimeAxis.Tempos[0].Bpm;
        public int Key => Doc.Key;
        public string KeyName => MusicMath.KeysInOctave[Key].Item1;
        public int Resolution => Doc.Resolution;
        public int PlayPosTick => DocManager.Inst.playPosTick;
        public TimeSpan PlayPosTime => TimeSpan.FromMilliseconds((int)Doc.TimeAxis.TickPosToMsPos(DocManager.Inst.playPosTick));
        public bool Metronome {
            get => PlaybackManager.Inst.Metronome;
            set {
                if (PlaybackManager.Inst.Metronome != value) {
                    PlaybackManager.Inst.Metronome = value;
                    this.RaisePropertyChanged(nameof(Metronome));
                }
            }
        }
        public bool HasRangeSelection => DocManager.Inst.rangeEndTick > DocManager.Inst.rangeStartTick;
        public bool IsPlaying => PlaybackManager.Inst.PlayingMaster;
        public bool ShowPlayPosHighlight => !IsPlaying || HasRangeSelection;
        public bool LoopPlayback {
            get => PlaybackManager.Inst.LoopPlayback;
            set {
                if (PlaybackManager.Inst.LoopPlayback != value) {
                    PlaybackManager.Inst.LoopPlayback = value;
                    this.RaisePropertyChanged(nameof(LoopPlayback));
                }
            }
        }

        public PlaybackViewModel() {
            DocManager.Inst.AddSubscriber(this);
        }

        public void SeekStart() {
            Pause();
            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(0));
        }
        public void SeekEnd() {
            Pause();
            DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(Doc.EndTick));
        }
        public void PlayOrPause(int tick = -1, int endTick = -1, int trackNo = -1) {
            PlaybackManager.Inst.PlayOrPause(tick: tick, endTick: endTick, trackNo: trackNo);
            var lockStartTime = Convert.ToBoolean(Preferences.Default.LockStartTime);
            if (!PlaybackManager.Inst.OutputActive && !PlaybackManager.Inst.StartingToPlay && lockStartTime) {
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(PlaybackManager.Inst.StartTick, true));
            }
        }
        public void Pause() {
            PlaybackManager.Inst.PausePlayback();
        }

        public void MovePlayPos(int tick) {
            if (DocManager.Inst.playPosTick != tick) {
                DocManager.Inst.ExecuteCmd(new SeekPlayPosTickNotification(Math.Max(0, tick)));
            }
        }

        public void SetTimeSignature(int beatPerBar, int beatUnit) {
            if (beatPerBar > 1 && (beatUnit == 2 || beatUnit == 4 || beatUnit == 8 || beatUnit == 16)) {
                DocManager.Inst.ExecuteDocEdit(
                    doc => Core.Doc.ProjectDocReducers.SetTimeSignature(doc, 0, beatPerBar, beatUnit),
                    nameKey: "command.project.timesignature");
            }
        }

        public void SetBpm(double bpm) {
            double clamped = Math.Clamp(bpm, 10, 1000);
            if (clamped == Doc.TimeAxis.Tempos[0].Bpm) {
                return;
            }
            DocManager.Inst.ExecuteDocEdit(
                doc => Core.Doc.ProjectDocReducers.SetTempo(doc, 0, clamped),
                nameKey: "command.project.tempo");
        }

        public void SetKey(int key) {
            if (key == Doc.Key) {
                return;
            }
            DocManager.Inst.ExecuteDocEdit(
                doc => Core.Doc.ProjectDocReducers.SetKey(doc, key),
                nameKey: "command.project.key");
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is BpmCommand ||
                cmd is TimeSignatureCommand ||
                cmd is AddTempoChangeCommand ||
                cmd is DelTempoChangeCommand ||
                cmd is AddTimeSigCommand ||
                cmd is DelTimeSigCommand ||
                cmd is KeyCommand ||
                cmd is ValidateProjectNotification ||
                cmd is LoadProjectNotification) {
                this.RaisePropertyChanged(nameof(BeatPerBar));
                this.RaisePropertyChanged(nameof(BeatUnit));
                this.RaisePropertyChanged(nameof(Bpm));
                this.RaisePropertyChanged(nameof(KeyName));
                MessageBus.Current.SendMessage(new TimeAxisChangedEvent());
                if (cmd is LoadProjectNotification) {
                    DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(0));
                    this.RaisePropertyChanged(nameof(ShowPlayPosHighlight));
                    this.RaisePropertyChanged(nameof(IsPlaying));
                }
            } else if (cmd is SeekPlayPosTickNotification ||
                cmd is SetPlayPosTickNotification) {
                this.RaisePropertyChanged(nameof(PlayPosTick));
                this.RaisePropertyChanged(nameof(PlayPosTime));
            } else if (cmd is SetRangeSelectionNotification) {
                this.RaisePropertyChanged(nameof(ShowPlayPosHighlight));
                this.RaisePropertyChanged(nameof(HasRangeSelection));
            }
        }
    }
}
