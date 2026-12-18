using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 读取 Add-In 生成的工程快照，压成一段可塞进对话上下文的结构化摘要。
    /// 快照文件按修改时间取最新的一份。
    /// </summary>
    internal static class ProjectSnapshotReader
    {
        private const int MaxBlocks = 40;
        private const int MaxTags = 60;

        private static DateTime _cachedWriteTime;
        private static string _cachedSummary;

        public static string Summary()
        {
            try
            {
                var dir = AppPaths.SnapshotDir;
                if (!Directory.Exists(dir))
                {
                    return string.Empty;
                }

                var file = new DirectoryInfo(dir)
                    .GetFiles("*.json")
                    .OrderByDescending(f => f.LastWriteTime)
                    .FirstOrDefault();

                if (file == null)
                {
                    return string.Empty;
                }

                if (_cachedSummary != null && file.LastWriteTime == _cachedWriteTime)
                {
                    return _cachedSummary;
                }

                var document = Json.Read<SnapshotDocument>(File.ReadAllText(file.FullName, Encoding.UTF8));
                if (document == null)
                {
                    return string.Empty;
                }

                _cachedWriteTime = file.LastWriteTime;
                _cachedSummary = Build(document);
                AppLog.Info("已加载工程快照：" + file.Name + "，摘要 " + _cachedSummary.Length + " 字");
                return _cachedSummary;
            }
            catch (Exception ex)
            {
                AppLog.Error("读取工程快照失败", ex);
                return string.Empty;
            }
        }

        private static string Build(SnapshotDocument document)
        {
            var builder = new StringBuilder();
            builder.AppendLine("【工程快照】" + document.ProjectName
                               + "（生成于 " + document.GeneratedAt + "）");

            foreach (var device in document.Devices)
            {
                builder.AppendLine("设备：" + device.Name);
                foreach (var plc in device.Plcs)
                {
                    builder.AppendLine("PLC：" + plc.Name
                                       + "，块 " + plc.Blocks.Count
                                       + "，变量 " + plc.Tags.Count);

                    foreach (var block in plc.Blocks.Take(MaxBlocks))
                    {
                        builder.AppendLine("- " + block.Number + " " + block.Name
                                           + " [" + block.Type + " / " + block.Language + "]"
                                           + (block.Consistent ? string.Empty : " (未编译)"));
                    }

                    if (plc.Blocks.Count > MaxBlocks)
                    {
                        builder.AppendLine("… 其余 " + (plc.Blocks.Count - MaxBlocks) + " 个块省略");
                    }

                    foreach (var tag in plc.Tags.Take(MaxTags))
                    {
                        builder.AppendLine("- 变量 " + tag.Name + " : " + tag.Type
                                           + (string.IsNullOrWhiteSpace(tag.Address)
                                               ? string.Empty
                                               : " @ " + tag.Address));
                    }

                    if (plc.Tags.Count > MaxTags)
                    {
                        builder.AppendLine("… 其余 " + (plc.Tags.Count - MaxTags) + " 个变量省略");
                    }
                }
            }

            return builder.ToString().TrimEnd();
        }

        [DataContract]
        private sealed class SnapshotDocument
        {
            [DataMember(Name = "generatedAt")]
            public string GeneratedAt { get; set; }

            [DataMember(Name = "project")]
            public string ProjectName { get; set; }

            [DataMember(Name = "devices")]
            public List<SnapshotDevice> Devices { get; set; }
        }

        [DataContract]
        private sealed class SnapshotDevice
        {
            [DataMember(Name = "name")]
            public string Name { get; set; }

            [DataMember(Name = "plcs")]
            public List<SnapshotPlc> Plcs { get; set; }
        }

        [DataContract]
        private sealed class SnapshotPlc
        {
            [DataMember(Name = "name")]
            public string Name { get; set; }

            [DataMember(Name = "blocks")]
            public List<SnapshotBlock> Blocks { get; set; }

            [DataMember(Name = "tags")]
            public List<SnapshotTag> Tags { get; set; }
        }

        [DataContract]
        private sealed class SnapshotBlock
        {
            [DataMember(Name = "number")]
            public int Number { get; set; }

            [DataMember(Name = "name")]
            public string Name { get; set; }

            [DataMember(Name = "type")]
            public string Type { get; set; }

            [DataMember(Name = "language")]
            public string Language { get; set; }

            [DataMember(Name = "consistent")]
            public bool Consistent { get; set; }
        }

        [DataContract]
        private sealed class SnapshotTag
        {
            [DataMember(Name = "name")]
            public string Name { get; set; }

            [DataMember(Name = "type")]
            public string Type { get; set; }

            [DataMember(Name = "address")]
            public string Address { get; set; }
        }
    }
}
