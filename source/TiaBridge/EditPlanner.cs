using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Collections.Generic;

namespace TiaAssistant.AddIn
{
    internal static class EditPlanner
    {
        private static BridgeResponse Error(string id, string code, string message) =>
            new BridgeResponse { Id=id, Error=new BridgeError {Code=code, Message=message} };

        internal static BridgeResponse Prepare(BridgeRequest request, out string digest, PendingChange review = null)
        {
            digest = null;
            var name = request.Data.Block.Trim();
            if (string.IsNullOrWhiteSpace(request.CheckedXml))
                return Error(request.Id, "REVIEW_STALE", "缺少已复核的编辑源。");

            XDocument document;
            EditSpec spec;
            try
            {
                var currentXml = request.CheckedXml;
                WriteGuard.RequireRevision(currentXml, name, request.ReviewedRevision);
                document = XDocument.Parse(currentXml, LoadOptions.PreserveWhitespace);
                // A fresh V21 export changes only this metadata timestamp. Keep the exact preview
                // value for this ticket so the full import digest still covers every other field.
                var created = document.Root?.Element("DocumentInfo")?.Element("Created");
                if (review != null && created != null && !created.HasElements &&
                    created.Nodes().Count() == 1 && created.FirstNode is XText)
                {
                    if (request.Preview) review.ExportCreated = created.Value;
                    else if (review.ExportCreated != null) created.Value = review.ExportCreated;
                }
                spec = NetworkBuilder.ParseSpec(request.Data.Spec);
            }
            catch (InvalidDataException ex) { return Error(request.Id, "REVIEW_STALE", ex.Message); }
            catch (Exception ex)
            {
                return Error(request.Id, "SPEC_INVALID", "IR 解析失败：" + ex.Message);
            }

            var networks = document.Descendants()
                .Where(e => e.Name.LocalName.EndsWith("CompileUnit", StringComparison.Ordinal))
                .ToList();
            var original = new XDocument(document);
            var changes = new List<string>();
            var before = networks.Count;
            if (spec?.Ops == null || spec.Ops.Count == 0)
                return Error(request.Id,"SPEC_INVALID","缺少编辑操作。");
            var idCounter = 1000;

            try
            {
                foreach (var op in spec.Ops)
                {
                    ChangeReview.ExplainEdit(op);
                    if (op.NetworkIndex.HasValue && (op.NetworkIndex.Value < 1 || op.NetworkIndex.Value > networks.Count))
                        return Error(request.Id, "SPEC_INVALID", "指定的网络号超出范围，已停止编辑。");
                    var type = (op.Type ?? string.Empty).Trim().ToLowerInvariant();
                    switch (type)
                    {
                        case "insert_network":
                        {
                            if (op.Network == null || op.Network.Series == null || op.Network.Series.Count == 0)
                            {
                                return Error(request.Id, "SPEC_INVALID", "insert_network 需要 series 描述。");
                            }

                            var built = NetworkBuilder.Build(op.Network, ref idCounter);
                            var objectList = document.Descendants()
                                .FirstOrDefault(e => e.Name.LocalName == "ObjectList"
                                                     && e.Parent != null
                                                     && e.Parent.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal));
                            if (objectList == null)
                            {
                                return Error(request.Id, "SPEC_INVALID", "块里找不到 ObjectList。");
                            }

                            var after = op.After ?? networks.Count;
                            if (after < 0 || after > networks.Count)
                                return Error(request.Id, "SPEC_INVALID", "插入位置超出当前网络范围。");
                            if (after == 0)
                            {
                                objectList.AddFirst(built);
                            }
                            else if (after >= networks.Count)
                            {
                                objectList.Add(built);
                            }
                            else
                            {
                                networks[after - 1].AddAfterSelf(built);
                            }

                            networks = document.Descendants()
                                .Where(e => e.Name.LocalName.EndsWith("CompileUnit", StringComparison.Ordinal))
                                .ToList();
                            break;
                        }

                        case "negate":
                        {
                            // UId 只在网络内唯一：未指定 networkIndex 时要求全局唯一，否则拒绝。
                            var negateScope = op.NetworkIndex.HasValue
                                              && op.NetworkIndex.Value >= 1
                                              && op.NetworkIndex.Value <= networks.Count
                                ? networks[op.NetworkIndex.Value - 1]
                                : null;

                            var negateMatches = (negateScope != null ? negateScope.Descendants() : document.Descendants())
                                .Where(e => e.Name.LocalName == "Part"
                                            && (string)e.Attribute("UId") == op.Uid)
                                .ToList();

                            if (negateMatches.Count > 1)
                            {
                                return Error(request.Id, "AMBIGUOUS_UID",
                                    "UId=" + op.Uid + " 在多处出现，请用 networkIndex 指明是第几个网络。");
                            }

                            var part = negateMatches.FirstOrDefault();
                            if (part == null)
                            {
                                return Error(request.Id, "SPEC_INVALID", "找不到 UId=" + op.Uid + " 的元件。");
                            }

                            if ((string)part.Attribute("Name") != "Contact" ||
                                part.Elements().Any(e => e.Name.LocalName != "Negated" ||
                                    (string)e.Attribute("Name") != "operand" || e.HasElements) ||
                                part.Elements().Count() > 1)
                                return Error(request.Id, "SPEC_INVALID", "仅支持普通触点的操作数取反。");
                            if (op.Negated == part.Elements().Any())
                                return Error(request.Id, "NO_CHANGE", "该触点已是请求的状态。");
                            changes.Add("网络 " + op.NetworkIndex + " · 触点 " + op.Uid +
                                (op.Negated == true ? " 常开 → 常闭" : " 常闭 → 常开"));
                            var negated = part.Elements().FirstOrDefault(e => e.Name.LocalName == "Negated" && (string)e.Attribute("Name") == "operand");
                            if (op.Negated == true && negated == null)
                            {
                                part.Add(new XElement(part.Name.Namespace + "Negated", new XAttribute("Name", "operand")));
                            }
                            else if (op.Negated == false && negated != null)
                            {
                                negated.Remove();
                            }

                            break;
                        }

                        case "delete_network":
                        {
                            var index = op.Index ?? 0;
                            if (index < 1 || index > networks.Count)
                            {
                                return Error(request.Id, "SPEC_INVALID", "网络号超出范围：" + index);
                            }

                            networks[index - 1].Remove();
                            networks = document.Descendants()
                                .Where(e => e.Name.LocalName.EndsWith("CompileUnit", StringComparison.Ordinal))
                                .ToList();
                            break;
                        }

                        case "set_symbol":
                        {
                            var symbolScope = op.NetworkIndex.HasValue
                                              && op.NetworkIndex.Value >= 1
                                              && op.NetworkIndex.Value <= networks.Count
                                ? networks[op.NetworkIndex.Value - 1]
                                : null;

                            var symbolMatches = (symbolScope != null ? symbolScope.Descendants() : document.Descendants())
                                .Where(e => e.Name.LocalName == "Access"
                                            && (string)e.Attribute("UId") == op.Uid)
                                .ToList();

                            if (symbolMatches.Count > 1)
                            {
                                return Error(request.Id, "AMBIGUOUS_UID",
                                    "UId=" + op.Uid + " 在多处出现，请用 networkIndex 指明是第几个网络。");
                            }

                            var access = symbolMatches.FirstOrDefault();
                            if (access == null)
                            {
                                return Error(request.Id, "SPEC_INVALID", "找不到 UId=" + op.Uid + " 的访问点。");
                            }

                            if (op.Symbol == null || op.Symbol.Count == 0)
                            {
                                return Error(request.Id, "SPEC_INVALID", "set_symbol 需要 symbol。");
                            }

                            var scope = (string)access.Attribute("Scope");
                            var symbol = access.Elements().SingleOrDefault();
                            if ((scope != "GlobalVariable" && scope != "LocalVariable") ||
                                symbol == null || symbol.Name.LocalName != "Symbol" || !symbol.HasElements ||
                                symbol.Elements().Any(e => e.Name.LocalName != "Component" || e.HasElements ||
                                    e.Attributes().Any(attr => !attr.IsNamespaceDeclaration && attr.Name.LocalName != "Name") ||
                                    string.IsNullOrWhiteSpace((string)e.Attribute("Name"))))
                                return Error(request.Id, "SPEC_INVALID", "复杂索引、常量或特殊访问点不能按普通变量替换。");
                            if (op.Symbol.Any(x => x != x.Trim() || x.IndexOfAny(new[]{'.','[',']','\r','\n'})>=0))
                                return Error(request.Id,"SPEC_INVALID","请逐级提供变量名，不能包含下标或路径分隔符。");
                            var oldNames = symbol.Elements().Select(e => (string)e.Attribute("Name")).ToArray();
                            if (oldNames.SequenceEqual(op.Symbol, StringComparer.OrdinalIgnoreCase))
                                return Error(request.Id, "NO_CHANGE", "操作数没有变化。");
                            changes.Add("网络 " + op.NetworkIndex + " · " + (scope=="LocalVariable" ? "局部" : "全局")
                                + "变量 " + string.Join(".",oldNames) + " → " + string.Join(".",op.Symbol));
                            symbol.RemoveNodes();
                            foreach (var component in op.Symbol)
                            {
                                symbol.Add(new XElement(symbol.Name.Namespace + "Component", new XAttribute("Name", component)));
                            }

                            break;
                        }

                        default:
                            return Error(request.Id, "SPEC_INVALID", "不支持的编辑操作：" + op.Type);
                    }
                }
            }
            catch (Exception ex)
            {
                return Error(request.Id, "EDIT_FAILED", "应用编辑失败：" + ex.Message);
            }

            if (XNode.DeepEquals(original,document))
                return Error(request.Id,"NO_CHANGE","所有修改相互抵消，无需写入。");
            var editedXml = document.ToString(SaveOptions.DisableFormatting);
            var candidate = new BridgeRequest { Data = new BridgeRequestData
                { Xml = document.ToString(SaveOptions.DisableFormatting) } };
            var preview = SimaticMlRepair.PrepareWrite(candidate, name, out digest);
            request.CheckedXml = candidate.CheckedXml;
            // 审批前的前后对比：original 是本次复核的导出原文，candidate.CheckedXml 是将要导入的最终 XML。
            // 只用于展示，不改变 PendingChange 的快照/确认语义。
            var diff = ChangeDiff.SafeBuild(() => ChangeDiff.ForEdit(name,
                original.ToString(SaveOptions.DisableFormatting), editedXml));
            var body = "网络数  " + before + " → " + networks.Count + Environment.NewLine
                + string.Join(Environment.NewLine,changes) + Environment.NewLine + preview;
            return new BridgeResponse { Id = request.Id, Ok = true, Data = new BridgeResultData {
                Text = diff + Environment.NewLine + Environment.NewLine + body,
                Diff = diff
            } };
        }
    }
}
