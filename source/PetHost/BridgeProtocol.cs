using System.Collections.Generic;
using System.Runtime.Serialization;

namespace TiaAssistant.AddIn
{
    internal static class BridgeProtocolNames
    {
        public const string PipeName = "TiaAssistant.Embedded.TiaBridge.v3";
        public const string MutexName = @"Local\TiaAssistant.Embedded.TiaBridge.v3";
    }

    // ── 编辑用的 IR 描述（网桥和宠物进程共用）────────────────────────────────

    [DataContract]
    internal sealed class EditSpec
    {
        [DataMember(Name = "ops", EmitDefaultValue = false)]
        public List<EditOp> Ops { get; set; } = new List<EditOp>();
    }

    [DataContract]
    internal sealed class EditOp
    {
        [DataMember(Name = "type")]
        public string Type { get; set; }

        [DataMember(Name = "uid", EmitDefaultValue = false)]
        public string Uid { get; set; }

        [DataMember(Name = "index", EmitDefaultValue = false)]
        public int? Index { get; set; }

        [DataMember(Name = "after", EmitDefaultValue = false)]
        public int? After { get; set; }

        [DataMember(Name = "negated", EmitDefaultValue = false)]
        public bool? Negated { get; set; }

        [DataMember(Name = "symbol", EmitDefaultValue = false)]
        public List<string> Symbol { get; set; }

        [DataMember(Name = "network", EmitDefaultValue = false)]
        public NetworkSpec Network { get; set; }

        /// <summary>按 UId 定位元素时，限定在第几个网络（UId 只在网络内唯一）。</summary>
        [DataMember(Name = "networkIndex", EmitDefaultValue = false)]
        public int? NetworkIndex { get; set; }
    }

    [DataContract]
    internal sealed class NetworkSpec
    {
        [DataMember(Name = "title", EmitDefaultValue = false)]
        public string Title { get; set; }

        [DataMember(Name = "comment", EmitDefaultValue = false)]
        public string Comment { get; set; }

        [DataMember(Name = "series", EmitDefaultValue = false)]
        public List<SeriesItem> Series { get; set; } = new List<SeriesItem>();
    }

    [DataContract]
    internal sealed class SeriesItem
    {
        [DataMember(Name = "kind", EmitDefaultValue = false)]
        public string Kind { get; set; }

        [DataMember(Name = "symbol", EmitDefaultValue = false)]
        public List<string> Symbol { get; set; }

        [DataMember(Name = "negated", EmitDefaultValue = false)]
        public bool? Negated { get; set; }

        [DataMember(Name = "coil", EmitDefaultValue = false)]
        public string Coil { get; set; }

        [DataMember(Name = "parallel", EmitDefaultValue = false)]
        public List<SeriesItem> Parallel { get; set; }

        [DataMember(Name = "instance", EmitDefaultValue = false)]
        public string Instance { get; set; }

        [DataMember(Name = "pt", EmitDefaultValue = false)]
        public string Pt { get; set; }

        /// <summary>比较运算符：ge / le / eq / ne / gt / lt。</summary>
        [DataMember(Name = "op", EmitDefaultValue = false)]
        public string Op { get; set; }

        /// <summary>比较用的常量值（字符串形式）。</summary>
        [DataMember(Name = "value", EmitDefaultValue = false)]
        public string Value { get; set; }

        /// <summary>数据类型：Int / Real / DInt 等，默认 Int。</summary>
        [DataMember(Name = "type", EmitDefaultValue = false)]
        public string Type { get; set; }

        /// <summary>call 元素要调用的块名。</summary>
        [DataMember(Name = "block", EmitDefaultValue = false)]
        public string Block { get; set; }

        /// <summary>call 元素被调用块的类型：FC / FB，默认 FC。</summary>
        [DataMember(Name = "blockType", EmitDefaultValue = false)]
        public string BlockType { get; set; }

        /// <summary>并联分支里的串联链（用于嵌套）。</summary>
        [DataMember(Name = "series", EmitDefaultValue = false)]
        public List<SeriesItem> Series { get; set; }

        /// <summary>计数器 CTUD 的加计数条件（操作数）。</summary>
        [DataMember(Name = "cu", EmitDefaultValue = false)]
        public List<string> Cu { get; set; }

        /// <summary>CTUD 的减计数条件。</summary>
        [DataMember(Name = "cd", EmitDefaultValue = false)]
        public List<string> Cd { get; set; }

        /// <summary>CTUD 的复位条件。</summary>
        [DataMember(Name = "r", EmitDefaultValue = false)]
        public List<string> R { get; set; }

        /// <summary>CTUD 的装载条件。</summary>
        [DataMember(Name = "ld", EmitDefaultValue = false)]
        public List<string> Ld { get; set; }

        /// <summary>CTUD 的当前值输出（操作数）。</summary>
        [DataMember(Name = "cv", EmitDefaultValue = false)]
        public List<string> Cv { get; set; }

        /// <summary>
        /// add/sub/mul/div/mod、convert、move 的第一个输入操作数。
        /// 逐级变量名；只有一项且是纯数字时按 type 当作字面常量。
        /// </summary>
        [DataMember(Name = "in1", EmitDefaultValue = false)]
        public List<string> In1 { get; set; }

        /// <summary>add/sub/mul/div/mod 的第二个输入操作数（变量路径或纯数字常量）。</summary>
        [DataMember(Name = "in2", EmitDefaultValue = false)]
        public List<string> In2 { get; set; }

        /// <summary>add/sub/mul/div/mod、convert、move 的结果目标操作数（逐级变量名）。</summary>
        [DataMember(Name = "out", EmitDefaultValue = false)]
        public List<string> Out { get; set; }

        /// <summary>上升沿 pcontact / 下降沿 ncontact 的边沿存储位（Bool 变量，不能与操作数相同）。</summary>
        [DataMember(Name = "bit", EmitDefaultValue = false)]
        public List<string> Bit { get; set; }

        /// <summary>convert 的目标数据类型（例如 Real / DInt / LReal），必填。</summary>
        [DataMember(Name = "destType", EmitDefaultValue = false)]
        public string DestType { get; set; }
    }

    [DataContract]
    internal sealed class BridgeRequest
    {
        [DataMember(Name = "expectedProject", EmitDefaultValue = false)]
        public string ExpectedProject { get; set; }

        [IgnoreDataMember]
        internal string ReviewedRevision { get; set; }
        [IgnoreDataMember] internal string CheckedXml { get; set; }
        [IgnoreDataMember] internal string TemplateName { get; set; }
        [IgnoreDataMember] internal string TemplateLanguage { get; set; }

        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "preview", EmitDefaultValue = false)]
        public bool Preview { get; set; }

        [DataMember(Name = "op")]
        public string Operation { get; set; }

        [DataMember(Name = "data")]
        public BridgeRequestData Data { get; set; }
    }

    [DataContract]
    internal sealed class BridgeRequestData
    {
        [DataMember(Name = "plc", EmitDefaultValue = false)]
        public string Plc { get; set; }

        [DataMember(Name = "block", EmitDefaultValue = false)]
        public string Block { get; set; }

        /// <summary>describe_db 的分页起点（从 0 开始），省略为 0。</summary>
        [DataMember(Name = "offset", EmitDefaultValue = false)]
        public int? Offset { get; set; }

        /// <summary>describe_db 的单页上限，省略为 200，最大 500。</summary>
        [DataMember(Name = "limit", EmitDefaultValue = false)]
        public int? Limit { get; set; }

        [DataMember(Name = "network", EmitDefaultValue = false)]
        public int? Network { get; set; }

        /// <summary>写回时可直接给整份 SimaticML；只用 path 也可以。</summary>
        [DataMember(Name = "xml", EmitDefaultValue = false)]
        public string Xml { get; set; }

        /// <summary>写回时的来源文件（例如上一次导出、或改好的副本）。</summary>
        [DataMember(Name = "path", EmitDefaultValue = false)]
        public string Path { get; set; }

        /// <summary>新建块时用作样板块的名称（取其 XML 结构，清空程序段后改名）。</summary>
        [DataMember(Name = "template", EmitDefaultValue = false)]
        public string Template { get; set; }

        /// <summary>新建块时的编程语言（LAD/FBD/SCL/STL），留空则跟随样板。</summary>
        [DataMember(Name = "language", EmitDefaultValue = false)]
        public string Language { get; set; }

        /// <summary>编辑块的 IR 描述（JSON）：insert_network / negate / delete_network 等。</summary>
        [DataMember(Name = "spec", EmitDefaultValue = false)]
        public string Spec { get; set; }

        /// <summary>
        /// write_scl_source 的完整 SCL 源码文本（单个 FC/FB）。只接受显式字符串，
        /// 不接文件路径；由桥接校验块名、编码、大小并走预览/确认/回滚。
        /// </summary>
        [DataMember(Name = "source", EmitDefaultValue = false)]
        public string Source { get; set; }
    }

    [DataContract]
    internal sealed class BridgeResponse
    {
        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "ok")]
        public bool Ok { get; set; }

        [DataMember(Name = "data")]
        public BridgeResultData Data { get; set; }

        [DataMember(Name = "error")]
        public BridgeError Error { get; set; }
    }

    [DataContract]
    internal sealed class BridgeResultData
    {
        [DataMember(Name = "diagnostic", EmitDefaultValue = false)]
        public string Diagnostic { get; set; }

        public string LocalSummary => string.IsNullOrWhiteSpace(Diagnostic) ? Text : Diagnostic;

        [DataMember(Name = "projectKey", EmitDefaultValue = false)]
        public string ProjectKey { get; set; }

        [DataMember(Name = "projectName", EmitDefaultValue = false)]
        public string ProjectName { get; set; }

        [DataMember(Name = "text")]
        public string Text { get; set; }

        /// <summary>
        /// 写操作审批预览顶部的“修改前 / 修改后”对比（只用于展示；不参与 PendingChange
        /// 的请求快照，也不是确认票据的一部分，缺失或为空时旧预览照常工作）。
        /// </summary>
        [DataMember(Name = "diff", EmitDefaultValue = false)]
        public string Diff { get; set; }

        [DataMember(Name = "context", EmitDefaultValue = false)]
        public string Context { get; set; }

        [DataMember(Name = "truncated")]
        public bool Truncated { get; set; }

        [DataMember(Name = "partial")]
        public bool Partial { get; set; }

        /// <summary>本次是否真的把改动写进了工程（由网关判定，模型无法伪造）。</summary>
        [DataMember(Name = "wrote", EmitDefaultValue = false)]
        public bool Wrote { get; set; }
    }

    [DataContract]
    internal sealed class BridgeError
    {
        [IgnoreDataMember] internal bool PreviewOnly { get; set; }
        [DataMember(Name = "code")]
        public string Code { get; set; }

        [DataMember(Name = "message")]
        public string Message { get; set; }

        [DataMember(Name = "details", EmitDefaultValue = false)]
        public BridgeErrorDetails Details { get; set; }

        /// <summary>失败后是否已经用备份把原块还原。</summary>
        [DataMember(Name = "rolled_back", EmitDefaultValue = false)]
        public bool RolledBack { get; set; }
    }

    [DataContract]
    internal sealed class BridgeErrorDetails
    {
        [DataMember(Name = "plcs", EmitDefaultValue = false)]
        public List<string> Plcs { get; set; } = new List<string>();

        [DataMember(Name = "blocks", EmitDefaultValue = false)]
        public List<string> Blocks { get; set; } = new List<string>();
    }
}
