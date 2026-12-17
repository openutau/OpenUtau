using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media.TextFormatting;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Doc;
using OpenUtau.Core.Execution;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Core.WorkGraph;

namespace OpenUtau.App.ViewModels {
    public struct NoteHitInfo {
        public UNote note;
        public UPhoneme phoneme;
        public Guid NoteId;
        public NoteDoc? NoteDoc;
        public PhonemeDoc? PhonemeDoc;
        public bool hitBody;
        public bool hitResizeArea;
        public bool hitResizeAreaFromStart;
        public bool hitX;
    }

    public struct PitchPointHitInfo {
        public UNote Note;
        public Guid NoteId;
        public NoteDoc? NoteDoc;
        public int Index;
        public bool OnPoint;
        public float X;
        public float Y;
    }

    public struct VibratoHitInfo {
        public UNote note;
        public Guid NoteId;
        public NoteDoc? NoteDoc;
        public bool hit;
        public bool hitToggle;
        public bool hitStart;
        public bool hitIn;
        public bool hitOut;
        public bool hitDepth;
        public bool hitShift;
        public bool hitPeriod;
        public Point point;
        public float initialShift;
    }

    public struct PhonemeHitInfo {
        public UPhoneme phoneme;
        public PhonemeDoc? PhonemeDoc;
        public bool hit;
        public bool hitPosition;
        public bool hitPreutter;
        public bool hitOverlap;
        public bool hitAttackTime;
        public bool hitReleaseTime;
        public Point point;
    }

    public struct AliasHitInfo {
        public UPhoneme phoneme;
        public PhonemeDoc? PhonemeDoc;
        public bool hit;
        public Point point;
    }

    class NotesViewModelHitTest {
        private readonly NotesViewModel viewModel;

        public NotesViewModelHitTest(NotesViewModel viewModel) {
            this.viewModel = viewModel;
        }

        private bool TryGetOpenPart(out ProjectDoc doc, out VoicePartDoc partDoc) {
            doc = DocManager.Inst.ProjectDoc;
            if (viewModel.PartId is Guid partId && doc.TryGetVoicePart(partId, out var vp)) {
                partDoc = vp;
                return true;
            }
            partDoc = null!;
            return false;
        }

        private UNote ResolveMutableNote(Guid noteId) {
            var part = viewModel.Part;
            if (part != null) {
                foreach (var n in part.notes) {
                    if (n.Id == noteId) {
                        return n;
                    }
                }
            }
            return null!;
        }

        private UPhoneme ResolveMutablePhoneme(Guid noteId, int phonemeIndex) {
            var part = viewModel.Part;
            if (part != null) {
                foreach (var p in part.phonemes) {
                    if (p.Parent != null && p.Parent.Id == noteId && p.index == phonemeIndex) {
                        return p;
                    }
                }
            }
            return null!;
        }

        private static PartNoteLayout? GetLayout(ProjectDoc doc, VoicePartDoc partDoc) {
            return AppSession.Current.WorkGraph.GetOrBuildNoteLayout(doc, partDoc.Id);
        }

        public NoteHitInfo HitTestNote(Point point) {
            if (!TryGetOpenPart(out _, out var partDoc)) {
                return default;
            }
            NoteHitInfo result = default;
            int tick = viewModel.PointToTick(point);
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                var note = partDoc.Notes[i];
                if (note.Position > tick || note.End < tick) {
                    continue;
                }
                result.NoteId = note.Id;
                result.NoteDoc = note;
                result.hitX = true;
                var tone = viewModel.PointToToneDouble(point);
                if (tone > note.AdjustedTone + 0.5 || tone < note.AdjustedTone - 0.5) {
                    continue;
                }
                result.note = ResolveMutableNote(note.Id);
                result.hitBody = true;
                double x1 = viewModel.TickToneToPoint(note.Position, note.AdjustedTone).X;
                double x2 = viewModel.TickToneToPoint(note.End, tone).X;
                var hitLeftResizeArea = point.X >= x1 && point.X < x1 + ViewConstants.ResizeMargin;
                var hitRightResizeArea = point.X <= x2 && point.X > x2 - ViewConstants.ResizeMargin;
                result.hitResizeAreaFromStart = hitLeftResizeArea && !hitRightResizeArea; // prefer resizing from end
                result.hitResizeArea = hitLeftResizeArea || hitRightResizeArea; // hit either of the areas
                break;
            }
            if (result.hitX && result.note == null && result.NoteId != Guid.Empty) {
                result.note = ResolveMutableNote(result.NoteId);
            }
            return result;
        }

        /// <summary>
        /// The other voice part on the track that a click on the notes at the point is for: one with a
        /// note there, or, outside the open part, the part the point is in. Null when the open part
        /// takes the click, as when one of its notes, pitch points or vibrato handles is there; pitch
        /// points can lie before the open part's start.
        /// </summary>
        public UVoicePart? HitTestOtherPartNote(Point point, bool pitchPointTool) {
            if (!TryGetOpenPart(out var doc, out var partDoc)
                || HitTestNote(point).hitBody
                || HitTestPitchPoint(point, pitchPointTool).NoteId != Guid.Empty
                || HitTestVibrato(point).hit) {
                return null;
            }
            int tick = viewModel.PointToTick(point) + partDoc.Position;
            double tone = viewModel.PointToToneDouble(point);
            var hitId = OtherPartAt(doc, partDoc, tick, other => {
                for (int i = 0; i < other.Notes.Length; i++) {
                    var note = other.Notes[i];
                    if (other.Position + note.Position <= tick && tick <= other.Position + note.End &&
                        Math.Abs(tone - note.AdjustedTone) <= 0.5) {
                        return true;
                    }
                }
                return false;
            });
            return hitId is Guid id
                ? DocManager.Inst.Project.parts.FirstOrDefault(p => p.Id == id) as UVoicePart
                : null;
        }

        /// <summary>As <see cref="HitTestOtherPartNote"/>, for a click on the phonemes at the point.</summary>
        public UVoicePart? HitTestOtherPartPhoneme(Point point) {
            if (!TryGetOpenPart(out var doc, out var partDoc)
                || !viewModel.ShowPhoneme
                || HitTestPhoneme(point).hit) {
                return null;
            }
            int tick = viewModel.PointToTick(point) + partDoc.Position;
            var hitId = OtherPartAt(doc, partDoc, tick, other => {
                if (!AppSession.Current.WorkGraph.TryGetLivePhonemes(other.Id, out var live) || live == null) {
                    return false;
                }
                for (int i = 0; i < live.Phonemes.Length; i++) {
                    var p = live.Phonemes[i];
                    if (other.Position + p.Position <= tick && tick <= other.Position + p.Position + p.Duration) {
                        return true;
                    }
                }
                return false;
            });
            return hitId is Guid id
                ? DocManager.Inst.Project.parts.FirstOrDefault(p => p.Id == id) as UVoicePart
                : null;
        }

        private static Guid? OtherPartAt(ProjectDoc doc, VoicePartDoc openPart, int tick, Func<VoicePartDoc, bool> hits) {
            // Parts later in the project are drawn on top in the parts panel, so they come first here too.
            for (int i = doc.Parts.Length - 1; i >= 0; i--) {
                if (doc.Parts[i] is VoicePartDoc other && other.TrackNo == openPart.TrackNo && other.Id != openPart.Id) {
                    if (hits(other)) {
                        return other.Id;
                    }
                }
            }
            if (openPart.Position <= tick && tick < openPart.End) {
                return null;
            }
            for (int i = doc.Parts.Length - 1; i >= 0; i--) {
                if (doc.Parts[i] is VoicePartDoc other && other.TrackNo == openPart.TrackNo && other.Id != openPart.Id) {
                    if (other.Position <= tick && tick < other.End) {
                        return other.Id;
                    }
                }
            }
            return null;
        }

        public NoteHitInfo HitTestExp(Point point) {
            if (!TryGetOpenPart(out var doc, out var partDoc) ||
                !AppSession.Current.WorkGraph.TryGetLivePhonemes(partDoc.Id, out var live) || live == null) {
                return default;
            }
            var layout = GetLayout(doc, partDoc);
            int tick = viewModel.PointToTick(point);
            for (int i = 0; i < live.Phonemes.Length; i++) {
                var phoneme = live.Phonemes[i];
                int left = phoneme.Position;
                int right = phoneme.Position + phoneme.Duration;
                if (left > tick || right < tick) {
                    continue;
                }
                NoteDoc? noteDoc = layout != null && layout.TryGetEntry(phoneme.NoteId, out var entry) &&
                    entry.Index >= 0 && entry.Index < partDoc.Notes.Length
                    ? partDoc.Notes[entry.Index]
                    : null;
                return new NoteHitInfo {
                    note = ResolveMutableNote(phoneme.NoteId),
                    phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex),
                    NoteId = phoneme.NoteId,
                    NoteDoc = noteDoc,
                    PhonemeDoc = phoneme,
                    hitX = true,
                };
            }
            return default;
        }

        public List<NoteHitInfo> HitTestExpRange(Point point1, Point point2) {
            var hits = new List<NoteHitInfo>();
            if (!TryGetOpenPart(out var doc, out var partDoc) ||
                !AppSession.Current.WorkGraph.TryGetLivePhonemes(partDoc.Id, out var live) || live == null) {
                return hits;
            }
            var layout = GetLayout(doc, partDoc);
            int tick1 = viewModel.PointToTick(point1);
            int tick2 = viewModel.PointToTick(point2);
            for (int i = 0; i < live.Phonemes.Length; i++) {
                var phoneme = live.Phonemes[i];
                int left = phoneme.Position;
                int right = phoneme.Position + phoneme.Duration;
                if (left > tick2 || right < tick1) {
                    continue;
                }
                NoteDoc? noteDoc = layout != null && layout.TryGetEntry(phoneme.NoteId, out var entry) &&
                    entry.Index >= 0 && entry.Index < partDoc.Notes.Length
                    ? partDoc.Notes[entry.Index]
                    : null;
                hits.Add(new NoteHitInfo {
                    note = ResolveMutableNote(phoneme.NoteId),
                    phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex),
                    NoteId = phoneme.NoteId,
                    NoteDoc = noteDoc,
                    PhonemeDoc = phoneme,
                    hitX = true,
                });
            }
            return hits;
        }

        public PitchPointHitInfo HitTestPitchPoint(Point point, bool pitchPointTool) {
            if (!TryGetOpenPart(out var doc, out var partDoc) || !viewModel.ShowPitch) {
                return default;
            }
            var timeAxis = doc.TimeAxis;
            var layout = GetLayout(doc, partDoc);
            if (layout == null) {
                return default;
            }
            double leftTick = viewModel.TickOffset - 480;
            double rightTick = leftTick + viewModel.ViewportTicks + 480;
            bool lockUnselected = Preferences.Default.LockUnselectedNotesPitch && viewModel.Selection.Count > 0;
            for (int n = 0; n < partDoc.Notes.Length; n++) {
                var note = partDoc.Notes[n];
                var entry = layout.Entries[n];
                if (entry.Error || note.Pitch.Data.Length == 0) {
                    continue;
                }
                int noteLeftBound = Math.Min(note.Position, timeAxis.MsPosToTickPos(entry.PositionMs + note.Pitch.Data[0].X) - partDoc.Position);
                int noteRightBound = Math.Max(note.End, timeAxis.MsPosToTickPos(entry.PositionMs + note.Pitch.Data[^1].X) - partDoc.Position);
                if (noteLeftBound >= rightTick || noteRightBound <= leftTick) {
                    continue;
                }
                if (lockUnselected && !viewModel.Selection.Contains(note.Id)) {
                    continue;
                }
                double lastX = 0, lastY = 0;
                double x_1 = 0, y_1 = 0;
                PitchPointShape lastShape = PitchPointShape.l;
                for (int i = 0; i < note.Pitch.Data.Length; i++) {
                    var pit = note.Pitch.Data[i];
                    float pitY = (i == 0 && entry.SnappedFirstPitchY.HasValue) ? entry.SnappedFirstPitchY.Value : pit.Y;
                    int posTick = timeAxis.MsPosToTickPos(entry.PositionMs + pit.X) - partDoc.Position;
                    double tone = note.AdjustedTone + pitY / 10;
                    var pitPoint = viewModel.TickToneToPoint(posTick, tone);
                    double x = pitPoint.X;
                    double y = pitPoint.Y + viewModel.TrackHeight / 2;
                    if (Math.Abs(point.X - x) < 4 && Math.Abs(point.Y - y) < 4) {
                        return new PitchPointHitInfo() {
                            Note = ResolveMutableNote(note.Id),
                            NoteId = note.Id,
                            NoteDoc = note,
                            Index = i,
                            OnPoint = true,
                        };
                    } else if (point.X < x && i > 0 && point.X > lastX) {
                        // Hit test curve
                        double castY;
                        CubicSplineSegment? curve = null;
                        if (pitchPointTool) {
                            double msX = timeAxis.TickPosToMsPos(viewModel.PointToTick(point) + partDoc.Position) - entry.PositionMs;
                            double decCentY = (viewModel.PointToToneDouble(point) - note.AdjustedTone) * 10;
                            return new PitchPointHitInfo() {
                                Note = ResolveMutableNote(note.Id),
                                NoteId = note.Id,
                                NoteDoc = note,
                                Index = i - 1,
                                OnPoint = false,
                                X = (float)msX,
                                Y = (float)decCentY,
                            };
                        } else if (note.Pitch.Data.Length > 2 && note.Pitch.Data[i - 1].Shape == PitchPointShape.sp) {
                            double x2 = x, y2 = y;
                            if (i == 1) {
                                if (note.Pitch.Data[0].X > 0) {
                                    var pitPoint_1 = viewModel.TickToneToPoint(note.Position, note.AdjustedTone);
                                    x_1 = pitPoint_1.X;
                                } else {
                                    x_1 = lastX;
                                }
                                y_1 = lastY;
                            }
                            if (i < note.Pitch.Data.Length - 1) {
                                var pit2 = note.Pitch.Data[i + 1];
                                int posTick2 = timeAxis.MsPosToTickPos(entry.PositionMs + pit2.X) - partDoc.Position;
                                double tone2 = note.AdjustedTone + pit2.Y / 10;
                                var pitPoint2 = viewModel.TickToneToPoint(posTick2, tone2);
                                x2 = pitPoint2.X;
                                y2 = pitPoint2.Y + viewModel.TrackHeight / 2;
                            } else if (note.Pitch.Data[i].X < entry.DurationMs) {
                                var pitPoint2 = viewModel.TickToneToPoint(note.End, note.AdjustedTone);
                                x2 = pitPoint2.X;
                                y2 = pitPoint2.Y + viewModel.TrackHeight / 2;
                            }
                            curve = new CubicSplineSegment(
                                x_1, y_1,
                                lastX, lastY,
                                x, y,
                                x2, y2);
                            castY = curve.GetY(point.X) - point.Y;
                        } else {
                            if (y >= lastY) {
                                if (point.Y - y > 3 || lastY - point.Y > 3) break;
                            } else {
                                if (y - point.Y > 3 || point.Y - lastY > 3) break;
                            }
                            castY = MusicMath.InterpolateShape(lastX, x, lastY, y, point.X, lastShape) - point.Y;
                        }
                        double castX = (curve?.GetX(point.Y) ?? MusicMath.InterpolateShapeX(lastX, x, lastY, y, point.Y, lastShape)) - point.X;
                        double dis = double.IsNaN(castX) ? Math.Abs(castY) : Math.Cos(Math.Atan2(Math.Abs(castY), Math.Abs(castX))) * Math.Abs(castY);
                        if (dis < 3) {
                            double msX = timeAxis.TickPosToMsPos(viewModel.PointToTick(point) + partDoc.Position) - entry.PositionMs;
                            double decCentY = (viewModel.PointToToneDouble(point) - note.AdjustedTone) * 10;
                            return new PitchPointHitInfo() {
                                Note = ResolveMutableNote(note.Id),
                                NoteId = note.Id,
                                NoteDoc = note,
                                Index = i - 1,
                                OnPoint = false,
                                X = (float)msX,
                                Y = (float)decCentY,
                            };
                        } else break;
                    }
                    x_1 = lastX;
                    y_1 = lastY;
                    lastX = x;
                    lastY = y;
                    lastShape = pit.Shape;
                }
            }
            return default;
        }

        public double? SamplePitch(Point point) {
            if (!TryGetOpenPart(out var doc, out var partDoc) || partDoc.Notes.Length == 0) {
                return null;
            }
            var layout = GetLayout(doc, partDoc);
            if (layout == null) {
                return null;
            }
            double tick = viewModel.PointToTick(point);
            int noteIdx = -1;
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                if (partDoc.Notes[i].End >= tick) {
                    noteIdx = i;
                    break;
                }
            }
            if (noteIdx < 0) {
                noteIdx = partDoc.Notes.Length - 1;
            }
            var note = partDoc.Notes[noteIdx];
            var entry = layout.Entries[noteIdx];
            double pitch = note.AdjustedTone * 100;
            pitch += note.Pitch.Sample(doc.TimeAxis, partDoc.Position, entry.PositionMs, entry.SnappedFirstPitchY, tick) ?? 0;
            if (noteIdx + 1 < partDoc.Notes.Length) {
                var next = partDoc.Notes[noteIdx + 1];
                if (next.Position == note.End) {
                    var nextEntry = layout.Entries[noteIdx + 1];
                    double? delta = next.Pitch.Sample(doc.TimeAxis, partDoc.Position, nextEntry.PositionMs, nextEntry.SnappedFirstPitchY, tick);
                    if (delta != null) {
                        pitch += delta.Value + next.AdjustedTone * 100 - note.AdjustedTone * 100;
                    }
                }
            }
            return pitch;
        }

        public double? SampleOverwritePitch(Point point) {
            if (!TryGetOpenPart(out _, out var partDoc)) {
                return null;
            }
            if (!AppSession.Current.WorkGraph.TryGetRenderPhrases(partDoc.Id, out var phrases) || phrases.IsDefaultOrEmpty) {
                return null;
            }
            double tick = viewModel.PointToTick(point);
            double absTick = tick + partDoc.Position;

            var phrase = phrases.FirstOrDefault(p => p.end >= absTick) ?? phrases[^1];
            if (phrase == null || phrase.pitchesBeforeDeviation.Length == 0) {
                return null;
            }
            var curve = phrase.pitchesBeforeDeviation;
            int phraseStartRel = phrase.position - partDoc.Position;
            var pitchIndex = (int)Math.Round((tick - phraseStartRel + phrase.leading) / 5.0);
            pitchIndex = Math.Clamp(pitchIndex, 0, curve.Length - 1);
            return curve[pitchIndex];
        }

        public VibratoHitInfo HitTestVibrato(Point mousePos) {
            if (!TryGetOpenPart(out var doc, out var partDoc) || !viewModel.ShowVibrato) {
                return default;
            }
            var layout = GetLayout(doc, partDoc);
            if (layout == null) {
                return default;
            }
            bool lockUnselected = Preferences.Default.LockUnselectedNotesVibrato && viewModel.Selection.Count > 0;
            for (int i = 0; i < partDoc.Notes.Length; i++) {
                var note = partDoc.Notes[i];
                if (lockUnselected && !viewModel.Selection.Contains(note.Id)) {
                    continue;
                }
                var vibrato = note.Vibrato;
                Point toggle = viewModel.TickToneToPoint(vibrato.GetToggle(note));
                toggle = toggle.WithX(toggle.X - 10);
                if (WithIn(toggle, mousePos, 5)) {
                    return new VibratoHitInfo {
                        note = ResolveMutableNote(note.Id),
                        NoteId = note.Id,
                        NoteDoc = note,
                        point = mousePos,
                        hit = true,
                        hitToggle = true,
                    };
                }
                if (vibrato.Length == 0) {
                    continue;
                }
                VibratoHitInfo result = default;
                result.point = mousePos;
                Point start = viewModel.TickToneToPoint(vibrato.GetEnvelopeStart(note));
                Point fadeIn = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeIn(note));
                Point fadeOut = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeOut(note));
                if (WithIn(start, mousePos, 3)) {
                    result.hit = true;
                    result.hitStart = true;
                } else if (WithIn(fadeIn, mousePos, 3)) {
                    result.hit = true;
                    result.hitIn = true;
                } else if (WithIn(fadeOut, mousePos, 3)) {
                    result.hit = true;
                    result.hitOut = true;
                } else if (Math.Abs(fadeIn.Y - mousePos.Y) < 3 && fadeIn.X < mousePos.X && mousePos.X < fadeOut.X) {
                    result.hit = true;
                    result.hitDepth = true;
                }

                vibrato.GetPeriodStartEnd(doc.TimeAxis, note, layout.Entries[i].PositionMs, out var periodStartPos, out var periodEndPos);
                Point periodStart = viewModel.TickToneToPoint(periodStartPos);
                Point periodEnd = viewModel.TickToneToPoint(periodEndPos);
                if (Math.Abs(mousePos.Y - periodEnd.Y) < viewModel.TrackHeight / 6) {
                    if (Math.Abs(mousePos.X - periodEnd.X) < 3) {
                        result.hit = true;
                        result.hitPeriod = true;
                    } else if (mousePos.X > periodStart.X && mousePos.X < periodEnd.X) {
                        result.hit = true;
                        result.hitShift = true;
                        result.initialShift = vibrato.Shift;
                    }
                }
                if (result.hit) {
                    result.note = ResolveMutableNote(note.Id);
                    result.NoteId = note.Id;
                    result.NoteDoc = note;
                    return result;
                }
            }
            return default;
        }

        public PhonemeHitInfo HitTestPhoneme(Point mousePos) {
            if (!TryGetOpenPart(out var doc, out var partDoc) || !viewModel.ShowPhoneme ||
                !AppSession.Current.WorkGraph.TryGetLivePhonemes(partDoc.Id, out var live) || live == null) {
                return default;
            }
            var timeAxis = doc.TimeAxis;
            var layout = GetLayout(doc, partDoc);
            if (layout == null) {
                return default;
            }
            PhonemeHitInfo result = default;
            result.point = mousePos;
            double leftTick = viewModel.TickOffset - 480;
            double rightTick = leftTick + viewModel.ViewportTicks + 480;
            bool IsNoteError(PhonemeDoc p) {
                if (layout != null && layout.TryGetEntry(p.NoteId, out var entry)) {
                    return entry.Error || entry.OverlapError;
                }
                return p.ParentOverlapError;
            }
            // Since handles are no longer needed in renderers that ignore envelopes, handle hit testing has been skipped (the line indicating the position can still be dragged).
            if (PhonemeUIRender.SupportsPhonemeEnvelope(partDoc.TrackNo)) {
                for (int i = 0; i < live.Phonemes.Length; i++) {
                    var phoneme = live.Phonemes[i];
                    double leftBound = timeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.Preutter) - partDoc.Position;
                    double rightBound = phoneme.Position + phoneme.Duration;
                    if (leftBound >= rightTick || rightBound <= leftTick || IsNoteError(phoneme) || phoneme.Envelope.IsDefault || phoneme.Envelope.Length < 5) {
                        continue;
                    }
                    // p0 Preutter
                    int p0Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.Envelope[0].X) - partDoc.Position;
                    double p0x = viewModel.TickToneToPoint(p0Tick, 0).X;
                    var point = new Point(p0x, 60 - phoneme.Envelope[0].Y * 0.24 - 1);
                    if (WithIn(point, mousePos, 3)) {
                        result.phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex);
                        result.PhonemeDoc = phoneme;
                        result.hit = true;
                        result.hitPreutter = true;
                        return result;
                    }
                    // p1 AttackTime
                    int p1Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.Envelope[1].X) - partDoc.Position;
                    double p1x = viewModel.TickToneToPoint(p1Tick, 0).X;
                    point = new Point(p1x, 60 - phoneme.Envelope[1].Y * 0.24);
                    if (WithIn(point, mousePos, 3)) {
                        result.phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex);
                        result.PhonemeDoc = phoneme;
                        result.hit = true;
                        result.hitAttackTime = true;
                        return result;
                    }
                    // p3 ReleaseTime
                    int p3Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.Envelope[3].X) - partDoc.Position;
                    double p3x = viewModel.TickToneToPoint(p3Tick, 0).X;
                    point = new Point(p3x, 60 - phoneme.Envelope[3].Y * 0.24);
                    if (WithIn(point, mousePos, 3)) {
                        result.phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex);
                        result.PhonemeDoc = phoneme;
                        result.hit = true;
                        result.hitReleaseTime = true;
                        return result;
                    }
                    // p4 Overlap
                    if (!phoneme.Adjacent) {
                        continue;
                    }
                    int p4Tick = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.Envelope[4].X) - partDoc.Position;
                    double p4x = viewModel.TickToneToPoint(p4Tick, 0).X;
                    point = new Point(p4x, 60 - phoneme.Envelope[4].Y * 0.24 - 1);
                    if (WithIn(point, mousePos, 3)) {
                        result.phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex);
                        result.PhonemeDoc = phoneme;
                        result.hit = true;
                        result.hitOverlap = true;
                        return result;
                    }
                }
            }
            for (int i = 0; i < live.Phonemes.Length; i++) {
                var phoneme = live.Phonemes[i];
                double leftBound = timeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.Preutter) - partDoc.Position;
                double rightBound = phoneme.Position + phoneme.Duration;
                if (leftBound >= rightTick || rightBound <= leftTick || IsNoteError(phoneme)) {
                    continue;
                }
                // Position
                var point = viewModel.TickToneToPoint(phoneme.Position, 0);
                if (Math.Abs(point.X - mousePos.X) < 3) {
                    result.phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex);
                    result.PhonemeDoc = phoneme;
                    result.hit = true;
                    result.hitPosition = true;
                    return result;
                }
            }
            for (int i = 0; i < live.Phonemes.Length; i++) {
                var phoneme = live.Phonemes[i];
                if (IsNoteError(phoneme)) {
                    continue;
                }
                var left = timeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.Preutter + (phoneme.Overlap / 2)) - partDoc.Position;
                var leftPoint = viewModel.TickToneToPoint(left, 0).X;
                var right = timeAxis.MsPosToTickPos(phoneme.PositionMs + phoneme.DurationMs - phoneme.TailIntrude + (phoneme.TailOverlap / 2)) - partDoc.Position;
                var rightPoint = viewModel.TickToneToPoint(right, 0).X;
                if (leftPoint <= mousePos.X && mousePos.X <= rightPoint && mousePos.Y >= 36) {
                    result.phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex);
                    result.PhonemeDoc = phoneme;
                    result.hit = true;
                    return result;
                }
            }
            return result;
        }

        public AliasHitInfo HitTestAlias(Point mousePos) {
            if (!TryGetOpenPart(out var doc, out var partDoc) || !viewModel.ShowPhoneme ||
                !AppSession.Current.WorkGraph.TryGetLivePhonemes(partDoc.Id, out var live) || live == null) {
                return default;
            }
            var layout = GetLayout(doc, partDoc);
            AliasHitInfo result = default;
            result.point = mousePos;
            double lastTextEndX = double.NegativeInfinity;
            bool raiseText = false;
            double leftTick = viewModel.TickOffset - 480;
            double rightTick = leftTick + viewModel.ViewportTicks + 480;
            string langCode = PhonemeUIRender.getLangCode(partDoc.TrackNo);
            for (int i = 0; i < live.Phonemes.Length; i++) {
                var phoneme = live.Phonemes[i];
                double leftBound = doc.TimeAxis.MsPosToTickPos(phoneme.PositionMs - phoneme.Preutter) - partDoc.Position;
                double rightBound = phoneme.Position + phoneme.Duration;
                if (leftBound >= rightTick || rightBound <= leftTick) {
                    continue;
                }
                if (layout != null && layout.TryGetEntry(phoneme.NoteId, out var entry) ? entry.OverlapError : phoneme.ParentOverlapError) {
                    continue;
                }
                // Mimicking the rendering logic of `PhonemeCanvas`. Might have a better solution.
                if (viewModel.TickWidth <= ViewConstants.PianoRollTickWidthShowDetails) {
                    continue;
                }
                string phonemeText = !string.IsNullOrEmpty(phoneme.PhonemeMapped) ? phoneme.PhonemeMapped : phoneme.Phoneme;
                if (string.IsNullOrEmpty(phonemeText)) {
                    continue;
                }
                (double textX, double textY, Size size, TextLayout textLayout)
                    = PhonemeUIRender.AliasPosition(viewModel, phoneme, langCode, ref lastTextEndX, ref raiseText);
                var rect = new Rect(new Point(textX - 2, textY + 1.5), size);
                if (rect.Contains(mousePos)) {
                    result.phoneme = ResolveMutablePhoneme(phoneme.NoteId, phoneme.PhonemeIndex);
                    result.PhonemeDoc = phoneme;
                    result.hit = true;
                    return result;
                }
            }
            return result;
        }

        private bool WithIn(Point p0, Point p1, double dist) {
            return Math.Abs(p0.X - p1.X) < dist && Math.Abs(p0.Y - p1.Y) < dist;
        }
    }
}
