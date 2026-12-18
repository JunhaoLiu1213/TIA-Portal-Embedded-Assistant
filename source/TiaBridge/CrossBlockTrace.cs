using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 只读跨块变量追踪（trace_variable 的纯解析内核，不引用 Openness 类型，可在离线验证里单测）。
    /// 输入：一个 PLC 下的全部块 XML（由 TiaGateway 导出）；输出：变量定义 + 按块/网络分组的读写引用。
    /// 不写工程、不编译、不调用在线接口。
    /// </summary>
    internal static class CrossBlockTrace
    {
        internal const int MaxVariableChars = 128;
        internal const int MaxOutputChars = 11000;
        internal const int MaxBlocks = 300;
        internal const long MaxBlockXmlBytes = 8L * 1024 * 1024;
        private const int MaxListedCandidates = 20;

        internal sealed class BlockSource
        {
            /// <summary>PLC 名（仅用于多 PLC 诊断；Trace 只接收单个 PLC 的块）。</summary>
            public string Plc { get; set; }
            public string Name { get; set; }
            /// <summary>FC / FB / OB / GlobalDB / InstanceDB / ArrayDB 等（Openness 的块类型名）。</summary>
            public string Kind { get; set; }
            public int Number { get; set; }
            public string Language { get; set; }
            public string Xml { get; set; }
        }

        internal sealed class TraceResult
        {
            public bool Ok { get; set; }
            public string Code { get; set; }
            public string Text { get; set; }
            public bool Truncated { get; set; }
            public int ReferenceCount { get; set; }
            public string ResolvedPath { get; set; }
        }

        // ── 对网关暴露的 PLC 选择校验（也便于离线测试多 PLC 歧义）──────────────

        /// <summary>
        /// 根据工程 PLC 名列表与请求的 plc 参数选出唯一 PLC；多 PLC 且未指定、或指定了不存在的名字时
        /// 返回 null，并给出稳定错误码与中文说明（不自动猜测）。
        /// </summary>
        internal static string SelectPlc(IList<string> plcNames, string requested, out string code, out string message)
        {
            code = null;
            message = null;
            var names = new List<string>();
            if (plcNames != null)
            {
                foreach (var name in plcNames)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (!names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) names.Add(name.Trim());
                }
            }

            if (names.Count == 0)
            {
                code = "PLC_NOT_FOUND";
                message = "当前工程没有可用 PLC。";
                return null;
            }

            var req = (requested ?? string.Empty).Trim();
            if (req.Length == 0)
            {
                if (names.Count == 1) return names[0];
                code = "PLC_SELECTION_REQUIRED";
                message = "当前工程有多个 PLC（" + string.Join("、", names.Take(MaxListedCandidates).ToArray())
                          + "），请用 plc 参数指定要追踪的 PLC；不会自动选择。";
                return null;
            }

            var match = names.FirstOrDefault(n => string.Equals(n, req, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                code = "PLC_NOT_FOUND";
                message = "没有找到指定 PLC：" + req + "。当前工程的 PLC：" + string.Join("、", names.Take(MaxListedCandidates).ToArray()) + "。";
                return null;
            }

            return match;
        }

        // ── 主入口 ──────────────────────────────────────────────────────────────

        /// <summary>
        /// 追踪一个变量。plcName 仅用于输出标题；blocks 必须属于同一个 PLC。
        /// 找不到/歧义时返回 Ok=false（Code=VARIABLE_NOT_FOUND / VARIABLE_AMBIGUOUS），Text 是完整中文说明。
        /// </summary>
        internal static TraceResult Trace(string plcName, string variable, IList<BlockSource> blocks, IList<string> notes)
        {
            var totalRefs = 0;
            string normalized;
            try
            {
                normalized = NormalizeQuery(variable);
            }
            catch (ArgumentException ex)
            {
                return Fail("BAD_REQUEST", ex.Message);
            }

            if (normalized.Length == 0)
                return Fail("BAD_REQUEST", "请提供要追踪的变量名（如 中间变量.关门延时 或 关门延时）。");
            if (normalized.Length > MaxVariableChars)
                return Fail("BAD_REQUEST", "变量名过长，最多 " + MaxVariableChars + " 个字符。");

            string dbPart, memberPart;
            var qualified = SplitQuery(normalized, out dbPart, out memberPart);
            if (qualified && (dbPart.Length == 0 || memberPart.Length == 0))
                return Fail("BAD_REQUEST", "变量名格式应为“DB名.成员路径”（如 输入变量.自动运行信号），请检查点号两侧不能为空。");

            var plcLabel = string.IsNullOrWhiteSpace(plcName) ? "(未命名 PLC)" : plcName.Trim();

            // ── 解析所有块 ─────────────────────────────────────────────────────
            var dbs = new List<DbInfo>();
            var scans = new List<BlockScan>();
            var allNotes = new List<string>();
            if (notes != null) allNotes.AddRange(notes.Where(n => !string.IsNullOrWhiteSpace(n)));
            var categories = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in new[] { "FC", "FB", "OB", "DB" }) categories[key] = 0;
            var totalBlocks = 0;

            if (blocks != null)
            {
                foreach (var src in blocks)
                {
                    if (src == null) continue;
                    if (dbs.Count + scans.Count >= MaxBlocks)
                    {
                        allNotes.Add("块数超过扫描上限 " + MaxBlocks + "，其余块未扫描（结果可能不完整）。");
                        break;
                    }

                    totalBlocks++;
                    var kind = (src.Kind ?? string.Empty).Trim();
                    XDocument doc = null;
                    XElement root = null;
                    string parseError = null;
                    try
                    {
                        doc = ParseXml(src.Xml);
                        if (doc == null) parseError = "XML 为空";
                    }
                    catch (Exception ex)
                    {
                        parseError = ex.Message;
                    }

                    if (doc != null)
                    {
                        root = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal));
                        if (root == null)
                        {
                            parseError = "没有找到 SW.Blocks.* 程序块元素";
                        }
                        else if (kind.Length == 0)
                        {
                            kind = root.Name.LocalName.Substring("SW.Blocks.".Length);
                        }
                    }

                    var category = KindCategory(kind);
                    if (category != null)
                    {
                        categories[category] = categories[category] + 1;
                    }
                    else if (kind.Length > 0)
                    {
                        categories["其他:" + kind] = (categories.ContainsKey("其他:" + kind) ? categories["其他:" + kind] : 0) + 1;
                    }

                    if (parseError != null)
                    {
                        allNotes.Add("块 “" + (src.Name ?? "?") + "” 无法解析（" + Shorten(Clean(parseError), 120) + "），其结果可能不完整。");
                        continue;
                    }

                    if (IsDbKind(kind))
                    {
                        var db = ReadDb(src, kind, root);
                        if (db == null)
                            allNotes.Add("DB “" + (src.Name ?? "?") + "” 的 Interface 无法读取，未计入定义。");
                        else
                            dbs.Add(db);
                    }
                    else if (IsProgramKind(kind))
                    {
                        scans.Add(ScanProgramBlock(src, kind, root));
                    }
                    else
                    {
                        allNotes.Add("块 “" + (src.Name ?? "?") + "” 类型为 " + (kind.Length == 0 ? "未知" : kind) + "，不在 FC/FB/OB/DB 范围内，已跳过。");
                    }
                }
            }

            var kindSummary = BuildKindSummary(categories);
            var candidateList = new List<DbCandidate>();
            foreach (var db in dbs)
            {
                if (!DbMatches(db, dbPart, qualified)) continue;
                foreach (var member in db.Members)
                {
                    if (MemberMatches(member, memberPart, qualified))
                        candidateList.Add(new DbCandidate { Db = db, Member = member });
                }
            }

            if (candidateList.Count > 1)
                return AmbiguousDefinitions(plcLabel, normalized, candidateList);
            if (candidateList.Count == 1)
            {
                var chosen = candidateList[0];
                var resolved = chosen.Db.Name + "." + chosen.Member.Path;
                var refs = CollectMatchingRefs(scans, resolved);
                totalRefs = refs.Count;
                var text = BuildSuccess(plcLabel, normalized, resolved, chosen, dbs, scans, refs, totalBlocks,
                    kindSummary, allNotes, true, null);
                return Finish(text, totalRefs, resolved);
            }

            // ── 没有 DB 定义：按引用路径兜底（例如 DB 未导出/未定义也能给出引用）────────
            string resolvedMissing;
            bool referenceOnlyAmbiguous;
            var fallback = FindReferenceOnlyPath(scans, normalized, qualified, dbPart, memberPart, dbs,
                out resolvedMissing, out referenceOnlyAmbiguous);
            if (referenceOnlyAmbiguous)
            {
                var lines = new StringBuilder();
                lines.AppendLine("# 变量不唯一：" + normalized);
                lines.AppendLine();
                lines.AppendLine("在 PLC " + plcLabel + " 的 DB 定义中没有找到唯一匹配；按程序块里的访问路径找到多个候选，未自动选择：");
                foreach (var p in fallback.Take(MaxListedCandidates))
                    lines.AppendLine("- `" + p + "`");
                if (fallback.Count > MaxListedCandidates)
                    lines.AppendLine("- …还有 " + (fallback.Count - MaxListedCandidates) + " 个未列出");
                lines.AppendLine();
                lines.AppendLine("请用“DB名.成员路径”指明；若同名 DB 位于不同 PLC，请再用 plc 指定。");
                return new TraceResult { Ok = false, Code = "VARIABLE_AMBIGUOUS", Text = Cap(lines.ToString().TrimEnd(), out _) };
            }

            if (fallback.Count == 0)
            {
                var lines = new StringBuilder();
                lines.AppendLine("# 未找到变量：" + normalized);
                lines.AppendLine();
                lines.AppendLine("- PLC：" + plcLabel);
                lines.AppendLine("- 已扫描 " + totalBlocks + " 个块（" + kindSummary + "；DB 定义不算读/写）。");
                lines.AppendLine("- DB 成员定义：没有与 “" + normalized + "” 匹配的成员。");
                lines.AppendLine("- 程序块引用：没有与 “" + normalized + "” 匹配的全局变量访问。");
                var dbNameHit = dbs.FirstOrDefault(db => string.Equals(db.Name, dbPart.Length > 0 ? dbPart : normalized, StringComparison.OrdinalIgnoreCase));
                if (dbNameHit == null && !qualified)
                    dbNameHit = dbs.FirstOrDefault(db => string.Equals("DB" + db.Number, normalized, StringComparison.OrdinalIgnoreCase));
                if (dbNameHit != null)
                {
                    lines.AppendLine();
                    if (qualified)
                    {
                        lines.AppendLine("提示：DB “" + dbNameHit.Name + "” 存在，但没有找到成员 “" + memberPart + "”；可用 describe_db 查看该 DB 的成员名。");
                    }
                    else
                    {
                        lines.AppendLine("提示：“" + normalized + "” 是 DB 名称，不是成员；请写成 “" + dbNameHit.Name + ".成员名”。");
                        lines.AppendLine("该 DB 的成员可用 describe_db 查看。");
                    }
                }
                lines.AppendLine();
                lines.AppendLine("可能原因：名称写错、变量属于另一个 PLC、它是 PLC 变量表/局部变量，或所在块尚未解析。");
                lines.AppendLine("请核对名称后用 “DB名.成员路径” 重试（例如 中间变量.关门延时）；plc 参数当前为 “" + (plcName ?? string.Empty) + "”。");
                if (allNotes.Count > 0) AppendNotes(lines, allNotes);
                var notFound = new TraceResult { Ok = false, Code = "VARIABLE_NOT_FOUND", Text = Cap(lines.ToString().TrimEnd(), out _) };
                return notFound;
            }

            // 引用兜底命中唯一路径（或与查询同前缀的路径组）
            resolvedMissing = resolvedMissing ?? (qualified ? dbPart + "." + memberPart : normalized);
            var refsOnly = CollectMatchingRefs(scans, resolvedMissing);
            var textOnly = BuildSuccess(plcLabel, normalized, resolvedMissing, null, dbs, scans, refsOnly, totalBlocks,
                kindSummary, allNotes, false, null);
            return Finish(textOnly, refsOnly.Count, resolvedMissing);
        }

        private static TraceResult Fail(string code, string message)
        {
            return new TraceResult { Ok = false, Code = code, Text = message };
        }

        private static TraceResult Finish(string text, int refCount, string resolvedPath)
        {
            var truncated = false;
            var capped = Cap(text, out truncated);
            return new TraceResult
            {
                Ok = true,
                Text = capped,
                Truncated = truncated,
                ReferenceCount = refCount,
                ResolvedPath = resolvedPath
            };
        }

        private static string Cap(string text, out bool truncated)
        {
            truncated = false;
            if (text == null) return string.Empty;
            if (text.Length <= MaxOutputChars) return text;
            truncated = true;
            var cut = text.LastIndexOf('\n', MaxOutputChars - 160);
            if (cut < MaxOutputChars / 2) cut = MaxOutputChars - 160;
            return text.Substring(0, cut).TrimEnd()
                   + Environment.NewLine + Environment.NewLine
                   + "…（输出过长已截断：只显示前面的引用。请用“DB名.成员”缩小范围，或先按块用 read_block 查看。）";
        }

        // ── 查询与匹配 ──────────────────────────────────────────────────────────

        private static string NormalizeQuery(string variable)
        {
            var text = (variable ?? string.Empty).Trim();
            text = text.Trim('"', '\'', '“', '”', '‘', '’', '「', '」', '『', '』', '`');
            text = text.Replace('．', '.');
            if (text.Length == 0) return string.Empty;
            // 只去掉点号两侧的空白，保留名字内部可能的空格。
            var parts = text.Split('.');
            for (var i = 0; i < parts.Length; i++)
                parts[i] = parts[i].Trim().Trim('"', '\'', '“', '”', '‘', '’', '「', '」', '『', '』', '`');
            return string.Join(".", parts);
        }

        private static bool SplitQuery(string query, out string dbPart, out string memberPart)
        {
            var dot = query.IndexOf('.');
            if (dot < 0)
            {
                dbPart = string.Empty;
                memberPart = query;
                return false;
            }

            dbPart = query.Substring(0, dot).Trim();
            memberPart = query.Substring(dot + 1).Trim();
            return true;
        }

        private static bool DbMatches(DbInfo db, string dbPart, bool qualified)
        {
            if (!qualified || string.IsNullOrEmpty(dbPart)) return true;
            if (string.Equals(db.Name, dbPart, StringComparison.OrdinalIgnoreCase)) return true;
            var number = db.Number ?? string.Empty;
            if (number.Length > 0
                && (string.Equals("DB" + number, dbPart, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(number, dbPart, StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        private static bool MemberMatches(DbMember member, string memberPart, bool qualified)
        {
            if (qualified)
            {
                if (string.Equals(member.Path, memberPart, StringComparison.OrdinalIgnoreCase)) return true;
                // 查询写了 DB.成员名（只给末级名字，没写嵌套路径）时也接受。
                if (memberPart.IndexOf('.') < 0 && string.Equals(member.Name, memberPart, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }

            return string.Equals(member.Name, memberPart, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(member.Path, memberPart, StringComparison.OrdinalIgnoreCase);
        }

        private static TraceResult AmbiguousDefinitions(string plcLabel, string query, List<DbCandidate> candidates)
        {
            var lines = new StringBuilder();
            lines.AppendLine("# 变量不唯一：" + query);
            lines.AppendLine();
            lines.AppendLine("在 PLC " + plcLabel + " 中找到 " + candidates.Count + " 个匹配的 DB 成员定义，未自动选择：");
            var shown = 0;
            foreach (var c in candidates)
            {
                if (shown >= MaxListedCandidates)
                {
                    lines.AppendLine("- …还有 " + (candidates.Count - shown) + " 个未列出");
                    break;
                }
                shown++;
                lines.AppendLine((shown) + ". `" + c.Db.Name + "." + c.Member.Path + "`（DB " + c.Db.Name + " · "
                                 + c.Db.Kind + " · 编号 " + (string.IsNullOrEmpty(c.Db.Number) ? "?" : c.Db.Number)
                                 + " · " + (string.IsNullOrEmpty(c.Member.Section) ? "?" : c.Member.Section)
                                 + " · " + (string.IsNullOrEmpty(c.Member.Datatype) ? "类型未标注" : c.Member.Datatype)
                                 + (string.IsNullOrEmpty(c.Member.Comment) ? "" : " · 注释：" + Shorten(c.Member.Comment, 30)) + "）");
            }
            lines.AppendLine();
            lines.AppendLine("请用 “DB名.成员路径” 重试来唯一指定（例如 `" + candidates[0].Db.Name + "." + candidates[0].Member.Path + "`）。");
            lines.AppendLine("若同名 DB 位于不同 PLC，请再用 plc 参数指定。");
            return new TraceResult { Ok = false, Code = "VARIABLE_AMBIGUOUS", Text = lines.ToString().TrimEnd() };
        }

        /// <summary>没有定义时按访问路径兜底：返回匹配的“唯一访问路径”列表（多于 1 个视为歧义）。</summary>
        private static List<string> FindReferenceOnlyPath(
            List<BlockScan> scans, string query, bool qualified, string dbPart, string memberPart,
            List<DbInfo> dbs, out string resolvedPath, out bool ambiguous)
        {
            resolvedPath = null;
            ambiguous = false;
            var allRefs = scans.SelectMany(s => s.References).ToList();
            var distinct = new List<string>();

            if (qualified)
            {
                // “DB1.成员” 这类用编号写的查询，如果 DB 定义能提供名字，转成 DB 名再匹配引用。
                var qDb = dbPart;
                var dbByNumber = dbs.FirstOrDefault(db => string.Equals("DB" + db.Number, dbPart, StringComparison.OrdinalIgnoreCase)
                                                          || string.Equals(db.Number, dbPart, StringComparison.OrdinalIgnoreCase));
                if (dbByNumber != null) qDb = dbByNumber.Name;
                var qpath = qDb + "." + memberPart;
                var matchedRefs = CollectMatchingRefs(scans, qpath);
                if (matchedRefs.Count == 0) return new List<string>();
                resolvedPath = qpath;
                return new List<string> { qpath };
            }

            foreach (var r in allRefs)
            {
                if (!LastComponentEquals(r.Path, query)) continue;
                if (!distinct.Any(p => string.Equals(p, r.Path, StringComparison.OrdinalIgnoreCase)))
                    distinct.Add(r.Path);
            }

            if (distinct.Count > 1)
            {
                ambiguous = true;
                return distinct;
            }

            if (distinct.Count == 1)
            {
                resolvedPath = distinct[0];
                return distinct;
            }

            return distinct;
        }

        private static bool LastComponentEquals(string path, string name)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(name)) return false;
            var dot = path.LastIndexOf('.');
            var leaf = dot < 0 ? path : path.Substring(dot + 1);
            return string.Equals(leaf, name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>actual 是程序块里真实访问路径，target 是已定位的变量全路径。</summary>
        private static string MatchRelation(string actual, string target)
        {
            if (string.IsNullOrEmpty(actual) || string.IsNullOrEmpty(target)) return null;
            if (string.Equals(actual, target, StringComparison.OrdinalIgnoreCase)) return "精确";
            if (actual.StartsWith(target + ".", StringComparison.OrdinalIgnoreCase)) return "经子成员";
            if (target.StartsWith(actual + ".", StringComparison.OrdinalIgnoreCase)) return "经上级结构";
            return null;
        }

        private static List<Reference> CollectMatchingRefs(List<BlockScan> scans, string targetPath)
        {
            var result = new List<Reference>();
            foreach (var scan in scans)
            {
                foreach (var r in scan.References)
                {
                    var relation = MatchRelation(r.Path, targetPath);
                    if (relation == null) continue;
                    var copy = r.Clone();
                    copy.MatchRelation = relation;
                    result.Add(copy);
                }
            }
            return result;
        }

        // ── 输出 ────────────────────────────────────────────────────────────────

        private static string BuildSuccess(
            string plcLabel, string query, string resolvedPath, DbCandidate candidate, List<DbInfo> dbs,
            List<BlockScan> scans, List<Reference> refs, int totalBlocks, string kindSummary,
            List<string> notes, bool hasDefinition, string unused)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 跨块变量追踪：" + query);
            sb.AppendLine();
            sb.AppendLine("- PLC：" + plcLabel);
            sb.AppendLine("- 已扫描：" + totalBlocks + " 个块（" + kindSummary + "）；DB 定义不算读/写，也不导出未解析块。");
            if (hasDefinition) sb.AppendLine("- 定位：" + query + " → `" + resolvedPath + "`");
            else sb.AppendLine("- 定位：" + query + " → `" + resolvedPath + "`（没有本地 DB 定义，按程序块中的引用路径匹配）");
            sb.AppendLine();

            if (hasDefinition && candidate != null)
            {
                var m = candidate.Member;
                var db = candidate.Db;
                sb.AppendLine("## 变量定义（来自 DB " + db.Name + "）");
                sb.AppendLine("- DB：" + db.Name + "（" + db.Kind + "，编号 " + (string.IsNullOrEmpty(db.Number) ? "?" : db.Number)
                              + "，MemoryLayout " + (string.IsNullOrEmpty(db.MemoryLayout) ? "未标注" : db.MemoryLayout) + "）");
                sb.AppendLine("- 成员：" + m.Path + "（" + (string.IsNullOrEmpty(m.Section) ? "Section 未标注" : m.Section) + "，第 " + m.Index + " 个成员）");
                sb.AppendLine("  - 类型：" + (string.IsNullOrEmpty(m.Datatype) ? "未标注" : m.Datatype)
                              + " ｜ 初值：" + (string.IsNullOrEmpty(m.StartValue) ? "未设置" : m.StartValue)
                              + " ｜ Remanence：" + (string.IsNullOrEmpty(m.Remanence) ? "未标注" : m.Remanence)
                              + " ｜ Accessibility：" + (string.IsNullOrEmpty(m.Accessibility) ? "未标注" : m.Accessibility)
                              + " ｜ 注释：" + (string.IsNullOrEmpty(m.Comment) ? "无" : m.Comment));
                var header = DbSummaryHeader(db);
                if (!string.IsNullOrEmpty(header))
                {
                    sb.AppendLine("- DB 概览（复用 DbSummary 解析）：");
                    foreach (var line in header.Split('\n'))
                        if (line.Trim().Length > 0) sb.AppendLine("  - " + line.TrimEnd());
                }
                if (dbs.Count > 1 || !string.IsNullOrEmpty(m.Comment))
                {
                    // 额外给出一行“同名成员候选”提示：只提示，不改变已唯一选中的定义。
                    var otherSameName = new List<string>();
                    foreach (var d in dbs)
                    {
                        if (ReferenceEquals(d, db)) continue;
                        foreach (var mm in d.Members)
                            if (string.Equals(mm.Name, m.Name, StringComparison.OrdinalIgnoreCase))
                                otherSameName.Add(d.Name + "." + mm.Path);
                    }
                    if (otherSameName.Count > 0)
                        sb.AppendLine("- 备注：其他 DB 里还有同名成员 " + string.Join("、", otherSameName.Take(5).ToArray())
                                      + "；本结果只追踪已由“" + (query.IndexOf('.') >= 0 ? "DB.成员" : "成员名") + "”唯一定位的这一个。");
                }
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine("## 变量定义");
                sb.AppendLine("- 未在当前 PLC 的 DB 成员定义中找到与 “" + query + "” 匹配的成员；以下按程序块中的全局变量访问路径 `" + resolvedPath + "` 匹配。");
                sb.AppendLine("- 没有 DB 定义可核对类型/初值/注释；命中可能来自 PLC 变量（单段路径）或尚未导出的 DB，请结合变量表/块内容核对。");
                sb.AppendLine();
            }

            var read = refs.Count(r => r.Role == RoleRead);
            var write = refs.Count(r => r.Role == RoleWrite);
            var both = refs.Count(r => r.Role == RoleBoth);
            var unknown = refs.Count(r => r.Role == RoleUnknown);
            var hitBlocks = scans.Where(s => refs.Any(r => ReferenceEquals(r.Block, s))).ToList();

            sb.AppendLine("## 读写引用");
            sb.AppendLine("共 " + refs.Count + " 处（读 " + read + "、写 " + write + "、读写 " + both + "、未知 " + unknown
                          + "），命中 " + hitBlocks.Count + " 个程序块（共扫描 " + scans.Count + " 个 FC/FB/OB）。");
            if (refs.Count == 0)
            {
                sb.AppendLine();
                sb.AppendLine("未在已解析的 FC/FB/OB 源码中发现对 `" + resolvedPath + "` 的读写引用。");
                sb.AppendLine("可能没有被程序使用，或位于未能解析的块/语言中；请查看下方“解析提示”。");
            }
            else
            {
                sb.AppendLine();
                foreach (var scan in hitBlocks)
                {
                    var blockRefs = refs.Where(r => ReferenceEquals(r.Block, scan)).ToList();
                    var numberPrefix = scan.Number > 0 ? scan.Kind + scan.Number : scan.Kind;
                    sb.AppendLine("### " + numberPrefix + " " + scan.Name + "（" + scan.Kind + " · "
                                  + (string.IsNullOrEmpty(scan.Language) ? "语言未标注" : scan.Language)
                                  + "，" + scan.NetworkCount + " 个网络，命中 " + blockRefs.Count + " 处）");
                    foreach (var r in blockRefs)
                    {
                        var line = new StringBuilder();
                        line.Append("- 网络 ").Append(r.Network);
                        if (!string.IsNullOrEmpty(r.NetworkTitle))
                            line.Append("「").Append(Shorten(r.NetworkTitle, 36)).Append("」");
                        line.Append("｜").Append(RoleLabel(r.Role));
                        line.Append("｜").Append(string.IsNullOrEmpty(r.Part) ? "Access" : r.Part);
                        line.Append("(UId=").Append(r.Uid);
                        if (!string.IsNullOrEmpty(r.Pin)) line.Append(", ").Append(r.Pin);
                        line.Append(")");
                        line.Append("｜").Append(string.IsNullOrEmpty(r.RoleNote) ? "未说明" : r.RoleNote);
                        line.Append("｜`").Append(r.Path).Append("`");
                        if (!string.IsNullOrEmpty(r.MatchRelation) && r.MatchRelation != "精确")
                            line.Append("（").Append(r.MatchRelation).Append("访问）");
                        sb.AppendLine(line.ToString());
                    }
                    sb.AppendLine();
                }
            }

            sb.AppendLine("说明：读/写角色由 SimaticML 的元件引脚/令牌位置推断：LAD 按 Coil/S/Coil/触点/比较/数学 out/Move/Convert/边沿位等引脚判断；SCL 按顶层 `:=` 左值与 `=>` 输出参数判断，其余为读；STL/FBD 等未能识别结构时只标“未知”。UId 只在所在网络内唯一。");
            sb.AppendLine("本工具只读：导出的是临时 XML 副本，不写工程、不编译、不调用在线接口。");
            if (notes != null && notes.Count > 0) AppendNotes(sb, notes);
            return sb.ToString().TrimEnd();
        }

        private static void AppendNotes(StringBuilder sb, List<string> notes)
        {
            sb.AppendLine();
            sb.AppendLine("## 解析提示（结果可能不完整）");
            foreach (var note in notes.Take(8)) sb.AppendLine("- " + note);
            if (notes.Count > 8) sb.AppendLine("- …还有 " + (notes.Count - 8) + " 条提示未列出");
        }

        private static string DbSummaryHeader(DbInfo db)
        {
            try
            {
                var summary = DbSummary.Describe(db.Xml, 0, 1);
                var lines = summary.Text.Replace("\r\n", "\n").Split('\n');
                var header = new List<string>();
                foreach (var line in lines)
                {
                    if (line.StartsWith("分页：", StringComparison.Ordinal)) break;
                    if (line.Trim().Length > 0) header.Add(line);
                }
                return string.Join("\n", header.ToArray());
            }
            catch
            {
                return "（DbSummary 无法解析该 DB XML；以上成员信息来自块 XML 的直接读取）";
            }
        }

        private static string RoleLabel(string role)
        {
            if (role == RoleRead) return "读";
            if (role == RoleWrite) return "写";
            if (role == RoleBoth) return "读/写";
            return "未知";
        }

        private const string RoleRead = "读";
        private const string RoleWrite = "写";
        private const string RoleBoth = "读写";
        private const string RoleUnknown = "未知";

        private static string BuildKindSummary(Dictionary<string, int> categories)
        {
            var parts = new List<string> { "FC " + categories["FC"], "FB " + categories["FB"], "OB " + categories["OB"], "DB " + categories["DB"] };
            foreach (var pair in categories.Where(p => p.Key.StartsWith("其他:", StringComparison.Ordinal)))
                parts.Add(pair.Key.Substring("其他:".Length) + " " + pair.Value);
            return string.Join("、", parts.ToArray());
        }

        private static string Shorten(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            value = value.Trim();
            if (value.Length <= max) return value;
            return value.Substring(0, Math.Max(0, max - 1)) + "…";
        }

        // ── XML 基础工具 ────────────────────────────────────────────────────────

        private static XDocument ParseXml(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml)) return null;
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true
            };
            using (var reader = XmlReader.Create(new StringReader(xml), settings))
            {
                return XDocument.Load(reader, LoadOptions.None);
            }
        }

        private static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return Regex.Replace(value, @"\s+", " ").Trim();
        }

        private static bool IsDbKind(string kind)
        {
            var k = (kind ?? string.Empty).Trim();
            return k.EndsWith("DB", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsProgramKind(string kind)
        {
            var k = (kind ?? string.Empty).Trim();
            return string.Equals(k, "FC", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(k, "FB", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(k, "OB", StringComparison.OrdinalIgnoreCase);
        }

        private static string KindCategory(string kind)
        {
            var k = (kind ?? string.Empty).Trim();
            if (k.Length == 0) return null;
            if (k.EndsWith("DB", StringComparison.OrdinalIgnoreCase)) return "DB";
            if (string.Equals(k, "FC", StringComparison.OrdinalIgnoreCase)) return "FC";
            if (string.Equals(k, "FB", StringComparison.OrdinalIgnoreCase)) return "FB";
            if (string.Equals(k, "OB", StringComparison.OrdinalIgnoreCase)) return "OB";
            return null;
        }

        private static bool IsGlobalAccess(XElement element)
        {
            return element.Name.LocalName == "Access"
                   && string.Equals(((string)element.Attribute("Scope") ?? string.Empty).Trim(), "GlobalVariable", StringComparison.OrdinalIgnoreCase);
        }

        private static List<AccessData> TopGlobalAccesses(XElement scope)
        {
            var result = new List<AccessData>();
            foreach (var element in scope.Descendants().Where(IsGlobalAccess))
            {
                if (element.Ancestors().Any(a => a.Name.LocalName == "Access")) continue;
                var path = AccessPath(element);
                if (path.Length == 0) continue;
                result.Add(new AccessData
                {
                    Uid = ((string)element.Attribute("UId") ?? string.Empty).Trim(),
                    Path = path
                });
            }
            return result;
        }

        /// <summary>取 Symbol/Component 的逐级名字；数组下标的嵌套 Access 属于下标，不计入变量路径。</summary>
        private static string AccessPath(XElement access)
        {
            var symbol = access.Elements().FirstOrDefault(e => e.Name.LocalName == "Symbol");
            if (symbol == null) return string.Empty;
            var parts = new List<string>();
            foreach (var component in symbol.Descendants().Where(e => e.Name.LocalName == "Component"))
            {
                var nested = false;
                for (var parent = component.Parent; parent != null && parent != symbol; parent = parent.Parent)
                {
                    if (parent.Name.LocalName == "Access") { nested = true; break; }
                }
                if (nested) continue;
                var name = Clean((string)component.Attribute("Name"));
                if (name.Length > 0) parts.Add(name);
            }
            return string.Join(".", parts.ToArray());
        }

        // ── DB 定义 ─────────────────────────────────────────────────────────────

        private sealed class DbMember
        {
            public int Index;
            public string Section;
            public string Name;
            public string Path;
            public string Datatype;
            public string StartValue;
            public string Remanence;
            public string Accessibility;
            public string Comment;
        }

        private sealed class DbInfo
        {
            public string Name;
            public string Kind;
            public string Number;
            public string MemoryLayout;
            public string Xml;
            public List<DbMember> Members = new List<DbMember>();
        }

        private sealed class DbCandidate
        {
            public DbInfo Db;
            public DbMember Member;
        }

        private static DbInfo ReadDb(BlockSource source, string kind, XElement root)
        {
            var db = new DbInfo
            {
                Name = source.Name,
                Kind = kind,
                Number = source.Number > 0 ? source.Number.ToString() : string.Empty,
                Xml = source.Xml
            };
            var attrList = root.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList");
            if (attrList != null)
            {
                var xmlName = Clean(ValueOf(attrList, "Name"));
                if (!string.IsNullOrEmpty(xmlName)) db.Name = xmlName;
                var xmlNumber = Clean(ValueOf(attrList, "Number"));
                if (!string.IsNullOrEmpty(xmlNumber)) db.Number = xmlNumber;
                db.MemoryLayout = Clean(ValueOf(attrList, "MemoryLayout"));
            }

            var iface = attrList == null ? null : attrList.Elements().FirstOrDefault(e => e.Name.LocalName == "Interface");
            var sections = iface == null ? null : iface.Descendants().FirstOrDefault(e => e.Name.LocalName == "Sections");
            if (sections == null) return null;

            foreach (var section in sections.Elements().Where(e => e.Name.LocalName == "Section"))
            {
                var sectionName = Clean((string)section.Attribute("Name"));
                if (sectionName.Length == 0) sectionName = "(未命名 Section)";
                foreach (var member in section.Elements().Where(e => e.Name.LocalName == "Member"))
                    AddDbMember(db.Members, member, sectionName, string.Empty);
            }
            return db;
        }

        private static void AddDbMember(List<DbMember> rows, XElement member, string section, string parentPath)
        {
            var name = Clean((string)member.Attribute("Name"));
            if (name.Length == 0) name = "(未命名成员)";
            var path = string.IsNullOrEmpty(parentPath) ? name : parentPath + "." + name;
            rows.Add(new DbMember
            {
                Index = rows.Count + 1,
                Section = section,
                Name = name,
                Path = path,
                Datatype = Clean((string)member.Attribute("Datatype")),
                Remanence = Clean((string)member.Attribute("Remanence")),
                Accessibility = Clean((string)member.Attribute("Accessibility")),
                StartValue = StartValueOf(member),
                Comment = CommentOf(member)
            });
            foreach (var child in member.Elements().Where(e => e.Name.LocalName == "Member"))
                AddDbMember(rows, child, section, path);
        }

        private static string ValueOf(XElement attrList, string localName)
        {
            var element = attrList.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
            return element == null ? string.Empty : element.Value;
        }

        private static string StartValueOf(XElement member)
        {
            var values = OwnElements(member, "StartValue")
                .Select(e => Clean(e.Value))
                .Where(v => v.Length > 0)
                .ToList();
            if (values.Count == 0)
            {
                var attribute = member.Attribute("StartValue");
                if (attribute != null && Clean(attribute.Value).Length > 0) values.Add(Clean(attribute.Value));
            }
            return values.Count == 0 ? string.Empty : string.Join(" / ", values.Distinct().ToArray());
        }

        private static string CommentOf(XElement member)
        {
            var comments = new List<string>();
            foreach (var comment in OwnElements(member, "Comment"))
            {
                var texts = comment.Descendants()
                    .Where(e => e.Name.LocalName == "Text")
                    .Select(e => Clean(e.Value))
                    .Where(t => t.Length > 0)
                    .Distinct()
                    .ToList();
                if (texts.Count > 0) comments.Add(string.Join(" / ", texts.ToArray()));
                else
                {
                    var whole = Clean(comment.Value);
                    if (whole.Length > 0) comments.Add(whole);
                }
            }
            var attribute = member.Attribute("Comment");
            if (attribute != null && Clean(attribute.Value).Length > 0) comments.Add(Clean(attribute.Value));
            return comments.Count == 0 ? string.Empty : string.Join(" / ", comments.Distinct().ToArray());
        }

        /// <summary>只看 Member 自己层级里的内容，跳过嵌套子成员（与 DbSummary 的口径一致）。</summary>
        private static IEnumerable<XElement> OwnElements(XElement root, string localName)
        {
            foreach (var child in root.Elements())
            {
                if (child.Name.LocalName == "Member") continue;
                if (child.Name.LocalName == localName) yield return child;
                foreach (var nested in OwnElements(child, localName)) yield return nested;
            }
        }

        // ── 程序块扫描 ──────────────────────────────────────────────────────────

        private sealed class AccessData
        {
            public string Uid;
            public string Path;
        }

        private sealed class LadBinding
        {
            public string Role;
            public string RoleNote;
            public string Part;
            public string Pin;
            public string PartUid;
        }

        private sealed class Reference
        {
            public BlockScan Block;
            public int Network;
            public string NetworkTitle;
            public string Path;
            public string Uid;
            public string Part;
            public string Pin;
            public string Role;
            public string RoleNote;
            public string MatchRelation;

            public Reference Clone()
            {
                return new Reference
                {
                    Block = Block, Network = Network, NetworkTitle = NetworkTitle, Path = Path, Uid = Uid, Part = Part, Pin = Pin,
                    Role = Role, RoleNote = RoleNote, MatchRelation = MatchRelation
                };
            }
        }

        private sealed class BlockScan
        {
            public string Name;
            public string Kind;
            public int Number;
            public string Language;
            public int NetworkCount;
            public int UnrecognizedNetworks;
            public List<Reference> References = new List<Reference>();
        }

        private static BlockScan ScanProgramBlock(BlockSource src, string kind, XElement root)
        {
            var scan = new BlockScan
            {
                Name = string.IsNullOrEmpty(src.Name) ? "?" : src.Name,
                Kind = kind,
                Number = src.Number,
                Language = (src.Language ?? string.Empty).Trim()
            };
            var attrList = root.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList");
            if (attrList != null)
            {
                var xmlLang = Clean(ValueOf(attrList, "ProgrammingLanguage"));
                if (xmlLang.Length > 0) scan.Language = xmlLang;
            }

            var units = root.Descendants().Where(e => e.Name.LocalName == "SW.Blocks.CompileUnit").ToList();
            scan.NetworkCount = units.Count;
            for (var i = 0; i < units.Count; i++)
            {
                var unit = units[i];
                var unitAttrs = unit.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList");
                var source = unitAttrs == null ? null : unitAttrs.Elements().FirstOrDefault(e => e.Name.LocalName == "NetworkSource");
                if (source == null) continue;
                var title = NetworkTitle(unit);
                var hasFlgNet = source.Descendants().Any(e => e.Name.LocalName == "FlgNet");
                var hasStructured = source.Descendants().Any(e => e.Name.LocalName == "StructuredText");
                if (hasFlgNet)
                    ScanLad(source, scan, i + 1, title);
                else if (hasStructured)
                    ScanStructuredText(source, scan, i + 1, title);
                else if (source.Descendants().Any(IsGlobalAccess))
                    ScanOpaque(source, scan, i + 1, title, scan.Language);
                else if (source.Elements().Any())
                    scan.UnrecognizedNetworks++;
            }
            return scan;
        }

        private static string NetworkTitle(XElement unit)
        {
            var objectList = unit.Elements().FirstOrDefault(e => e.Name.LocalName == "ObjectList");
            if (objectList == null) return string.Empty;
            var title = objectList.Elements().FirstOrDefault(e => e.Name.LocalName == "MultilingualText"
                && string.Equals((string)e.Attribute("CompositionName"), "Title", StringComparison.OrdinalIgnoreCase));
            if (title == null) return string.Empty;
            var text = title.Descendants().Where(e => e.Name.LocalName == "Text")
                .Select(e => Clean(e.Value)).FirstOrDefault(v => v.Length > 0);
            return text ?? string.Empty;
        }

        private static void ScanLad(XElement networkSource, BlockScan scan, int network, string title)
        {
            var flg = networkSource.Descendants().FirstOrDefault(e => e.Name.LocalName == "FlgNet");
            if (flg == null) return;
            var partsElement = flg.Elements().FirstOrDefault(e => e.Name.LocalName == "Parts");
            var wiresElement = flg.Elements().FirstOrDefault(e => e.Name.LocalName == "Wires");
            var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (partsElement != null)
            {
                foreach (var part in partsElement.Elements().Where(e => e.Name.LocalName == "Part"))
                {
                    var uid = ((string)part.Attribute("UId") ?? string.Empty).Trim();
                    if (uid.Length == 0) continue;
                    parts[uid] = (string)part.Attribute("Name") ?? string.Empty;
                }
            }

            var accesses = TopGlobalAccesses(flg);
            var bindings = new List<LadBinding>[accesses.Count];
            for (var i = 0; i < bindings.Length; i++) bindings[i] = new List<LadBinding>();

            var byUid = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < accesses.Count; i++)
            {
                var uid = accesses[i].Uid;
                if (uid.Length == 0) continue;
                if (!byUid.ContainsKey(uid)) byUid[uid] = new List<int>();
                byUid[uid].Add(i);
            }

            if (wiresElement != null)
            {
                foreach (var wire in wiresElement.Elements().Where(e => e.Name.LocalName == "Wire"))
                {
                    var idents = wire.Elements().Where(e => e.Name.LocalName == "IdentCon")
                        .Select(e => ((string)e.Attribute("UId") ?? string.Empty).Trim()).Where(u => u.Length > 0).ToList();
                    var pins = wire.Elements().Where(e => e.Name.LocalName == "NameCon")
                        .Select(e => new { Uid = ((string)e.Attribute("UId") ?? string.Empty).Trim(), Name = ((string)e.Attribute("Name") ?? string.Empty).Trim() })
                        .Where(p => p.Uid.Length > 0 && p.Name.Length > 0).ToList();
                    if (idents.Count == 0 || pins.Count == 0) continue;

                    foreach (var ident in idents)
                    {
                        List<int> indexes;
                        if (!byUid.TryGetValue(ident, out indexes)) continue;
                        foreach (var pin in pins)
                        {
                            string partName;
                            if (!parts.TryGetValue(pin.Uid, out partName)) continue;
                            var role = ClassifyLadPin(partName, pin.Name);
                            foreach (var index in indexes)
                            {
                                var exists = bindings[index].Any(b => b.Role == role.Role && b.RoleNote == role.Note
                                                                      && string.Equals(b.Part, partName, StringComparison.OrdinalIgnoreCase)
                                                                      && string.Equals(b.Pin, pin.Name, StringComparison.OrdinalIgnoreCase)
                                                                      && string.Equals(b.PartUid, pin.Uid, StringComparison.OrdinalIgnoreCase));
                                if (exists) continue;
                                bindings[index].Add(new LadBinding
                                {
                                    Role = role.Role, RoleNote = role.Note, Part = partName, Pin = pin.Name, PartUid = pin.Uid
                                });
                            }
                        }
                    }
                }
            }

            for (var i = 0; i < accesses.Count; i++)
            {
                var access = accesses[i];
                if (bindings[i].Count == 0)
                {
                    AddReference(scan, network, title, access, "Access", string.Empty, RoleUnknown, "未见引脚连线，无法判断读/写", null);
                    continue;
                }
                foreach (var b in bindings[i])
                    AddReference(scan, network, title, access, b.Part, b.Pin, b.Role, b.RoleNote, b.PartUid);
            }
        }

        private static void AddReference(BlockScan scan, int network, string title, AccessData access,
            string part, string pin, string role, string note, string uidOverride)
        {
            scan.References.Add(new Reference
            {
                Block = scan,
                Network = network,
                NetworkTitle = title ?? string.Empty,
                Path = access.Path,
                Uid = string.IsNullOrEmpty(uidOverride) ? access.Uid : uidOverride,
                Part = part,
                Pin = pin,
                Role = role,
                RoleNote = note ?? string.Empty
            });
        }

        private struct PinRole
        {
            public string Role;
            public string Note;
        }

        private static PinRole R(string role, string note)
        {
            return new PinRole { Role = role, Note = note };
        }

        private static bool IsInPin(string pin)
        {
            return pin == "in" || Regex.IsMatch(pin, @"^in\d+$", RegexOptions.IgnoreCase);
        }

        private static bool IsOutPin(string pin)
        {
            return pin == "out" || Regex.IsMatch(pin, @"^out\d+$", RegexOptions.IgnoreCase);
        }

        /// <summary>LAD 元件引脚 → 读/写。只对已知元件和已知引脚下结论，其余返回“未知”。</summary>
        private static PinRole ClassifyLadPin(string partName, string pinName)
        {
            var part = (partName ?? string.Empty).Trim().ToLowerInvariant();
            var pin = (pinName ?? string.Empty).Trim().ToLowerInvariant();
            switch (part)
            {
                case "coil":
                    if (pin == "operand") return R(RoleWrite, "线圈输出");
                    break;
                case "scoil":
                    if (pin == "operand") return R(RoleWrite, "置位线圈 S（写）");
                    break;
                case "rcoil":
                    if (pin == "operand") return R(RoleWrite, "复位线圈 R（写）");
                    break;
                case "contact":
                    if (pin == "operand") return R(RoleRead, "常开/常闭触点");
                    break;
                case "pcontact":
                case "ncontact":
                    if (pin == "operand") return R(RoleRead, "边沿触点操作数（读）");
                    if (pin == "bit") return R(RoleBoth, "边沿存储位（读旧值并写新值）");
                    break;
                case "eq":
                case "ne":
                case "ge":
                case "le":
                case "gt":
                case "lt":
                    if (IsInPin(pin) || pin == "operand") return R(RoleRead, "比较输入" + (pin.Length == 0 ? "" : " " + pin.ToUpperInvariant()));
                    break;
                case "add":
                case "sub":
                case "mul":
                case "div":
                case "mod":
                    if (IsInPin(pin)) return R(RoleRead, "算术输入 " + pin.ToUpperInvariant());
                    if (IsOutPin(pin)) return R(RoleWrite, "算术结果输出 " + pin.ToUpperInvariant());
                    break;
                case "move":
                    if (IsInPin(pin)) return R(RoleRead, "传送源（读）");
                    if (IsOutPin(pin)) return R(RoleWrite, "传送目标（写）");
                    break;
                case "convert":
                    if (IsInPin(pin)) return R(RoleRead, "转换源（读）");
                    if (IsOutPin(pin)) return R(RoleWrite, "转换目标（写）");
                    break;
                case "ton":
                case "tof":
                case "tp":
                case "tonr":
                case "tofr":
                    if (pin == "in") return R(RoleRead, "定时器使能 IN（读）");
                    if (pin == "pt") return R(RoleRead, "定时器预置值 PT（读）");
                    if (pin == "et") return R(RoleWrite, "定时器当前值 ET（写）");
                    if (pin == "q") return R(RoleRead, "定时器输出 Q（读）");
                    if (pin == "r") return R(RoleRead, "定时器复位 R（读）");
                    break;
                case "ctu":
                case "ctd":
                case "ctud":
                    if (pin == "cu" || pin == "cd" || pin == "r" || pin == "ld" || pin == "pv" || pin == "s")
                        return R(RoleRead, "计数器输入 " + pin.ToUpperInvariant() + "（读）");
                    if (pin == "cv") return R(RoleWrite, "计数器当前值 CV（写）");
                    if (pin == "q" || pin == "qd") return R(RoleRead, "计数器状态 " + pin.ToUpperInvariant() + "（读）");
                    break;
                case "sr":
                case "rs":
                    if (pin == "operand") return R(RoleWrite, "置位/复位输出（写）");
                    if (pin == "s" || pin == "r" || pin == "r1" || pin == "set" || pin == "reset")
                        return R(RoleRead, "置位/复位条件（读）");
                    if (pin == "q") return R(RoleRead, "置位/复位输出状态（读）");
                    break;
            }
            return R(RoleUnknown, "未识别的元件/引脚（不判断读/写）");
        }

        /// <summary>
        /// SCL：StructuredText 是 Token/Access 流。顶层 := 左边最近一个 Access 为写；=> 后一个 Access 为写；
        /// 其余 Access 为读；调用参数等无明确方向的结构标“未知”。
        /// </summary>
        private static void ScanStructuredText(XElement networkSource, BlockScan scan, int network, string title)
        {
            var st = networkSource.Descendants().FirstOrDefault(e => e.Name.LocalName == "StructuredText");
            if (st == null) return;
            var events = new List<SclEvent>();
            var depth = 0;
            foreach (var element in st.Descendants())
            {
                if (element.Name.LocalName == "Token")
                {
                    var text = ((string)element.Attribute("Text") ?? string.Empty).Trim();
                    if (text.Length == 0 && !element.HasElements) text = Clean(element.Value);
                    if (text == ")" || text == "]") depth = Math.Max(0, depth - 1);
                    events.Add(new SclEvent { IsAccess = false, Token = text, Depth = depth });
                    if (text == "(" || text == "[") depth++;
                    if (text == ";") depth = 0;
                    continue;
                }

                if (!IsGlobalAccess(element)) continue;
                if (element.Ancestors().Any(a => a.Name.LocalName == "Access")) continue;
                var path = AccessPath(element);
                if (path.Length == 0) continue;
                var inCall = false;
                for (var parent = element.Parent; parent != null && parent != st; parent = parent.Parent)
                {
                    if (parent.Name.LocalName == "CallInfo" || parent.Name.LocalName == "Call") { inCall = true; break; }
                }
                events.Add(new SclEvent
                {
                    IsAccess = true,
                    Depth = depth,
                    InCall = inCall,
                    Access = new AccessData { Uid = ((string)element.Attribute("UId") ?? string.Empty).Trim(), Path = path }
                });
            }

            for (var i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (e.IsAccess || e.Token != ":=" || e.Depth != 0) continue;
                for (var j = i - 1; j >= 0; j--)
                {
                    if (!events[j].IsAccess) continue;
                    MarkSclWrite(events[j], "SCL 赋值左值（:=）");
                    break;
                }
            }

            for (var i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (e.IsAccess || e.Token != "=>") continue;
                for (var j = i + 1; j < events.Count; j++)
                {
                    if (!events[j].IsAccess) continue;
                    MarkSclWrite(events[j], "SCL 输出参数（=>）");
                    break;
                }
            }

            foreach (var e in events)
            {
                if (!e.IsAccess) continue;
                if (string.IsNullOrEmpty(e.Role))
                {
                    if (e.InCall)
                    {
                        e.Role = RoleUnknown;
                        e.Note = "SCL 调用参数（未解析出方向，不判断读/写）";
                    }
                    else
                    {
                        e.Role = RoleRead;
                        e.Note = "SCL 表达式/实参（读）";
                    }
                }
                AddReference(scan, network, title, e.Access, "SCL", string.Empty, e.Role, e.Note, null);
            }
        }

        private sealed class SclEvent
        {
            public bool IsAccess;
            public bool InCall;
            public string Token;
            public int Depth;
            public AccessData Access;
            public string Role;
            public string Note;
        }

        private static void MarkSclWrite(SclEvent e, string note)
        {
            if (!string.IsNullOrEmpty(e.Role)) return;
            e.Role = RoleWrite;
            e.Note = note;
        }

        /// <summary>STL / FBD / 其他无法可靠判断方向的源码结构：只列“引用”，不判读/写。</summary>
        private static void ScanOpaque(XElement networkSource, BlockScan scan, int network, string title, string language)
        {
            var langLabel = string.IsNullOrEmpty(language) ? "非 LAD/SCL" : language;
            foreach (var access in TopGlobalAccesses(networkSource))
            {
                AddReference(scan, network, title, access, "Access", string.Empty, RoleUnknown,
                    langLabel + " 结构：只判定为引用（角色未知）", null);
            }
        }
    }
}
