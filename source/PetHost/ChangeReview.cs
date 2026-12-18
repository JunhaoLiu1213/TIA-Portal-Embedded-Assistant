using System;
using System.IO;
using System.Text;

namespace TiaAssistant.AddIn
{
    internal static class ChangeReview
    {
        internal static bool StopAfter(BridgeError error)
        {
            if (error == null) return true;
            switch (error.Code)
            {
                case "NO_CHANGE": case "PROJECT_CHANGED": case "USER_CANCELLED": case "WRITE_UNCERTAIN": case "REVIEW_STALE":
                case "REVIEW_TIMEOUT": case "BACKUP_FAILED": case "DELETE_FAILED":
                case "DELETE_UNVERIFIED": case "READBACK_FAILED": case "BRIDGE_TIMEOUT":
                case "BRIDGE_UNAVAILABLE": case "OPENNESS_ERROR":
                    return true;
                case "IMPORT_FAILED": case "COMPILE_FAILED":
                    return !error.RolledBack;
                default: return false;
            }
        }

        internal static string Label(string op)
        {
            switch ((op ?? "").Trim().ToLowerInvariant())
            {
                case "write_block": return "覆盖块 XML";
                case "write_scl_source": return "写入 SCL 源码";
                case "edit_block": return "编辑程序块";
                case "create_block": return "新建程序块";
                case "delete_block": return "删除程序块";
                case "revert_block": return "恢复最近备份";
                default: return null;
            }
        }

        internal static string ExplainEdit(EditOp op)
        {
            if (op == null) throw new InvalidDataException("空编辑指令。");
            var type = (op.Type ?? "").Trim().ToLowerInvariant();
            if (type == "insert_network" && op.Network?.Series?.Count > 0 && (op.After ?? 0) >= 0)
                return (!op.After.HasValue ? "追加网络" : op.After == 0 ? "在开头插入网络" : "在网络 " + op.After + " 后插入网络") + "  " + op.Network.Title;
            if (type == "delete_network" && op.Index > 0) return "删除网络 " + op.Index;
            if (op.NetworkIndex > 0 && !string.IsNullOrWhiteSpace(op.Uid))
            {
                var target = "网络 " + op.NetworkIndex + "，UId " + op.Uid + "  ";
                if (type == "negate" && op.Negated.HasValue) return target + (op.Negated.Value ? "设置取反" : "取消取反");
                if (type == "set_symbol" && op.Symbol?.Count > 0 && !op.Symbol.Exists(string.IsNullOrWhiteSpace))
                    return target + "改为 " + string.Join(".", op.Symbol);
            }
            throw new InvalidDataException("编辑参数不完整，请检查操作类型、网络号、UId 和操作数。");
        }

        internal static string Describe(BridgeRequest request, string project, string plc)
        {
            var data = request.Data;
            var name = data?.Block?.Trim();
            if (Label(request.Operation) == null || string.IsNullOrWhiteSpace(name) ||
                string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(plc))
                throw new InvalidDataException("无法确定操作、工程、PLC 或程序块。");
            if (!string.IsNullOrWhiteSpace(data.Path))
                throw new InvalidDataException("外部写入请求必须提供完整内容，不能使用文件引用。");
            var msg = new StringBuilder();
            msg.AppendLine("工程文件  " + project);
            msg.AppendLine("PLC  " + plc);
            msg.AppendLine("目标块  " + name);
            if (request.Operation == "delete_block")
                msg.AppendLine("删除可能导致其他块引用失效。将先备份目标块。");
            if (request.Operation == "revert_block")
                msg.AppendLine("按当前工程、PLC 和块名查找最近的完整备份。");
            if (!string.IsNullOrWhiteSpace(data.Language)) msg.AppendLine("语言  " + data.Language);
            if (!string.IsNullOrWhiteSpace(data.Template)) msg.AppendLine("模板  " + data.Template);
            if (request.Operation == "edit_block")
            {
                EditSpec spec;
                try { spec = Json.Read<EditSpec>(data.Spec); }
                catch (Exception ex) { throw new InvalidDataException("编辑指令解析失败。", ex); }
                if (spec?.Ops == null || spec.Ops.Count == 0) throw new InvalidDataException("没有可执行的修改。");
                foreach (var op in spec.Ops) msg.AppendLine(ExplainEdit(op));
                msg.AppendLine().AppendLine("原始修改指令").AppendLine(data.Spec);
            }
            if (request.Operation == "write_scl_source")
            {
                if (string.IsNullOrWhiteSpace(data.Source))
                    throw new InvalidDataException("缺少 SCL 源码。");
                if (data.Source.Length > 40000)
                    throw new InvalidDataException("SCL 源码过长：最多 40000 字符。");
                msg.AppendLine("语言  SCL（外部源生成，单个 FC/FB；完整源码与 SHA256 见下方）");
            }
            else if (!string.IsNullOrWhiteSpace(data.Source))
                throw new InvalidDataException("此操作不接受 SCL 源码。");
            if (request.Operation != "write_block" && !string.IsNullOrWhiteSpace(data.Xml))
                throw new InvalidDataException("此操作不接受额外 XML。");
            return msg.ToString();
        }
    }

    // The bridge processes requests serially. Any subsequent preview supersedes this pending one.
    internal sealed class PendingChange
    {
        internal string ExportCreated { get; set; }
        private string _snapshot;
        private DateTime _until;
        private static string Snapshot(BridgeRequest r, int pid, string project, string plc, string revision)
        {
            return Json.Write(new[] { r.Id, r.Operation, pid.ToString(), project, plc, revision, Json.Write(r.Data) });
        }

        internal void Stage(BridgeRequest r, int pid, string project, string plc, DateTime now, string revision = null)
        {
            _snapshot = Snapshot(r, pid, project, plc, revision);
            _until = now.AddMinutes(2);
        }

        // Detach before looking up the project. Failed lookups also invalidate the review.
        internal PendingChange Take()
        {
            var detached = new PendingChange { _snapshot = _snapshot, _until = _until, ExportCreated = ExportCreated };
            ExportCreated = null;
            _snapshot = null;
            return detached;
        }

        internal bool Consume(BridgeRequest r, int pid, string project, string plc, DateTime now, string revision = null)
        {
            var old = _snapshot;
            _snapshot = null;
            return old != null && now < _until && old == Snapshot(r, pid, project, plc, revision);
        }
    }
}

