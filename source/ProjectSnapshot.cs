using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Tags;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 把当前工程拍成一份 JSON 快照，存到 %APPDATA%\TiaAssistant\snapshot\。
    /// 宠物进程只读这份文件，不直接碰 Openness——回调结束对象就失效了。
    /// </summary>
    internal static class ProjectSnapshot
    {
        private const int MaxBlocks = 300;
        private const int MaxTags = 600;

        public static string Capture(IEngineeringObject anchor)
        {
            var started = DateTime.Now;
            try
            {
                var project = TiaProjectService.ResolveProject(anchor);
                if (project == null)
                {
                    AppLog.Info("生成工程快照：未拿到工程对象");
                    return "没有拿到当前工程。请在项目树里右键选中工程、设备或程序块后再试。";
                }

                var document = new SnapshotDocument
                {
                    GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ProjectName = project.Name
                };

                foreach (var device in project.Devices)
                {
                    var deviceEntry = new SnapshotDevice { Name = device.Name };
                    foreach (var item in TiaProjectService.Flatten(device.DeviceItems))
                    {
                        var plc = TiaProjectService.FindPlcIn(item);
                        if (plc == null)
                        {
                            continue;
                        }

                        deviceEntry.Plcs.Add(CapturePlc(plc, Path.Combine(AppPaths.SnapshotDir, "blocks")));
                    }

                    if (deviceEntry.Plcs.Count > 0)
                    {
                        document.Devices.Add(deviceEntry);
                    }
                }

                Directory.CreateDirectory(AppPaths.SnapshotDir);
                var path = Path.Combine(AppPaths.SnapshotDir, SafeFileName(document.ProjectName) + ".json");
                File.WriteAllText(path, Serialize(document), new UTF8Encoding(false));

                var blockCount = document.Devices.Sum(d => d.Plcs.Sum(p => p.Blocks.Count));
                var tagCount = document.Devices.Sum(d => d.Plcs.Sum(p => p.Tags.Count));
                var elapsed = (int)(DateTime.Now - started).TotalMilliseconds;

                AppLog.Info("生成工程快照成功：" + path + "，设备 " + document.Devices.Count
                            + "，块 " + blockCount + "，变量 " + tagCount
                            + "，耗时 " + elapsed + "ms");

                var builder = new StringBuilder();
                builder.AppendLine("已生成工程快照：" + document.ProjectName);
                builder.AppendLine("设备：" + document.Devices.Count
                                   + "，PLC：" + document.Devices.Sum(d => d.Plcs.Count)
                                   + "，块：" + blockCount
                                   + "，变量：" + tagCount);
                builder.AppendLine("文件：" + path);
                builder.AppendLine("耗时：" + elapsed + " ms");

                if (blockCount == 0)
                {
                    builder.AppendLine();
                    builder.AppendLine("注意：一个块都没读到。先确认账号在 Siemens TIA Openness 用户组里，且加组后注销重登过。");
                }

                return builder.ToString().TrimEnd();
            }
            catch (Exception ex)
            {
                AppLog.Error("生成工程快照失败", ex);
                return "生成工程快照失败：" + ex.GetType().Name + " - " + ex.Message;
            }
        }

        private static SnapshotPlc CapturePlc(PlcSoftware plc, string blocksDir)
        {
            var entry = new SnapshotPlc { Name = plc.Name };

            var blocks = new List<PlcBlock>();
            Walk(plc.BlockGroup, blocks);
            blocks.Sort((a, b) => a.Number.CompareTo(b.Number));

            foreach (var block in blocks.Take(MaxBlocks))
            {
                var blockEntry = new SnapshotBlock
                {
                    Number = block.Number,
                    Name = block.Name,
                    Type = BlockTypeName(block),
                    Language = block.ProgrammingLanguage.ToString(),
                    Consistent = block.IsConsistent
                };

                var xmlPath = ExportBlockXml(block, blocksDir);
                if (xmlPath != null)
                {
                    blockEntry.File = Path.GetFileName(xmlPath);
                    blockEntry.Networks.AddRange(
                        LadNetworkParser.Summarize(File.ReadAllText(xmlPath, Encoding.UTF8)));
                }

                entry.Blocks.Add(blockEntry);
            }

            if (plc.TagTableGroup != null)
            {
                WalkTags(plc.TagTableGroup, entry.Tags);
            }

            return entry;
        }

        private static void Walk(PlcBlockGroup group, ICollection<PlcBlock> blocks)
        {
            if (group == null || blocks.Count >= MaxBlocks)
            {
                return;
            }

            foreach (var block in group.Blocks)
            {
                if (blocks.Count >= MaxBlocks)
                {
                    return;
                }

                blocks.Add(block);
            }

            foreach (var child in group.Groups)
            {
                Walk(child, blocks);
            }
        }

        private static string ExportBlockXml(PlcBlock block, string directory)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, SafeFileName(block.Name) + ".xml");
                block.Export(new FileInfo(path), Siemens.Engineering.ExportOptions.WithDefaults);
                return path;
            }
            catch (Exception ex)
            {
                AppLog.Error("导出块 " + block.Name + " 失败", ex);
                return null;
            }
        }

        private static void WalkTags(PlcTagTableGroup group, ICollection<SnapshotTag> tags)
        {
            if (group == null || tags.Count >= MaxTags)
            {
                return;
            }

            foreach (var table in group.TagTables)
            {
                foreach (var tag in table.Tags)
                {
                    if (tags.Count >= MaxTags)
                    {
                        return;
                    }

                    tags.Add(new SnapshotTag
                    {
                        Name = tag.Name,
                        Type = tag.DataTypeName,
                        Address = tag.LogicalAddress
                    });
                }
            }

            foreach (var child in group.Groups)
            {
                WalkTags(child, tags);
            }
        }

        private static string BlockTypeName(PlcBlock block)
        {
            if (block is OB)
            {
                return "OB";
            }

            if (block is FB)
            {
                return "FB";
            }

            if (block is FC)
            {
                return "FC";
            }

            if (block is InstanceDB)
            {
                return "InstanceDB";
            }

            if (block is GlobalDB)
            {
                return "DB";
            }

            return block.GetType().Name;
        }

        private static string Serialize(SnapshotDocument document)
        {
            var serializer = new DataContractJsonSerializer(typeof(SnapshotDocument));
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, document);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        private static string SafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "project";
            }

            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(name.Length);
            foreach (var ch in name)
            {
                builder.Append(invalid.Contains(ch) ? '_' : ch);
            }

            return builder.ToString();
        }

        [DataContract]
        private sealed class SnapshotDocument
        {
            [DataMember(Name = "generatedAt", Order = 1)]
            public string GeneratedAt { get; set; }

            [DataMember(Name = "project", Order = 2)]
            public string ProjectName { get; set; }

            [DataMember(Name = "devices", Order = 3)]
            public List<SnapshotDevice> Devices { get; set; } = new List<SnapshotDevice>();
        }

        [DataContract]
        private sealed class SnapshotDevice
        {
            [DataMember(Name = "name", Order = 1)]
            public string Name { get; set; }

            [DataMember(Name = "plcs", Order = 2)]
            public List<SnapshotPlc> Plcs { get; set; } = new List<SnapshotPlc>();
        }

        [DataContract]
        private sealed class SnapshotPlc
        {
            [DataMember(Name = "name", Order = 1)]
            public string Name { get; set; }

            [DataMember(Name = "blocks", Order = 2)]
            public List<SnapshotBlock> Blocks { get; set; } = new List<SnapshotBlock>();

            [DataMember(Name = "tags", Order = 3)]
            public List<SnapshotTag> Tags { get; set; } = new List<SnapshotTag>();
        }

        [DataContract]
        private sealed class SnapshotBlock
        {
            [DataMember(Name = "number", Order = 1)]
            public int Number { get; set; }

            [DataMember(Name = "name", Order = 2)]
            public string Name { get; set; }

            [DataMember(Name = "type", Order = 3)]
            public string Type { get; set; }

            [DataMember(Name = "language", Order = 4)]
            public string Language { get; set; }

            [DataMember(Name = "consistent", Order = 5)]
            public bool Consistent { get; set; }

            [DataMember(Name = "networks", Order = 6)]
            public List<string> Networks { get; set; } = new List<string>();

            [DataMember(Name = "file", Order = 7)]
            public string File { get; set; }
        }

        [DataContract]
        private sealed class SnapshotTag
        {
            [DataMember(Name = "name", Order = 1)]
            public string Name { get; set; }

            [DataMember(Name = "type", Order = 2)]
            public string Type { get; set; }

            [DataMember(Name = "address", Order = 3)]
            public string Address { get; set; }
        }
    }
}
