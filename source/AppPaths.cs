using System;
using System.IO;

namespace TiaAssistant.AddIn
{
    internal static class AppPaths
    {
        public static string Dir
        {
            get
            {
                return Environment.GetEnvironmentVariable("HM_EMBEDDED_DATA") ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "TiaAssistant");
            }
        }

        public static string AgentsFile => Path.Combine(Dir, "agents.json");

        public static string LegacyConfigFile => Path.Combine(Dir, "ai-config.json");

        public static string PetPosFile => Path.Combine(Dir, "pet-pos.txt");

        public static string LogFile => Path.Combine(Dir, "assistant.log");

        public static string ExportDir => Path.Combine(Dir, "exports");

        public static string SnapshotDir => Path.Combine(Dir, "snapshot");

        public static void Ensure()
        {
            Directory.CreateDirectory(Dir);
        }
    }
}
