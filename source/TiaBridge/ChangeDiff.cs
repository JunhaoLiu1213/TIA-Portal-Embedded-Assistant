using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 审批预览用的“修改前 / 修改后”结构化对比。只读取内存里的 XML / 源码，不参与
    /// ticket 快照，也不改写任何请求数据；异常由调用方通过 SafeBuild 降级为完整预览。
    /// </summary>
    internal static class ChangeDiff
    {
        internal const string Fallback = "（无法生成对比，以下为完整预览）";
        private const int MaxDetailLinesPerNetwork = 24;
        private const int MaxLineDiffOutput = 90;
        private const int MaxLcsCells = 4000000;

        // ── 对外入口 ───────────────────────────────────────────────────────────

        internal static string SafeBuild(Func<string> build)
        {
            try
            {
                var text = build == null ? null : build();
                return string.IsNullOrWhiteSpace(text) ? Fallback : text.TrimEnd();
            }
            catch
            {
                return Fallback;
            }
        }

        /// <summary>edit_block：original 与候选（最终将导入的）XML 逐网络对比。</summary>
        internal static string ForEdit(string block, string beforeXml, string afterXml)
        {
            var meta = ReadMeta(beforeXml ?? afterXml, block);
            // EditPlanner 传入的是“复核原文”和“应用 IR 后、写回整理前”的 XML：
            // 两者还在同一套 UId 编号里，保持原 UId 显示（如 触点 UId 26）。
            var a = ReadNetworks(beforeXml, false);
            var b = ReadNetworks(afterXml, false);
            if (a.Count == 0 && b.Count == 0) return GenericLineDiff(meta, beforeXml, afterXml, "编辑程序块");
            var sb = new StringBuilder();
            sb.AppendLine("变更对比 · 块：" + Display(meta) + " · 网络 " + a.Count + " → " + b.Count);
            AppendNetworkBody(sb, a, b);
            sb.AppendLine("注：UId 为编辑前导出 XML 的编号；写回前系统会统一重新编号，不影响上述逻辑。");
            return sb.ToString().TrimEnd();
        }

        /// <summary>write_block：整份 XML。优先按网络/标题比较，其次 SCL 源码，最后 XML 行 diff。</summary>
        internal static string ForWriteBlock(string block, string beforeXml, string afterXml)
        {
            var meta = ReadMeta(beforeXml ?? afterXml, block);
            var oldScl = ReconstructScl(beforeXml);
            var newScl = ReconstructScl(afterXml);
            if (oldScl != null && newScl != null)
            {
                var sb = new StringBuilder();
                sb.AppendLine("变更对比 · 块：" + Display(meta) + " · 整份 XML（SCL 源码行）");
                sb.AppendLine("对比方式：新旧 XML 的 StructuredText 均重建为源码（仅程序体，非原始源码），按行比较。");
                AppendLineDiff(sb, oldScl, newScl);
                return sb.ToString().TrimEnd();
            }

            var a = ReadNetworks(beforeXml);
            var b = ReadNetworks(afterXml);
            if (a.Count > 0 || b.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine("变更对比 · 块：" + Display(meta) + " · 网络 " + a.Count + " → " + b.Count);
                sb.AppendLine("对比方式：整份 XML 覆盖，按网络/标题比较。");
                AppendNetworkBody(sb, a, b);
                return sb.ToString().TrimEnd();
            }

            return GenericLineDiff(meta, beforeXml, afterXml, "整份 XML 覆盖");
        }

        /// <summary>
        /// write_scl_source：旧块没有源码原文，只能从导出 XML 的 StructuredText 令牌/注释重建
        /// 程序体（明确标注“重建”），再与新源码的 BEGIN…END 程序体按行比较。
        /// </summary>
        internal static string ForScl(string block, string beforeXml, string newSource, bool existing)
        {
            var meta = ReadMeta(beforeXml, block);
            var body = ExtractSclBody(newSource);
            var sourceLines = SplitLines(newSource);
            var sb = new StringBuilder();
            if (!existing || string.IsNullOrWhiteSpace(beforeXml))
            {
                sb.AppendLine("变更对比 · 新建 SCL 块：" + (!string.IsNullOrWhiteSpace(meta.Name) ? meta.Name : block)
                    + "（" + (string.IsNullOrWhiteSpace(meta.Kind) ? "FC/FB" : meta.Kind) + " · SCL）");
                sb.AppendLine("+ 新建 SCL 块「" + block + "」，源码 " + sourceLines.Length + " 行"
                    + (sourceLines.Length > 0 ? "，首行：" + sourceLines[0].Trim() : ""));
                return sb.ToString().TrimEnd();
            }

            var oldBody = ReconstructScl(beforeXml);
            if (oldBody == null)
            {
                sb.AppendLine("变更对比 · 块：" + Display(meta) + " · 覆盖 SCL 源码");
                sb.AppendLine("旧版：无法从导出 XML 重建 SCL 源码（未找到 StructuredText）；新版源码共 "
                    + sourceLines.Length + " 行（完整内容见下方预览）。");
                return sb.ToString().TrimEnd();
            }

            sb.AppendLine("变更对比 · 块：" + Display(meta) + " · 覆盖 SCL 源码（行对比）");
            sb.AppendLine("旧版：由导出 XML 的 StructuredText 令牌/注释重建（仅程序体，非原始源码）。");
            sb.AppendLine("新版：以下只比较 BEGIN 与 END_FUNCTION* 之间的程序体；空行/缩进以重建文本为准。");
            AppendLineDiff(sb, oldBody, body ?? newSource);
            return sb.ToString().TrimEnd();
        }

        internal static string ForCreate(string block, string language, string template, string draftXml)
        {
            var meta = ReadMeta(draftXml, block);
            var kind = string.IsNullOrWhiteSpace(meta.Kind) ? "块" : meta.Kind;
            var lang = string.IsNullOrWhiteSpace(language) ? "" : language.Trim().ToUpperInvariant();
            var sb = new StringBuilder();
            sb.AppendLine("变更对比 · 新建块：" + block + "（" + kind + (lang.Length > 0 ? " · " + lang : "") + "）");
            sb.AppendLine("+ 新建块「" + block + "」"
                + (lang.Length > 0 ? "，语言 " + lang : "")
                + (string.IsNullOrWhiteSpace(template) ? "" : "，样板 " + template));
            var networks = ReadNetworks(draftXml);
            AppendNetworkBody(sb, new List<NetworkView>(), networks);
            return sb.ToString().TrimEnd();
        }

        internal static string ForDelete(string block, string beforeXml)
        {
            var meta = ReadMeta(beforeXml, block);
            var networks = ReadNetworks(beforeXml);
            var sb = new StringBuilder();
            sb.AppendLine("变更对比 · 删除块：" + Display(meta) + " · 网络 " + networks.Count + " → 0");
            sb.AppendLine("目标：将删除整个块「" + (string.IsNullOrWhiteSpace(meta.Name) ? block : meta.Name) + "」"
                + (string.IsNullOrWhiteSpace(meta.Kind) ? "" : "（" + meta.Kind + "）") + "。");
            AppendNetworkBody(sb, networks, new List<NetworkView>());
            sb.AppendLine("! 备份提示：删除前会先完整备份目标块；如需撤销，可用 revert_block 从最近备份恢复。");
            return sb.ToString().TrimEnd();
        }

        internal static string ForRevert(string block, string currentXml, string backupXml, string backupName)
        {
            var meta = ReadMeta(backupXml ?? currentXml, block);
            var currentScl = ReconstructScl(currentXml);
            var backupScl = ReconstructScl(backupXml);
            if (currentScl != null || backupScl != null)
            {
                var text = new StringBuilder();
                text.AppendLine("变更对比 · 恢复块：" + Display(meta) + " · 当前 → 备份"
                    + (string.IsNullOrWhiteSpace(backupName) ? "" : " " + backupName));
                text.AppendLine("恢复方向：当前工程中的版本 → 最近一次完整备份（备份内容将写回工程）。");
                text.AppendLine("SCL 源码由导出 XML 的 StructuredText 重建（仅程序体，非原始源码）。");
                AppendLineDiff(text, currentScl ?? "", backupScl ?? "");
                return text.ToString().TrimEnd();
            }
            var current = ReadNetworks(currentXml);
            var backup = ReadNetworks(backupXml);
            var sb = new StringBuilder();
            sb.AppendLine("变更对比 · 恢复块：" + Display(meta) + " · 当前 → 备份"
                + (string.IsNullOrWhiteSpace(backupName) ? "" : " " + backupName));
            if (string.IsNullOrWhiteSpace(currentXml))
            {
                sb.AppendLine("当前块不存在；以下备份内容将写回工程（备份 → 工程）。");
            }
            else
            {
                sb.AppendLine("恢复方向：当前工程中的版本 → 最近一次完整备份（备份内容将写回工程）。");
            }
            if (current.Count == 0 && backup.Count == 0)
            {
                sb.AppendLine("（当前与备份都未解析到 LAD/FBD 网络；请以完整预览中的 XML 为准。）");
                return sb.ToString().TrimEnd();
            }
            AppendNetworkBody(sb, current, backup);
            return sb.ToString().TrimEnd();
        }

        // ── 块元数据 ───────────────────────────────────────────────────────────

        private sealed class BlockMeta
        {
            public string Kind { get; set; }
            public string Number { get; set; }
            public string Name { get; set; }
        }

        private static BlockMeta ReadMeta(string xml, string fallbackName)
        {
            var meta = new BlockMeta { Name = fallbackName ?? "", Kind = "", Number = "" };
            if (string.IsNullOrWhiteSpace(xml)) return meta;
            try
            {
                var doc = XDocument.Parse(xml);
                var block = doc.Descendants().FirstOrDefault(e =>
                    e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal)
                    && e.Elements().Any(c => c.Name.LocalName == "AttributeList"));
                if (block == null) return meta;
                meta.Kind = block.Name.LocalName.Substring("SW.Blocks.".Length);
                var attrs = block.Elements().FirstOrDefault(c => c.Name.LocalName == "AttributeList");
                var name = attrs == null ? null : attrs.Elements().FirstOrDefault(c => c.Name.LocalName == "Name").ValueOrNull();
                var number = attrs == null ? null : attrs.Elements().FirstOrDefault(c => c.Name.LocalName == "Number").ValueOrNull();
                if (!string.IsNullOrWhiteSpace(name)) meta.Name = name.Trim();
                meta.Number = number == null ? "" : number.Trim();
            }
            catch
            {
                // 元数据只用于标题，解析不了就退回调用方给的块名。
            }
            return meta;
        }

        private static string Display(BlockMeta meta)
        {
            var name = string.IsNullOrWhiteSpace(meta.Name) ? "（未知块）" : meta.Name;
            var tag = (meta.Kind ?? "") + (meta.Number ?? "");
            return tag.Length == 0 ? name : name + "（" + tag + "）";
        }

        // ── 网络视图 ───────────────────────────────────────────────────────────

        private sealed class ElementView
        {
            public string Uid { get; set; }
            public string Kind { get; set; }
            public string RawKind { get; set; }
            public string Operand { get; set; }
            public bool Negated { get; set; }
            public string Extra { get; set; }
            public string Canonical { get; set; }
        }

        private sealed class WireView
        {
            public string From { get; set; }
            public string To { get; set; }
            public bool Branch { get; set; }
            public string Canonical { get; set; }
            public string Text { get; set; }
        }

        private sealed class NetworkView
        {
            public int Number { get; set; }
            public string Title { get; set; }
            public string Comment { get; set; }
            public bool HasGraphical { get; set; }
            public string RawCanonical { get; set; }
            public string Signature { get; set; }
            public List<ElementView> Elements { get; set; } = new List<ElementView>();
            public List<WireView> Wires { get; set; } = new List<WireView>();
        }

        private static List<NetworkView> ReadNetworks(string xml, bool normalizeUids = true)
        {
            var result = new List<NetworkView>();
            if (string.IsNullOrWhiteSpace(xml)) return result;
            // SimaticMlRepair 在每次预览/写回时会把网络内的 UId 按“首次出现顺序”重编号
            // （真实导出是 21..36，写回时改成 1..16）。对比前对两边做同样的归一化，
            // 否则未改动的网络也会因为 UId 变化被误报成全网络元素都变了。
            var normalized = xml;
            if (normalizeUids)
            {
                try
                {
                    var doc = XDocument.Parse(xml);
                    NormalizeUIds(doc);
                    normalized = doc.ToString(SaveOptions.DisableFormatting);
                }
                catch
                {
                    normalized = xml;
                }
            }
            LadNetworkDocument document;
            try { document = LadNetworkParser.Analyze(normalized); }
            catch { return result; }
            if (document == null || document.Networks == null) return result;
            foreach (var network in document.Networks) result.Add(ToView(network));
            return result;
        }

        private static void NormalizeUIds(XDocument document)
        {
            foreach (var unit in document.Descendants()
                .Where(e => e.Name.LocalName.EndsWith("CompileUnit", StringComparison.Ordinal)))
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                var counter = 1;
                foreach (var element in unit.DescendantsAndSelf())
                {
                    var attribute = element.Attribute("UId");
                    if (attribute == null) continue;
                    string mapped;
                    if (!map.TryGetValue(attribute.Value, out mapped))
                    {
                        mapped = counter.ToString();
                        counter++;
                        map[attribute.Value] = mapped;
                    }
                    attribute.Value = mapped;
                }
            }
        }

        private static NetworkView ToView(LadNetwork network)
        {
            var view = new NetworkView
            {
                Number = network.Number,
                Title = string.IsNullOrWhiteSpace(network.Title) ? "(无标题)" : network.Title.Trim(),
                Comment = (network.Comment ?? "").Trim(),
                HasGraphical = network.RawXml != null
                    && network.RawXml.IndexOf("FlgNet", StringComparison.OrdinalIgnoreCase) >= 0,
                RawCanonical = RawCanonical(network.RawXml)
            };

            var rawKinds = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(network.RawXml))
            {
                try
                {
                    var doc = XDocument.Parse(network.RawXml);
                    foreach (var part in doc.Descendants().Where(e => e.Name.LocalName == "Part"))
                    {
                        var uid = (string)part.Attribute("UId");
                        if (uid != null) rawKinds[uid] = (string)part.Attribute("Name") ?? "";
                    }
                }
                catch { }
            }

            foreach (var element in network.Elements ?? new List<LadElement>())
            {
                var uid = element.UId ?? "";
                string rawKind;
                if (!rawKinds.TryGetValue(uid, out rawKind)) rawKind = element.Kind ?? "";
                var e = new ElementView
                {
                    Uid = uid,
                    Kind = element.Kind ?? "",
                    RawKind = rawKind ?? "",
                    Operand = element.Operand ?? "",
                    Negated = element.Negated,
                    Extra = element.Extra ?? ""
                };
                e.Canonical = e.Uid + "\u0001" + e.RawKind + "\u0001" + e.Kind + "\u0001" + e.Operand
                    + "\u0001" + (e.Negated ? "1" : "0") + "\u0001" + e.Extra;
                view.Elements.Add(e);
            }

            foreach (var wire in network.Wires ?? new List<LadWire>())
            {
                // operand 绑定的另一端是符号名，跟着 set_symbol 变化；已在元件行里体现，这里跳过避免重复计数。
                if (IsOperandWire(wire.To)) continue;
                var w = new WireView
                {
                    From = wire.From ?? "",
                    To = wire.To ?? "",
                    Branch = wire.Branch
                };
                w.Canonical = w.From + "\u0001" + w.To + "\u0001" + (w.Branch ? "1" : "0");
                w.Text = (w.From.Length == 0 ? "?" : w.From) + " → " + (w.To.Length == 0 ? "?" : w.To)
                    + (w.Branch ? "（分支）" : "");
                view.Wires.Add(w);
            }

            var parts = new List<string> { "T:" + view.Title, "C:" + view.Comment };
            if (view.HasGraphical)
            {
                parts.Add("E:" + string.Join("\u0003", view.Elements.Select(e => e.Canonical).ToArray()));
                parts.Add("W:" + string.Join("\u0003", view.Wires.Select(w => w.Canonical).ToArray()));
            }
            else
            {
                parts.Add("R:" + view.RawCanonical);
            }
            view.Signature = string.Join("\u0002", parts.ToArray());
            return view;
        }

        private static bool IsOperandWire(string to)
        {
            return !string.IsNullOrEmpty(to)
                && to.EndsWith(".operand", StringComparison.OrdinalIgnoreCase);
        }

        private static string RawCanonical(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            return Regex.Replace(raw, @">\s+<", "><").Trim();
        }

        // ── 对齐（全局 DP，精确相同优先，其次标题/UId 相似）──────────────────

        private enum AlignKind { Unchanged, Modified, Added, Removed }

        private sealed class AlignOp
        {
            public AlignKind Kind { get; set; }
            public NetworkView Before { get; set; }
            public NetworkView After { get; set; }
        }

        private static int Similarity(NetworkView a, NetworkView b)
        {
            if (a.Signature == b.Signature) return 1000;
            var score = 0;
            if (!string.IsNullOrEmpty(a.Title) && a.Title == b.Title) score += 20;
            var aIds = new HashSet<string>(a.Elements.Select(e => e.Uid).Where(u => !string.IsNullOrEmpty(u)));
            var bIds = new HashSet<string>(b.Elements.Select(e => e.Uid).Where(u => !string.IsNullOrEmpty(u)));
            var ids = Math.Min(aIds.Count, bIds.Count) == 0
                ? 0
                : aIds.Count(id => bIds.Contains(id));
            if (ids > 0) score += Math.Min(ids, 20) * 2;
            if (a.Elements.Count > 0 && a.Elements.Count == b.Elements.Count) score += 4;
            var aOps = new HashSet<string>(a.Elements.Select(e => e.Operand).Where(o => !string.IsNullOrEmpty(o)));
            var bOps = new HashSet<string>(b.Elements.Select(e => e.Operand).Where(o => !string.IsNullOrEmpty(o)));
            if (aOps.Count > 0 && bOps.Count > 0 && aOps.Overlaps(bOps)) score += 6;
            return score;
        }

        private static List<AlignOp> Align(List<NetworkView> before, List<NetworkView> after)
        {
            var n = before.Count;
            var m = after.Count;
            var dp = new int[n + 1, m + 1];
            for (var i = 1; i <= n; i++)
            {
                for (var j = 1; j <= m; j++)
                {
                    var best = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                    var similarity = Similarity(before[i - 1], after[j - 1]);
                    if (similarity > 0)
                    {
                        var diagonal = dp[i - 1, j - 1] + similarity;
                        if (diagonal > best) best = diagonal;
                    }
                    dp[i, j] = best;
                }
            }

            var ops = new List<AlignOp>();
            var x = n;
            var y = m;
            while (x > 0 || y > 0)
            {
                if (x > 0 && y > 0)
                {
                    var similarity = Similarity(before[x - 1], after[y - 1]);
                    if (similarity > 0 && dp[x, y] == dp[x - 1, y - 1] + similarity)
                    {
                        ops.Add(new AlignOp
                        {
                            Kind = similarity >= 1000 ? AlignKind.Unchanged : AlignKind.Modified,
                            Before = before[x - 1],
                            After = after[y - 1]
                        });
                        x--;
                        y--;
                        continue;
                    }
                }
                if (y > 0 && (x == 0 || dp[x, y] == dp[x, y - 1]))
                {
                    ops.Add(new AlignOp { Kind = AlignKind.Added, After = after[y - 1] });
                    y--;
                    continue;
                }
                ops.Add(new AlignOp { Kind = AlignKind.Removed, Before = before[x - 1] });
                x--;
            }
            ops.Reverse();
            return ops;
        }

        // ── 网络差异正文 ───────────────────────────────────────────────────────

        private static void AppendNetworkBody(StringBuilder sb, List<NetworkView> before, List<NetworkView> after)
        {
            var ops = Align(before, after);
            var added = ops.Count(o => o.Kind == AlignKind.Added);
            var removed = ops.Count(o => o.Kind == AlignKind.Removed);
            var modified = ops.Count(o => o.Kind == AlignKind.Modified);
            var unchanged = ops.Count(o => o.Kind == AlignKind.Unchanged);
            sb.AppendLine("网络变化：新增 " + added + " · 修改 " + modified + " · 删除 " + removed + " · 不变 " + unchanged);

            foreach (var op in ops)
            {
                if (op.Kind == AlignKind.Unchanged) continue;
                if (op.Kind == AlignKind.Added)
                {
                    sb.AppendLine("+ 新增网络 " + op.After.Number + "「" + op.After.Title + "」"
                        + (op.After.Elements.Count > 0 ? "  " + op.After.Elements.Count + " 个元件" : ""));
                    continue;
                }
                if (op.Kind == AlignKind.Removed)
                {
                    sb.AppendLine("- 删除网络 " + op.Before.Number + "「" + op.Before.Title + "」"
                        + (op.Before.Elements.Count > 0 ? "  " + op.Before.Elements.Count + " 个元件" : ""));
                    continue;
                }
                AppendModifiedNetwork(sb, op.Before, op.After);
            }

            if (added + removed + modified == 0)
            {
                sb.AppendLine("未检测到网络逻辑差异（可能只有格式或元数据变化）。");
            }

            var unchangedNumbers = ops.Where(o => o.Kind == AlignKind.Unchanged)
                .Select(o => o.After.Number.ToString()).ToArray();
            sb.Append("不变 " + unchanged + " 个网络");
            if (unchangedNumbers.Length > 0) sb.Append("（网络 " + string.Join("、", unchangedNumbers) + "）");
            sb.AppendLine();
        }

        private static void AppendModifiedNetwork(StringBuilder sb, NetworkView before, NetworkView after)
        {
            var lines = new List<string>();
            var count = 0;

            if (!string.Equals(before.Title, after.Title, StringComparison.Ordinal))
            {
                lines.Add("  ~ 标题：「" + before.Title + "」 → 「" + after.Title + "」");
                count++;
            }
            if (!string.Equals(before.Comment, after.Comment, StringComparison.Ordinal))
            {
                lines.Add("  ~ 注释：「" + Shorten(before.Comment, 80) + "」 → 「" + Shorten(after.Comment, 80) + "」");
                count++;
            }

            var detailElements = before.HasGraphical && after.HasGraphical;
            if (detailElements)
            {
                var bById = before.Elements.GroupBy(e => e.Uid).ToDictionary(g => g.Key, g => g.ToList());
                var aById = after.Elements.GroupBy(e => e.Uid).ToDictionary(g => g.Key, g => g.ToList());
                var uniqueAndKeyed = before.Elements.All(e => e.Uid.Length > 0)
                    && after.Elements.All(e => e.Uid.Length > 0)
                    && bById.Values.All(v => v.Count == 1) && aById.Values.All(v => v.Count == 1);

                if (uniqueAndKeyed)
                {
                    foreach (var e in after.Elements)
                    {
                        List<ElementView> matches;
                        if (!bById.TryGetValue(e.Uid, out matches))
                        {
                            lines.Add("  + 新增 " + ElementLine(e) + "（新）");
                            count++;
                        }
                        else if (matches[0].Canonical != e.Canonical)
                        {
                            lines.Add("  - " + ElementLine(matches[0]) + "（旧）");
                            lines.Add("  + " + ElementLine(e) + "（新）");
                            count++;
                        }
                    }
                    foreach (var e in before.Elements)
                    {
                        if (!aById.ContainsKey(e.Uid))
                        {
                            lines.Add("  - 删除 " + ElementLine(e) + "（旧）");
                            count++;
                        }
                    }
                }
                else if (!before.Elements.Select(e => e.Canonical).SequenceEqual(after.Elements.Select(e => e.Canonical)))
                {
                    lines.Add("  ~ 元件列表有变化（UId 不唯一或缺失，详见完整预览）");
                    count++;
                }
            }

            var bWireKeys = before.Wires.Select(w => w.Canonical).ToList();
            var aWireKeys = after.Wires.Select(w => w.Canonical).ToList();
            if (!bWireKeys.SequenceEqual(aWireKeys))
            {
                var beforeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var key in bWireKeys) beforeCounts[key] = (beforeCounts.ContainsKey(key) ? beforeCounts[key] : 0) + 1;
                var afterCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var key in aWireKeys) afterCounts[key] = (afterCounts.ContainsKey(key) ? afterCounts[key] : 0) + 1;

                var removedWires = new List<string>();
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach (var w in before.Wires)
                {
                    if (used.Contains(w.Canonical)) continue;
                    used.Add(w.Canonical);
                    var oldCount = beforeCounts[w.Canonical];
                    var newCount = afterCounts.ContainsKey(w.Canonical) ? afterCounts[w.Canonical] : 0;
                    for (var k = newCount; k < oldCount; k++) removedWires.Add(w.Text);
                }
                var addedWires = new List<string>();
                used.Clear();
                foreach (var w in after.Wires)
                {
                    if (used.Contains(w.Canonical)) continue;
                    used.Add(w.Canonical);
                    var oldCount = beforeCounts.ContainsKey(w.Canonical) ? beforeCounts[w.Canonical] : 0;
                    var newCount = afterCounts[w.Canonical];
                    for (var k = oldCount; k < newCount; k++) addedWires.Add(w.Text);
                }
                foreach (var text in removedWires)
                {
                    lines.Add("  - 接线：" + text + "（旧）");
                    count++;
                }
                foreach (var text in addedWires)
                {
                    lines.Add("  + 接线：" + text + "（新）");
                    count++;
                }
            }

            if (count == 0 && before.HasGraphical && after.HasGraphical
                && !string.Equals(before.RawCanonical, after.RawCanonical, StringComparison.Ordinal))
            {
                lines.Add("  ~ 网络结构或属性有变化（详见完整预览）");
                count = 1;
            }

            if (count == 0)
            {
                // 签名不同却找不到可视差异时，不谎报“无变化”。
                lines.Add("  ~ 网络内容有变化（详见完整预览）");
                count = 1;
            }

            var header = "~ 网络 " + after.Number + "「" + after.Title + "」"
                + (before.Number != after.Number ? "（原网络 " + before.Number + "）" : "")
                + "  " + count + " 处变化";
            sb.AppendLine(header);
            if (lines.Count > MaxDetailLinesPerNetwork)
            {
                var shown = lines.Take(MaxDetailLinesPerNetwork).ToList();
                var hidden = lines.Count - MaxDetailLinesPerNetwork;
                sb.AppendLine(string.Join(Environment.NewLine, shown.ToArray()));
                sb.AppendLine("  … 还有 " + hidden + " 行差异（详见完整预览）");
            }
            else if (lines.Count > 0)
            {
                sb.AppendLine(string.Join(Environment.NewLine, lines.ToArray()));
            }
        }

        private static string ElementLine(ElementView e)
        {
            var raw = (e.RawKind ?? "").Trim();
            var lower = raw.ToLowerInvariant();
            string type;
            switch (lower)
            {
                case "contact": type = "触点"; break;
                case "pcontact": type = "上升沿触点"; break;
                case "ncontact": type = "下降沿触点"; break;
                case "coil": type = "线圈"; break;
                case "scoil": type = "置位线圈"; break;
                case "rcoil": type = "复位线圈"; break;
                case "timer": type = "定时器"; break;
                default: type = string.IsNullOrWhiteSpace(e.Kind) ? "元件" : e.Kind; break;
            }
            var detail = lower == "contact" ? (e.Negated ? "常闭" : "常开") : "";
            if (!string.IsNullOrWhiteSpace(e.Operand))
                detail += (detail.Length > 0 ? " " : "") + e.Operand;
            if (!string.IsNullOrWhiteSpace(e.Extra))
                detail += (detail.Length > 0 ? " " : "") + e.Extra;
            if (detail.Length == 0) detail = "（无操作数）";
            return type + (string.IsNullOrWhiteSpace(e.Uid) ? "" : " UId " + e.Uid) + "：" + detail;
        }

        private static string Shorten(string value, int max)
        {
            value = (value ?? "").Replace("\r", " ").Replace("\n", " ");
            return value.Length <= max ? value : value.Substring(0, max) + "…";
        }

        // ── 通用 XML 行 diff ───────────────────────────────────────────────────

        private static string GenericLineDiff(BlockMeta meta, string beforeXml, string afterXml, string mode)
        {
            var sb = new StringBuilder();
            sb.AppendLine("变更对比 · 块：" + Display(meta) + " · 整块文本差异");
            sb.AppendLine("对比方式：" + mode + "，按行比较（未识别为 LAD/FBD 网络或 SCL 源码）。");
            AppendLineDiff(sb, beforeXml, afterXml);
            return sb.ToString().TrimEnd();
        }

        // ── 行级 LCS diff ─────────────────────────────────────────────────────

        private static string[] SplitLines(string text)
        {
            text = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            return text.Split('\n');
        }

        private static void AppendLineDiff(StringBuilder sb, string before, string after)
        {
            var a = SplitLines(before);
            var b = SplitLines(after);
            var n = a.Length;
            var m = b.Length;

            var prefix = 0;
            while (prefix < n && prefix < m && a[prefix] == b[prefix]) prefix++;
            var suffix = 0;
            while (suffix < n - prefix && suffix < m - prefix && a[n - 1 - suffix] == b[m - 1 - suffix]) suffix++;

            var midA = new List<string>();
            var midB = new List<string>();
            for (var i = prefix; i < n - suffix; i++) midA.Add(a[i]);
            for (var i = prefix; i < m - suffix; i++) midB.Add(b[i]);

            var changed = new List<DiffOp>();
            var added = 0;
            var removed = 0;
            if ((long)midA.Count * midB.Count > MaxLcsCells)
            {
                sb.AppendLine("（差异范围较大，按整段替换显示，行号对应旧/新文本）");
                foreach (var line in midA) { changed.Add(new DiffOp { Mark = '-', BeforeLine = prefix + changed.Count + 1, Text = line }); removed++; }
                foreach (var line in midB) { changed.Add(new DiffOp { Mark = '+', BeforeLine = prefix + 1, Text = line }); added++; }
            }
            else
            {
                var pa = midA.Count;
                var pb = midB.Count;
                var dp = new int[pa + 1, pb + 1];
                for (var i = pa - 1; i >= 0; i--)
                {
                    for (var j = pb - 1; j >= 0; j--)
                    {
                        dp[i, j] = midA[i] == midB[j]
                            ? 1 + dp[i + 1, j + 1]
                            : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                    }
                }
                var x = 0;
                var y = 0;
                var oldNo = prefix + 1;
                var newNo = prefix + 1;
                while (x < pa || y < pb)
                {
                    if (x < pa && y < pb && midA[x] == midB[y])
                    {
                        changed.Add(new DiffOp { Mark = ' ', BeforeLine = oldNo, AfterLine = newNo, Text = midA[x] });
                        x++; y++; oldNo++; newNo++;
                    }
                    else if (y < pb && (x >= pa || dp[x, y + 1] >= dp[x + 1, y]))
                    {
                        changed.Add(new DiffOp { Mark = '+', AfterLine = newNo, Text = midB[y] });
                        y++; newNo++; added++;
                    }
                    else
                    {
                        changed.Add(new DiffOp { Mark = '-', BeforeLine = oldNo, Text = midA[x] });
                        x++; oldNo++; removed++;
                    }
                }
            }

            var ops = new List<DiffOp>();
            for (var i = 0; i < prefix; i++) ops.Add(new DiffOp { Mark = ' ', BeforeLine = i + 1, AfterLine = i + 1, Text = a[i] });
            ops.AddRange(changed);
            for (var i = 0; i < suffix; i++)
            {
                var ai = n - suffix + i;
                var bi = m - suffix + i;
                ops.Add(new DiffOp { Mark = ' ', BeforeLine = ai + 1, AfterLine = bi + 1, Text = a[ai] });
            }

            sb.AppendLine("行变化：新增 " + added + " 行 · 删除 " + removed + " 行");
            if (added == 0 && removed == 0)
            {
                sb.AppendLine("未检测到文本差异。");
                return;
            }

            var visible = new bool[ops.Count];
            for (var i = 0; i < ops.Count; i++)
            {
                if (ops[i].Mark == ' ') continue;
                for (var k = Math.Max(0, i - 2); k <= Math.Min(ops.Count - 1, i + 2); k++) visible[k] = true;
            }

            var printed = 0;
            var truncated = false;
            var lastPrinted = -2;
            for (var i = 0; i < ops.Count; i++)
            {
                if (!visible[i]) continue;
                if (i != lastPrinted + 1 && lastPrinted >= 0) sb.AppendLine("        …");
                if (printed >= MaxLineDiffOutput) { truncated = true; break; }
                var op = ops[i];
                var number = op.Mark == '+' ? op.AfterLine : op.BeforeLine;
                sb.AppendLine("  " + op.Mark + " " + Math.Max(1, number).ToString().PadLeft(4) + " │ " + op.Text);
                printed++;
                lastPrinted = i;
            }
            if (truncated) sb.AppendLine("        … 差异较长，仅显示前 " + MaxLineDiffOutput + " 行；完整内容见下方预览。");
        }

        private sealed class DiffOp
        {
            public char Mark { get; set; }
            public int BeforeLine { get; set; }
            public int AfterLine { get; set; }
            public string Text { get; set; }
        }

        // ── SCL 源码重建（仅展示用，尽力还原）──────────────────────────────────

        /// <summary>从导出 XML 的 StructuredText 令牌/注释重建程序体；找不到时返回 null。</summary>
        internal static string ReconstructScl(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml)) return null;
            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch { return null; }
            var st = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "StructuredText");
            if (st == null) return null;

            var sb = new StringBuilder();
            foreach (var node in st.Elements()) AppendStructuredNode(sb, node);
            var text = sb.ToString().Replace("\r\n", "\n").Replace('\r', '\n');
            text = text.Trim('\n');
            return text;
        }

        private static void AppendStructuredNode(StringBuilder sb, XElement node)
        {
            switch (node.Name.LocalName)
            {
                case "NewLine":
                {
                    var count = ReadCount(node, "Num", 1);
                    for (var i = 0; i < count; i++) sb.Append('\n');
                    return;
                }
                case "Blank":
                {
                    var count = ReadCount(node, "Num", 1);
                    for (var i = 0; i < count; i++) sb.Append(' ');
                    return;
                }
                case "Token":
                {
                    sb.Append((string)node.Attribute("Text") ?? "");
                    return;
                }
                case "Access":
                {
                    AppendStructuredAccess(sb, node);
                    return;
                }
                case "LineComment":
                {
                    sb.Append("//");
                    sb.Append(JoinTexts(node));
                    return;
                }
                case "BlockComment":
                {
                    sb.Append("(*");
                    sb.Append(JoinTexts(node));
                    sb.Append("*)");
                    return;
                }
                default:
                {
                    var text = (string)node.Attribute("Text");
                    if (!string.IsNullOrEmpty(text)) sb.Append(text);
                    else if (!node.HasElements) sb.Append(node.Value ?? "");
                    return;
                }
            }
        }

        private static string JoinTexts(XElement node)
        {
            var texts = node.Descendants().Where(e => e.Name.LocalName == "Text").Select(e => e.Value).ToArray();
            return texts.Length > 0 ? string.Join("", texts) : (node.Value ?? "");
        }

        private static void AppendStructuredAccess(StringBuilder sb, XElement access)
        {
            var scope = (string)access.Attribute("Scope") ?? "";
            var components = access.Descendants()
                .Where(e => e.Name.LocalName == "Component")
                .Select(e => (string)e.Attribute("Name"))
                .Where(n => !string.IsNullOrEmpty(n))
                .ToArray();
            if (components.Length > 0)
            {
                var path = string.Join(".", components);
                if (scope.Equals("LocalVariable", StringComparison.OrdinalIgnoreCase)) sb.Append('#');
                sb.Append(path);
                return;
            }
            var constant = access.Descendants().FirstOrDefault(e => e.Name.LocalName == "ConstantValue");
            if (constant != null)
            {
                sb.Append(constant.Value);
                return;
            }
            var text = access.Descendants().FirstOrDefault(e => e.Name.LocalName == "Text");
            if (text != null) sb.Append(text.Value);
        }

        private static int ReadCount(XElement node, string attribute, int fallback)
        {
            var raw = (string)node.Attribute(attribute);
            int value;
            if (!int.TryParse(raw, out value) || value < 0) return fallback;
            if (value > 500) value = 500;
            return value;
        }

        /// <summary>取出新 SCL 源码中 BEGIN 与 END_FUNCTION* 之间的程序体；找不到返回 null。</summary>
        internal static string ExtractSclBody(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return null;
            var lines = SplitLines(source);
            var begin = -1;
            for (var i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (t.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)
                    && (t.Length == 5 || !char.IsLetterOrDigit(t[5])))
                {
                    begin = i;
                    break;
                }
            }
            if (begin < 0) return null;
            var end = lines.Length;
            for (var i = lines.Length - 1; i > begin; i--)
            {
                var t = lines[i].Trim();
                if (t.StartsWith("END_FUNCTION", StringComparison.OrdinalIgnoreCase))
                {
                    end = i;
                    break;
                }
            }
            if (end <= begin) return null;
            var collected = new List<string>();
            var remainder = lines[begin].Trim().Substring("BEGIN".Length).Trim();
            if (remainder.Length > 0) collected.Add(remainder);
            for (var i = begin + 1; i < end; i++) collected.Add(lines[i]);
            return string.Join("\n", collected.ToArray()).Trim('\n');
        }
    }

    internal static class ChangeDiffXmlExtensions
    {
        // XElement.Value 对缺失元素会返回 null（不是空串），这里给元数据读取用一个小包装。
        internal static string ValueOrNull(this XElement element)
        {
            return element == null ? null : element.Value;
        }
    }
}
