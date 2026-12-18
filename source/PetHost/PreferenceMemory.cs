using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TiaAssistant.AddIn
{
    [System.Runtime.Serialization.DataContract]
    internal sealed class PreferenceItem
    {
        [System.Runtime.Serialization.DataMember(Name = "text")]
        public string Text { get; set; }

        [System.Runtime.Serialization.DataMember(Name = "created")]
        public string Created { get; set; }
    }

    /// <summary>
    /// User-confirmed preferences only, stored locally with DPAPI. Inspired by
    /// moepet's "candidate then review" memory flow, without copying its code.
    /// Project facts stay in ProjectNotes; this store crosses projects.
    /// </summary>
    internal static class PreferenceMemory
    {
        private const int MaxItems = 50;
        private const int MaxTextLength = 500;
        private const int MaxContextItems = 12;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TiaAssistant.PreferenceMemory.v1");
        private static readonly string[] Markers = { "以后", "下次", "每次", "记住", "不要再", "别再", "优先" };

        internal static string Normalize(string command)
        {
            var text = (command ?? string.Empty).Trim();
            if (text.StartsWith("／", StringComparison.Ordinal)) text = "/" + text.Substring(1);
            return text;
        }

        internal static bool Handles(string command)
        {
            var text = Normalize(command);
            return text == "/记忆" || text == "/记住" || text == "/忽略"
                || text.StartsWith("/记忆 ", StringComparison.Ordinal)
                || text.StartsWith("/记忆改 ", StringComparison.Ordinal)
                || text.StartsWith("/记住 ", StringComparison.Ordinal)
                || text.StartsWith("/忘记 ", StringComparison.Ordinal)
                || text == "/忘记";
        }

        internal static bool IsConfirmOnly(string command) => Normalize(command) == "/记住";
        internal static bool IsIgnore(string command) => Normalize(command) == "/忽略";

        internal static string ExtractCandidate(string text)
        {
            var candidate = (text ?? string.Empty).Trim();
            if (candidate.Length < 5 || candidate.Length > 240) return null;
            if (candidate.StartsWith("/", StringComparison.Ordinal)) return null;
            if (candidate.EndsWith("?", StringComparison.Ordinal) || candidate.EndsWith("？", StringComparison.Ordinal)) return null;
            for (var i = 0; i < Markers.Length; i++)
                if (candidate.IndexOf(Markers[i], StringComparison.OrdinalIgnoreCase) >= 0) return candidate;
            return null;
        }

        internal static string Execute(string root, string command)
        {
            var text = Normalize(command);
            if (!Handles(text)) throw new InvalidDataException("无法识别的记忆指令。");
            if (text == "/记忆")
            {
                var all = Load(root);
                if (all.Count == 0) return "还没有记住用户偏好。输入 /记住 内容（或 /记忆 内容）可保存一条经过确认的偏好。";
                var builder = new StringBuilder("已确认的用户偏好（共 ").Append(all.Count).AppendLine(" 条，仅本机加密存储）：");
                for (var i = 0; i < all.Count; i++)
                    builder.Append(i + 1).Append(". ").AppendLine(all[i].Text);
                builder.Append("输入 /记忆改 序号 新内容 修改，/忘记 序号 删除一条。");
                return builder.ToString();
            }

            if (text.StartsWith("/忘记", StringComparison.Ordinal))
            {
                var part = text.Length > 3 ? text.Substring(3).Trim() : string.Empty;
                int index;
                if (!int.TryParse(part, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out index) || index < 1)
                    throw new InvalidDataException("请输入要删除的序号，例如 /忘记 2。");
                var all = Load(root);
                if (index > all.Count) throw new InvalidDataException("没有第 " + index + " 条用户偏好。");
                all.RemoveAt(index - 1);
                Save(root, all);
                return "已删除第 " + index + " 条用户偏好。";
            }

            if (text.StartsWith("/记忆改 ", StringComparison.Ordinal))
            {
                var rest = text.Substring(4).Trim();
                var gap = rest.IndexOfAny(new[] { ' ', '　' });
                int index;
                if (gap <= 0 || !int.TryParse(rest.Substring(0, gap), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out index) || index < 1)
                    throw new InvalidDataException("请提供要修改的序号和新内容，例如 /记忆改 2 以后回答先给结论。");
                var editBody = rest.Substring(gap + 1).Trim();
                if (editBody.Length == 0) throw new InvalidDataException("新的偏好内容不能为空。");
                if (editBody.Length > MaxTextLength) throw new InvalidDataException("单条偏好最多 " + MaxTextLength + " 个字符。");
                var editItems = Load(root);
                if (index > editItems.Count) throw new InvalidDataException("没有第 " + index + " 条用户偏好。");
                for (var i = 0; i < editItems.Count; i++)
                    if (i != index - 1 && string.Equals(editItems[i].Text, editBody, StringComparison.OrdinalIgnoreCase))
                        return "这条偏好已经记住。";
                editItems[index - 1].Text = editBody;
                Save(root, editItems);
                return "已修改第 " + index + " 条用户偏好（仅本机加密存储）。";
            }

            if (text == "/记住")
                throw new InvalidDataException("请提供偏好内容，例如 /记住 以后先用中文说明再给修改预览。");
            var body = text.StartsWith("/记住 ", StringComparison.Ordinal)
                ? text.Substring(4)
                : text.StartsWith("/记忆 ", StringComparison.Ordinal) ? text.Substring(4) : null;
            if (body == null) throw new InvalidDataException("请使用 /记住 内容 或 /记忆 内容 保存偏好。");
            body = body.Trim();
            if (body.Length == 0) throw new InvalidDataException("偏好内容不能为空。");
            if (body.Length > MaxTextLength) throw new InvalidDataException("单条偏好最多 " + MaxTextLength + " 个字符。");
            var items = Load(root);
            for (var i = 0; i < items.Count; i++)
                if (string.Equals(items[i].Text, body, StringComparison.OrdinalIgnoreCase))
                    return "这条偏好已经记住。";
            if (items.Count >= MaxItems) throw new InvalidDataException("最多保存 " + MaxItems + " 条用户偏好，请先删除不用的条目。");
            items.Add(new PreferenceItem { Text = body, Created = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) });
            Save(root, items);
            return "已保存为用户偏好（仅本机加密，跨工程生效）。输入 /记忆 查看。";
        }

        internal static string BuildContext(string root)
        {
            try
            {
                var items = Load(root);
                if (items.Count == 0) return null;
                var start = Math.Max(0, items.Count - MaxContextItems);
                var builder = new StringBuilder();
                builder.AppendLine("[用户确认的偏好] 仅用于调整回答方式，不是工程事实；与本次用户要求冲突时以本次要求为准。");
                for (var i = start; i < items.Count; i++) builder.Append("- ").AppendLine(items[i].Text);
                return builder.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static List<PreferenceItem> Load(string root)
        {
            var path = FilePath(root);
            if (!File.Exists(path)) return new List<PreferenceItem>();
            try
            {
                if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
                var data = File.ReadAllBytes(path);
                var plain = ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
                var items = Json.Read<List<PreferenceItem>>(Encoding.UTF8.GetString(plain));
                return items ?? new List<PreferenceItem>();
            }
            catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is InvalidDataException)
            {
                throw new InvalidDataException("本机用户偏好无法读取，原文件已保留。", ex);
            }
        }

        private static void Save(string root, List<PreferenceItem> items)
        {
            var dir = Path.GetFullPath(string.IsNullOrWhiteSpace(root) ? "." : root);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "preferences.dat");
            var plain = Encoding.UTF8.GetBytes(Json.Write(items));
            var encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, encrypted);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        private static string FilePath(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidDataException("本机存储目录不可用。");
            return Path.Combine(Path.GetFullPath(root), "preferences.dat");
        }
    }
}
