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
    /// 把 TIA Openness 导出的 DB SimaticML 压成“DB 属性 + Section/成员摘要”的纯文本。
    /// 只读解析：不写工程、不返回整段 XML；成员按层级展平成带路径的行，可用 offset/limit 分页。
    /// </summary>
    internal static class DbSummary
    {
        internal const int DefaultLimit = 200;
        internal const int MaxLimit = 500;

        private static readonly string[] DbKinds = { "GlobalDB", "InstanceDB", "ArrayDB" };

        internal sealed class NotADbException : Exception
        {
            internal NotADbException(string message) : base(message) { }
        }

        internal sealed class Result
        {
            internal string Text { get; set; }
            internal string DbName { get; set; }
            internal string DbKind { get; set; }
            internal int TotalMembers { get; set; }
            internal int Offset { get; set; }
            internal int Limit { get; set; }
            internal int Returned { get; set; }
            internal bool HasMore { get { return Offset + Returned < TotalMembers; } }
        }

        private sealed class MemberRow
        {
            internal int Index { get; set; }
            internal string Section { get; set; }
            internal string Name { get; set; }
            internal string Path { get; set; }
            internal int Depth { get; set; }
            internal string Datatype { get; set; }
            internal string StartValue { get; set; }
            internal string Remanence { get; set; }
            internal string Accessibility { get; set; }
            internal string Comment { get; set; }
            internal string Extra { get; set; }
        }

        internal static Result Describe(string xml, int? offset, int? limit)
        {
            if (string.IsNullOrWhiteSpace(xml))
                throw new InvalidDataException("DB XML 为空。");

            ValidatePaging(offset, limit);
            var off = offset ?? 0;
            var lim = limit ?? DefaultLimit;

            XDocument doc;
            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true,
                    IgnoreWhitespace = true
                };
                using (var reader = XmlReader.Create(new StringReader(xml), settings))
                {
                    doc = XDocument.Load(reader, LoadOptions.None);
                }
            }
            catch (XmlException ex)
            {
                throw new InvalidDataException("DB XML 不是有效的 SimaticML：" + ex.Message, ex);
            }

            var block = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal));
            if (block == null)
                throw new InvalidDataException("导出的 XML 中没有程序块元素（SW.Blocks.*）。");

            var kind = block.Name.LocalName.Substring("SW.Blocks.".Length);
            if (!DbKinds.Contains(kind, StringComparer.Ordinal))
                throw new NotADbException("目标块是 " + kind + "，不是 DB；describe_db 只支持 GlobalDB/InstanceDB/ArrayDB。");

            var attrList = block.Elements().FirstOrDefault(e => e.Name.LocalName == "AttributeList");
            if (attrList == null)
                throw new InvalidDataException("DB XML 缺少 AttributeList，无法读取 DB 属性。");

            var attrs = new List<KeyValuePair<string, string>>();
            foreach (var element in attrList.Elements())
            {
                var key = element.Name.LocalName;
                if (key == "Interface")
                    continue;
                attrs.Add(new KeyValuePair<string, string>(key, Clean(element.Value)));
            }

            Func<string, string> attr = key =>
            {
                var hit = attrs.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
                return hit.Key == null ? null : hit.Value;
            };

            var name = attr("Name");
            if (string.IsNullOrWhiteSpace(name))
                name = "(未命名 DB)";
            var number = attr("Number");
            var autoNumber = attr("AutoNumber");
            var memoryLayout = attr("MemoryLayout");

            var iface = attrList.Elements().FirstOrDefault(e => e.Name.LocalName == "Interface");
            if (iface == null)
                throw new InvalidDataException("DB XML 缺少 Interface，无法确认成员（不会把未知当作 0 个成员）。");
            var sectionsElement = iface.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Sections");
            if (sectionsElement == null)
                throw new InvalidDataException("DB XML 缺少 Interface/Sections，无法确认成员（不会把未知当作 0 个成员）。");

            var rows = new List<MemberRow>();
            var sectionNames = new List<string>();
            foreach (var section in sectionsElement.Elements().Where(e => e.Name.LocalName == "Section"))
            {
                var sectionName = Clean((string)section.Attribute("Name"));
                if (sectionName.Length == 0)
                    sectionName = "(未命名 Section)";
                if (!sectionNames.Contains(sectionName))
                    sectionNames.Add(sectionName);

                foreach (var member in section.Elements().Where(e => e.Name.LocalName == "Member"))
                {
                    AddMember(rows, member, sectionName, null, 0);
                }
            }

            var total = rows.Count;
            var returned = Math.Max(0, Math.Min(lim, total - off));
            var hasMore = off + returned < total;

            var builder = new StringBuilder();
            builder.AppendLine("DB：" + name + "  |  类型：" + kind + "  |  编号：" + (string.IsNullOrEmpty(number) ? "?" : number)
                               + "  |  AutoNumber：" + (string.IsNullOrEmpty(autoNumber) ? "未导出" : autoNumber));
            builder.AppendLine("MemoryLayout：" + (string.IsNullOrEmpty(memoryLayout) ? "未导出" : memoryLayout)
                               + MemoryLayoutNote(memoryLayout));

            var otherAttrs = attrs
                .Where(pair => !string.Equals(pair.Key, "Name", StringComparison.OrdinalIgnoreCase)
                               && !string.Equals(pair.Key, "Number", StringComparison.OrdinalIgnoreCase)
                               && !string.Equals(pair.Key, "AutoNumber", StringComparison.OrdinalIgnoreCase)
                               && !string.Equals(pair.Key, "MemoryLayout", StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key + "=" + (string.IsNullOrEmpty(pair.Value) ? "(空)" : pair.Value))
                .ToList();
            builder.AppendLine("其他属性：" + (otherAttrs.Count == 0 ? "无" : string.Join("；", otherAttrs)));

            builder.AppendLine("成员总数：" + total + "（按 Section 展平，含嵌套成员）");
            builder.AppendLine("Section 计数：" + (sectionNames.Count == 0
                ? "无 Section"
                : string.Join("；", sectionNames.Select(section =>
                    section + "=" + rows.Count(row => row.Section == section)).ToArray())));

            var range = returned > 0 ? "第 " + (off + 1) + "–" + (off + returned) + " 个" : "0 个";
            builder.AppendLine("分页：offset=" + off + "，limit=" + lim + "，返回 " + range + "，共 " + total + " 个。");

            if (hasMore)
                builder.AppendLine("本段不是全部：还有 " + (total - (off + returned)) + " 个未返回，请用 offset=" + (off + returned) + " 读取下一段。");
            else if (total == 0)
                builder.AppendLine("该 DB 没有成员。");
            else if (returned == 0)
                builder.AppendLine("本段为空：offset 超出成员总数 " + total + "（有效 offset 为 0–" + (total - 1) + "），没有更多成员。");
            else
                builder.AppendLine("已返回全部成员。");

            if (returned > 0)
            {
                builder.AppendLine();
                builder.AppendLine("成员（第 " + (off + 1) + "–" + (off + returned) + " 个）：");
                for (var i = off; i < off + returned; i++)
                {
                    var row = rows[i];
                    var line = new StringBuilder();
                    line.Append(row.Index).Append(". ");
                    if (row.Depth > 0)
                        line.Append(new string(' ', row.Depth * 2));
                    line.Append("[").Append(row.Section).Append("] ");
                    line.Append(row.Path);
                    line.Append(" | 类型=").Append(Placeholder(row.Datatype));
                    line.Append(" | 初值=").Append(string.IsNullOrEmpty(row.StartValue) ? "未设置" : row.StartValue);
                    line.Append(" | Remanence=").Append(Placeholder(row.Remanence));
                    line.Append(" | Accessibility=").Append(Placeholder(row.Accessibility));
                    line.Append(" | 注释=").Append(string.IsNullOrEmpty(row.Comment) ? "无" : row.Comment);
                    if (!string.IsNullOrEmpty(row.Extra))
                        line.Append(" | 属性=").Append(row.Extra);
                    builder.AppendLine(line.ToString());
                }
            }

            return new Result
            {
                Text = builder.ToString().TrimEnd(),
                DbName = name,
                DbKind = kind,
                TotalMembers = total,
                Offset = off,
                Limit = lim,
                Returned = returned
            };
        }

        /// <summary>校验分页参数；非法时抛 InvalidDataException，网关据此报 BAD_REQUEST。</summary>
        internal static void ValidatePaging(int? offset, int? limit)
        {
            var off = offset ?? 0;
            var lim = limit ?? DefaultLimit;
            if (off < 0)
                throw new InvalidDataException("offset 不能小于 0（从 0 开始计数）。");
            if (lim < 1)
                throw new InvalidDataException("limit 必须在 1–" + MaxLimit + " 之间（当前 " + lim + "）。");
            if (lim > MaxLimit)
                throw new InvalidDataException("limit 最大 " + MaxLimit + "（当前 " + lim + "）；请减小 limit 或用 offset 分段读取。");
        }

        private static void AddMember(List<MemberRow> rows, XElement member, string section, string parentPath, int depth)
        {
            var name = Clean((string)member.Attribute("Name"));
            if (name.Length == 0)
                name = "(未命名成员)";
            var path = string.IsNullOrEmpty(parentPath) ? name : parentPath + "." + name;

            var row = new MemberRow
            {
                Index = rows.Count + 1,
                Section = section,
                Name = name,
                Path = path,
                Depth = depth,
                Datatype = Clean((string)member.Attribute("Datatype")),
                Remanence = Clean((string)member.Attribute("Remanence")),
                Accessibility = Clean((string)member.Attribute("Accessibility")),
                StartValue = StartValue(member),
                Comment = Comment(member),
                Extra = ExtraAttributes(member)
            };
            rows.Add(row);

            foreach (var child in member.Elements().Where(e => e.Name.LocalName == "Member"))
            {
                AddMember(rows, child, section, path, depth + 1);
            }
        }

        private static string StartValue(XElement member)
        {
            var values = OwnElements(member, "StartValue")
                .Select(e => Clean(e.Value))
                .Where(v => v.Length > 0)
                .ToList();
            if (values.Count == 0)
            {
                var attribute = member.Attribute("StartValue");
                if (attribute != null && Clean(attribute.Value).Length > 0)
                    values.Add(Clean(attribute.Value));
            }
            return values.Count == 0 ? "" : string.Join(" / ", values.Distinct().ToArray());
        }

        private static string Comment(XElement member)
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
                if (texts.Count > 0)
                    comments.Add(string.Join(" / ", texts.ToArray()));
                else
                {
                    var whole = Clean(comment.Value);
                    if (whole.Length > 0)
                        comments.Add(whole);
                }
            }

            var attribute = member.Attribute("Comment");
            if (attribute != null && Clean(attribute.Value).Length > 0)
                comments.Add(Clean(attribute.Value));

            return comments.Count == 0 ? "" : string.Join(" / ", comments.Distinct().ToArray());
        }

        private static string ExtraAttributes(XElement member)
        {
            var extras = member.Attributes()
                .Where(a => !string.Equals(a.Name.LocalName, "Name", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(a.Name.LocalName, "Datatype", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(a.Name.LocalName, "Remanence", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(a.Name.LocalName, "Accessibility", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(a.Name.LocalName, "Comment", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(a.Name.LocalName, "StartValue", StringComparison.OrdinalIgnoreCase)
                            && !a.IsNamespaceDeclaration)
                .Select(a => a.Name.LocalName + "=" + Clean(a.Value))
                .ToList();
            return extras.Count == 0 ? "" : string.Join("；", extras.ToArray());
        }

        /// <summary>只遍历 Member 自身的内容，跳过嵌套子成员，避免把子成员的初值/注释算到父成员头上。</summary>
        private static IEnumerable<XElement> OwnElements(XElement root, string localName)
        {
            foreach (var child in root.Elements())
            {
                if (child.Name.LocalName == "Member")
                    continue;
                if (child.Name.LocalName == localName)
                    yield return child;
                foreach (var nested in OwnElements(child, localName))
                    yield return nested;
            }
        }

        private static string MemoryLayoutNote(string layout)
        {
            if (string.Equals(layout, "Standard", StringComparison.OrdinalIgnoreCase))
                return "（标准/非优化块访问；Optimized 才是优化块访问）";
            if (string.Equals(layout, "Optimized", StringComparison.OrdinalIgnoreCase))
                return "（优化块访问）";
            return "";
        }

        private static string Placeholder(string value)
        {
            return string.IsNullOrEmpty(value) ? "未标注" : value;
        }

        private static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            return Regex.Replace(value, @"\s+", " ").Trim();
        }
    }
}
