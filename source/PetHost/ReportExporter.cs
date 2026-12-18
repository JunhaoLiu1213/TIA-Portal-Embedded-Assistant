using System;
using System.IO;
using System.Text;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// Saves a finished engineering-checkup report as a UTF-8 Markdown file
    /// under the local export directory. Report text is local only; nothing is
    /// uploaded here.
    /// </summary>
    internal static class ReportExporter
    {
        internal static string SaveCheckup(string root, string report, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(report)) return null;
            var directory = Path.Combine(root, "exports");
            Directory.CreateDirectory(directory);
            var baseName = "工程体检报告-" + now.ToString("yyyyMMdd-HHmmss");
            var path = Path.Combine(directory, baseName + ".md");
            var suffix = 2;
            while (File.Exists(path))
            {
                path = Path.Combine(directory, baseName + "-" + suffix + ".md");
                suffix++;
            }
            File.WriteAllText(path, report, new UTF8Encoding(false));
            return path;
        }
    }
}
