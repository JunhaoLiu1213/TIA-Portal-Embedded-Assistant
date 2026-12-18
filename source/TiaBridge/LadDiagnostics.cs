using System;
using System.Linq;
using System.Collections.Generic;

namespace TiaAssistant.AddIn
{
    internal static class LadDiagnostics
    {
        private static string Label(string kind) =>
            kind == "SetCoil" ? "置位" : kind == "ResetCoil" ? "复位" : "普通";

        internal static string Review(LadNetworkDocument doc, int? network)
        {
            if (doc == null) return "";
            var notes = new List<string>();
            var writes = doc.Networks.SelectMany(n => n.Elements
                .Where(e => e.WriteKey != null)
                .Select(e => new { n.Number, e.WriteKey, e.Operand, e.Kind }));
            var groups = writes.GroupBy(w => w.WriteKey, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1 && g.Any(w => w.Kind == "Coil")
                    && (!network.HasValue || g.Any(w => w.Number == network.Value))).ToList();
            foreach (var group in groups.Take(6))
            {
                var mixed = group.Any(w => w.Kind != "Coil");
                var locations = group.GroupBy(w => new { w.Number, w.Kind })
                    .Select(g => g.Key.Number + (mixed ? " " + Label(g.Key.Kind) : "")
                        + (g.Count() == 1 ? "" : "（" + g.Count() + " 次）")).ToList();
                var variable = group.First().Operand;
                if (group.Key.StartsWith("LocalVariable:", StringComparison.Ordinal)) variable = "#" + variable;
                if (variable.Length > 96) variable = variable.Substring(0, 96) + "…";
                var prefix = mixed ? "普通线圈与置位或复位线圈混用 " : "普通线圈多次写入 ";
                notes.Add(prefix + variable + "，网络 " + string.Join("、", locations.Take(10))
                    + (locations.Count > 10 ? " 等 " + locations.Count + " 处" : "") + "。");
            }
            if (groups.Count > 6) notes.Add("另有 " + (groups.Count - 6) + " 个变量需要核对。");
            if (groups.Count > 0) notes.Add("请核对执行顺序和条件，后执行的赋值可能覆盖先前结果。此提示不代表逻辑错误。");
            var conflicts = doc.Networks.Where(n => !network.HasValue || network == n.Number)
                .SelectMany(n => n.Wires.Where(w => w.ContactOut?.SymbolKey != null && w.ContactIn?.SymbolKey != null
                    && w.ContactOut.Negated != w.ContactIn.Negated
                    && string.Equals(w.ContactOut.SymbolKey,w.ContactIn.SymbolKey,StringComparison.OrdinalIgnoreCase))
                    .Select(w => new { n.Number, Contact = w.ContactOut }));
            foreach (var pair in conflicts.Take(4))
            {
                var symbol = pair.Contact.Operand;
                if (symbol.Length > 96) symbol = symbol.Substring(0,96) + "…";
                if (pair.Contact.SymbolKey.StartsWith("LocalVariable:",StringComparison.Ordinal)) symbol = "#" + symbol;
                notes.Add("网络 " + pair.Number + " 中 " + symbol + " 的常开、常闭触点直接串联。若两次读取值相同，该支路无法导通，请核对取反设置。");
            }
            if (doc.Partial) notes.Add("部分结构未能解析，请对照原图核实。");
            return notes.Count == 0 ? "" : "【本地检查】" + string.Join(Environment.NewLine, notes) + Environment.NewLine;
        }
    }
}
