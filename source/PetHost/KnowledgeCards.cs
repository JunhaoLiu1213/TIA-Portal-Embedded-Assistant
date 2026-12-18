using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;

namespace TiaAssistant.AddIn
{
    [DataContract]
    internal sealed class KnowledgeCard
    {
        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "title")]
        public string Title { get; set; }

        [DataMember(Name = "source")]
        public string Source { get; set; }

        [DataMember(Name = "version")]
        public string Version { get; set; }

        [DataMember(Name = "chapter")]
        public string Chapter { get; set; }

        [DataMember(Name = "tags")]
        public List<string> Tags { get; set; }

        [DataMember(Name = "content")]
        public string Content { get; set; }
    }

    /// <summary>
    /// Small, versioned knowledge cards with a source and chapter, modelled on
    /// the SKILL.md layout from siemens/tia-portal-ai-extensions. Cards are
    /// matched locally; no project data is sent by this retrieval path.
    /// </summary>
    internal static class KnowledgeCards
    {
        private static readonly Lazy<List<KnowledgeCard>> Defaults =
            new Lazy<List<KnowledgeCard>>(LoadAll);

        internal static IList<KnowledgeCard> Match(string query)
        {
            return Match(query, Defaults.Value, 2);
        }

        internal static IList<KnowledgeCard> Match(string query, IEnumerable<KnowledgeCard> cards, int limit)
        {
            var text = (query ?? string.Empty).Trim();
            var results = new List<KeyValuePair<int, KnowledgeCard>>();
            if (text.Length == 0 || cards == null) return new List<KnowledgeCard>();

            foreach (var card in cards)
            {
                if (card == null || string.IsNullOrWhiteSpace(card.Content)) continue;
                var score = 0;
                if (card.Tags != null)
                {
                    foreach (var tag in card.Tags)
                    {
                        if (string.IsNullOrWhiteSpace(tag)) continue;
                        if (text.IndexOf(tag.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) score += 3;
                    }
                }
                if (!string.IsNullOrWhiteSpace(card.Title)
                    && text.IndexOf(card.Title.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) score += 4;
                if (score > 0) results.Add(new KeyValuePair<int, KnowledgeCard>(score, card));
            }

            return results
                .OrderByDescending(x => x.Key)
                .ThenBy(x => x.Value.Id, StringComparer.Ordinal)
                .Take(limit)
                .Select(x => x.Value)
                .ToList();
        }

        internal static List<KnowledgeCard> Parse(string json)
        {
            try { return Json.Read<List<KnowledgeCard>>(json) ?? new List<KnowledgeCard>(); }
            catch (Exception) { return new List<KnowledgeCard>(); }
        }

        internal static string BuildContext(IList<KnowledgeCard> cards)
        {
            if (cards == null || cards.Count == 0) return null;
            var builder = new StringBuilder();
            builder.AppendLine("[本机知识卡] 仅在和问题相关时使用；采用时标注资料名、来源、版本和章节。资料没有覆盖就明确说明，不得编造出处。");
            for (var i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                builder.Append("[资料").Append(i + 1).Append("] ").AppendLine(card.Title);
                builder.Append("来源：").Append(card.Source).Append("；适用：").Append(card.Version)
                    .Append("；章节：").AppendLine(card.Chapter);
                builder.AppendLine(card.Content);
                builder.AppendLine();
            }
            return builder.ToString();
        }

        internal static string CitationText(IList<KnowledgeCard> cards)
        {
            if (cards == null || cards.Count == 0) return null;
            var items = new List<string>();
            foreach (var card in cards)
                items.Add(card.Title + "（" + card.Source + " · " + card.Version + " · " + card.Chapter + "）");
            return "本机资料命中：" + string.Join("；", items.ToArray());
        }

        /// <summary>
        /// Add or replace cards from %APPDATA%\TiaAssistant\knowledge\*.json.
        /// A card may be updated by keeping the same id; restart to reload.
        /// </summary>
        internal static List<KnowledgeCard> MergeDirectory(List<KnowledgeCard> cards, string directory)
        {
            if (cards == null) cards = new List<KnowledgeCard>();
            try
            {
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return cards;
                foreach (var file in Directory.GetFiles(directory, "*.json"))
                {
                    try
                    {
                        foreach (var card in Parse(File.ReadAllText(file, Encoding.UTF8)))
                        {
                            if (card == null || string.IsNullOrWhiteSpace(card.Id)
                                || string.IsNullOrWhiteSpace(card.Content)) continue;
                            cards.RemoveAll(c => c != null
                                && string.Equals(c.Id, card.Id, StringComparison.OrdinalIgnoreCase));
                            cards.Add(card);
                        }
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return cards;
        }

        private static List<KnowledgeCard> LoadAll()
        {
            return MergeDirectory(LoadEmbedded(), Path.Combine(AppPaths.Dir, "knowledge"));
        }

        private static List<KnowledgeCard> LoadEmbedded()
        {
            try
            {
                var assembly = typeof(KnowledgeCards).Assembly;
                var name = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("knowledge.json", StringComparison.OrdinalIgnoreCase));
                if (name == null) return new List<KnowledgeCard>();
                using (var stream = assembly.GetManifestResourceStream(name))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return Parse(reader.ReadToEnd());
            }
            catch (Exception)
            {
                return new List<KnowledgeCard>();
            }
        }
    }
}
