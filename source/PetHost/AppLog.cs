using System;
using System.IO;
using System.Text;

namespace TiaAssistant.AddIn
{
    internal static class AppLog
    {
        private static readonly object SyncRoot = new object();
        private const long MaxBytes = 1024 * 1024;

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Error(string message, Exception ex)
        {
            Write("ERROR", ex == null ? message : message + " | " + ex);
        }

        private static void Write(string level, string message)
        {
            try
            {
                lock (SyncRoot)
                {
                    AppPaths.Ensure();
                    Roll();
                    File.AppendAllText(
                        AppPaths.LogFile,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + level + "] " + message + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch
            {
                // 日志失败不能影响主流程
            }
        }

        private static void Roll()
        {
            var file = new FileInfo(AppPaths.LogFile);
            if (!file.Exists || file.Length < MaxBytes)
            {
                return;
            }

            var backup = AppPaths.LogFile + ".1";
            if (File.Exists(backup))
            {
                File.Delete(backup);
            }

            File.Move(AppPaths.LogFile, backup);
        }
    }
}
