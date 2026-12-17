using Avalonia;
using Avalonia.Media.TextFormatting;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Controls {
    static class PhonemeUIRender {
        public static bool SupportsPhonemeEnvelope(int trackNo) {
            var trackDoc = DocManager.Inst.ProjectDoc.GetTrackByNo(trackNo);
            if (trackDoc == null) {
                return true;
            }
            var rendererName = trackDoc.RendererSettings.Renderer;
            if (string.IsNullOrEmpty(rendererName) &&
                !string.IsNullOrEmpty(trackDoc.SingerId) &&
                Core.Execution.AppSession.Current.Singers.TryGet(trackDoc.SingerId, out var singerSnap)) {
                rendererName = Core.Render.Renderers.GetDefaultRenderer(singerSnap.SingerType);
            }
            return (string.IsNullOrEmpty(rendererName) ? null : Core.Render.Renderers.GetOrCreate(rendererName))?.SupportsPhonemeEnvelope ?? true;
        }

        public static string getLangCode(int trackNo) {
            var tracks = DocManager.Inst.Project.tracks;
            if (trackNo < 0 || trackNo >= tracks.Count) {
                return "";
            }
            var track = tracks[trackNo];
            string langCode = "";
            if (track.Phonemizer is DiffSingerG2pPhonemizer g2pPhonemizer) {
                langCode = g2pPhonemizer.GetLangCode();
            } else if (track.Phonemizer is DiffSingerBasePhonemizer basePhonemizer) {
                langCode = basePhonemizer.GetLangCode();
            }
            return langCode;
        }
        //Calculates the position of a phoneme alias on a piano roll view, 
        //considering factors like tick width, phoneme text, and text layout. 
        //It returns the x-coordinate and text y-coordinate of the alias
        public static (double textX, double textY, Size size, TextLayout textLayout)
            AliasPosition(NotesViewModel viewModel, UPhoneme phoneme, string? langCode, ref double lastTextEndX, ref bool raiseText) {
            return AliasPosition(
                viewModel,
                phoneme.position,
                phoneme.phoneme,
                phoneme.phonemeMapped,
                phoneme.phoneme != phoneme.rawPhoneme,
                langCode,
                ref lastTextEndX,
                ref raiseText);
        }

        public static (double textX, double textY, Size size, TextLayout textLayout)
            AliasPosition(NotesViewModel viewModel, Core.WorkGraph.PhonemeDoc phoneme, string? langCode, ref double lastTextEndX, ref bool raiseText) {
            return AliasPosition(
                viewModel,
                phoneme.Position,
                phoneme.Phoneme,
                phoneme.PhonemeMapped,
                phoneme.IsOverridden,
                langCode,
                ref lastTextEndX,
                ref raiseText);
        }

        private static (double textX, double textY, Size size, TextLayout textLayout)
            AliasPosition(
                NotesViewModel viewModel,
                int position,
                string phoneme,
                string phonemeMapped,
                bool bold,
                string? langCode,
                ref double lastTextEndX,
                ref bool raiseText) {
            string phonemeText = !string.IsNullOrEmpty(phonemeMapped) ? phonemeMapped : phoneme;
            if (Preferences.Default.DiffSingerLangCodeHide && !string.IsNullOrEmpty(langCode) && phonemeText.StartsWith(langCode + "/")) {
                phonemeText = phonemeText.Substring(langCode.Length + 1);
            }
            var x = viewModel.TickToneToPoint(position, 0).X;
            var textLayout = TextLayoutCache.Get(phonemeText, ThemeManager.ForegroundBrush!, 12, bold,
                useUiFont: Preferences.Default.UseUiFontForNotes);
            if (x < lastTextEndX) {
                raiseText = !raiseText;
            } else {
                raiseText = false;
            }
            double textY = raiseText ? 2 : 18;
            var size = new Size(textLayout.Width + 4, textLayout.Height - 2);
            lastTextEndX = x + size.Width;
            return (x, textY, size, textLayout);
        }
    }
}
