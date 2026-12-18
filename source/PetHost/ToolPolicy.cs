using System;
using System.Collections.Generic;
using System.Text;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// One source of truth for write tools. A read-only agent must neither see
    /// them in its tool list nor be able to dispatch them. Pattern adapted from
    /// the --allow-write registration used by heilingbrunner/tiaportal-mcp.
    /// </summary>
    internal static class ToolPolicy
    {
        private static readonly string[] WriteNames =
        {
            "insert_network", "patch_block", "write_block_xml", "write_scl_source",
            "create_block", "delete_block", "revert_block"
        };

        internal static bool IsWrite(string name)
        {
            name = (name ?? string.Empty).Trim();
            for (var i = 0; i < WriteNames.Length; i++)
                if (string.Equals(name, WriteNames[i], StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>
        /// Remove write function entries from the embedded tools.json text. The
        /// fixed two-space layout has one object per element; any unexpected
        /// layout fails closed (no tools) rather than leaking a write tool.
        /// </summary>
        internal static string FilterToolsJson(string toolsJson, bool allowWrites)
        {
            if (string.IsNullOrWhiteSpace(toolsJson)) return "[]";
            if (allowWrites) return toolsJson;

            var lines = toolsJson.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var kept = new List<string>();
            StringBuilder entry = null;
            foreach (var line in lines)
            {
                if (entry == null)
                {
                    if (line == "  {") entry = new StringBuilder(line);
                    continue;
                }

                entry.Append('\n').Append(line);
                if (line != "  }," && line != "  }") continue;

                var text = entry.ToString();
                var write = false;
                for (var i = 0; i < WriteNames.Length; i++)
                {
                    if (text.IndexOf("\"name\": \"" + WriteNames[i] + "\"", StringComparison.Ordinal) < 0) continue;
                    write = true;
                    break;
                }
                if (!write) kept.Add(text.TrimEnd().TrimEnd(','));
                entry = null;
            }

            if (entry != null || kept.Count == 0) return "[]";
            return "[\n" + string.Join(",\n", kept) + "\n]";
        }
    }
}
