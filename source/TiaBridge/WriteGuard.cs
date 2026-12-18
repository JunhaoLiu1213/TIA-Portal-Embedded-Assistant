using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TiaAssistant.AddIn
{
    internal static class WriteGuard
    {
        public static string Folder(string root, string project, string plc, string block)
        {
            if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(plc) || string.IsNullOrWhiteSpace(block))
                throw new InvalidDataException("工程路径、PLC 或块名不完整。");
            var scope = Path.GetFullPath(project).ToUpperInvariant() + "\0" + plc + "\0" + block;
            using (var sha = SHA256.Create())
                return Path.Combine(root, "backup", BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(scope))).Replace("-", ""));
        }

        public static void Validate(string xml, string expected) => Parse(xml, expected);

        public static string Revision(string xml, string expected)
        {
            var block = Parse(xml, expected);
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(
                    block.ToString(SaveOptions.DisableFormatting)))).Replace("-", "");
        }

        public static FileInfo Latest(string dir)
        {
            if (!Directory.Exists(dir)) return null;
            return new DirectoryInfo(dir).GetFiles("*.xml")
                .Where(f => !f.Name.EndsWith(".pending.xml", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).FirstOrDefault();
        }

        private static XElement Parse(string xml, string expected)
        {
            var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using (var reader = XmlReader.Create(new StringReader(xml), options))
            {
                var root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
                if (root == null || root.Name.LocalName != "Document") throw new InvalidDataException("无效的块文档。");
                var targets = root.Elements().Where(e => e.Name.LocalName != "Engineering" && e.Name.LocalName != "DocumentInfo").ToArray();
                if (targets.Length != 1 || !targets[0].Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal))
                    throw new InvalidDataException("只能导入一个独立程序块。");
                var names = targets[0].Elements().Where(e => e.Name.LocalName == "AttributeList")
                    .Elements().Where(e => e.Name.LocalName == "Name").ToArray();
                if (names.Length != 1 || !string.Equals(names[0].Value, expected, StringComparison.Ordinal))
                    throw new InvalidDataException("XML 块名和目标不一致，已取消写入。");
                return targets[0];
            }
        }

        public static void RequireRevision(string xml, string name, string reviewed)
        {
            var current = xml == null ? "missing" : Revision(xml, name);
            if (!string.Equals(current, reviewed, StringComparison.Ordinal))
                throw new InvalidDataException("目标块在确认后发生变化，请重新读取并确认。");
        }

        public static string Backup(string dir, string name, Action<string> export, string reviewed = null)
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + "-" + Guid.NewGuid().ToString("N") + ".xml");
            var partial = path + ".pending.xml";
            export(partial);
            var xml = File.ReadAllText(partial);
            if (reviewed == null) Validate(xml, name);
            else RequireRevision(xml, name, reviewed);
            File.Move(partial, path);
            return path;
        }

        internal static string Capture(string dir, string name, Action<string> export)
        {
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".review.xml");
            try
            {
                export(temp);
                var xml = File.ReadAllText(temp);
                Validate(xml, name);
                return xml;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static int ImportChecked(string dir, string name, string xml, Func<FileInfo,int> import)
        {
            Validate(xml, name);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".import.xml");
            var bytes = new UTF8Encoding(false,true).GetBytes(xml);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes, 0, bytes.Length);
            try
            {
                using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (locked.Length != bytes.Length) throw new InvalidDataException("待导入文件长度不一致。");
                    var buffer = new byte[8192];
                    int offset = 0, count;
                    while ((count = locked.Read(buffer,0,buffer.Length)) > 0)
                        for (var i = 0; i < count; i++)
                            if (bytes[offset++] != buffer[i]) throw new InvalidDataException("待导入内容已改变。");
                    if (offset != bytes.Length) throw new EndOfStreamException();
                    return import(new FileInfo(path));
                }
            }
            finally
            {
                // Cleanup must not convert a successful import into a rollback.
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static bool RestoreVerified(string path, string name, string expected,
            Func<FileInfo,int> restore, Func<bool> compile, Action<string> export)
        {
            if (string.IsNullOrWhiteSpace(expected) || expected == "missing" || !File.Exists(path))
                return false;
            // Keep the checked backup open read-only until the importer finishes.
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(locked, Encoding.UTF8, true))
            {
                RequireRevision(reader.ReadToEnd(), name, expected);
                if (restore(new FileInfo(path)) != 1) return false;
            }
            if (!compile()) return false;
            var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)),
                Guid.NewGuid().ToString("N") + ".pending.xml");
            try
            {
                export(temp);
                return File.Exists(temp) && Revision(File.ReadAllText(temp), name) == expected;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public static bool Passed(int errors, string state)
        {
            return errors == 0 && (state == "Success" || state == "Warning" || state == "Information");
        }
    }
}
