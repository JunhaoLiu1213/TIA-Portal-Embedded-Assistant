using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using UI = System.Windows.Controls;

namespace TiaAssistant.AddIn
{
    public partial class PetWindow
    {
        // The in-chat execution-plan card lives in Messages (so it scrolls with
        // the conversation and never steals height from the input row). It is
        // created for complex turns only and removed when the turn closes.
        private UI.Border _planHost;
        private AgentPlanCard _planCard;

        private void ShowPlan(AgentPlan plan)
        {
            if (plan == null) return;
            ClosePlan();
            _planCard = new AgentPlanCard();
            _planCard.Bind(plan);
            _planHost = new UI.Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 5, 0, 2),
                Child = _planCard,
                Tag = "agent-plan"
            };
            Messages.Children.Add(_planHost);
            LogScroll.ScrollToEnd();
        }

        private void RefreshPlan()
        {
            if (_planCard != null) _planCard.Refresh();
        }

        private void ClosePlan()
        {
            if (_planHost != null)
            {
                Messages.Children.Remove(_planHost);
                _planHost = null;
            }
            _planCard = null;
        }

        private void UpdateActiveContextUi(ActiveContext context)
        {
            var text = ActiveContextLogic.DescribeUi(context);
            if (string.IsNullOrEmpty(text))
            {
                ActiveContextText.Text = string.Empty;
                ActiveContextText.Visibility = Visibility.Collapsed;
                return;
            }
            ActiveContextText.Text = text;
            ActiveContextText.Visibility = Visibility.Visible;
        }

        // Lives only for one user message. Never reuse results across project or model changes.
        private sealed class AgentProgress
        {
            private readonly PetWindow _owner;
            private readonly CancellationToken _session;
            private readonly Dictionary<string,int> _reads = new Dictionary<string,int>();
            private readonly HashSet<string> _writes = new HashSet<string>();
            private readonly AgentPlan _plan;
            private int _step;

            internal AgentProgress(PetWindow owner, CancellationToken session, AgentPlan plan = null)
            {
                _owner = owner;
                _session = session;
                _plan = plan;
                if (_plan != null) _owner.ShowPlan(_plan);
            }

            private static string Subject(string name, string arguments)
            {
                if (name != "read_block" && name != "read_block_xml" && name != "find_blocks"
                    && name != "read_active_lad") return "";
                try
                {
                    var args = Json.Read<BlockArg>(arguments);
                    var value = (name == "find_blocks" ? args?.Query : args?.Block) ?? "";
                    value = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (value.Length > 42) value = value.Substring(0, 41) + "…";
                    return (value.Length == 0 ? "" : " " + value) +
                        (args?.Network > 0 ? " · 网络 " + args.Network : "");
                }
                catch (Exception) { return ""; }
            }

            internal async Task<ToolResult> ExecuteAsync(string name, string arguments, bool allowWrites)
            {
                _session.ThrowIfCancellationRequested();
                var action = AgentSteps.Label(name) + Subject(name, arguments);
                var key = name + "\n" + arguments;
                var prefix = "步骤 " + (++_step) + "  " + action;
                ChatMessageBox row = null;
                await _owner.Dispatcher.InvokeAsync(() =>
                {
                    _session.ThrowIfCancellationRequested();
                    _owner.Append(prefix + " …");
                    if (ToolPolicy.IsWrite(name))
                    {
                        _owner._writeInFlight = true;
                        _owner.StopTask.IsEnabled = false;
                    }
                    row = _owner._lastMessage;
                    _owner.StatusText.Text = action;
                    _owner.SetState(PetState.Working);
                    _owner.ShowStatusBubble(WorkBubbleForTool(name));
                });
                ToolResult result = null;
                try
                {
                    if (ToolPolicy.IsWrite(name))
                    {
                        if (!_writes.Add(key))
                            return result = new ToolResult { Stop=true, PreviewOnly=true, Code="NO_CHANGE",
                                Text="本轮相同写入已请求过，未重复提交。请核对前一次回执。" };
                        _reads.Clear();
                    }
                    else
                    {
                        int n;
                        _reads.TryGetValue(key, out n);
                        if (n >= 2)
                            return result = new ToolResult { Stop=true, Code="REPEATED_READ",
                                Text="相同查询已执行两次，停止重复调用。请补充块名、PLC 或网络号。" };
                        _reads[key] = n + 1;
                    }
                    _session.ThrowIfCancellationRequested();
                    result = await AgentTools.ExecuteAsync(name, arguments, allowWrites).ConfigureAwait(false);
                    return result;
                }
                finally
                {
                    if (!_owner.Dispatcher.HasShutdownStarted)
                    {
                        await _owner.Dispatcher.InvokeAsync(() =>
                        {
                            if (ToolPolicy.IsWrite(name))
                            {
                                _owner._writeInFlight = false;
                                _owner.StopTask.IsEnabled = !_owner._stopRequested;
                            }
                            // Advance the execution plan from the real local tool
                            // result before the step row and receipts are updated.
                            if (_plan != null)
                            {
                                _plan.ObserveTool(name, result);
                                _owner.RefreshPlan();
                            }
                            if (!_session.IsCancellationRequested)
                                _owner.OnToolFinished(name, result);
                            if (row == null || row.Parent == null || !_owner.Messages.Children.Contains((UI.Border)row.Parent)) return;
                            if (_session.IsCancellationRequested)
                            {
                                var interrupted = prefix + "  ·  已中断，请核对结果";
                                var oldCancelledLength = row.DisplayLength;
                                row.SetMarkdown(interrupted);
                                _owner._messageSize += row.DisplayLength - oldCancelledLength;
                                return;
                            }
                            string outcome = DescribeToolResult(name, result);
                            if (name == "find_blocks" && result?.Code == null && result?.Stop == false)
                                outcome = (result.Text ?? "").Split('\r', '\n')[0].TrimEnd('：');
                            string updated = prefix + "  ·  " + outcome;
                            var oldLength = row.DisplayLength;
                            row.SetMarkdown(updated);
                            _owner._messageSize += row.DisplayLength - oldLength;
                        });
                    }
                }
            }
        }
    }
}
