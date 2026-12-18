using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// Openness 只读访问。所有方法都要求调用方传入当次菜单选中的对象，
    /// 不在任何字段里缓存工程对象（TIA V20+ Add-In 约束）。
    /// </summary>
    internal static class TiaProjectService
    {
        private const int MaxBlocks = 80;
        private const int MaxMessages = 25;

        public static string DescribeProject(IEngineeringObject anchor)
        {
            var project = ResolveProject(anchor);
            if (project == null)
            {
                return "没有拿到当前工程。请在项目树里右键选中工程、设备或程序块后再试。";
            }

            var devices = project.Devices;
            var plcCount = 0;
            foreach (var device in devices)
            {
                foreach (var item in Flatten(device.DeviceItems))
                {
                    if (FindPlcIn(item) != null)
                    {
                        plcCount++;
                    }
                }
            }

            return "工程：" + ProjectName(project)
                   + Environment.NewLine + "设备：" + devices.Count
                   + "，PLC：" + plcCount;
        }

        public static string ListBlocks(IEngineeringObject anchor)
        {
            var plc = FindPlc(anchor);
            if (plc == null)
            {
                return "没有找到 PLC 软件。请右键选中 PLC 或程序块后再试。";
            }

            var blocks = GetBlocks(plc);

            var builder = new StringBuilder();
            builder.AppendLine("PLC：" + plc.Name + "，共 " + blocks.Count + " 个块");

            foreach (var block in blocks.Take(MaxBlocks))
            {
                builder.AppendLine("- " + block.Number + "  " + block.Name
                                   + "  [" + block.ProgrammingLanguage + "]"
                                   + (block.IsConsistent ? string.Empty : "  (未编译)"));
            }

            if (blocks.Count > MaxBlocks)
            {
                builder.AppendLine("… 其余 " + (blocks.Count - MaxBlocks) + " 个块未显示");
            }

            return builder.ToString().TrimEnd();
        }

        public static string ExportBlock(IEngineeringObject selected)
        {
            var block = selected as PlcBlock;
            if (block == null)
            {
                return "当前选中的不是程序块。请右键选中 OB / FB / FC / DB 后再导出。";
            }

            try
            {
                var path = ExportBlockXml(block);

                var text = File.ReadAllText(path, Encoding.UTF8);
                var networks = Regex.Matches(text, "<CompileUnit").Count;

                return "已导出块 " + block.Name + "（" + block.ProgrammingLanguage + "）"
                       + Environment.NewLine + "文件：" + path
                       + Environment.NewLine + "网络数：" + networks
                       + Environment.NewLine + "片段："
                       + Environment.NewLine + "```" + Environment.NewLine
                       + FirstLines(text, 10)
                       + Environment.NewLine + "```";
            }
            catch (Exception ex)
            {
                AppLog.Error("导出块失败", ex);
                return "导出失败：" + ex.Message;
            }
        }

        public static string Compile(IEngineeringObject anchor)
        {
            var plc = FindPlc(anchor);
            if (plc == null)
            {
                return "没有找到 PLC 软件，无法编译。请右键选中 PLC 或程序块后再试。";
            }

            try
            {
                if ((plc as ICompilable) == null)
                {
                    return "当前 PLC 软件没有提供编译接口。";
                }

                return CompileCore(plc, MaxMessages);
            }
            catch (Exception ex)
            {
                AppLog.Error("编译失败", ex);
                return "编译失败：" + ex.Message;
            }
        }

        internal static List<PlcSoftware> FindPlcs(Project project)
        {
            var result = new List<PlcSoftware>();
            if (project == null)
            {
                return result;
            }

            foreach (var device in project.Devices)
            {
                foreach (var item in Flatten(device.DeviceItems))
                {
                    var plc = FindPlcIn(item);
                    if (plc != null)
                    {
                        result.Add(plc);
                    }
                }
            }

            return result;
        }

        internal static List<PlcBlock> GetBlocks(PlcSoftware plc)
        {
            var blocks = new List<PlcBlock>();
            if (plc != null)
            {
                Walk(plc.BlockGroup, blocks);
                blocks.Sort((a, b) => a.Number.CompareTo(b.Number));
            }

            return blocks;
        }

        internal static string ExportBlockXml(PlcBlock block)
        {
            var safeName = Regex.Replace(block.Name, "[^\\w\\-\\.]+", "_");
            var path = Path.Combine(AppPaths.ExportDir, safeName + ".xml");
            return ExportBlockXmlTo(block, path);
        }

        internal static string ExportBlockXmlTo(PlcBlock block, string path)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Openness 的 Export 不允许目标文件已存在，先清掉上一次的导出副本。
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            block.Export(new FileInfo(path), ExportOptions.WithDefaults);
            return path;
        }

        internal sealed class CompileOutcome
        {
            public int Errors { get; set; }

            public int Warnings { get; set; }

            public string State { get; set; }

            public string Text { get; set; }
        }

        internal static string CompileCore(PlcSoftware plc, int maxMessages)
        {
            return CompileDetailed(plc, maxMessages).Text;
        }

        internal static CompileOutcome CompileDetailed(PlcSoftware plc, int maxMessages)
        {
            // PlcSoftware 本身不实现 ICompilable，必须通过服务提供者取编译服务；
            // 旧写法 `plc as ICompilable` 永远返回 null，所以编译菜单从来没真正编译过。
            var compilable = plc as ICompilable;
            if (compilable == null)
            {
                var provider = plc as IEngineeringServiceProvider;
                if (provider != null)
                {
                    compilable = provider.GetService<ICompilable>();
                }
            }

            if (compilable == null)
            {
                throw new InvalidOperationException("当前 PLC 软件没有提供编译接口。");
            }

            // 刚导入的块第一次编译偶尔会返回 "Security error. The operation has timed out."
            // （博途还在处理导入），隔两秒重试一次基本都能过。
            Siemens.Engineering.Compiler.CompilerResult result = null;
            for (var attempt = 0; attempt < 2 && result == null; attempt++)
            {
                try
                {
                    result = compilable.Compile();
                }
                catch (Exception ex)
                {
                    var transient = ex.Message.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0
                                    || ex.Message.IndexOf("Security", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!transient || attempt == 1)
                    {
                        throw;
                    }

                    AppLog.Info("编译首次失败，2 秒后重试：" + ex.Message);
                    System.Threading.Thread.Sleep(2000);
                }
            }
            var builder = new StringBuilder();
            builder.AppendLine("编译状态：" + result.State
                               + "，错误 " + result.ErrorCount
                               + "，警告 " + result.WarningCount);

            var messages = result.Messages;
            var index = 0;
            var shown = messages == null ? 0 : messages.Count();

            if (messages != null)
            {
                foreach (var message in messages.Take(maxMessages))
                {
                    index++;
                    var network = Regex.Match(
                        message.Description ?? string.Empty,
                        @"(?:Network|网络)\s*(\d+)",
                        RegexOptions.IgnoreCase);
                    var location = network.Success
                        ? "网络 " + network.Groups[1].Value
                        : "块级定位";

                    builder.AppendLine(index + ". [" + message.State + "] "
                                       + (string.IsNullOrWhiteSpace(message.Path) ? "(无路径)" : message.Path)
                                       + " · " + location
                                       + "：" + message.Description);
                }
            }

            if (shown > maxMessages)
            {
                builder.AppendLine("… 其余消息未显示");
            }

            return new CompileOutcome
            {
                Errors = result.ErrorCount,
                Warnings = result.WarningCount,
                State = result.State.ToString(),
                Text = builder.ToString().TrimEnd()
            };
        }

        internal static Project ResolveProject(IEngineeringObject anchor)
        {
            var current = anchor;
            while (current != null)
            {
                var project = current as Project;
                if (project != null)
                {
                    return project;
                }

                current = current.Parent as IEngineeringObject;
            }

            return null;
        }

        internal static PlcSoftware FindPlc(IEngineeringObject anchor)
        {
            var current = anchor;
            while (current != null)
            {
                var plc = current as PlcSoftware;
                if (plc != null)
                {
                    return plc;
                }

                current = current.Parent as IEngineeringObject;
            }

            var project = ResolveProject(anchor);
            if (project == null)
            {
                return null;
            }

            foreach (var device in project.Devices)
            {
                foreach (var item in Flatten(device.DeviceItems))
                {
                    var plc = FindPlcIn(item);
                    if (plc != null)
                    {
                        return plc;
                    }
                }
            }

            return null;
        }

        internal static PlcSoftware FindPlcIn(DeviceItem item)
        {
            try
            {
                var provider = item as IEngineeringServiceProvider;
                var container = provider == null ? null : provider.GetService<SoftwareContainer>();
                return container == null ? null : container.Software as PlcSoftware;
            }
            catch
            {
                return null;
            }
        }

        internal static IEnumerable<DeviceItem> Flatten(IEnumerable<DeviceItem> items)
        {
            foreach (var item in items)
            {
                yield return item;
                foreach (var child in Flatten(item.DeviceItems))
                {
                    yield return child;
                }
            }
        }

        private static void Walk(PlcBlockGroup group, ICollection<PlcBlock> blocks)
        {
            if (group == null)
            {
                return;
            }

            foreach (var block in group.Blocks)
            {
                blocks.Add(block);
            }

            foreach (var child in group.Groups)
            {
                Walk(child, blocks);
            }
        }

        private static string ProjectName(Project project)
        {
            var name = project.GetAttribute("Name") as string;
            return string.IsNullOrWhiteSpace(name) ? "(未命名工程)" : name;
        }

        private static string FirstLines(string text, int count)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var preview = string.Join(Environment.NewLine, lines.Take(count));
            return preview.Length > 900 ? preview.Substring(0, 900) + "…" : preview;
        }
    }
}

