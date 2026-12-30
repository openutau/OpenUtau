using System.IO;
using OpenUtau.Core;

namespace Classic {
    public enum ExeType { resampler, wavtool }
    public class ExeInstaller {
        public static void Install(string filePath, ExeType exeType) {
            string fileName = Path.GetFileName(filePath);

            string destPath = exeType == ExeType.wavtool
                ? PathManager.Inst.WavtoolsPath
                : PathManager.Inst.ResamplersInstallPath;
            string destName = Path.Combine(destPath, fileName);
            File.Copy(filePath, destName, true);

            DocManager.Inst.Post(new SingersChangedNotification());
            DocManager.Inst.Post(new ProgressBarNotification(0, $"Installed {fileName}"));
        }
    }
}
