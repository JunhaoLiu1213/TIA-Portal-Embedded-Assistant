using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 模型生成的 SimaticML 经常在细节上不合规，直接导入会被 TIA 拒绝。
    /// 仅清除空的非法 AttributeList。接线引用存在歧义时拒绝处理。
    /// 只处理结构性问题，不改逻辑接线。
    /// </summary>
    internal static class SimaticMlRepair
    {
        internal static string PrepareWrite(BridgeRequest request, string name, out string digest)
        {
            var original = request.Data?.Xml;
            if (string.IsNullOrWhiteSpace(original) || original.Length < 200)
                throw new InvalidDataException("请提供完整的块 XML。");
            WriteGuard.Validate(original, name);
            var prepared = Apply(original);
            WriteGuard.Validate(prepared, name);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                digest = BitConverter.ToString(sha.ComputeHash(new UTF8Encoding(false,true).GetBytes(prepared))).Replace("-", "");
            request.CheckedXml = prepared;
            return "最终导入 XML · SHA256 " + digest.Substring(0,12) + Environment.NewLine
                + (string.Equals(original,prepared,StringComparison.Ordinal) ? "内容与请求相同。" : "已整理标识或格式，请核对以下实际导入内容。")
                + Environment.NewLine + prepared;
        }

        public static string Apply(string xmlText)
        {
            var document = XDocument.Parse(xmlText, LoadOptions.PreserveWhitespace);
            RemoveIllegalPartChildren(document);
            EnsureUIds(document);
            ValidateWiring(document);
            RenumberIds(document);
            RenumberUIdsPerNetwork(document);
            return Save(document);
        }

        /// <summary>
        /// 模型经常漏写 UId，而 Part / Wire / Access 都要求这个属性。
        /// 先补一个临时值，随后统一重编号。
        /// </summary>
        private static void EnsureUIds(XDocument document)
        {
            var needsUId = new HashSet<string>(StringComparer.Ordinal)
            {
                "Part", "Wire", "Access"
            };

            var reserved = new HashSet<string>(document.Descendants().Attributes("UId").Select(a=>a.Value));
            var temp = 900000;
            foreach (var element in document.Descendants())
            {
                if (!needsUId.Contains(element.Name.LocalName))
                {
                    continue;
                }

                if (element.Attribute("UId") == null)
                {
                    while (reserved.Contains(temp.ToString())) temp++;
                    element.SetAttributeValue("UId", temp.ToString());
                    temp++;
                }
            }
        }

        private static void RemoveIllegalPartChildren(XDocument document)
        {
            foreach (var child in document.Descendants().Where(e => e.Name.LocalName == "AttributeList"
                && e.Parent?.Name.LocalName == "Part").ToList())
            {
                if (child.HasAttributes || child.HasElements || !string.IsNullOrWhiteSpace(child.Value))
                    throw new InvalidDataException("元件属性包含数据，无法安全清理。");
                child.Remove();
            }
        }

        private static void ValidateWiring(XDocument document)
        {
            foreach (var network in document.Descendants().Where(e => e.Name.LocalName == "FlgNet"))
            {
                var definitions = new Dictionary<string,string>(StringComparer.Ordinal);
                foreach (var node in network.Descendants())
                {
                    var kind = node.Name.LocalName;
                    if (kind != "Part" && kind != "Access" && kind != "Wire" && kind != "Call") continue;
                    var key = (string)node.Attribute("UId");
                    if (string.IsNullOrWhiteSpace(key) || definitions.ContainsKey(key))
                        throw new InvalidDataException("网络内元件标识缺失或重复，无法确定接线。");
                    definitions.Add(key,kind);
                }
                foreach (var pin in network.Descendants().Where(e => e.Name.LocalName == "IdentCon" || e.Name.LocalName == "NameCon"))
                {
                    var id = (string)pin.Attribute("UId");
                    if (id == null || !definitions.TryGetValue(id,out var kind)
                        || (pin.Name.LocalName == "IdentCon" ? kind != "Access" : kind != "Part" && kind != "Call"))
                        throw new InvalidDataException("网络接线引用缺失或对象类型不符。");
                }
            }
        }

        private static void RenumberIds(XDocument document)
        {
            var counter = 1;
            foreach (var element in document.Descendants().Where(e => e.Attribute("ID") != null))
            {
                element.SetAttributeValue("ID", counter.ToString());
                counter++;
            }
        }

        private static void RenumberUIdsPerNetwork(XDocument document)
        {
            var networks = document.Descendants()
                .Where(e => e.Name.LocalName.EndsWith("CompileUnit", StringComparison.Ordinal))
                .ToList();

            foreach (var network in networks)
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                var counter = 1;
                foreach (var element in network.DescendantsAndSelf())
                {
                    var attribute = element.Attribute("UId");
                    if (attribute == null)
                    {
                        continue;
                    }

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

        private static string Save(XDocument document)
        {
            using (var stream = new MemoryStream())
            {
                var settings = new System.Xml.XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    Indent = true,
                    OmitXmlDeclaration = false
                };
                using (var writer = System.Xml.XmlWriter.Create(stream, settings))
                {
                    document.Save(writer);
                }

                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
    }
}
