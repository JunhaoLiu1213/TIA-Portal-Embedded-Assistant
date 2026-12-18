using System.Collections.Generic;
using System.Linq;
using Siemens.Engineering;
using Siemens.Engineering.AddIn.Menu;

namespace TiaAssistant.AddIn
{
    public class AssistantContextMenu : ContextMenuAddIn
    {
        public AssistantContextMenu()
            : base("博途学习助手")
        {
        }

        protected override void BuildContextMenuItems(ContextMenuAddInRoot addInRoot)
        {
            addInRoot.Items.AddActionItem<IEngineeringObject>("打开学习助手", OnOpen);
            addInRoot.Items.AddActionItem<IEngineeringObject>("读取工程信息", OnReadProject);
            addInRoot.Items.AddActionItem<IEngineeringObject>("列出程序块", OnListBlocks);
            addInRoot.Items.AddActionItem<IEngineeringObject>("导出当前块源码", OnExportBlock);
            addInRoot.Items.AddActionItem<IEngineeringObject>("编译当前 PLC", OnCompile);
            addInRoot.Items.AddActionItem<IEngineeringObject>("生成工程快照", OnSnapshot);
            addInRoot.Items.AddActionItem<IEngineeringObject>("关闭学习助手", OnClose);
        }

        private static void OnOpen(MenuSelectionProvider<IEngineeringObject> selection)
        {
            var selected = SelectAndLog(selection, "打开学习助手");
            PetLauncher.EnsureRunning();
            PublishSelection(selected);
        }

        private static void OnReadProject(MenuSelectionProvider<IEngineeringObject> selection)
        {
            var selected = SelectAndLog(selection, "读取工程信息");
            PetLauncher.EnsureRunning();
            PublishSelection(selected);
            PetLauncher.SendResult(TiaProjectService.DescribeProject(selected));
        }

        private static void OnListBlocks(MenuSelectionProvider<IEngineeringObject> selection)
        {
            var selected = SelectAndLog(selection, "列出程序块");
            PetLauncher.EnsureRunning();
            PublishSelection(selected);
            PetLauncher.SendResult(TiaProjectService.ListBlocks(selected));
        }

        private static void OnExportBlock(MenuSelectionProvider<IEngineeringObject> selection)
        {
            var selected = SelectAndLog(selection, "导出当前块源码");
            PetLauncher.EnsureRunning();
            PublishSelection(selected);
            PetLauncher.SendResult(TiaProjectService.ExportBlock(selected));
        }

        private static void OnCompile(MenuSelectionProvider<IEngineeringObject> selection)
        {
            var selected = SelectAndLog(selection, "编译当前 PLC");
            PetLauncher.EnsureRunning();
            PublishSelection(selected);
            PetLauncher.SendResult(TiaProjectService.Compile(selected));
        }

        private static void OnSnapshot(MenuSelectionProvider<IEngineeringObject> selection)
        {
            var selected = SelectAndLog(selection, "生成工程快照");
            PetLauncher.EnsureRunning();
            PublishSelection(selected);
            PetLauncher.SendResult(ProjectSnapshot.Capture(selected));
        }

        private static void OnClose(MenuSelectionProvider<IEngineeringObject> selection)
        {
            PetLauncher.SendShutdown();
        }

        private static void PublishSelection(IEngineeringObject selected)
        {
            if (selected == null)
            {
                PetLauncher.SendSelection(null, null, null, null);
                return;
            }

            var segments = new List<string>();
            var current = selected;
            string project = null;
            string projectKey = null;

            while (current != null)
            {
                var name = ReadName(current);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    segments.Add(name);
                }

                if (current is Project)
                {
                    project = name;
                    try
                    {
                        var file = ((Project)current).Path?.FullName;
                        projectKey = ProjectIdentity.FromPath(file);
                    }
                    catch (System.Exception) { projectKey = null; }
                    break;
                }

                current = current.Parent as IEngineeringObject;
            }

            segments.Reverse();
            PetLauncher.SendSelection(
                ReadName(selected),
                selected.GetType().Name,
                string.Join("/", segments),
                project, projectKey);
        }

        private static IEngineeringObject Select(MenuSelectionProvider<IEngineeringObject> selection)
        {
            return selection == null
                ? null
                : selection.GetSelection().OfType<IEngineeringObject>().FirstOrDefault();
        }

        private static IEngineeringObject SelectAndLog(
            MenuSelectionProvider<IEngineeringObject> selection,
            string action)
        {
            IEngineeringObject selected;
            try
            {
                selected = Select(selection);
            }
            catch (System.Exception ex)
            {
                AppLog.Error("菜单：" + action + " 取选中对象失败", ex);
                return null;
            }

            AppLog.Info("菜单：" + action + "，选中="
                        + (selected == null ? "(空)" : selected.GetType().Name));
            return selected;
        }

        private static string ReadName(IEngineeringObject engineeringObject)
        {
            try
            {
                return engineeringObject.GetAttribute("Name") as string;
            }
            catch
            {
                return null;
            }
        }
    }
}
