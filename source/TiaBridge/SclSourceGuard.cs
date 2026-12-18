using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    /// <summary>校验通过、可用于 Openness ExternalSource 的单块 SCL 源码。</summary>
    internal sealed class SclSourceInfo
    {
        public string Name { get; set; }

        /// <summary>FB 或 FC。</summary>
        public string Kind { get; set; }

        /// <summary>去除首尾空白后的完整源码（预览、哈希和落盘都用这一份）。</summary>
        public string Source { get; set; }

        public string Sha256 { get; set; }
    }

    /// <summary>
    /// write_scl_source 的输入闸门。模型只能显式给出整份 SCL 源码文本，
    /// 这里拒绝多块、非 FC/FB、块名不符、控制字符、过长或无效 Unicode 的输入。
    /// 落盘时用 UTF-8 BOM（TIA ExternalSource 实测需要 BOM），并强制 ASCII 临时路径
    /// ——中文路径会让 CreateFromFile 抛出误导性的 "method is not supported by the current version"。
    /// </summary>
    internal static class SclSourceGuard
    {
        internal const int MinChars = 30;
        internal const int MaxChars = 40000;
        internal const int MaxNameChars = 128;

        private static readonly Regex HeaderLine = new Regex(
            "^[ \\t]*(?<kw>FUNCTION_BLOCK|FUNCTION)[ \\t]+(?:\"(?<quoted>[^\"\\r\\n]+)\"|(?<bare>[A-Za-z_][A-Za-z0-9_]*))(?=[ \\t\\r\\n:])",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex AnyBlockDecl = new Regex(
            "^[ \\t]*(FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE|VAR_GLOBAL)\\b",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex BeginLine = new Regex(
            "^[ \\t]*BEGIN\\b", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex EndFb = new Regex(
            "^[ \\t]*END_FUNCTION_BLOCK\\b", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex EndFc = new Regex(
            "^[ \\t]*END_FUNCTION\\b", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static SclSourceInfo Validate(BridgeRequestData data)
        {
            if (data == null) throw new InvalidDataException("缺少 SCL 写入参数。");
            var name = (data.Block ?? string.Empty).Trim();
            ValidateName(name);
            var text = data.Source;
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("必须显式提供完整的 SCL 源码（source），不接受文件路径或空源码。");
            if (text.Length > MaxChars)
                throw new InvalidDataException("SCL 源码过长：最多 " + MaxChars + " 字符，当前 " + text.Length + " 字符。");
            text = text.Trim();
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1).Trim();
            if (text.Length < MinChars)
                throw new InvalidDataException("SCL 源码过短或不完整（至少 " + MinChars + " 字符）。");

            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                if (ch == '\0' || (char.IsControl(ch) && ch != '\r' && ch != '\n' && ch != '\t'))
                    throw new InvalidDataException("SCL 源码包含不允许的控制字符（位置 " + i + "）。");
            }

            try
            {
                new UTF8Encoding(false, true).GetBytes(text);
            }
            catch (EncoderFallbackException)
            {
                throw new InvalidDataException("SCL 源码不是有效的 Unicode 文本，无法按 UTF-8 写入。");
            }

            var headers = HeaderLine.Matches(text);
            if (headers.Count != 1)
                throw new InvalidDataException("一次只能写入一个 SCL 块：源码需要且只能有一个 FUNCTION / FUNCTION_BLOCK 声明行（找到 "
                                               + headers.Count + " 个）。多块源码、DB/UDT/OB 暂不支持。");

            var decls = AnyBlockDecl.Matches(text);
            if (decls.Count != 1)
                throw new InvalidDataException("SCL 源码只能声明一个 FC 或 FB 块（检测到 " + decls.Count
                                               + " 个块/全局声明）。DB、UDT、OB 或多块源码请拆开，本工具不支持。");

            var header = headers[0];
            var declared = header.Groups["quoted"].Success
                ? header.Groups["quoted"].Value
                : header.Groups["bare"].Value;
            var kind = string.Equals(header.Groups["kw"].Value, "FUNCTION_BLOCK", StringComparison.OrdinalIgnoreCase)
                ? "FB"
                : "FC";
            if (!string.Equals(declared, name, StringComparison.Ordinal))
                throw new InvalidDataException("源码声明的块名 \"" + declared + "\" 与目标块 \"" + name
                                               + "\" 不一致（区分大小写），已拒绝。block 必须与源码里的名字完全相同。");

            if (!BeginLine.IsMatch(text))
                throw new InvalidDataException("SCL 源码缺少 BEGIN 行。");
            var terminator = kind == "FB" ? EndFb : EndFc;
            if (!terminator.IsMatch(text))
                throw new InvalidDataException("SCL 源码缺少 " + (kind == "FB" ? "END_FUNCTION_BLOCK" : "END_FUNCTION")
                                               + " 结束行，源码不完整。");

            return new SclSourceInfo
            {
                Name = name,
                Kind = kind,
                Source = text,
                Sha256 = Hash(text)
            };
        }

        internal static void ValidateName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("必须提供目标块名。");
            if (name.Length > MaxNameChars)
                throw new InvalidDataException("块名过长：最多 " + MaxNameChars + " 字符。");
            if (name.Length == 0 || name != name.Trim())
                throw new InvalidDataException("块名首尾不能有空白。");
            foreach (var ch in name)
            {
                if (char.IsControl(ch) || ch == '"' || ch == '/' || ch == '\\' || ch == ':' || ch == '*'
                    || ch == '?' || ch == '<' || ch == '>' || ch == '|')
                    throw new InvalidDataException("块名包含不允许的字符：" + ch);
            }
            if (name == "." || name == "..")
                throw new InvalidDataException("块名无效。");
        }

        internal static string Hash(string text)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty);
            }
        }

        internal static string Preview(SclSourceInfo info, bool exists)
        {
            var builder = new StringBuilder();
            builder.AppendLine("源码 SHA256  " + info.Sha256);
            builder.AppendLine("块类型  " + info.Kind + " · SCL（外部源生成，单块）");
            builder.AppendLine(exists
                ? "目标已存在：确认后先备份旧块并删除，再由外部源生成替换；编译失败自动恢复旧块。"
                : "目标是新块：确认后由外部源生成；编译失败自动删除。");
            builder.AppendLine("完整 SCL 源码（" + info.Source.Length + " 字符）：");
            builder.AppendLine("```scl");
            builder.AppendLine(info.Source);
            builder.AppendLine("```");
            return builder.ToString();
        }

        /// <summary>按 ASCII 优先级选临时目录；TIA ExternalSource 不接受非 ASCII 路径。</summary>
        internal static string FindAsciiTempDirectory()
        {
            var candidates = new List<string>();
            try { candidates.Add(Path.Combine(AppPaths.Dir, "scl-temp")); } catch { }
            candidates.Add(Path.GetTempPath());
            try
            {
                candidates.Add(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TiaAssistant", "scl-temp"));
            }
            catch { }
            candidates.Add(@"C:\Windows\Temp\TiaAssistant-scl");
            foreach (var candidate in candidates)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(candidate)) continue;
                    var full = Path.GetFullPath(candidate);
                    if (!IsAscii(full)) continue;
                    Directory.CreateDirectory(full);
                    return full;
                }
                catch { }
            }

            throw new InvalidOperationException("找不到可写的纯 ASCII 临时目录，无法调用 TIA ExternalSource。");
        }

        /// <summary>写入带 UTF-8 BOM 的 .scl 临时文件，返回绝对 ASCII 路径。调用方负责删除。</summary>
        internal static string WriteTempFile(string source)
        {
            var dir = FindAsciiTempDirectory();
            var path = Path.Combine(dir, "scl-" + Guid.NewGuid().ToString("N") + ".scl");
            File.WriteAllText(path, source, new UTF8Encoding(true, true));
            return path;
        }

        internal static void DeleteFileQuietly(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }

        internal static bool IsAscii(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (var i = 0; i < value.Length; i++)
                if (value[i] > 0x7F) return false;
            return true;
        }
    }
}
