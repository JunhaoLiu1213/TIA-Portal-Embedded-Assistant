using System;

namespace TiaAssistant.AddIn
{
    internal static class AgentSteps
    {
        internal static string Label(string name)
        {
            switch (name)
            {
                case "list_blocks": return "列出程序块";
                case "find_blocks": return "查找程序块";
                case "read_block": return "读取程序块";
                case "read_block_xml": return "读取块XML";
                case "describe_db": return "读取DB成员摘要";
                case "trace_variable": return "追踪变量";
                case "read_active_lad": return "读取当前梯形图";
                case "compile": return "编译";
                case "search_knowledge": return "查询知识库";
                case "insert_network": return "插入网络";
                case "patch_block": return "修改程序块";
                case "write_block_xml": return "写入块XML";
                case "write_scl_source": return "写入 SCL 源码";
                case "create_block": return "新建程序块";
                case "delete_block": return "删除程序块";
                case "revert_block": return "回退程序块";
                default: return "处理请求";
            }
        }
    }
}
