using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Midi;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Primitives;
using ReactiveUI.SourceGenerators;
using Serilog;
using static ReactiveUI.Primitives.SubscribeExtensions;

namespace OpenUtau.App.ViewModels {
    public partial class MidiInViewModel : ViewModelBase, ICmdSubscriber {
        private static MidiIn? midiIn;
        private NotesViewModel notesViewModel;
        private VoicePartDoc? part => notesViewModel.PartId is Guid id && DocManager.Inst.ProjectDoc.TryGetVoicePart(id, out var vp) ? vp : null;

        [Reactive] public partial bool RecReady { get; set; } = false;
        [Reactive] public partial int MidiDeviceNum { get; set; } = -1;
        public ObservableCollection<string> DeviceList { get; set; } = new ObservableCollection<string>();
        [Reactive] public partial int ExpandIntervalMs { get; set; } = Preferences.Default.MidiStepInterval;

        private int activeTone = 0;
        private Guid? recordingNoteId;
        private NoteDoc? recordingNote => part?.Notes.FirstOrDefault(n => n.Id == recordingNoteId);
        private CancellationTokenSource? _noteExpandCts;
        private bool viewUpdating = true;

        public MidiInViewModel(NotesViewModel notesViewModel) {
            this.notesViewModel = notesViewModel;

            this.WhenAnyValue(x => x.RecReady)
                .Subscribe(value => {
                    if (midiIn != null) {
                        StopRecording();
                    }
                });
            this.WhenAnyValue(x => x.MidiDeviceNum)
                .Subscribe(value => {
                    if (viewUpdating) return;
                    try {
                        if (value == -1) {
                            StopMidiInput();
                            return;
                        }
                        SelectMidiDevice(value);
                    } catch (Exception e) {
                        Log.Error(e, "Failed to select MIDI device");
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                        StopMidiInput();
                    }
                });
            this.WhenAnyValue(x => x.ExpandIntervalMs)
                .Subscribe(value => {
                    Preferences.Default.MidiStepInterval = value;
                });

            DocManager.Inst.AddSubscriber(this);
            viewUpdating = false;
        }

        public bool TryInitDevice() {
            try {
                int deviceCount = MidiIn.NumberOfDevices;
                if (deviceCount == 0) {
                    DocManager.Inst.ExecuteCmd(new ToastNotification("Pianoroll", "No MIDI input device was found.", "pianoroll.midi.sensitivity"));
                    StopMidiInput();
                    return false;
                }

                DeviceList.Clear();
                for (int i = 0; i < deviceCount; i++) {
                    DeviceList.Add(MidiIn.DeviceInfo(i).ProductName);
                }
                int midiInDeviceNumber = 0;
                if (!string.IsNullOrWhiteSpace(Preferences.Default.MidiDevice) && DeviceList.Contains(Preferences.Default.MidiDevice)) {
                    midiInDeviceNumber = DeviceList.IndexOf(Preferences.Default.MidiDevice);
                }
                SelectMidiDevice(midiInDeviceNumber);
                return true;
            } catch (Exception e) {
                Log.Error(e, "Failed to open MIDI device");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                StopMidiInput();
                return false;
            }
        }

        public void SelectMidiDevice(int deviceNumber) {
            StopMidiInput();
            if (deviceNumber < 0 || deviceNumber >= MidiIn.NumberOfDevices) {
                viewUpdating = true;
                MidiDeviceNum = -1;
                viewUpdating = false;
                throw new ArgumentOutOfRangeException(nameof(deviceNumber), "Invalid MIDI device number.");
            }

            midiIn = new MidiIn(deviceNumber);
            midiIn.MessageReceived += MidiIn_MessageReceived;
            midiIn.ErrorReceived += MidiIn_ErrorReceived;
            midiIn.Start();

            string deviceName = MidiIn.DeviceInfo(deviceNumber).ProductName;
            Log.Debug($"MIDI input device selected: {deviceName}");
            if (Preferences.Default.MidiDevice != deviceName) {
                Preferences.Default.MidiDevice = deviceName;
                Preferences.Save();
            }

            viewUpdating = true;
            MidiDeviceNum = deviceNumber;
            viewUpdating = false;
        }

        public void StopMidiInput() {
            StopRecording();
            if (midiIn != null) {
                try {
                    midiIn.Stop();
                    midiIn.Dispose();
                    midiIn = null;
                } catch (Exception e) {
                    Log.Error(e, "Failed to stop MIDI input");
                }
                RecReady = false;
            }
        }

        public void StopRecording() {
            NoteOff(activeTone);
        }

        private void MidiIn_MessageReceived(object? sender, MidiInMessageEventArgs arg) {
            try {
                MidiCommandCode commandCode = arg.MidiEvent.CommandCode;
                switch (commandCode) {
                    case MidiCommandCode.NoteOn:
                        NoteOnEvent noteOn = (NoteOnEvent)arg.MidiEvent;
                        if (noteOn.Velocity > 0) {
                            Log.Debug($"[MIDI NOTE ON] Channel: {noteOn.Channel}, Pitch: {noteOn.NoteNumber} ({noteOn.NoteName}), Velocity: {noteOn.Velocity}");
                            NoteOn(noteOn.NoteNumber);
                        } else {
                            Log.Debug($"[MIDI NOTE OFF (Velocity=0)] Channel: {noteOn.Channel}, Pitch: {noteOn.NoteNumber} ({noteOn.NoteName}), Velocity: {noteOn.Velocity}");
                            NoteOff(noteOn.NoteNumber);
                        }
                        break;
                    case MidiCommandCode.NoteOff:
                        NoteEvent noteOff = (NoteEvent)arg.MidiEvent;
                        Log.Debug($"[MIDI NOTE OFF] Channel: {noteOff.Channel}, Pitch: {noteOff.NoteNumber} ({noteOff.NoteName})");
                        NoteOff(noteOff.NoteNumber);
                        break;
                    case MidiCommandCode.ControlChange:
                        ControlChangeEvent controlChange = (ControlChangeEvent)arg.MidiEvent;
                        Log.Debug($"[MIDI CONTROL CHANGE] Channel: {controlChange.Channel}, Controller: {controlChange.Controller}, Value: {controlChange.ControllerValue}");
                        break;
                    default:
                        Log.Debug($"[MIDI OTHER MESSAGES] Command: {commandCode}");
                        break;
                }
            } catch (Exception e) {
                Log.Error(e, "Error processing MIDI message");
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
        }

        private void NoteOn(int tone) {
            if (part == null) return;

            // Monitor
            if (activeTone != tone) {
                NoteOff(activeTone);
            }
            PlaybackManager.Inst.PlayTone(MusicMath.ToneToFreq(tone));
            activeTone = tone;

            if (!RecReady) return;

            var playhead = DocManager.Inst.playPosTick;
            if (playhead < part.Position || part.End <= playhead) {
                DocManager.Inst.ExecuteCmd(new ToastNotification("Pianoroll", "Playhead is not within the range of the part.", "pianoroll.midi.outofrange"));
                return;
            }
            playhead = playhead - part.Position;
            var project = DocManager.Inst.ProjectDoc;
            var SnapDiv = notesViewModel.SnapDiv;
            int snapUnit = project.Resolution * 4 / SnapDiv;

            if (PlaybackManager.Inst.PlayingMaster) {
                // MIDI Recording
                int snappedTick = (int)Math.Round((double)playhead / snapUnit) * snapUnit;
                NoteDoc note = NoteDoc.CreateDefault(tone, snappedTick, snapUnit);
                recordingNoteId = note.Id;

                // Extend note while holding the key
                _noteExpandCts?.Cancel();
                _noteExpandCts = new CancellationTokenSource();
                var token = _noteExpandCts.Token;

                Task.Run(async () => {
                    try {
                        while (!token.IsCancellationRequested) {
                            await Task.Delay(50, token);
                            if (!PlaybackManager.Inst.PlayingMaster) {
                                StopRecording();
                                return;
                            }
                            playhead = DocManager.Inst.playPosTick - part.Position;
                            snappedTick = (int)Math.Round((double)playhead / snapUnit) * snapUnit;
                            if (recordingNote != null && recordingNote.End < snappedTick) {
                                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(part.Id, recordingNote.Id, snappedTick - recordingNote.End));
                            }
                        }
                    } catch (TaskCanceledException) {
                        // Do nothing when the key is released
                    }
                }, token);

                // Create new note
                DocManager.Inst.StartUndoGroup("command.note.add");
                DocManager.Inst.ExecuteCmd(new AddNoteCommand(part.Id, note));
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(note.End + part.Position));
            } else {
                // Step Input
                int snappedTick = (int)Math.Floor((double)playhead / snapUnit) * snapUnit;
                NoteDoc note = NoteDoc.CreateDefault(tone, snappedTick, snapUnit);
                recordingNoteId = note.Id;

                // Extend note while holding the key
                _noteExpandCts?.Cancel();
                _noteExpandCts = new CancellationTokenSource();
                var token = _noteExpandCts.Token;

                Task.Run(async () => {
                    try {
                        while (!token.IsCancellationRequested) {
                            await Task.Delay(ExpandIntervalMs, token);
                            if (recordingNote != null) {
                                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(recordingNote.End + snapUnit + part.Position));
                                DocManager.Inst.ExecuteCmd(new ResizeNoteCommand(part.Id, recordingNote.Id, snapUnit));
                            }
                        }
                    } catch (TaskCanceledException) {
                        // Do nothing when the key is released
                    }
                }, token);

                // Create new note
                DocManager.Inst.StartUndoGroup("command.note.add");
                DocManager.Inst.ExecuteCmd(new AddNoteCommand(part.Id, note));
                DocManager.Inst.ExecuteCmd(new SetPlayPosTickNotification(note.End + part.Position));
            }
        }

        private void NoteOff(int tone) {
            // Monitor
            PlaybackManager.Inst.EndTone(MusicMath.ToneToFreq(tone));
            activeTone = 0;

            if (_noteExpandCts != null && recordingNote != null && recordingNote.Tone == tone) {
                _noteExpandCts.Cancel();
                _noteExpandCts = null;
                DocManager.Inst.EndUndoGroup();
                recordingNoteId = null;
            }
        }

        private void MidiIn_ErrorReceived(object? sender, MidiInMessageEventArgs e) {
            DocManager.Inst.ExecuteCmd(new ToastNotification("Pianoroll", "MIDI input error", $"MIDI input error: {e.RawMessage}"));
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is LoadPartNotification
                || cmd is LoadProjectNotification
                || cmd is FocusNoteNotification
                || cmd is ValidateProjectNotification
                || cmd is SingersRefreshedNotification
                || cmd is RemovePartCommand
                || cmd is MovePartCommand) {
                StopRecording();
            }
        }
    }
}
