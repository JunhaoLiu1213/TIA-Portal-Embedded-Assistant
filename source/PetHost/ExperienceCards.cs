using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;

namespace TiaAssistant.AddIn
{
    [DataContract]
    internal sealed class ExperienceCard
    {
        [DataMember(Name = "time")]
        public string Time { get; set; }

        [DataMember(Name = "kind")]
        public string Kind { get; set; }

        [DataMember(Name = "request")]
        public string Request { get; set; }

        [DataMember(Name = "summary")]
        public string Summary { get; set; }

        [DataMember(Name = "result")]
        public string Result { get; set; }
    }

    /// <summary>
    /// Local, project-scoped "experience card / mistake book". A card is written
    /// after a turn that actually attempted a write (confirmed, skipped, rolled
    /// back and uncertain all count). It never calls Kcmem, is never uploaded on
    /// its own, and stays readable/deletable by the user on this machine.
    /// </summary>
    internal static class ExperienceCards
    {
        internal static bool Handles(string text)
        {
            var t = (text ?? string.Empty).Trim();
            return t == "/经验" || t == "／经验" || t == "/经验卡" || t == "／经验卡";
        }

        private static string Folder(string root, string key)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("请先确认当前工程。");
            var bytes = Convert.FromBase64String(key);
            if (bytes.Length != 32) throw new InvalidDataException("工程标识无效。");
            return Path.Combine(root, "experience", BitConverter.ToString(bytes).Replace("-", ""));
        }

        internal static string View(string root, string key, int take = 5)
        {
            try
            {
                var file = Path.Combine(Folder(root, key), "cards.jsonl");
                if (!File.Exists(file)) return "本工程暂无经验卡。做一次会写入工程的操作（成功或回滚）后会自动生成。";
                var cards = new List<ExperienceCard>();
                foreach (var line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try { var card = Json.Read<ExperienceCard>(line); if (card != null) cards.Add(card); } catch { }
                }
                if (cards.Count == 0) return "本工程暂无经验卡。做一次会写入工程的操作（成功或回滚）后会自动生成。";
                var shown = cards.Skip(Math.Max(0, cards.Count - take)).ToList();
                var sb = new StringBuilder("本机工程经验卡 / 错题本 · 最近 " + shown.Count + "/" + cards.Count + " 条（只存本机）");
                foreach (var card in shown)
                {
                    sb.AppendLine().Append("• ").Append(card.Time).Append("  ")
                        .AppendLine(card.Kind == "错题" ? "【错题卡】" : "【经验卡】")
                        .Append("  请求：").AppendLine(card.Request ?? "")
                        .Append("  ").AppendLine(card.Summary ?? "");
                    if (!string.IsNullOrWhiteSpace(card.Result))
                        sb.Append("  结果：").AppendLine(card.Result);
                }
                return sb.ToString();
            }
            catch (InvalidDataException ex)
            {
                return ex.Message;
            }
        }

        internal static void Record(string root, string key, string request, ToolReceipt receipt, string result)
        {
            if (receipt == null) return;
            if (receipt.Confirmed + receipt.Reverted + receipt.Skipped + receipt.Unconfirmed <= 0) return;
            if (string.IsNullOrWhiteSpace(key)) return;
            var folder = Folder(root, key);
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "cards.jsonl");
            var card = new ExperienceCard
            {
                Time = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
                Kind = (receipt.HasIssue || receipt.Uncertain) ? "错题" : "经验",
                Request = Clip(OneLine(request), 240),
                Summary = receipt.Summary(),
                Result = Clip(OneLine(result), 500)
            };
            var all = new List<string>();
            if (File.Exists(file)) all.AddRange(File.ReadAllLines(file, Encoding.UTF8).Where(x => !string.IsNullOrWhiteSpace(x)));
            all.Add(Json.Write(card));
            if (all.Count > 50) all = all.Skip(all.Count - 50).ToList();
            File.WriteAllLines(file, all.ToArray(), new UTF8Encoding(false));
        }

        private static string OneLine(string text)
        {
            return (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private static string Clip(string value, int max)
        {
            value = value ?? string.Empty;
            return value.Length <= max ? value : value.Substring(0, max) + "…";
        }
    }
}
