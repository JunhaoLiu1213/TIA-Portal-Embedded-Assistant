using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Automation;

namespace TiaAssistant.AddIn
{
    internal static class ActiveLadResolver
    {
        private static readonly string[] FrameIds =
        {
            "HierarchyFrameControl", "EditorMainFrame", "S7CodeBlockEditorFrame",
            "S7CodeBlockEditorPageFrame01", "PLFrame_InterfaceContainer"
        };

        /// <summary>
        /// Legacy entry point: resolve only the active block. Kept byte-for-byte
        /// behaviour compatible with the old single-value scanner.
        /// </summary>
        public static bool TryGetBlockName(out string blockName)
        {
            blockName = null;
            try
            {
                var target = PetWindow.ResolveOwner();
                if (target == IntPtr.Zero) return false;
                var window = AutomationElement.FromHandle(target);
                var processId = window.Current.ProcessId;
                // V21's interface header belongs to the editor, unlike the project
                // tree selection. Limit the search to that subtree to avoid scanning LAD nodes.
                var editors = new List<AutomationElement> { window };
                foreach (var id in FrameIds)
                {
                    var next = new List<AutomationElement>();
                    foreach (var parent in editors)
                    {
                        var pages = id == "S7CodeBlockEditorPageFrame01";
                        var children = parent.FindAll(TreeScope.Children, pages ? Condition.TrueCondition :
                            new PropertyCondition(AutomationElement.AutomationIdProperty, id));
                        foreach (AutomationElement child in children)
                            if ((!pages || child.Current.AutomationId.StartsWith("S7CodeBlockEditorPageFrame", StringComparison.Ordinal))
                                && !child.Current.IsOffscreen) next.Add(child);
                    }
                    editors = next;
                    if (editors.Count == 0) break;
                }
                if (editors.Count != 1) return false;
                var headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (AutomationElement editor in editors)
                {
                    if (editor.Current.IsOffscreen || editor.Current.ProcessId != processId) continue;
                    var control = editor.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.NameProperty, "HeaderControl"));
                    if (control == null || control.Current.IsOffscreen) continue;
                    var value = control.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    var name = value.Trim();
                    if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^[\p{L}\p{N}_][\p{L}\p{N}_ .-]{0,123}$"))
                        headers.Add(name);
                }

                if (headers.Count > 1 || PetWindow.ResolveOwner() != target) return false;
                if (headers.Count == 1)
                {
                    blockName = headers.Single();
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Error("无法确认活动块，请指定块名", ex);
                return false;
            }
        }

        /// <summary>
        /// Single UIA walk that returns the active block and, only when the same
        /// walk yields unambiguous selected/focused/unique evidence, its network.
        /// Network stays null when the network title cannot be confirmed; callers
        /// must then read the whole block and never guess a network number.
        /// The block and network always come from this one snapshot; the owner is
        /// re-checked at the end to reject an editor switch during the scan.
        /// </summary>
        public static bool TryGetActive(out ActiveContext context)
        {
            context = null;
            try
            {
                var target = PetWindow.ResolveOwner();
                if (target == IntPtr.Zero) return false;
                var window = AutomationElement.FromHandle(target);
                var processId = window.Current.ProcessId;
                var pages = new List<AutomationElement>();
                var editors = new List<AutomationElement> { window };
                foreach (var id in FrameIds)
                {
                    var pagesStep = id == "S7CodeBlockEditorPageFrame01";
                    var next = new List<AutomationElement>();
                    foreach (var parent in editors)
                    {
                        var children = parent.FindAll(TreeScope.Children, pagesStep ? Condition.TrueCondition :
                            new PropertyCondition(AutomationElement.AutomationIdProperty, id));
                        foreach (AutomationElement child in children)
                            if ((!pagesStep || child.Current.AutomationId.StartsWith("S7CodeBlockEditorPageFrame", StringComparison.Ordinal))
                                && !child.Current.IsOffscreen) next.Add(child);
                    }
                    if (pagesStep) pages = new List<AutomationElement>(next);
                    editors = next;
                    if (editors.Count == 0) break;
                }
                if (editors.Count != 1 || pages.Count != 1) return false;

                var page = pages[0];
                var editor = editors[0];
                if (editor.Current.IsOffscreen || editor.Current.ProcessId != processId) return false;
                if (page.Current.IsOffscreen || page.Current.ProcessId != processId) return false;

                var headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var control = editor.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.NameProperty, "HeaderControl"));
                if (control != null && !control.Current.IsOffscreen)
                {
                    var value = control.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var name = value.Trim();
                        if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^[\p{L}\p{N}_][\p{L}\p{N}_ .-]{0,123}$"))
                            headers.Add(name);
                    }
                }

                // Network title scanning is best-effort. A provider error or a
                // too-expensive subtree only loses the network, never the block.
                var candidates = new List<NetworkTitleCandidate>();
                try
                {
                    CollectNetworkCandidates(page, candidates);
                }
                catch (Exception ex)
                {
                    candidates.Clear();
                    AppLog.Error("读取当前网络标题失败，仅使用块上下文", ex);
                }

                if (headers.Count != 1 || PetWindow.ResolveOwner() != target) return false;
                context = new ActiveContext
                {
                    Block = headers.Single(),
                    Network = ActiveContextLogic.ChooseNetworkNumber(candidates)
                };
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("无法确认当前编辑上下文，请指定块名", ex);
                return false;
            }
        }

        private static void CollectNetworkCandidates(AutomationElement page, List<NetworkTitleCandidate> candidates)
        {
            // A full page FindAll(Descendants) was measured at ~15s on the real
            // V21 editor (on top of the ~12s header scan), which pushes the
            // whole context lookup to the 30s timeout. Walk the subtree
            // progressively with a hard budget instead: if the title is not
            // found quickly the network is simply unknown (never guessed), and
            // the block context is still returned on time.
            var watch = Stopwatch.StartNew();
            const int MaxNodes = 600;
            const long BudgetMs = 2500;
            var pending = new Stack<AutomationElement>();
            pending.Push(page);
            var inspected = 0;
            while (pending.Count > 0)
            {
                if (++inspected > MaxNodes || watch.ElapsedMilliseconds > BudgetMs) break;
                var element = pending.Pop();
                string name, automationId;
                try
                {
                    name = element.Current.Name;
                    automationId = element.Current.AutomationId;
                }
                catch (Exception)
                {
                    continue;
                }

                // Only controls that already mention a network are considered.
                // A random text block containing a bare number is never a candidate.
                if (!ActiveContextLogic.ContainsNetworkKeyword(name) && !ActiveContextLogic.ContainsNetworkKeyword(automationId))
                    continue;

                var selected = false;
                var focused = false;
                try
                {
                    var selection = element.GetCurrentPattern(SelectionItemPattern.Pattern) as SelectionItemPattern;
                    if (selection != null) selected = selection.Current.IsSelected;
                }
                catch (Exception) { }
                try
                {
                    focused = element.Current.HasKeyboardFocus;
                }
                catch (Exception) { }

                AddCandidate(candidates, name, selected, focused);
                AddCandidate(candidates, automationId, selected, focused);

                // Some titles are only exposed through their value.
                try
                {
                    var value = element.GetCurrentPattern(ValuePattern.Pattern) as ValuePattern;
                    if (value != null) AddCandidate(candidates, value.Current.Value, selected, focused);
                }
                catch (Exception) { }

                AutomationElement child = null;
                try { child = TreeWalker.RawViewWalker.GetFirstChild(element); }
                catch (Exception) { }
                while (child != null)
                {
                    pending.Push(child);
                    if (watch.ElapsedMilliseconds > BudgetMs) break;
                    try { child = TreeWalker.RawViewWalker.GetNextSibling(child); }
                    catch (Exception) { child = null; }
                }
            }
        }

        private static void AddCandidate(List<NetworkTitleCandidate> candidates, string text, bool selected, bool focused)
        {
            if (!ActiveContextLogic.LooksLikeNetworkTitle(text)) return;
            candidates.Add(new NetworkTitleCandidate { Text = text, IsSelected = selected, HasFocus = focused });
        }
    }
}
