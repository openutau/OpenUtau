using System.IO;

namespace OpenUtau.Core.Api
{
    public class PhonemizerInstaller
    {
        public static void Install(string filePath) {
            string fileName = Path.GetFileName(filePath);
            string destName = Path.Combine(PathManager.Inst.PluginsPath, fileName);
            File.Copy(filePath, destName, true);
            DocManager.Inst.Post(new SingersChangedNotification());
            DocManager.Inst.Post(new ProgressBarNotification(0, $"Installed {fileName}"));
        }
    }
}