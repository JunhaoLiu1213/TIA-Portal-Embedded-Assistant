using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace TiaAssistant.AddIn
{
    internal sealed class LadNetworkDocument
    {
        public List<LadNetwork> Networks { get; set; } = new List<LadNetwork>();

        public bool Partial { get; set; }
    }

    internal sealed class LadNetwork
    {
        public int Number { get; set; }

        public string Title { get; set; }

        public string Comment { get; set; }

        public List<LadElement> Elements { get; set; } = new List<LadElement>();

        public List<LadWire> Wires { get; set; } = new List<LadWire>();

        public string RawXml { get; set; }
    }

    internal sealed class LadElement
    {
        public string UId { get; set; }

        public string Kind { get; set; }

        public string Operand { get; set; }

        public bool Negated { get; set; }
        internal string SymbolKey { get; set; }
        internal string WriteKey => Kind == "Contact" ? null : SymbolKey;
        internal bool SimpleContact { get; set; }

        public string Extra { get; set; }
    }

    internal sealed class LadWire
    {
        public string From { get; set; }

        public string To { get; set; }

        public bool Branch { get; set; }
        internal LadElement ContactOut { get; set; }
        internal LadElement ContactIn { get; set; }
    }

    internal static class LadNetworkParser
    {
        public static LadNetworkDocument Analyze(string xmlText)
        {
            var document = new LadNetworkDocument();
            if (string.IsNullOrWhiteSpace(xmlText))
            {
                document.Partial = true;
                return document;
            }

            XDocument xml;
            try
            {
                xml = XDocument.Parse(xmlText);
            }
            catch
            {
                document.Partial = true;
                return document;
            }

            var index = 0;
            foreach (var unit in xml.Descendants().Where(e =>
                e.Name.LocalName == "CompileUnit" || e.Name.LocalName == "SW.Blocks.CompileUnit"))
            {
                index++;
                var network = new LadNetwork
                {
                    Number = index,
                    Title = ReadText(unit, "Title") ?? "(无标题)",
                    Comment = ReadText(unit, "Comment"),
                    RawXml = unit.ToString()
                };
                var accessSymbols = ReadAccessSymbols(unit);
                var ambiguous = new HashSet<string>(unit.Descendants()
                    .Where(e => e.Name.LocalName == "Access" || e.Name.LocalName == "Part")
                    .Select(e => (string)e.Attribute("UId")).Where(id => !string.IsNullOrWhiteSpace(id))
                    .GroupBy(id => id).Where(g => g.Count() > 1).Select(g => g.Key));
                if (ambiguous.Count > 0) document.Partial = true;
                var wired = new HashSet<string>();
                // Indexed accesses cannot be compared reliably using only their display names.
                var simple = unit.Descendants().Where(e => e.Name.LocalName == "Access" &&
                    ((string)e.Attribute("Scope") == "GlobalVariable" || (string)e.Attribute("Scope") == "LocalVariable") &&
                    e.Attribute("UId") != null && e.Descendants().Any(c => c.Name.LocalName == "Component") &&
                    e.Descendants().All(c => c.Name.LocalName == "Symbol" ||
                        (c.Name.LocalName == "Component" && !c.HasElements && c.Attribute("AccessModifier") == null &&
                         !string.IsNullOrWhiteSpace((string)c.Attribute("Name")) && !c.Attribute("Name").Value.Contains("."))))
                    .GroupBy(e => e.Attribute("UId").Value).Where(g => g.Count() == 1)
                    .ToDictionary(g => g.Key, g => g.First().Attribute("Scope").Value);
                var partElements = new Dictionary<string, LadElement>();

                foreach (var part in unit.Descendants().Where(e => e.Name.LocalName == "Part"))
                {
                    var kind = NormalizeKind(part.Attribute("Name")?.Value ?? string.Empty);
                    var element = new LadElement
                    {
                        UId = part.Attribute("UId")?.Value,
                        Kind = kind,
                        Operand = part.Descendants()
                            .FirstOrDefault(e => e.Name.LocalName == "Component")?.Attribute("Name")?.Value,
                        Negated = ReadNegated(part),
                        SimpleContact = kind == "Contact" && part.Elements().All(x =>
                            x.Name.LocalName == "Negated" && (string)x.Attribute("Name") == "operand"),
                        Extra = kind.Equals("Timer", StringComparison.OrdinalIgnoreCase)
                            ? ReadTimerPreset(part)
                            : null
                    };
                    network.Elements.Add(element);
                    // 只把"读不出元件类型"当作解析不完整；O / Le / Eq 这类本来就在白名单外，
                    // 旧逻辑因此对每个网络都报 partial，属于误报。
                    if (string.IsNullOrWhiteSpace(element.Kind))
                    {
                        document.Partial = true;
                    }

                    if (!string.IsNullOrWhiteSpace(element.UId))
                    {
                        partElements[element.UId] = element;
                    }
                }

                var wires = unit.Descendants().Where(e => e.Name.LocalName == "Wire").ToList();
                var pins = wires.SelectMany(w => w.Elements()).Where(x => x.Name.LocalName == "NameCon")
                    .GroupBy(x => new { Id = (string)x.Attribute("UId"), Pin = (string)x.Attribute("Name") })
                    .ToDictionary(g => g.Key, g => g.Count());
                foreach (var wire in wires)
                {
                    var connections = new List<string>();
                    foreach (var connection in wire.Elements())
                    {
                        if (connection.Name.LocalName == "Powerrail")
                        {
                            connections.Add("电源轨");
                            continue;
                        }

                        var uid = connection.Attribute("UId")?.Value;
                        if (string.IsNullOrWhiteSpace(uid)) { document.Partial = true; continue; }
                        if (connection.Name.LocalName == "IdentCon")
                        {
                            connections.Add(accessSymbols.ContainsKey(uid) ? accessSymbols[uid] : "UId=" + uid);
                            continue;
                        }

                        if (connection.Name.LocalName == "NameCon")
                        {
                            var pinName = connection.Attribute("Name")?.Value;
                            var part = partElements.ContainsKey(uid) ? partElements[uid] : null;
                            // 用 UId 而不是 Kind 做引用，否则多个 Contact.out 无法区分是哪一个。
                            connections.Add(string.IsNullOrWhiteSpace(uid)
                                ? (part == null ? "?" : part.Kind) + "." + pinName
                                : uid + "." + pinName);
                            if (part != null && (part.Kind == "Contact" || part.Kind == "Coil" || part.Kind == "SetCoil" || part.Kind == "ResetCoil") && string.Equals(pinName, "operand", StringComparison.OrdinalIgnoreCase))
                            {
                                var identifiers = wire.Elements().Where(e => e.Name.LocalName == "IdentCon").ToList();
                                var id = identifiers.Count == 1 ? (string)identifiers[0].Attribute("UId") : null;
                                if (!wired.Add(uid) || ambiguous.Contains(uid) || id == null ||
                                    ambiguous.Contains(id) || !accessSymbols.ContainsKey(id))
                                {
                                    part.SymbolKey = null;
                                    document.Partial = true;
                                }
                                else if (simple.ContainsKey(id))
                                {
                                    part.Operand = accessSymbols[id];
                                    part.SymbolKey = simple[id] + ":" + part.Operand;
                                }
                            }
                            if (part != null && string.IsNullOrWhiteSpace(part.Operand))
                            {
                                var source = wire.Elements()
                                    .FirstOrDefault(e => e.Name.LocalName == "IdentCon")?.Attribute("UId")?.Value;
                                if (source != null && accessSymbols.ContainsKey(source))
                                {
                                    part.Operand = accessSymbols[source];
                                }
                            }
                        }
                    }

                    LadElement upstream = null, downstream = null;
                    var ends = wire.Elements().ToArray();
                    if (ends.Length == 2 && ends.All(x => x.Name.LocalName == "NameCon"))
                    {
                        foreach (var end in ends)
                        {
                            var id = (string)end.Attribute("UId");
                            var pin = (string)end.Attribute("Name");
                            if (id == null || ambiguous.Contains(id) || !partElements.TryGetValue(id, out var contact)
                                || !contact.SimpleContact || pins[new { Id = id, Pin = pin }] != 1) continue;
                            if (pin == "out") upstream = contact;
                            if (pin == "in") downstream = contact;
                        }
                    }
                    network.Wires.Add(new LadWire
                    {
                        ContactOut = upstream, ContactIn = downstream,
                        From = connections.Count > 0 ? connections[0] : "电源/输入",
                        To = connections.Count > 1
                            ? string.Join("、", connections.Skip(1))
                            : "输出/其他元件",
                        Branch = wire.Elements().Any(e => e.Name.LocalName == "Openbranch")
                    });
                }

                document.Networks.Add(network);
            }

            return document;
        }

        public static string Describe(LadNetworkDocument document, int networkIndex)
        {
            if (document == null || networkIndex < 0 || networkIndex >= document.Networks.Count)
            {
                return "目标程序段不存在。";
            }

            var network = document.Networks[networkIndex];
            var builder = new StringBuilder();
            AppendNetwork(builder, network);
            // 原始 CompileUnit XML 动辄上万字符，会把上下文直接顶爆；
            // 需要原样 XML 时由调用方另行索取。
            if (document.Partial)
            {
                builder.Append("partial=true：有元件类型读不出来，已按原始名字展示。");
            }

            return builder.ToString();
        }

        public static string DescribeAll(LadNetworkDocument document)
        {
            if (document == null || document.Networks.Count == 0)
            {
                return "未解析到程序段。";
            }

            var builder = new StringBuilder();
            foreach (var network in document.Networks)
            {
                if (builder.Length > 0)
                {
                    builder.AppendLine();
                    builder.AppendLine();
                }

                AppendNetwork(builder, network);
            }

            if (document.Partial)
            {
                builder.AppendLine();
                builder.Append("partial=true：部分元素或连接无法完全解析，已保留原始 XML。");
            }

            return builder.ToString();
        }

        public static List<string> Summarize(string xmlText)
        {
            return Analyze(xmlText).Networks.Select(network =>
            {
                var builder = new StringBuilder();
                AppendNetwork(builder, network);
                return builder.ToString();
            }).ToList();
        }

        private static void AppendNetwork(StringBuilder builder, LadNetwork network)
        {
            builder.Append("网络 " + network.Number + "：" + network.Title);
            if (!string.IsNullOrWhiteSpace(network.Comment))
            {
                builder.Append("（" + network.Comment.Trim() + "）");
            }

            builder.AppendLine();
            foreach (var element in network.Elements)
            {
                builder.Append("  ");
                builder.Append(string.IsNullOrWhiteSpace(element.UId) ? "?" : element.UId);
                builder.Append(' ');
                builder.Append(KindLabel(element));
                if (!string.IsNullOrWhiteSpace(element.Operand))
                {
                    builder.Append(' ');
                    builder.Append(element.Operand);
                }

                if (!string.IsNullOrWhiteSpace(element.Extra))
                {
                    builder.Append(' ');
                    builder.Append(element.Extra);
                }

                builder.AppendLine();
            }

            if (network.Wires.Count > 0)
            {
                var edges = new List<string>();
                foreach (var wire in network.Wires)
                {
                    // X -> 元件.operand 这类是操作数绑定，元素行里已经写了，重复一遍纯属浪费。
                    if (wire.To != null
                        && wire.To.EndsWith(".operand", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var edge = ShortRef(wire.From) + ">" + ShortRef(wire.To);
                    if (wire.Branch)
                    {
                        edge += "*";
                    }

                    if (!edges.Contains(edge))
                    {
                        edges.Add(edge);
                    }
                }

                if (edges.Count > 0)
                {
                    builder.Append("  接线：");
                    builder.Append(string.Join(" ", edges.ToArray()));
                    builder.AppendLine();
                }
            }
        }

        private static string ShortRef(string reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return "?";
            }

            return reference == "电源轨" ? "P" : reference;
        }

        private static string KindLabel(LadElement element)
        {
            var kind = element.Kind ?? string.Empty;
            if (kind.Equals("Contact", StringComparison.OrdinalIgnoreCase))
            {
                return element.Negated ? "常闭" : "常开";
            }

            if (kind.Equals("Coil", StringComparison.OrdinalIgnoreCase))
            {
                return "线圈";
            }

            if (kind.Equals("SetCoil", StringComparison.OrdinalIgnoreCase))
            {
                return "置位";
            }

            if (kind.Equals("ResetCoil", StringComparison.OrdinalIgnoreCase))
            {
                return "复位";
            }

            if (kind.Equals("Timer", StringComparison.OrdinalIgnoreCase))
            {
                return "定时器";
            }

            return string.IsNullOrWhiteSpace(kind) ? "?" : kind;
        }

        private static string ReadText(XElement unit, string compositionName)
        {
            return unit.Descendants()
                .Where(e => e.Name.LocalName == "MultilingualText")
                .Where(e => (string)e.Attribute("CompositionName") == compositionName)
                .Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Text")?.Value;
        }

        private static bool ReadNegated(XElement part)
        {
            if (part.Descendants().Any(e => e.Name.LocalName == "Negated")
                || part.Elements().Any(e => e.Name.LocalName == "Negated"))
            {
                return true;
            }

            var value = part.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "TemplateValue"
                                     && (string)e.Attribute("Name") == "Negated")?.Value;
            return value != null
                   && (value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || value.Trim() == "1");
        }

        private static string ReadTimerPreset(XElement part)
        {
            var value = part.Elements()
                .FirstOrDefault(e => e.Name.LocalName == "TemplateValue"
                                     && (string)e.Attribute("Name") == "PT")?.Value;
            return string.IsNullOrWhiteSpace(value) ? null : "PT=" + value;
        }

        private static bool IsKnownPart(string kind)
        {
            return kind.Equals("Contact", StringComparison.OrdinalIgnoreCase)
                   || kind.Equals("Coil", StringComparison.OrdinalIgnoreCase)
                   || kind.Equals("SetCoil", StringComparison.OrdinalIgnoreCase)
                   || kind.Equals("ResetCoil", StringComparison.OrdinalIgnoreCase)
                   || kind.Equals("Timer", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeKind(string kind)
        {
            if (kind.Equals("PContact", StringComparison.OrdinalIgnoreCase))
            {
                return "Contact";
            }

            if (kind.Equals("SCoil", StringComparison.OrdinalIgnoreCase))
            {
                return "SetCoil";
            }

            if (kind.Equals("RCoil", StringComparison.OrdinalIgnoreCase))
            {
                return "ResetCoil";
            }

            return kind;
        }

        private static Dictionary<string, string> ReadAccessSymbols(XElement unit)
        {
            var result = new Dictionary<string, string>();
            foreach (var access in unit.Descendants().Where(e => e.Name.LocalName == "Access"))
            {
                var uid = access.Attribute("UId")?.Value;
                if (string.IsNullOrWhiteSpace(uid))
                {
                    continue;
                }

                var names = access.Descendants()
                    .Where(e => e.Name.LocalName == "Component")
                    .Select(e => e.Attribute("Name")?.Value)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToList();
                if (names.Count > 0)
                {
                    result[uid] = string.Join(".", names);
                    continue;
                }

                // 常量（比较指令的第二个操作数）也要能显示出来，否则接线里只剩 UId=24 这种噪声。
                var constant = access.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "ConstantValue")?.Value;
                if (!string.IsNullOrWhiteSpace(constant))
                {
                    result[uid] = constant.Trim();
                }
            }

            return result;
        }
    }
}
