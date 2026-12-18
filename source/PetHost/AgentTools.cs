using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;

namespace TiaAssistant.AddIn
{
    [DataContract]
    internal sealed class InsertNetworkArgs
    {
        [DataMember(Name = "block")]
        public string Block { get; set; }

        [DataMember(Name = "after")]
        public int? After { get; set; }

        [DataMember(Name = "network")]
        public NetworkSpec Network { get; set; }
    }

    [DataContract]
    internal sealed class PatchArgs
    {
        [DataMember(Name = "block")]
        public string Block { get; set; }

        [DataMember(Name = "ops")]
        public List<EditOp> Ops { get; set; }
    }

    [DataContract]
    internal sealed class WriteXmlArgs
    {
        [DataMember(Name = "block")]
        public string Block { get; set; }

        [DataMember(Name = "xml")]
        public string Xml { get; set; }
    }

    [DataContract]
    internal sealed class WriteSclArgs
    {
        [DataMember(Name = "block")]
        public string Block { get; set; }

        [DataMember(Name = "source")]
        public string Source { get; set; }

        [DataMember(Name = "plc")]
        public string Plc { get; set; }
    }

    [DataContract]
    internal sealed class BlockArg
    {
        [DataMember(Name = "plc")]
        public string Plc { get; set; }

        [DataMember(Name = "network")]
        public int? Network { get; set; }

        [DataMember(Name = "query")]
        public string Query { get; set; }

        [DataMember(Name = "block")]
        public string Block { get; set; }
    }

    [DataContract]
    internal sealed class DescribeDbArgs
    {
        [DataMember(Name = "block")]
        public string Block { get; set; }

        [DataMember(Name = "plc")]
        public string Plc { get; set; }

        /// <summary>从 0 开始的成员偏移；省略为 0。</summary>
        [DataMember(Name = "offset")]
        public int? Offset { get; set; }

        /// <summary>本页最多返回的成员数；省略为 200，最大 500。</summary>
        [DataMember(Name = "limit")]
        public int? Limit { get; set; }
    }

    [DataContract]
    internal sealed class TraceArgs
    {
        /// <summary>要追踪的变量：“DB名.成员路径”（如 输入变量.自动运行信号）或成员名（如 关门延时）。</summary>
        [DataMember(Name = "variable")]
        public string Variable { get; set; }

        [DataMember(Name = "plc")]
        public string Plc { get; set; }
    }

    [DataContract]
    internal sealed class NameArg
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "language")]
        public string Language { get; set; }
    }

    [DataContract]
    internal sealed class CompileArgs
    {
        [DataMember(Name = "plc")]
        public string Plc { get; set; }
    }

    [DataContract]
    internal sealed class KnowledgeSearchArgs
    {
        [DataMember(Name = "question")]
        public string Question { get; set; }
    }

    /// <summary>
    /// 给模型用的工具清单 + 执行器。工具只是它的手脚，调哪个、调几次由模型决定。
    /// </summary>

    internal static class AgentTools
    {
        /// <summary>
        /// 模型可见的 insert_network IR 指令提示（与 tools.json 的 series 说明、auto-programming 技能同步）。
        /// 新增指令时只改这一处常量，AgentPlaybook 直接引用，避免提示词各处漂移。
        /// </summary>
        internal const string LadInstructionHelp =
            "insert_network 的 series 支持 contact/coil/parallel/ton/tof/compare/call/ctu/ctud，以及 add/sub/mul/div/mod（in1,in2,out,type）、move（in1,out）、convert（in1,out,type,destType）、pcontact/ncontact（symbol,bit）；字段细节以工具 schema 与 auto-programming 技能为准。";


        private static readonly Lazy<string> ToolsJsonLazy = new Lazy<string>(BuildToolsJson);

        public static string ToolsJsonFor(AgentConfig agent)
        {
            return ToolPolicy.FilterToolsJson(ToolsJsonLazy.Value, agent != null && agent.AllowsWrites);
        }

        /// <summary>
        /// 工具清单来自嵌入资源 tools.json（结构由 JSON 校验保证，不手工拼字符串）。
        /// </summary>
        private static string BuildToolsJson()
        {
            var assembly = typeof(AgentTools).Assembly;
            var name = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("tools.json", StringComparison.OrdinalIgnoreCase));
            if (name == null)
            {
                return "[]";
            }

            using (var stream = assembly.GetManifestResourceStream(name))
            {
                if (stream == null)
                {
                    return "[]";
                }

                using (var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        public static async Task<ToolResult> ExecuteAsync(string name, string arguments, bool allowWrites)
        {
            if (ToolPolicy.IsWrite(name) && !allowWrites)
            {
                return new ToolResult
                {
                    Text = "当前模型处于只读学习模式，未写入工程。请在设置里开启「允许此模型修改工程」后再试。",
                    Code = "READ_ONLY"
                };
            }

            try
            {
                switch ((name ?? string.Empty).Trim())
                {
                    case "list_blocks":
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync("list_blocks", new BridgeRequestData()));

                    case "find_blocks":
                    {
                        var query = Json.Read<BlockArg>(arguments)?.Query;
                        if (string.IsNullOrWhiteSpace(query) || query.Length > 128)
                            return Fail("请输入 1 至 128 个字符的查找条件。");
                        var listing = await TiaBridgeClient.ExecuteAsync("list_blocks", new BridgeRequestData());
                        if (listing?.Ok != true || listing.Data == null) return ToolFeedback.Format(listing);
                        var text = BlockSearch.Find(listing.Data.Text, query);
                        return new ToolResult { Text = text, ModelText = ToolFeedback.Report(text) };
                    }
                    case "read_block":
                    {
                        var args = Json.Read<BlockArg>(arguments) ?? new BlockArg();
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "read_block", new BridgeRequestData { Block = args.Block, Plc = args.Plc, Network = args.Network }));
                    }

                    case "read_block_xml":
                    {
                        var args = Json.Read<BlockArg>(arguments) ?? new BlockArg();
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "read_block_xml", new BridgeRequestData { Block = args.Block, Plc = args.Plc }));
                    }

                    case "describe_db":
                    {
                        // 只读：只返回 DB 属性/Section/成员摘要（可分页），不读工程 XML 原文。
                        var args = Json.Read<DescribeDbArgs>(arguments) ?? new DescribeDbArgs();
                        if (string.IsNullOrWhiteSpace(args.Block))
                            return Fail("参数不完整：需要 block（DB 名称）。");
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "describe_db",
                            new BridgeRequestData
                            {
                                Block = args.Block,
                                Plc = args.Plc,
                                Offset = args.Offset,
                                Limit = args.Limit
                            }));
                    }

                    case "trace_variable":
                    {
                        // 只读跨块追踪：不给 ChangeReview 写名单、不申请写权限。
                        // 本轮共享的 BridgeRequestData 没有独立 Variable 字段，变量名复用 Block 传递；
                        // 工具对外参数仍然叫 variable。
                        var args = Json.Read<TraceArgs>(arguments) ?? new TraceArgs();
                        if (string.IsNullOrWhiteSpace(args.Variable))
                            return Fail("参数不完整：需要 variable（变量名，可写“DB名.成员路径”或成员名）。");
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "trace_variable",
                            new BridgeRequestData { Block = args.Variable, Plc = args.Plc }));
                    }

                    case "read_active_lad":
                    {
                        var args = Json.Read<BlockArg>(arguments) ?? new BlockArg();
                        var activeBlock = await PetWindow.ResolveActiveBlockAsync();
                        if (string.IsNullOrWhiteSpace(activeBlock))
                        {
                            return new ToolResult
                            {
                                Text = "无法可靠识别当前打开的块，请让用户输入块名后重试。",
                                Code = "ACTIVE_BLOCK_UNAVAILABLE"
                            };
                        }

                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "read_active_lad", new BridgeRequestData { Block = activeBlock, Plc = args.Plc, Network = args.Network }));
                    }

                    case "insert_network":
                    {
                        var args = Json.Read<InsertNetworkArgs>(arguments);
                        if (args == null || string.IsNullOrWhiteSpace(args.Block) || args.Network == null)
                        {
                            return Fail("参数不完整：需要 block 和 network。");
                        }

                        var spec = new EditSpec
                        {
                            Ops = new List<EditOp>
                            {
                                new EditOp
                                {
                                    Type = "insert_network",
                                    After = args.After,
                                    Network = args.Network
                                }
                            }
                        };
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "edit_block",
                            new BridgeRequestData { Block = args.Block, Spec = Json.Write(spec) }));
                    }

                    case "patch_block":
                    {
                        var args = Json.Read<PatchArgs>(arguments);
                        if (args == null || string.IsNullOrWhiteSpace(args.Block) || args.Ops == null)
                        {
                            return Fail("参数不完整：需要 block 和 ops。");
                        }

                        var spec = new EditSpec { Ops = args.Ops };
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "edit_block",
                            new BridgeRequestData { Block = args.Block, Spec = Json.Write(spec) }));
                    }

                    case "write_block_xml":
                    {
                        var args = Json.Read<WriteXmlArgs>(arguments);
                        if (args == null || string.IsNullOrWhiteSpace(args.Block) || string.IsNullOrWhiteSpace(args.Xml))
                        {
                            return Fail("参数不完整：需要 block 和 xml。");
                        }

                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "write_block",
                            new BridgeRequestData { Block = args.Block, Xml = args.Xml }));
                    }

                    case "write_scl_source":
                    {
                        var args = Json.Read<WriteSclArgs>(arguments);
                        if (args == null || string.IsNullOrWhiteSpace(args.Block) || string.IsNullOrWhiteSpace(args.Source))
                        {
                            return Fail("参数不完整：需要 block 和 source（完整 SCL 源码文本）。");
                        }

                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "write_scl_source",
                            new BridgeRequestData { Block = args.Block, Source = args.Source, Plc = args.Plc }));
                    }

                    case "compile":
                    {
                        var args = Json.Read<CompileArgs>(arguments);
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "compile_plc", new BridgeRequestData { Plc = args == null ? null : args.Plc }));
                    }

                    case "search_knowledge":
                    {
                        // Read-only public-docs lookup. This path is deliberately
                        // strict: the hosted Agent never receives project data,
                        // history or a session id, even when the user granted
                        // project access to the engineering tool model.
                        var args = Json.Read<KnowledgeSearchArgs>(arguments);
                        var question = args == null ? null : (args.Question ?? string.Empty).Trim();
                        if (question == null || question.Length < 2 || question.Length > 600)
                            return Fail("知识库问题需要 2 至 600 个字符的通用技术问题。");
                        if (CloudOutboundGuard.ContainsProjectData(question) || CloudOutboundGuard.ContainsCredential(question))
                            return new ToolResult
                            {
                                Text = "问题里含工程路径、工程扩展名或疑似密钥，未发送到知识库。请改为通用技术问题。",
                                Code = "KNOWLEDGE_QUESTION_BLOCKED"
                            };
                        if (!MemoryPolicy.AllowsHostedAgent)
                            return new ToolResult
                            {
                                Text = "云端记忆已关闭或处于隐私模式：不调用会写入 Kcmem 的托管搜索（search_knowledge 暂不可用）。工程工具仍可使用。",
                                Code = "MEMORY_POLICY_BLOCKED"
                            };
                        var hosted = AgentsStore.Active;
                        if (hosted == null || !hosted.IsCloud || !hosted.Ready)
                            return Fail("当前没有可用的托管云端 Agent，无法查询知识库。");
                        try
                        {
                            var answer = await AiClient.SearchCloudKnowledgeAsync(
                                hosted, question, ProjectSession.Active.Value).ConfigureAwait(false);
                            return new ToolResult
                            {
                                Text = answer,
                                ModelText = "【托管知识库只读回答（仅通用问题，无工程数据）】\n" + answer
                            };
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            return new ToolResult
                            {
                                Text = "知识库查询失败：" + ex.Message,
                                Code = "KNOWLEDGE_UNAVAILABLE"
                            };
                        }
                    }

                    case "create_block":
                    {
                        var args = Json.Read<NameArg>(arguments);
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "create_block",
                            new BridgeRequestData { Block = args == null ? null : args.Name, Language = args == null ? null : args.Language }));
                    }

                    case "delete_block":
                    {
                        // tools.json declares "block"; older callers/models may
                        // still send "name" from the create_block shape. Accept
                        // both, preferring the declared field. Previously only
                        // "name" was read, so a schema-following model call
                        // arrived with Block=null and failed REVIEW_INVALID.
                        var args = Json.Read<BlockArg>(arguments);
                        var blockName = args == null ? null : args.Block;
                        if (string.IsNullOrWhiteSpace(blockName))
                        {
                            var legacy = Json.Read<NameArg>(arguments);
                            blockName = legacy == null ? null : legacy.Name;
                        }
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "delete_block", new BridgeRequestData { Block = blockName }));
                    }

                    case "revert_block":
                    {
                        var args = Json.Read<BlockArg>(arguments);
                        return ToolFeedback.Format(await TiaBridgeClient.ExecuteAsync(
                            "revert_block", new BridgeRequestData { Block = args == null ? null : args.Block }));
                    }

                    default:
                        return Fail("未知工具：" + name);
                }
            }
            catch (Exception ex)
            {
                return new ToolResult { Stop = true, Text = "工具执行异常：" + ex.Message };
            }
        }

        private static ToolResult Fail(string text)
        {
            return new ToolResult { Text = text, Code = "INVALID_TOOL_REQUEST" };
        }

    }
}
