using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TiaAssistant.AddIn
{
    internal static class ProjectNotes
    {
        // Normalize only the command prefix. Never transform the private note body.
        private static readonly System.Text.RegularExpressions.Regex Prefix =
            new System.Text.RegularExpressions.Regex(@"\A[\s\p{Cf}]*[/／][\s\p{Cf}]*[笔筆][\s\p{Cf}]*([记記纪计])[\p{Cf}]*");

        internal static bool Handles(string text) => Prefix.IsMatch(text ?? "");

        private static string Normalize(string text)
        {
            var match = Prefix.Match(text);
            if (!match.Success || "记記".IndexOf(match.Groups[1].Value, StringComparison.Ordinal) < 0)
                throw new InvalidDataException("疑似笔记命令拼写错误，未发送也未保存。请使用 /笔记。");
            return "/笔记" + text.Substring(match.Length).TrimEnd();
        }

        internal static string Execute(string root, string key, string command)
        {
            if (!Handles(command) || string.IsNullOrWhiteSpace(key))
                throw new InvalidDataException("请先确认工程。");
            byte[] entropy;
            try { entropy = Convert.FromBase64String(key); }
            catch (FormatException) { throw new InvalidDataException("工程标识无效。"); }
            if (entropy.Length != 32) throw new InvalidDataException("工程标识无效。");
            var dir = Path.Combine(root, "notes", BitConverter.ToString(entropy).Replace("-", ""));
            var input = Normalize(command);
            var search = input.StartsWith("/笔记?", StringComparison.Ordinal) || input.StartsWith("/笔记？", StringComparison.Ordinal);
            var query = search ? input.Substring(4).Trim() : "";
            if (search && query.Length == 0) throw new InvalidDataException("请输入搜索词，例如 /笔记?计时。");
            if (search || input == "/笔记" || input.StartsWith("/笔记:", StringComparison.Ordinal)
                || input.StartsWith("/笔记：", StringComparison.Ordinal))
            {
                int page = 1;
                if (!search && input.Length > 3 && (!int.TryParse(input.Substring(4).Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out page) || page < 1))
                    throw new InvalidDataException("页码应为正整数，例如 /笔记:2。");
                var files = Directory.Exists(dir) ? Directory.GetFiles(dir,"*.note") : new string[0];
                if (files.Length == 0) return "本工程暂无笔记。输入 /笔记 空格 内容，可加密保存在本机。";
                var pages = (files.Length - 1) / 5 + 1;
                if (page > pages) throw new InvalidDataException("本工程笔记共 " + pages + " 页。");
                int hits = 0, skipped = 0;
                var result = new StringBuilder(search ? "本机笔记搜索 · 最近 " + Math.Min(100, files.Length) + " 条范围内，最多显示 5 条"
                    : "本机工程笔记 · 第 " + page + "/" + pages + " 页");
                foreach (var path in files.OrderByDescending(x => x,StringComparer.Ordinal).Skip((page-1)*5).Take(search ? 100 : 5))
                {
                    try
                    {
                        using (var stream = File.OpenRead(path))
                        {
                            if (stream.Length < 1 || stream.Length > 16384) throw new InvalidDataException();
                            var data = new byte[(int)stream.Length];
                            int offset = 0;
                            while (offset < data.Length)
                            {
                                int read = stream.Read(data, offset, data.Length-offset);
                                if (read == 0) throw new EndOfStreamException();
                                offset += read;
                            }
                            var bytes = ProtectedData.Unprotect(data,entropy,DataProtectionScope.CurrentUser);
                            var bodyText = Encoding.UTF8.GetString(bytes);
                            if (search && bodyText.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                            result.AppendLine().Append("• ").Append(bodyText);
                            if (++hits == 5) break;
                        }
                    }
                    catch(Exception ex) when (ex is CryptographicException || ex is IOException ||
                        ex is InvalidDataException || ex is UnauthorizedAccessException)
                    {
                        if (search) skipped++;
                        else result.AppendLine().Append("• 此条笔记无法读取，原文件已保留。");
                    }
                }
                if (search)
                {
                    if (hits == 0) result.AppendLine().Append("未找到匹配笔记。");
                    if (skipped > 0) result.AppendLine().Append("已跳过 " + skipped + " 条无法读取的笔记。");
                    return result.ToString();
                }
                if (page < pages) result.AppendLine().Append("下一页  /笔记:").Append(page+1);
                return result.ToString();
            }
            if (!char.IsWhiteSpace(input[3])) throw new InvalidDataException("输入 /笔记 查看，或 /笔记 空格 内容 追加一条。");
            var body = input.Substring(3).Trim();
            if (body.Length > 1000) throw new InvalidDataException("单条笔记最多 1000 个字符。");
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(body),entropy,DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(dir);
            var pathBase = Path.Combine(dir,DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(pathBase+".tmp",encrypted);
            File.Move(pathBase+".tmp",pathBase+".note");
            return "已加密保存到本机当前工程笔记。输入 /笔记 查看最近 5 条。";
        }
    }
}
