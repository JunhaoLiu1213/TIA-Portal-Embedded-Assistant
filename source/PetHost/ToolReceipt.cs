using System;

namespace TiaAssistant.AddIn
{
    internal sealed class ToolResult
    {
        public string Text { get; set; }
        internal string ModelText { get; set; }
        internal bool PreviewOnly { get; set; }
        public bool Wrote { get; set; }
        public bool Stop { get; set; }
        public bool RolledBack { get; set; }
        public string Code { get; set; }
    }

    // Only local tool receipts count. Model text never changes these totals.
    internal sealed class ToolReceipt
    {
        internal int Confirmed { get; private set; }
        internal int Reverted { get; private set; }
        // 已被后续“重新确认并成功写入”闭环的编译失败回滚笔数（仅由 AgentLoop 的自动纠错状态机登记）。
        internal int AutoCorrected { get; private set; }
        internal int Skipped { get; private set; }
        internal int Unconfirmed { get; private set; }
        internal bool Stopped { get; private set; }
        internal bool Uncertain { get; private set; }
        // 回滚历史始终保留在 Reverted 里；只有仍未闭环的回滚才算遗留问题。
        internal bool HasIssue => Skipped > 0 || Unconfirmed > 0 || Reverted > AutoCorrected || Stopped;
        internal string Status => Uncertain ? "需核查" : Stopped ? "已停止" :
            HasIssue ? "请核对" : Confirmed > 0 ? "已写入" : "未写入";

        internal string Halt(string reason)
        {
            Stopped = true;
            return reason;
        }

        internal void Record(string name, ToolResult result)
        {
            var write = IsWriteTool(name);
            Stopped |= result == null || result.Stop;
            if (!write) return;
            if (result != null && !result.Wrote && !result.RolledBack &&
                (result.PreviewOnly || result.Code == "READ_ONLY" || result.Code == "NO_CHANGE" || result.Code == "USER_CANCELLED" ||
                 result.Code == "PROJECT_CHANGED" || result.Code == "REVIEW_STALE" ||
                 result.Code == "REVIEW_TIMEOUT" || result.Code == "BACKUP_FAILED"))
            {
                Skipped++;
                return;
            }
            if (result != null && result.Wrote && !result.RolledBack && !result.Stop)
                Confirmed++;
            else if (result != null && result.RolledBack && !result.Wrote)
                Reverted++;
            else
            {
                Unconfirmed++;
                if (result == null || result.Code == "WRITE_UNCERTAIN" || result.Code == "DELETE_UNVERIFIED"
                    || result.Code == "READBACK_FAILED" || result.Wrote || result.Stop)
                    Uncertain = Stopped = true;
            }
        }

        internal string Summary()
        {
            var text = "博途回执 · 已确认写入 " + Confirmed + " 次";
            if (Skipped > 0) text += "，未执行 " + Skipped + " 次";
            if (Reverted > 0) text += "，已回滚 " + Reverted + " 次";
            if (AutoCorrected > 0) text += "，自动纠错 " + AutoCorrected + " 次";
            if (Unconfirmed > 0) text += "，未确认写入 " + Unconfirmed + " 次";
            if (Uncertain) text += "。请先在博途中核对目标块和编译结果，避免重复操作。";
            return text;
        }

        /// <summary>
        /// 自动纠错状态机确认“修正版写入已成功”后，用此方法把对应的编译失败回滚标记为已自动修正。
        /// 只调整遗留问题/摘要，不删除 Reverted 历史，也不改变 Confirmed 的计数口径。
        /// </summary>
        internal void NoteAutoCorrected(int rollbacksResolved)
        {
            if (rollbacksResolved <= 0) return;
            AutoCorrected += rollbacksResolved;
            if (AutoCorrected > Reverted) AutoCorrected = Reverted;
        }

        private static bool IsWriteTool(string name)
        {
            return ToolPolicy.IsWrite(name);
        }
    }
}
