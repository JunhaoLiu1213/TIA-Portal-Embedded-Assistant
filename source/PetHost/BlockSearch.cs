using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    internal static class BlockSearch
    {
        private const int MaxResults = 12;

        private sealed class BlockEntry
        {
            internal string Plc;
            internal string Number;
            internal string Name;
            internal string Type;
            internal string Language;
            internal string Alias;
            internal int Order;
        }

        private sealed class RankedEntry
        {
            internal BlockEntry Entry;
            internal int Tier;
            internal bool FullExact;
            internal int NameExactHits;
            internal int ExactHits;
            internal int PrefixHits;
            internal int SubstringHits;
        }

        private static readonly Regex HeaderPattern = new Regex(
            @"^\s*PLC\s*\d*\s*[：:]\s*(?<name>.+?)\s*(?:\s*[，,]?\s*共\s*\d+\s*个块)?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex BlockPattern = new Regex(
            @"^\s*[-－]\s*(?<number>\d+)\s+(?<name>.+?)\s*\[(?<type>[^\[\]/]+)/(?<lang>[^\[\]]+)\]\s*(?:\(未编译\))?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal sealed class Choice
        {
            internal string Plc;
            internal string Name;
        }

        internal static string Find(string listing, string query)
        {
            return Describe(listing, query, null);
        }

        internal static string Describe(string listing, string query, List<Choice> choices)
        {
            choices?.Clear();
            var input = query ?? string.Empty;
            if (input.Length > 128) return "请将关键词缩短至128个字符以内。";
            var tokens = input.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return "查询为空：请输入程序块名称或 FC2 之类的块类型和编号。";
            }

            var entries = Parse(listing);
            if (entries.Count == 0)
            {
                return "没有找到匹配的程序块。";
            }

            var phrase = string.Join(" ", tokens);
            var ranked = new List<RankedEntry>();
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var matched = true;
                var tier = 0;
                var nameExactHits = 0;
                var exactHits = 0;
                var prefixHits = 0;
                var substringHits = 0;

                for (var t = 0; t < tokens.Length; t++)
                {
                    var token = tokens[t];
                    var nameExact = string.Equals(entry.Name, token, StringComparison.OrdinalIgnoreCase);
                    var aliasExact = entry.Alias != null
                        && string.Equals(entry.Alias, token, StringComparison.OrdinalIgnoreCase);
                    int tokenTier;
                    if (nameExact || aliasExact)
                    {
                        tokenTier = 0;
                        exactHits++;
                        if (nameExact) nameExactHits++;
                    }
                    else if (entry.Name.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    {
                        tokenTier = 1;
                        prefixHits++;
                    }
                    else if (entry.Name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0
                        || string.Equals(entry.Plc, token, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry.Type, token, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry.Language, token, StringComparison.OrdinalIgnoreCase))
                    {
                        tokenTier = 2;
                        substringHits++;
                    }
                    else
                    {
                        matched = false;
                        break;
                    }

                    if (tokenTier > tier) tier = tokenTier;
                }

                if (!matched) continue;

                var fullExact = string.Equals(entry.Name, phrase, StringComparison.OrdinalIgnoreCase);
                if (fullExact)
                {
                    tier = 0;
                }
                else if (entry.Name.StartsWith(phrase, StringComparison.OrdinalIgnoreCase) && tier > 1)
                {
                    tier = 1;
                }

                ranked.Add(new RankedEntry
                {
                    Entry = entry,
                    Tier = tier,
                    FullExact = fullExact,
                    NameExactHits = nameExactHits,
                    ExactHits = exactHits,
                    PrefixHits = prefixHits,
                    SubstringHits = substringHits
                });
            }

            if (ranked.Count == 0)
            {
                return "没有找到匹配的程序块。";
            }

            ranked.Sort(delegate(RankedEntry left, RankedEntry right)
            {
                var compare = left.Tier.CompareTo(right.Tier);
                if (compare != 0) return compare;
                compare = right.FullExact.CompareTo(left.FullExact);
                if (compare != 0) return compare;
                compare = right.NameExactHits.CompareTo(left.NameExactHits);
                if (compare != 0) return compare;
                compare = right.ExactHits.CompareTo(left.ExactHits);
                if (compare != 0) return compare;
                compare = right.PrefixHits.CompareTo(left.PrefixHits);
                if (compare != 0) return compare;
                compare = right.SubstringHits.CompareTo(left.SubstringHits);
                if (compare != 0) return compare;
                return left.Entry.Order.CompareTo(right.Entry.Order);
            });

            var builder = new StringBuilder();
            if (ranked.Count > MaxResults)
            {
                builder.Append("共找到 ").Append(ranked.Count).Append(" 个匹配块，显示前 ")
                    .Append(MaxResults).Append(" 个：");
            }
            else
            {
                builder.Append("共找到 ").Append(ranked.Count).Append(" 个匹配块：");
            }

            var shown = Math.Min(ranked.Count, MaxResults);
            for (var i = 0; i < shown; i++)
            {
                var entry = ranked[i].Entry;
                choices?.Add(new Choice { Plc = entry.Plc, Name = entry.Name });
                builder.AppendLine();
                builder.Append(i + 1).Append(". PLC：").Append(entry.Plc)
                    .Append("  - ").Append(entry.Number).Append(' ').Append(entry.Name)
                    .Append("  [").Append(entry.Type).Append('/').Append(entry.Language).Append(']');
            }

            return builder.ToString();
        }

        private static List<BlockEntry> Parse(string listing)
        {
            var entries = new List<BlockEntry>();
            if (string.IsNullOrEmpty(listing)) return entries;

            var lines = listing.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            string plc = null;
            var order = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim().TrimStart('\uFEFF');
                if (line.Length == 0) continue;

                var header = HeaderPattern.Match(line);
                if (header.Success)
                {
                    plc = header.Groups["name"].Value.Trim();
                    if (plc.Length == 0) plc = null;
                    continue;
                }

                if (plc == null) continue;
                var block = BlockPattern.Match(line);
                if (!block.Success) continue;

                var name = block.Groups["name"].Value.Trim();
                if (name.Length == 0) continue;
                var type = block.Groups["type"].Value.Trim();
                var language = block.Groups["lang"].Value.Trim();
                var number = block.Groups["number"].Value.Trim();
                var alias = (string)null;
                int numberValue;
                if (type.Length > 0 && int.TryParse(number, NumberStyles.None,
                    CultureInfo.InvariantCulture, out numberValue))
                {
                    var kind = type.Equals("GlobalDB", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("InstanceDB", StringComparison.OrdinalIgnoreCase) ? "DB" : type;
                    alias = kind.ToUpperInvariant() + numberValue.ToString(CultureInfo.InvariantCulture);
                }

                entries.Add(new BlockEntry
                {
                    Plc = plc,
                    Number = number,
                    Name = name,
                    Type = type,
                    Language = language,
                    Alias = alias,
                    Order = order++
                });
            }

            return entries;
        }
    }
}
