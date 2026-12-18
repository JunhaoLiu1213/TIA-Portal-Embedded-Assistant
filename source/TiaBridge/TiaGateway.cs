using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;

namespace TiaAssistant.AddIn
{
    internal static class TiaGateway
    {
        // 精简后的描述大约每个网络 600-900 字符；上限放宽到 2 万字符，
        // 够放 20 个以上程序段，同时仍然防止把整块塞进上下文。
        private static readonly PendingChange Pending = new PendingChange();
        private const int MaxContextChars = 20000;

        public static BridgeResponse Execute(BridgeRequest request)
        {
            AppLog.Info("TiaBridge 操作开始：" + request.Operation);
            try
            {
                request.Operation = request.Operation.Trim().ToLowerInvariant();
                switch (request.Operation)
                {
                    case "project_identity":
                        return WithProject(request, (r,p) => Ok(r.Id, ""));
                    case "status":
                        return WithProject(request, Status);
                    case "list_blocks":
                        return WithProject(request, ListBlocks);
                    case "read_block":
                        return WithProject(request, ReadBlock);
                    case "read_active_lad":
                        return WithProject(request, ReadActiveLad);
                    case "compile_plc":
                        return WithProject(request, CompilePlc);
                    case "write_block":
                        return WithProject(request, WriteBlock);
                    case "write_scl_source":
                        return WithProject(request, WriteSclSource);
                    case "create_block":
                        return WithProject(request, CreateBlock);
                    case "delete_block":
                        return WithProject(request, DeleteBlock);
                    case "edit_block":
                        return WithProject(request, EditBlock);
                    case "read_block_xml":
                        return WithProject(request, ReadBlockXml);
                    case "describe_db":
                    case "list_db_members": // 只读别名：与 describe_db 同一实现。
                        return WithProject(request, DescribeDb);
                    case "trace_variable":
                        return WithProject(request, TraceVariable);
                    case "revert_block":
                        return WithProject(request, (r, p) => Error(r.Id, "REVIEW_STALE", "恢复必须使用已确认的备份。"));
                    default:
                        return Error(request.Id, "BAD_REQUEST", "不支持的操作：" + request.Operation);
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                AppLog.Error("TiaBridge 权限不足：" + request.Operation, ex);
                return Error(request.Id, "OPENNESS_DENIED", "Openness 权限不足，请检查 Siemens TIA Openness 用户组。");
            }
            catch (Exception ex)
            {
                AppLog.Error("TiaBridge 操作失败：" + request.Operation, ex);
                var compile = string.Equals(request.Operation, "compile_plc", StringComparison.OrdinalIgnoreCase);
                return Error(
                    request.Id,
                    compile ? "COMPILE_FAILED" : "OPENNESS_ERROR",
                    (compile ? "编译调用失败：" : "工程操作失败：") + ex.Message);
            }
        }

        // 每次请求都 Attach/Dispose 会让刚导入的块对象在下一请求里变成"已释放"，
        // 所以保留一个 Attach 会话复用；进程变了才重建。
        private static TiaPortal _portal;
        private static int _portalPid;

        private static BridgeResponse WithProject(
            BridgeRequest request,
            Func<BridgeRequest, Project, BridgeResponse> action)
        {
            var ticket = ChangeReview.Label(request.Operation) == null ? null : Pending.Take();
            var processes = TiaPortal.GetProcesses();
            if (processes == null || processes.Count == 0)
            {
                return Error(request.Id, "TIA_NOT_RUNNING", "未检测到博途进程，请启动博途并打开工程后重试。");
            }

            if (processes.Count != 1)
            {
                return Error(request.Id, "TIA_AMBIGUOUS", "检测到多个博途实例，请只保留需要操作的实例后重试。");
            }

            var pid = processes[0].Id;
            if (_portal == null || _portalPid != pid)
            {
                if (_portal != null)
                {
                    try { _portal.Dispose(); } catch { }
                    _portal = null;
                }

                AppLog.Info("TiaBridge 开始附加博途进程：" + pid);
                _portal = processes[0].Attach();
                _portalPid = pid;
            }

            AppLog.Info("TiaBridge 附加完成，工程数：" + (_portal.Projects == null ? 0 : _portal.Projects.Count));
            if (_portal.Projects == null || _portal.Projects.Count == 0)
            {
                return Error(request.Id, "PROJECT_NOT_OPEN", "博途中没有已打开的工程，请先打开工程。");
            }

            if (_portal.Projects.Count != 1)
            {
                return Error(request.Id, "TIA_AMBIGUOUS", "当前博途中无法唯一确定工程，请只保留一个已打开工程。");
            }

            var project = _portal.Projects[0];
            var key = ProjectIdentity.FromPath(project.Path?.FullName);
            if (request.Operation == "project_identity" && key != null)
            {
                var identity = Ok(request.Id, "");
                identity.Data.ProjectKey = key;
                identity.Data.ProjectName = project.Name;
                return identity;
            }
            if (!ProjectIdentity.Matches(request.ExpectedProject, key))
                return Error(request.Id, "PROJECT_CHANGED", "当前工程与会话不一致，请核对工程后重新发送。");
            if (ChangeReview.Label(request.Operation) != null)
            {
                var targets = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data?.Plc);
                if (targets.Count != 1)
                    return Error(request.Id, "PLC_SELECTION_REQUIRED", "请明确指定唯一的 PLC。", new BridgeErrorDetails { Plcs = targets.Select(p => p.Name).ToList() });
                var file = project.Path?.FullName;
                var plc = targets[0].Name;
                string preview;
                try { preview = ChangeReview.Describe(request, file, plc); }
                catch (InvalidDataException ex) { return Error(request.Id, "REVIEW_INVALID", ex.Message); }
                var name = request.Data.Block.Trim();
                string revision = "missing";
                FileInfo latest = null;
                string restoreXml = null;
                SclSourceInfo scl = null;
                string beforeXml = null;
                string diff = null;
                if (request.Operation == "write_scl_source")
                {
                    try { scl = SclSourceGuard.Validate(request.Data); }
                    catch (InvalidDataException ex) { return Error(request.Id, "SCL_SOURCE_INVALID", ex.Message); }
                }
                try
                {
                    var block = targets[0].BlockGroup.Blocks.Find(name);
                    if (block != null)
                    {
                        if (request.Operation == "create_block")
                            throw new InvalidDataException("目标块已存在。");
                        if (request.Operation == "write_scl_source")
                        {
                            if (!IsSclBlock(block))
                                throw new InvalidDataException("目标块 " + block.Name + " 不是 SCL 块（当前 "
                                    + block.ProgrammingLanguage + "）。不会把非 SCL 块改成 SCL，请换一个新块名。");
                            if (!string.Equals(block.GetType().Name, scl.Kind, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("目标块是 " + block.GetType().Name + "，但源码声明的是 "
                                    + scl.Kind + "，类型不一致，已拒绝。");
                        }
                        var snapshot = WriteGuard.Capture(AppPaths.ExportDir, name,
                            path => TiaProjectService.ExportBlockXmlTo(block, path));
                        beforeXml = snapshot;
                        revision = WriteGuard.Revision(snapshot, name);
                        if (request.Operation == "edit_block") request.CheckedXml = snapshot;
                    }
                    else if (request.Operation == "write_scl_source")
                    {
                        var elsewhere = TiaProjectService.GetBlocks(targets[0])
                            .FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                        if (elsewhere != null)
                            throw new InvalidDataException("同名块 " + elsewhere.Name + " 位于子分组；write_scl_source 只支持根分组，已拒绝。");
                    }
                    else if (request.Operation != "create_block" && request.Operation != "revert_block")
                        throw new InvalidDataException("目标块不存在。");
                    request.ReviewedRevision = revision;
                    preview += "当前版本  " + (block == null ? "不存在" : revision.Substring(0, 12)) + Environment.NewLine;
                    if (request.Operation == "edit_block")
                    {
                        var plan = EditPlanner.Prepare(request, out var editDigest, request.Preview ? Pending : ticket);
                        if (!plan.Ok) return plan;
                        // EditPlanner 的 Text 顶部已是结构化对比；这里把它提到整段预览的最前面，
                        // 其余完整预览（指令说明、最终 XML 等）原样保留在 diff 下方，避免重复显示。
                        if (!string.IsNullOrEmpty(plan.Data.Diff))
                        {
                            diff = plan.Data.Diff;
                            var rest = plan.Data.Text ?? string.Empty;
                            if (rest.StartsWith(diff, StringComparison.Ordinal))
                                rest = rest.Substring(diff.Length).TrimStart('\r', '\n');
                            preview += rest;
                        }
                        else
                        {
                            preview += plan.Data.Text;
                        }
                        revision += "/edit/" + editDigest;
                    }
                    if (request.Operation == "write_block")
                    {
                        string digest;
                        preview += SimaticMlRepair.PrepareWrite(request, name, out digest);
                        revision += "/prepared/" + digest;
                        var afterXml = request.CheckedXml;
                        diff = ChangeDiff.SafeBuild(() => ChangeDiff.ForWriteBlock(name, beforeXml, afterXml));
                    }
                    if (request.Operation == "write_scl_source")
                    {
                        // 版本里包含完整源码的 SHA256：确认前源码任何字符变化都会让 ticket 失效。
                        revision += "/scl/" + scl.Sha256;
                        preview += SclSourceGuard.Preview(scl, block != null);
                        diff = ChangeDiff.SafeBuild(() => ChangeDiff.ForScl(name, beforeXml, scl.Source, block != null));
                    }
                    if (request.Operation == "create_block")
                    {
                        var existing = TiaProjectService.GetBlocks(targets[0]).ToList();
                        if (existing.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidDataException("目标块已存在。");
                        PlcBlock template;
                        if (string.IsNullOrWhiteSpace(request.Data.Template))
                        {
                            template = existing.OfType<FC>().FirstOrDefault(item =>
                                string.Equals(item.ProgrammingLanguage.ToString(), request.Data.Language ?? "LAD",
                                    StringComparison.OrdinalIgnoreCase)) ?? existing.OfType<FC>().FirstOrDefault();
                        }
                        else
                        {
                            var matches = ResolveBlocks(existing.Select(item =>
                                new BlockMatch { Plc = targets[0], Block = item }).ToList(), request.Data.Template.Trim());
                            if (matches.Count != 1) throw new InvalidDataException("无法唯一确定样板块。");
                            template = matches[0].Block;
                        }
                        if (template == null) throw new InvalidDataException("无可用 FC 样板，请指定样板块。");
                        request.TemplateName = template.Name;
                        request.TemplateLanguage = template.ProgrammingLanguage.ToString();
                        request.CheckedXml = WriteGuard.Capture(AppPaths.ExportDir, template.Name,
                            path => TiaProjectService.ExportBlockXmlTo(template, path));
                        var templateHash = WriteGuard.Revision(request.CheckedXml, template.Name);
                        var draft = BlockTemplate.Prepare(request.CheckedXml, template.Name, name,
                            string.IsNullOrWhiteSpace(request.Data.Language) ? request.TemplateLanguage : request.Data.Language);
                        request.CheckedXml = draft.Xml;
                        revision += "/" + templateHash + "/" + WriteGuard.Revision(draft.Xml, name);
                        preview += "实际样板  " + template.Name + " · " + request.TemplateLanguage + " · "
                            + templateHash.Substring(0, 12) + Environment.NewLine
                            + draft.Summary + Environment.NewLine;
                        diff = ChangeDiff.SafeBuild(() => ChangeDiff.ForCreate(name,
                            string.IsNullOrWhiteSpace(request.Data.Language)
                                ? request.TemplateLanguage
                                : request.Data.Language.Trim().ToUpperInvariant(),
                            template.Name, draft.Xml));
                    }
                    if (request.Operation == "revert_block")
                    {
                        latest = WriteGuard.Latest(WriteGuard.Folder(AppPaths.ExportDir, file, plc, name));
                        if (latest == null) throw new InvalidDataException("没有可恢复的完整备份。");
                        restoreXml = File.ReadAllText(latest.FullName);
                        var source = WriteGuard.Revision(restoreXml, name);
                        revision += "/" + latest.Name + "/" + source;
                        preview += "恢复来源  " + latest.Name + "  " + source.Substring(0, 12);
                        diff = ChangeDiff.SafeBuild(() => ChangeDiff.ForRevert(name, beforeXml, restoreXml, latest.Name));
                    }
                }
                catch (Exception ex) { return Error(request.Id, "REVIEW_STALE", "无法核实版本，已停止：" + ex.Message); }
                if (diff == null && request.Operation == "delete_block" && beforeXml != null)
                    diff = ChangeDiff.SafeBuild(() => ChangeDiff.ForDelete(name, beforeXml));
                if (request.Preview)
                {
                    Pending.Stage(request, pid, file, plc, DateTime.UtcNow, revision);
                    var response = Ok(request.Id, preview);
                    if (!string.IsNullOrEmpty(diff))
                    {
                        // 只在展示文本前加对比；请求 Data 与 PendingChange 快照完全不变。
                        response.Data.Diff = diff;
                        response.Data.Text = diff + Environment.NewLine + Environment.NewLine + preview;
                    }
                    return response;
                }
                if (!ticket.Consume(request, pid, file, plc, DateTime.UtcNow, revision))
                    return Error(request.Id, "REVIEW_STALE", "工程、PLC、块版本、备份或操作内容有变化，或确认已过期。没有写入。");
                if (latest != null) return RestoreReviewed(request, project, name, latest, restoreXml);
            }
            return action(request, project);
        }

        private static BridgeResponse Status(BridgeRequest request, Project project)
        {
            var plcCount = TiaProjectService.FindPlcs(project).Count;
            return Ok(
                request.Id,
                "工程：" + project.Name + Environment.NewLine + "PLC：" + plcCount);
        }

        private static BridgeResponse ListBlocks(BridgeRequest request, Project project)
        {
            var plcs = TiaProjectService.FindPlcs(project);
            if (plcs.Count == 0)
            {
                return Error(request.Id, "PLC_NOT_FOUND", "当前工程没有可用 PLC。");
            }

            var total = 0;
            var builder = new StringBuilder();
            builder.AppendLine("工程：" + project.Name);
            foreach (var plc in plcs)
            {
                var blocks = TiaProjectService.GetBlocks(plc);
                total += blocks.Count;
                builder.AppendLine();
                builder.AppendLine("PLC：" + plc.Name + "，共 " + blocks.Count + " 个块");
                foreach (var block in blocks)
                {
                    builder.AppendLine("- " + block.Number + "  " + block.Name
                                       + "  [" + block.GetType().Name + "/" + block.ProgrammingLanguage + "]"
                                       + (block.IsConsistent ? string.Empty : "  (未编译)"));
                }
            }

            builder.Insert(0, "块总数：" + total + Environment.NewLine);
            return Ok(request.Id, builder.ToString().TrimEnd());
        }

        private static BridgeResponse ReadBlock(BridgeRequest request, Project project)
        {
            return ReadBlock(request, project, false);
        }

        private static BridgeResponse ReadActiveLad(BridgeRequest request, Project project)
        {
            return ReadBlock(request, project, true);
        }

        private static BridgeResponse ReadBlock(BridgeRequest request, Project project, bool requireGraphical)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
            {
                return Error(request.Id, "BAD_REQUEST", "读取块详情时必须提供块名。");
            }

            var plcs = TiaProjectService.FindPlcs(project);
            var candidates = FilterPlcs(plcs, request.Data.Plc);
            if (candidates.Count == 0)
            {
                return Error(request.Id, "PLC_NOT_FOUND", "没有找到指定 PLC：" + request.Data.Plc);
            }

            var all = new List<BlockMatch>();
            foreach (var plc in candidates)
            {
                all.AddRange(TiaProjectService.GetBlocks(plc)
                    .Select(block => new BlockMatch { Plc = plc, Block = block }));
            }

            var requested = request.Data.Block.Trim();
            var matches = ResolveBlocks(all, requested);
            AppLog.Info("TiaBridge 块名解析：" + requested + " -> "
                        + (matches.Count > 0 ? matches[0].Block.Name : "(未匹配)"));

            if (matches.Count == 0)
            {
                var names = all.Select(match => match.Block.Name).Distinct().ToList();
                return Error(
                    request.Id,
                    "BLOCK_NOT_FOUND",
                    "没有找到程序块：" + requested + "。工程里的块：" + string.Join("、", names.Take(20).ToArray()),
                    new BridgeErrorDetails { Blocks = names.Take(30).ToList() });
            }

            if (matches.Count > 1)
            {
                return Error(
                    request.Id,
                    "BLOCK_AMBIGUOUS",
                    "多个 PLC 中存在同名块，请同时指定 PLC。",
                    new BridgeErrorDetails
                    {
                        Plcs = matches.Select(match => match.Plc.Name).Distinct().ToList(),
                        Blocks = matches.Select(match => match.Block.Name).Distinct().ToList()
                    });
            }

            string xml;
            string exportPath;
            try
            {
                exportPath = TiaProjectService.ExportBlockXml(matches[0].Block);
                xml = File.ReadAllText(exportPath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                var inconsistent = ex.Message.IndexOf("Inconsistent", StringComparison.OrdinalIgnoreCase) >= 0;
                if (inconsistent)
                {
                    // 刚写回但还没编译的块不允许导出：先编译一次，再重试导出。
                    try
                    {
                        TiaProjectService.CompileCore(matches[0].Plc, 20);
                        exportPath = TiaProjectService.ExportBlockXml(matches[0].Block);
                        xml = File.ReadAllText(exportPath, Encoding.UTF8);
                    }
                    catch (Exception retry)
                    {
                        AppLog.Error("TiaBridge 编译后仍无法导出块：" + matches[0].Block.Name, retry);
                        return Error(request.Id, "BLOCK_NOT_EXPORTABLE",
                            "块未编译且自动编译失败，请先在博途里编译后再读：" + retry.Message);
                    }
                }
                else
                {
                    AppLog.Error("TiaBridge 导出块失败：" + matches[0].Block.Name, ex);
                    return Error(request.Id, "BLOCK_NOT_EXPORTABLE", "块受保护或无法导出：" + ex.Message);
                }
            }

            var language = matches[0].Block.ProgrammingLanguage.ToString();
            var graphical = language.IndexOf("LAD", StringComparison.OrdinalIgnoreCase) >= 0
                            || language.IndexOf("FBD", StringComparison.OrdinalIgnoreCase) >= 0;
            if (requireGraphical && !graphical)
            {
                return Error(request.Id, "ACTIVE_BLOCK_NOT_LAD", "当前活动块不是 LAD/FBD，请打开梯形图块或指定其他块。");
            }

            var analysis = graphical ? LadNetworkParser.Analyze(xml) : null;
            string detail;
            if (request.Data.Network.HasValue)
            {
                if (!graphical)
                {
                    return Error(request.Id, "NETWORK_NOT_FOUND", "只有 LAD/FBD 块支持按网络读取。");
                }

                var number = request.Data.Network.Value;
                if (number < 1 || number > analysis.Networks.Count)
                {
                    return Error(request.Id, "NETWORK_NOT_FOUND", "目标网络不存在，可解析网络数：" + analysis.Networks.Count);
                }

                detail = LadNetworkParser.Describe(analysis, number - 1);
            }
            else
            {
                detail = graphical
                    ? LadNetworkParser.DescribeAll(analysis)
                    : xml;
            }

            var header = "工程：" + project.Name
                         + Environment.NewLine + "PLC：" + matches[0].Plc.Name
                         + Environment.NewLine + "块：" + matches[0].Block.Name
                         + " [" + matches[0].Block.ProgrammingLanguage + "]"
                         + Environment.NewLine;
            var diagnostic = LadDiagnostics.Review(analysis, request.Data.Network);
            var context = header + diagnostic + detail;
            var truncated = context.Length > MaxContextChars;
            if (truncated)
            {
                context = context.Substring(0, MaxContextChars)
                          + Environment.NewLine + "[内容已截断，请指定网络继续询问]";
            }

            return new BridgeResponse
            {
                Id = request.Id,
                Ok = true,
                Data = new BridgeResultData
                {
                    Diagnostic = diagnostic.TrimEnd(),
                    Text = header + context.Substring(Math.Min(context.Length, header.Length + diagnostic.Length))
                        + (graphical && !request.Data.Network.HasValue ? Environment.NewLine + "导出文件：" + exportPath : ""),
                    Context = context,
                    Truncated = truncated,
                    Partial = analysis != null && analysis.Partial
                }
            };
        }

        /// <summary>
        /// 把改好的块写回工程：只使用本次确认流程生成的内存 XML。
        /// 写回前自动备份当前版本，写回后立即编译并回报结果。
        /// </summary>
        private static BridgeResponse WriteBlock(BridgeRequest request, Project project)
        {
            return WriteVerified(request, project, false);
        }

        private static BridgeResponse WriteVerified(BridgeRequest request, Project project, bool restoreMissing)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
            {
                return Error(request.Id, "BAD_REQUEST", "写回块时必须提供块名。");
            }

            var plcs = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data.Plc);
            if (plcs.Count == 0)
            {
                return Error(request.Id, "PLC_NOT_FOUND", "没有找到指定 PLC：" + request.Data.Plc);
            }

            if (plcs.Count > 1)
            {
                return Error(
                    request.Id,
                    "PLC_SELECTION_REQUIRED",
                    "当前工程有多个 PLC，请指定要写回的 PLC。",
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            }

            var targetPlc = plcs[0];
            var requestedName = request.Data.Block.Trim();
            var blockName = requestedName;
            var blockLanguage = string.IsNullOrWhiteSpace(request.Data.Language) ? "LAD" : request.Data.Language;

            var group = targetPlc.BlockGroup;
            var content = request.CheckedXml ?? request.Data.Xml;
            if (string.IsNullOrWhiteSpace(content) || !string.IsNullOrEmpty(request.Data.Path))
                return Error(request.Id, "IMPORT_SOURCE_INVALID", "只允许本次确认的 XML 内容。");
            if (content.Length < 200 || content.IndexOf("SW.Blocks", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return Error(request.Id, "IMPORT_SOURCE_INVALID",
                    "导入内容不像 SimaticML 块文件（缺少 SW.Blocks 节点），已拒绝写回。");
            }

            // 模型生成的 XML 常有 ID/UId 冲突、Part 下多出 AttributeList 之类的问题，
            // 先做一次机械修复再导入，能挡掉大部分 schema 级失败。
            string prepared;
            try
            {
                prepared = (restoreMissing || request.CheckedXml != null) ? content : SimaticMlRepair.Apply(content);
                WriteGuard.Validate(prepared, requestedName);
            }
            catch (Exception ex) { return Error(request.Id, "IMPORT_SOURCE_INVALID", ex.Message); }

            string backupPath = null;
            try
            {
                var existing = group.Blocks.Find(requestedName);
                if (existing == null && !restoreMissing)
                    return Error(request.Id, "BLOCK_NOT_FOUND", "目标块不存在，写回已取消。请使用新建块命令。");
                if (existing != null)
                    backupPath = WriteGuard.Backup(WriteGuard.Folder(AppPaths.ExportDir, project.Path?.FullName, targetPlc.Name, requestedName),
                        requestedName, p => TiaProjectService.ExportBlockXmlTo(existing, p),
                        request.ReviewedRevision ?? throw new InvalidDataException("缺少确认版本。"));
                else WriteGuard.RequireRevision(null, requestedName, request.ReviewedRevision);
            }
            catch (Exception ex)
            {
                return Error(request.Id, "BACKUP_FAILED", "无法备份当前块，已取消写入：" + ex.Message);
            }

            bool RestoreOriginal()
            {
                try
                {
                    return WriteGuard.RestoreVerified(backupPath, requestedName, request.ReviewedRevision,
                        file => group.Blocks.Import(file, ImportOptions.Override)?.Count ?? 0,
                        () =>
                        {
                            var check = TiaProjectService.CompileDetailed(targetPlc, 10);
                            return check != null && WriteGuard.Passed(check.Errors, check.State);
                        },
                        path =>
                        {
                            var restoredBlock = group.Blocks.Find(requestedName);
                            if (restoredBlock != null) TiaProjectService.ExportBlockXmlTo(restoredBlock, path);
                        });
                }
                catch (Exception ex)
                {
                    AppLog.Error("无法核实回滚结果：" + requestedName, ex);
                    return false;
                }
            }

            var attempted = false;
            try
            {
                var count = WriteGuard.ImportChecked(AppPaths.ExportDir, requestedName, prepared, file =>
                {
                    attempted = true;
                    return group.Blocks.Import(file, backupPath == null ? ImportOptions.None : ImportOptions.Override)?.Count ?? 0;
                });
                if (count != 1 || group.Blocks.Find(requestedName) == null)
                    throw new InvalidDataException("无法回读导入的目标块。");
                blockLanguage = group.Blocks.Find(requestedName).ProgrammingLanguage.ToString();
            }
            catch (Exception ex)
            {
                AppLog.Error("导入块失败：" + requestedName, ex);

                // Import(Override) 在校验失败时可能已经把同名块删掉了，
                // 这里立刻用备份把它恢复回去，避免"写失败反而丢块"。
                if (!attempted) return Error(request.Id, "IMPORT_SOURCE_INVALID", "尚未导入：" + ex.Message);
                var restored = RestoreOriginal();
                var importFailure = Error(request.Id, "IMPORT_FAILED",
                    "写回失败：" + ex.Message
                    + (restored ? Environment.NewLine + "（已恢复、通过编译并核对原块版本）" : " 恢复未验证，请检查目标块。备份：" + (backupPath ?? "无")));
                if (importFailure.Error != null)
                {
                    importFailure.Error.RolledBack = restored;
                }

                return importFailure;
            }

            TiaProjectService.CompileOutcome outcome = null;
            string compileReport;
            try
            {
                outcome = TiaProjectService.CompileDetailed(targetPlc, 40);
                compileReport = outcome.Text;
            }
            catch (Exception ex)
            {
                compileReport = "编译调用失败：" + ex.Message;
            }

            // 编译不过就是失败：立刻用备份还原，绝不把编译不过的块留在工程里。
            if (outcome == null || !WriteGuard.Passed(outcome.Errors, outcome.State))
            {
                var rolledBack = RestoreOriginal();
                AppLog.Info("写入 '" + blockName + "' 编译失败（" + (outcome?.Errors.ToString() ?? "未知") + " 个错误），已回滚=" + rolledBack);
                var compileFailure = Error(request.Id, "COMPILE_FAILED",
                    (rolledBack ? "已重新导入备份、通过编译并核对原块版本。" : "无法确认恢复成功，请检查工程。备份：" + (backupPath ?? "还原前无原块"))
                    + Environment.NewLine + compileReport);
                if (compileFailure.Error != null)
                {
                    compileFailure.Error.RolledBack = rolledBack;
                }

                return compileFailure;
            }

            AppLog.Info("TiaBridge 已写回块：" + blockName);
            var builder = new StringBuilder();
            builder.AppendLine("已写回块：" + blockName + "（" + blockLanguage + "）");

            builder.AppendLine("备份：" + backupPath);
            builder.AppendLine();
            builder.Append(compileReport);
            return OkWithWrite(request.Id, builder.ToString().TrimEnd());
        }

        private static bool IsSclBlock(PlcBlock block)
        {
            return block != null && block.ProgrammingLanguage.ToString()
                .IndexOf("SCL", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 用 TIA 原生外部源通道写 SCL：完整源码 → UTF-8 BOM 的 ASCII 临时 .scl 文件 →
        /// ExternalSources.CreateFromFile → GenerateBlocksFromSource(None) → 编译回读。
        /// 覆盖已有 SCL 块时先备份并删除旧块；生成/编译失败则恢复旧 XML（或删除新块），
        /// 并且无论成功失败都在 finally 里删除临时源文件和 ExternalSource。
        /// </summary>
        private static BridgeResponse WriteSclSource(BridgeRequest request, Project project)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
                return Error(request.Id, "BAD_REQUEST", "写入 SCL 时必须提供块名。");
            var plcs = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data.Plc);
            if (plcs.Count != 1)
                return Error(request.Id, "PLC_SELECTION_REQUIRED", "当前工程有多个 PLC，请指定要写入 SCL 的 PLC。",
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            var targetPlc = plcs[0];
            SclSourceInfo info;
            try { info = SclSourceGuard.Validate(request.Data); }
            catch (InvalidDataException ex) { return Error(request.Id, "SCL_SOURCE_INVALID", ex.Message); }

            var named = TiaProjectService.GetBlocks(targetPlc)
                .Where(block => string.Equals(block.Name, info.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count > 1)
                return Error(request.Id, "BLOCK_AMBIGUOUS", "工程中存在多个同名块：" + info.Name);
            var existing = named.Count == 1 ? named[0] : null;
            if (existing != null)
            {
                if (!IsSclBlock(existing))
                    return Error(request.Id, "SCL_TARGET_NOT_SCL", "目标块 " + existing.Name + " 不是 SCL 块（当前 "
                        + existing.ProgrammingLanguage + "），不会替换。");
                if (!string.Equals(existing.GetType().Name, info.Kind, StringComparison.OrdinalIgnoreCase))
                    return Error(request.Id, "SCL_KIND_MISMATCH", "目标块是 " + existing.GetType().Name
                        + "，但源码声明的是 " + info.Kind + "，类型不一致。");
                if (targetPlc.BlockGroup.Blocks.Find(existing.Name) == null)
                    return Error(request.Id, "SCL_GROUP_UNSUPPORTED", "目标块在子分组中；write_scl_source 只支持根分组。");
                if (!string.Equals(existing.Name, info.Name, StringComparison.Ordinal))
                    return Error(request.Id, "SCL_NAME_MISMATCH", "已有块名大小写与源码声明不一致，请使用完全一致的块名。");
            }

            string backupPath = null;
            try
            {
                if (existing != null)
                    backupPath = WriteGuard.Backup(
                        WriteGuard.Folder(AppPaths.ExportDir, project.Path?.FullName, targetPlc.Name, existing.Name),
                        existing.Name, p => TiaProjectService.ExportBlockXmlTo(existing, p),
                        request.ReviewedRevision ?? throw new InvalidDataException("缺少确认版本。"));
                else
                    WriteGuard.RequireRevision(null, info.Name, request.ReviewedRevision);
            }
            catch (Exception ex)
            {
                return Error(request.Id, "BACKUP_FAILED", "无法备份当前块，已取消写入：" + ex.Message);
            }

            bool RestoreOriginal()
            {
                try
                {
                    if (backupPath != null)
                    {
                        return WriteGuard.RestoreVerified(backupPath, info.Name, request.ReviewedRevision,
                            file => targetPlc.BlockGroup.Blocks.Import(file, ImportOptions.Override)?.Count ?? 0,
                            () =>
                            {
                                var check = TiaProjectService.CompileDetailed(targetPlc, 10);
                                return check != null && WriteGuard.Passed(check.Errors, check.State);
                            },
                            path =>
                            {
                                var restoredBlock = targetPlc.BlockGroup.Blocks.Find(info.Name);
                                if (restoredBlock != null) TiaProjectService.ExportBlockXmlTo(restoredBlock, path);
                            });
                    }

                    var stray = targetPlc.BlockGroup.Blocks.Find(info.Name);
                    if (stray != null) stray.Delete();
                    var gone = targetPlc.BlockGroup.Blocks.Find(info.Name) == null;
                    try { TiaProjectService.CompileDetailed(targetPlc, 10); } catch { }
                    return gone;
                }
                catch (Exception ex)
                {
                    AppLog.Error("无法核实 SCL 回滚结果：" + info.Name, ex);
                    return false;
                }
            }

            var sourceName = "SclWrite_" + Guid.NewGuid().ToString("N");
            string tempPath = null;
            PlcExternalSource source = null;
            string failure = null;
            try
            {
                tempPath = SclSourceGuard.WriteTempFile(info.Source);
                if (existing != null)
                {
                    existing.Delete();
                    if (targetPlc.BlockGroup.Blocks.Find(info.Name) != null)
                        throw new InvalidDataException("无法删除旧块，已停止。");
                }
                source = targetPlc.ExternalSourceGroup.ExternalSources.CreateFromFile(sourceName, tempPath);
                var generated = source.GenerateBlocksFromSource(GenerateBlockOption.None);
                if (generated == null || generated.Count != 1)
                    throw new InvalidDataException("外部源应生成恰好 1 个块，实际 "
                        + (generated == null ? 0 : generated.Count) + " 个。");
                var created = targetPlc.BlockGroup.Blocks.Find(info.Name);
                if (created == null)
                    throw new InvalidDataException("外部源生成后找不到目标块 " + info.Name + "。");
                if (!IsSclBlock(created))
                    throw new InvalidDataException("生成后的块不是 SCL（" + created.ProgrammingLanguage + "）。");
                if (!string.Equals(created.GetType().Name, info.Kind, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("生成后的块是 " + created.GetType().Name + "，与源码声明的 " + info.Kind + " 不一致。");
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                AppLog.Error("SCL 外部源生成失败：" + info.Name, ex);
            }
            finally
            {
                if (source != null)
                {
                    try { source.Delete(); }
                    catch (Exception ex) { AppLog.Error("删除 SCL ExternalSource 失败：" + sourceName, ex); }
                }
                if (tempPath != null) SclSourceGuard.DeleteFileQuietly(tempPath);
                try
                {
                    var leftoverSource = targetPlc.ExternalSourceGroup.ExternalSources.Find(sourceName);
                    if (leftoverSource != null) leftoverSource.Delete();
                    if (targetPlc.ExternalSourceGroup.ExternalSources.Find(sourceName) != null)
                        AppLog.Info("SCL ExternalSource 清理未确认：" + sourceName);
                }
                catch (Exception ex) { AppLog.Error("确认 SCL ExternalSource 清理失败：" + sourceName, ex); }
            }

            if (failure != null)
            {
                var rolledBack = RestoreOriginal();
                AppLog.Info("SCL 外部源生成失败 '" + info.Name + "'，已回滚=" + rolledBack);
                var failed = Error(request.Id, "IMPORT_FAILED",
                    "SCL 外部源生成失败：" + failure + Environment.NewLine
                    + (rolledBack
                        ? (backupPath != null ? "已恢复旧块、通过编译并核对原版本。" : "没有留下新块。")
                        : "回滚未验证，请检查工程。" + (backupPath == null ? "" : " 备份：" + backupPath)));
                if (failed.Error != null) failed.Error.RolledBack = rolledBack;
                return failed;
            }

            TiaProjectService.CompileOutcome outcome = null;
            string compileReport;
            try
            {
                outcome = TiaProjectService.CompileDetailed(targetPlc, 40);
                compileReport = outcome.Text;
            }
            catch (Exception ex)
            {
                compileReport = "编译调用失败：" + ex.Message;
            }

            if (outcome == null || !WriteGuard.Passed(outcome.Errors, outcome.State))
            {
                var rolledBack = RestoreOriginal();
                AppLog.Info("SCL 块 '" + info.Name + "' 编译失败，已回滚=" + rolledBack);
                var failed = Error(request.Id, "COMPILE_FAILED",
                    (rolledBack
                        ? (backupPath != null ? "已重新导入旧备份、通过编译并核对原块版本。" : "已删除编译失败的新块。")
                        : "无法确认回滚成功，请检查工程。" + (backupPath == null ? "" : " 备份：" + backupPath))
                    + Environment.NewLine + compileReport);
                if (failed.Error != null) failed.Error.RolledBack = rolledBack;
                return failed;
            }

            var written = targetPlc.BlockGroup.Blocks.Find(info.Name);
            AppLog.Info("TiaBridge 已写入 SCL 块：" + info.Name + " kind=" + info.Kind + " sha256=" + info.Sha256);
            var builder = new StringBuilder();
            builder.AppendLine("已通过 SCL 外部源写入块：" + info.Name + "（" + info.Kind + " · SCL，块号 "
                               + (written == null ? "?" : written.Number.ToString()) + "）");
            builder.AppendLine("源码 SHA256：" + info.Sha256);
            builder.AppendLine(backupPath == null ? "新建块（无旧备份）" : "旧块备份：" + backupPath);
            builder.AppendLine("外部源与临时 .scl 文件已清理。");
            builder.AppendLine();
            builder.Append(compileReport);
            return OkWithWrite(request.Id, builder.ToString().TrimEnd());
        }

        /// <summary>返回块当前的原始 SimaticML（供 agent 精确编辑），超长会截断。</summary>
        private static BridgeResponse ReadBlockXml(BridgeRequest request, Project project)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
            {
                return Error(request.Id, "BAD_REQUEST", "读取 XML 时必须提供块名。");
            }

            var plcs = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data.Plc);
            if (plcs.Count != 1)
            {
                return Error(request.Id, "PLC_SELECTION_REQUIRED", "请先确定唯一的 PLC。",
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            }

            var name = request.Data.Block.Trim();
            try
            {
                var block = plcs[0].BlockGroup.Blocks.Find(name);
                if (block == null)
                {
                    return Error(request.Id, "BLOCK_NOT_FOUND", "没有找到程序块：" + name);
                }

                var path = TiaProjectService.ExportBlockXmlTo(
                    block, Path.Combine(AppPaths.ExportDir, SafeName(name) + ".xml"));
                var xml = File.ReadAllText(path, Encoding.UTF8);
                var truncated = xml.Length > MaxContextChars;
                if (truncated)
                {
                    xml = xml.Substring(0, MaxContextChars)
                          + Environment.NewLine + "<!-- 已截断，共 " + xml.Length + " 字符 -->";
                }

                return new BridgeResponse
                {
                    Id = request.Id,
                    Ok = true,
                    Data = new BridgeResultData { Text = xml, Context = xml, Truncated = truncated }
                };
            }
            catch (Exception ex)
            {
                AppLog.Error("读取块 XML 失败：" + name, ex);
                return Error(request.Id, "READ_FAILED", "读取 XML 失败：" + ex.Message);
            }
        }

        private static BridgeResponse RestoreReviewed(BridgeRequest request, Project project, string name, FileInfo latest, string xml)
        {
            var writeRequest = new BridgeRequest
            {
                Id = request.Id,
                ReviewedRevision = request.ReviewedRevision,
                Operation = "write_block",
                Data = new BridgeRequestData
                {
                    Block = name,
                    Plc = request.Data.Plc,
                    Xml = xml
                }
            };
            var result = WriteVerified(writeRequest, project, true);
            if (result.Ok && result.Data != null)
            {
                result.Data.Text = "已还原到备份：" + latest.Name + Environment.NewLine + result.Data.Text;
            }

            return result;
        }

        /// <summary>
        /// 只读跨块变量追踪：变量名放在 request.Data.Block（本轮不改共享 BridgeProtocol，
        /// 对外工具参数仍是 variable）。导出各块 XML 到临时目录供 CrossBlockTrace 纯解析，
        /// 解析完即删除临时副本；不导入、不编译、不写工程、不需要写确认。
        /// 多 PLC 未指定 / 找不到 / 同名成员歧义都由结果明确说明，不自动猜测。
        /// </summary>
        private static BridgeResponse TraceVariable(BridgeRequest request, Project project)
        {
            var variable = request.Data == null ? null : request.Data.Block;
            if (string.IsNullOrWhiteSpace(variable))
                return Error(request.Id, "BAD_REQUEST", "追踪变量时必须提供变量名（variable，可写“DB名.成员路径”或成员名）。");
            variable = variable.Trim();
            if (variable.Length > CrossBlockTrace.MaxVariableChars)
                return Error(request.Id, "BAD_REQUEST", "变量名过长，最多 " + CrossBlockTrace.MaxVariableChars + " 个字符。");

            var plcNames = TiaProjectService.FindPlcs(project).Select(item => item.Name).ToList();
            string selectionCode, selectionMessage;
            var selectedName = CrossBlockTrace.SelectPlc(plcNames, request.Data.Plc, out selectionCode, out selectionMessage);
            if (selectedName == null)
            {
                return Error(
                    request.Id,
                    selectionCode,
                    selectionMessage,
                    new BridgeErrorDetails { Plcs = plcNames.Take(20).ToList() });
            }

            var plc = TiaProjectService.FindPlcs(project)
                .FirstOrDefault(item => string.Equals(item.Name, selectedName, StringComparison.OrdinalIgnoreCase));
            if (plc == null)
                return Error(request.Id, "PLC_NOT_FOUND", "没有找到指定 PLC：" + selectedName);

            var blocks = TiaProjectService.GetBlocks(plc);
            var notes = new List<string>();
            var sources = new List<CrossBlockTrace.BlockSource>();
            var traceDir = Path.Combine(AppPaths.ExportDir, "trace-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(traceDir);
                var exported = 0;
                foreach (var block in blocks)
                {
                    if (exported >= CrossBlockTrace.MaxBlocks)
                    {
                        notes.Add("块数超过扫描上限 " + CrossBlockTrace.MaxBlocks + "，其余块未扫描（结果可能不完整）。");
                        break;
                    }

                    var path = Path.Combine(traceDir, (exported + 1).ToString("D4") + "-" + SafeName(block.Name) + ".xml");
                    try
                    {
                        TiaProjectService.ExportBlockXmlTo(block, path);
                        var info = new FileInfo(path);
                        if (info.Length > CrossBlockTrace.MaxBlockXmlBytes)
                        {
                            notes.Add("块 “" + block.Name + "” 的 XML 超过 " + (CrossBlockTrace.MaxBlockXmlBytes / (1024 * 1024))
                                      + " MB，未纳入本次扫描（结果可能不完整）。");
                            continue;
                        }

                        sources.Add(new CrossBlockTrace.BlockSource
                        {
                            Plc = plc.Name,
                            Name = block.Name,
                            Kind = block.GetType().Name,
                            Number = block.Number,
                            Language = block.ProgrammingLanguage.ToString(),
                            Xml = File.ReadAllText(path, Encoding.UTF8)
                        });
                        exported++;
                    }
                    catch (Exception ex)
                    {
                        // 异常详情只写日志，避免把本机路径带回模型；给用户的结果只说明哪个块失败。
                        AppLog.Error("trace_variable 导出块失败：" + block.Name, ex);
                        notes.Add("块 “" + block.Name + "” 导出失败（" + ex.GetType().Name + "），未纳入本次扫描（结果可能不完整）。");
                    }
                }
            }
            finally
            {
                try { if (Directory.Exists(traceDir)) Directory.Delete(traceDir, true); } catch { }
            }

            var outcome = CrossBlockTrace.Trace(plc.Name, variable, sources, notes);
            if (!outcome.Ok)
                return Error(request.Id, string.IsNullOrEmpty(outcome.Code) ? "TRACE_FAILED" : outcome.Code, outcome.Text ?? "追踪变量失败。");

            var text = "工程：" + project.Name + Environment.NewLine
                       + "PLC：" + plc.Name + Environment.NewLine + Environment.NewLine
                       + outcome.Text;
            AppLog.Info("TiaBridge trace_variable：" + variable + " 在 " + plc.Name + " 共 " + outcome.ReferenceCount + " 处引用");
            return new BridgeResponse
            {
                Id = request.Id,
                Ok = true,
                Data = new BridgeResultData { Text = text, Context = text, Truncated = outcome.Truncated }
            };
        }

        /// <summary>
        /// 只读返回 DB 的成员摘要（DB 属性 / Section 计数 / 成员名称、类型、初值、Remanence、
        /// Accessibility、注释、嵌套路径），支持 offset/limit 分页；不导出整段 XML 给模型。
        /// 在 PLC 的全部分组中按块名解析，多个 PLC 或同名冲突时明确拒绝。
        /// </summary>
        private static BridgeResponse DescribeDb(BridgeRequest request, Project project)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
                return Error(request.Id, "BAD_REQUEST", "读取 DB 成员摘要时必须提供块名。");

            var requested = request.Data.Block.Trim();
            if (requested.Length > 128)
                return Error(request.Id, "BAD_REQUEST", "块名过长，最多 128 个字符。");

            var plcs = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data.Plc);
            if (plcs.Count == 0)
                return Error(request.Id, "PLC_NOT_FOUND", "没有找到指定 PLC：" + request.Data.Plc);
            if (plcs.Count > 1 && string.IsNullOrWhiteSpace(request.Data.Plc))
            {
                return Error(
                    request.Id,
                    "PLC_SELECTION_REQUIRED",
                    "当前工程有多个 PLC，请用 plc 指定要读取的 PLC。",
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            }

            var all = new List<BlockMatch>();
            foreach (var plc in plcs)
            {
                all.AddRange(TiaProjectService.GetBlocks(plc)
                    .Select(block => new BlockMatch { Plc = plc, Block = block }));
            }

            var matches = ResolveBlocks(all, requested);
            if (matches.Count == 0)
            {
                var names = all.Select(match => match.Block.Name).Distinct().ToList();
                return Error(
                    request.Id,
                    "BLOCK_NOT_FOUND",
                    "没有找到程序块：" + requested + "。工程里的块：" + string.Join("、", names.Take(20).ToArray()),
                    new BridgeErrorDetails { Blocks = names.Take(30).ToList() });
            }

            if (matches.Count > 1)
            {
                return Error(
                    request.Id,
                    "BLOCK_AMBIGUOUS",
                    "存在多个同名（或近似匹配）的块，请指定精确块名；跨 PLC 同名时同时指定 PLC。",
                    new BridgeErrorDetails
                    {
                        Plcs = matches.Select(match => match.Plc.Name).Distinct().ToList(),
                        Blocks = matches.Select(match => match.Block.Name).Distinct().ToList()
                    });
            }

            var target = matches[0];
            var blockType = target.Block.GetType().Name;
            if (!string.Equals(blockType, "GlobalDB", StringComparison.Ordinal)
                && !string.Equals(blockType, "InstanceDB", StringComparison.Ordinal)
                && !string.Equals(blockType, "ArrayDB", StringComparison.Ordinal))
            {
                return Error(request.Id, "NOT_A_DB",
                    "目标块 " + target.Block.Name + " 是 " + blockType + "（" + target.Block.ProgrammingLanguage
                    + "），不是 DB；describe_db 只读取 GlobalDB/InstanceDB/ArrayDB 的成员。程序块请用 read_block。");
            }

            try
            {
                DbSummary.ValidatePaging(request.Data.Offset, request.Data.Limit);
            }
            catch (InvalidDataException ex)
            {
                return Error(request.Id, "BAD_REQUEST", ex.Message);
            }

            try
            {
                // 与 read_block_xml 一样先导出到临时文件，再纯文本解析；不导入、不写入工程。
                var path = TiaProjectService.ExportBlockXmlTo(
                    target.Block, Path.Combine(AppPaths.ExportDir, "db-summary-" + SafeName(requested) + ".xml"));
                var xml = File.ReadAllText(path, Encoding.UTF8);

                DbSummary.Result summary;
                try
                {
                    summary = DbSummary.Describe(xml, request.Data.Offset, request.Data.Limit);
                }
                catch (DbSummary.NotADbException ex)
                {
                    return Error(request.Id, "NOT_A_DB", ex.Message);
                }
                catch (InvalidDataException ex)
                {
                    return Error(request.Id, "DB_PARSE_FAILED", "DB 成员解析失败：" + ex.Message);
                }

                var header = "工程：" + project.Name + Environment.NewLine
                             + "PLC：" + target.Plc.Name + Environment.NewLine;
                var text = header + summary.Text;
                AppLog.Info("TiaBridge describe_db：" + target.Block.Name + " 共 " + summary.TotalMembers
                            + " 个成员，offset=" + summary.Offset + " limit=" + summary.Limit + " 返回 " + summary.Returned);
                return new BridgeResponse
                {
                    Id = request.Id,
                    Ok = true,
                    Data = new BridgeResultData
                    {
                        Text = text,
                        Context = text,
                        Truncated = summary.HasMore,
                        Partial = false
                    }
                };
            }
            catch (Exception ex)
            {
                AppLog.Error("读取 DB 成员摘要失败：" + requested, ex);
                return Error(request.Id, "READ_FAILED", "读取 DB 成员摘要失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 新建一个空块：拿一个现有块做样板（保留它的 XML 结构），改名、清空程序段，
        /// 再 Import 进 PLC 根分组。Openness 只有 CreateFB，FC/OB/DB 只能走导入。
        /// </summary>
        private static BridgeResponse CreateBlock(BridgeRequest request, Project project)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
            {
                return Error(request.Id, "BAD_REQUEST", "新建块时必须提供块名。");
            }

            var plcs = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data.Plc);
            if (plcs.Count == 0)
            {
                return Error(request.Id, "PLC_NOT_FOUND", "没有找到指定 PLC：" + request.Data.Plc);
            }

            if (plcs.Count > 1)
            {
                return Error(request.Id, "PLC_SELECTION_REQUIRED",
                    "当前工程有多个 PLC，请指定在哪个 PLC 下新建。",
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            }

            var targetPlc = plcs[0];
            var newName = request.Data.Block.Trim();
            var existing = TiaProjectService.GetBlocks(targetPlc);
            if (existing.Any(block => string.Equals(block.Name, newName, StringComparison.OrdinalIgnoreCase)))
            {
                return Error(request.Id, "BLOCK_ALREADY_EXISTS", "同名块已存在：" + newName);
            }

            if (string.IsNullOrWhiteSpace(request.CheckedXml) || string.IsNullOrWhiteSpace(request.TemplateName))
                return Error(request.Id, "REVIEW_STALE", "缺少已确认的样板。");
            var language = string.IsNullOrWhiteSpace(request.Data.Language)
                ? request.TemplateLanguage
                : request.Data.Language.Trim().ToUpperInvariant();

            try
            {
                var count = WriteGuard.ImportChecked(AppPaths.ExportDir, newName, request.CheckedXml,
                    file => targetPlc.BlockGroup.Blocks.Import(file, ImportOptions.None)?.Count ?? 0);
                if (count != 1) return Error(request.Id, "READBACK_FAILED", "导入数量异常，请核对新块。");
            }
            catch (Exception ex)
            {
                AppLog.Error("导入新块失败：" + newName, ex);
                return Error(request.Id, "IMPORT_FAILED", "新建块导入失败：" + ex.Message);
            }

            string compileReport;
            try
            {
                var check = TiaProjectService.CompileDetailed(targetPlc, 20);
                if (!WriteGuard.Passed(check.Errors, check.State))
                    return Error(request.Id, "COMPILE_FAILED", "新块已导入但编译未通过，请核查：" + check.Text);
                compileReport = check.Text;
            }
            catch (Exception ex)
            {
                return Error(request.Id, "COMPILE_FAILED", "新块已导入但编译未验证：" + ex.Message);
            }

            var created = TiaProjectService.GetBlocks(targetPlc)
                .FirstOrDefault(block => string.Equals(block.Name, newName, StringComparison.OrdinalIgnoreCase));
            if (created == null || !string.Equals(created.ProgrammingLanguage.ToString(), language, StringComparison.OrdinalIgnoreCase))
                return Error(request.Id, "READBACK_FAILED", "新块不存在或语言与确认内容不符，请核对工程。");
            AppLog.Info("TiaBridge 已新建块：" + newName + "，样板 " + request.TemplateName);

            var builder = new StringBuilder();
            builder.AppendLine("已新建块：" + newName
                               + "（" + (created == null ? language : created.ProgrammingLanguage.ToString())
                               + "，块号 " + (created == null ? "?" : created.Number.ToString()) + "）");
            builder.AppendLine("样板：" + request.TemplateName);
            builder.AppendLine();
            builder.Append(compileReport);
            return OkWithWrite(request.Id, builder.ToString().TrimEnd());
        }

        /// <summary>
        /// 按 IR 描述编辑块：导出当前 XML → 应用 ops → 复用写回链路（备份/导入/编译/回滚）。
        /// 模型只输出十几行 JSON，SimaticML 由 NetworkBuilder 确定性生成。
        /// </summary>
        private static BridgeResponse EditBlock(BridgeRequest request, Project project)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
            {
                return Error(request.Id, "BAD_REQUEST", "编辑块时必须提供块名。");
            }

            if (string.IsNullOrWhiteSpace(request.Data.Spec))
            {
                return Error(request.Id, "BAD_REQUEST", "编辑块时必须提供 spec（IR JSON）。");
            }

            var plcs = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data.Plc);
            if (plcs.Count != 1)
            {
                return Error(request.Id, "PLC_SELECTION_REQUIRED", "请先确定唯一的 PLC 再编辑块。",
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            }

            if (string.IsNullOrWhiteSpace(request.CheckedXml))
                return Error(request.Id,"REVIEW_STALE","缺少已确认的编辑内容。");
            return WriteVerified(request, project, false);
        }

        private static BridgeResponse DeleteBlock(BridgeRequest request, Project project)
        {
            if (request.Data == null || string.IsNullOrWhiteSpace(request.Data.Block))
            {
                return Error(request.Id, "BAD_REQUEST", "删除块时必须提供块名。");
            }

            var plcs = FilterPlcs(TiaProjectService.FindPlcs(project), request.Data.Plc);
            if (plcs.Count != 1)
            {
                return Error(request.Id, "PLC_SELECTION_REQUIRED", "请先确定唯一的 PLC 再删除块。",
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            }

            var name = request.Data.Block.Trim();
            PlcBlock block;
            try
            {
                block = plcs[0].BlockGroup.Blocks.Find(name);
            }
            catch
            {
                block = null;
            }

            if (block == null)
            {
                return Error(request.Id, "BLOCK_NOT_FOUND", "没有找到程序块：" + name + "（只支持根分组）。");
            }

            string backup;
            try
            {
                backup = WriteGuard.Backup(WriteGuard.Folder(AppPaths.ExportDir, project.Path?.FullName, plcs[0].Name, name),
                    name, p => TiaProjectService.ExportBlockXmlTo(block, p),
                    request.ReviewedRevision ?? throw new InvalidDataException("缺少确认版本。"));
            }
            catch (Exception ex) { return Error(request.Id, "BACKUP_FAILED", "已取消删除：" + ex.Message); }
            try
            {
                block.Delete();
                if (plcs[0].BlockGroup.Blocks.Find(name) != null) return Error(request.Id, "DELETE_UNVERIFIED", "删除后仍能找到块，备份：" + backup);
            }
            catch (Exception ex)
            {
                AppLog.Error("删除块失败：" + name, ex);
                return Error(request.Id, "DELETE_FAILED", "删除失败：" + ex.Message);
            }

            AppLog.Info("TiaBridge 已删除块：" + name);
            return OkWithWrite(request.Id, "已删除块：" + name + "，备份：" + backup);
        }

        private static string SafeName(string name)
        {
            var safe = System.Text.RegularExpressions.Regex.Replace(name ?? string.Empty, @"[^\w\-\.]+", "_");
            return string.IsNullOrWhiteSpace(safe) ? "block" : safe;
        }

        private static BridgeResponse CompilePlc(BridgeRequest request, Project project)
        {
            var plcs = TiaProjectService.FindPlcs(project);
            if (plcs.Count == 0)
            {
                return Error(request.Id, "PLC_NOT_FOUND", "当前工程没有可用 PLC。");
            }

            var requestedName = request.Data == null ? null : request.Data.Plc;
            var candidates = FilterPlcs(plcs, requestedName);
            if (candidates.Count == 0)
            {
                return Error(
                    request.Id,
                    "PLC_NOT_FOUND",
                    "没有找到指定 PLC：" + requestedName,
                    new BridgeErrorDetails { Plcs = plcs.Select(plc => plc.Name).ToList() });
            }

            if (candidates.Count > 1)
            {
                return Error(
                    request.Id,
                    "PLC_SELECTION_REQUIRED",
                    "当前工程有多个 PLC，请指定要编译的名称。",
                    new BridgeErrorDetails { Plcs = candidates.Select(plc => plc.Name).ToList() });
            }

            var outcome = TiaProjectService.CompileDetailed(candidates[0], 100);
            return WriteGuard.Passed(outcome.Errors, outcome.State)
                ? Ok(request.Id, outcome.Text)
                : Error(request.Id, "COMPILE_FAILED", outcome.Text);
        }

        private static List<Siemens.Engineering.SW.PlcSoftware> FilterPlcs(
            IEnumerable<Siemens.Engineering.SW.PlcSoftware> plcs,
            string name)
        {
            return plcs.Where(plc => string.IsNullOrWhiteSpace(name)
                                     || string.Equals(plc.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private static BridgeResponse Ok(string id, string text)
        {
            return new BridgeResponse
            {
                Id = id,
                Ok = true,
                Data = new BridgeResultData { Text = text }
            };
        }

        private static BridgeResponse OkWithWrite(string id, string text)
        {
            return new BridgeResponse
            {
                Id = id,
                Ok = true,
                Data = new BridgeResultData { Text = text, Wrote = true }
            };
        }

        private static BridgeResponse Error(
            string id,
            string code,
            string message,
            BridgeErrorDetails details = null)
        {
            return new BridgeResponse
            {
                Id = id,
                Ok = false,
                Error = new BridgeError { Code = code, Message = message, Details = details }
            };
        }

        private static List<BlockMatch> ResolveBlocks(List<BlockMatch> all, string requested)
        {
            var exact = all
                .Where(match => string.Equals(match.Block.Name, requested, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (exact.Count > 0)
            {
                return exact;
            }

            var target = NormalizeBlockName(requested);
            if (target.Length == 0)
            {
                return exact;
            }

            var normalized = all
                .Where(match => string.Equals(
                    NormalizeBlockName(match.Block.Name), target, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (normalized.Count > 0)
            {
                return normalized;
            }

            var fuzzy = all.Where(match =>
            {
                var name = NormalizeBlockName(match.Block.Name);
                return name.Length > 0
                       && (name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0
                           || target.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            }).ToList();

            if (fuzzy.Count > 1)
            {
                var longest = fuzzy.Max(match => match.Block.Name.Length);
                fuzzy = fuzzy.Where(match => match.Block.Name.Length == longest).ToList();
            }

            return fuzzy;
        }

        /// <summary>
        /// 把"一下这个工程里的电梯上下行中的程序"这类问句压成块名"电梯上下行"。
        /// 中文块名本身没有边界，只能靠剥掉常见的前后缀词。
        /// </summary>
        private static string NormalizeBlockName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            var text = value.Trim().Trim(
                ' ', '\u3000', '"', '\'', '「', '」', '『', '』', '《', '》', '“', '”', '‘', '’', '？', '?', '。', '，', ',');
            text = text.Replace(" ", string.Empty).Replace("\u3000", string.Empty);

            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var prefix in NameNoisePrefixes)
                {
                    if (text.Length > prefix.Length
                        && text.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        text = text.Substring(prefix.Length);
                        changed = true;
                    }
                }

                foreach (var suffix in NameNoiseSuffixes)
                {
                    if (text.Length > suffix.Length
                        && text.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        text = text.Substring(0, text.Length - suffix.Length);
                        changed = true;
                    }
                }
            }

            return text.Trim();
        }

        private static readonly string[] NameNoisePrefixes =
        {
            "一下这个工程里的", "一下当前工程里的", "这个工程里的", "这个工程里",
            "当前工程里的", "当前工程里", "这个项目里的", "这个项目里",
            "当前项目里的", "当前项目里", "工程里的", "工程里",
            "项目里的", "项目里", "博途里的", "博途里",
            "一下这个", "一下那个", "这个块", "这个程序块", "一下", "这个", "那个", "当前", "把", "的"
        };

        private static readonly string[] NameNoiseSuffixes =
        {
            "中的梯形图", "里的梯形图", "的梯形图", "中梯形图", "里梯形图", "梯形图",
            "中的程序段", "里的程序段", "的程序段", "中程序段", "里程序段", "程序段",
            "中的程序", "里的程序", "的程序", "中程序", "里程序", "程序",
            "中的块", "里的块", "的块", "这个程序块", "这个块"
        };

        private sealed class BlockMatch
        {
            public Siemens.Engineering.SW.PlcSoftware Plc { get; set; }

            public PlcBlock Block { get; set; }
        }
    }
}
