using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace TiaAssistant.AddIn
{
    internal static class ActiveBlockTitle
    {
        internal static string Unique(IEnumerable<string> selectedTitles)
        {
            var names = selectedTitles.Select(Parse).Where(n => n != null)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return names.Length == 1 ? names[0] : null;
        }

        private static string Parse(string title)
        {
            if (string.IsNullOrWhiteSpace(title) || title.Length > 512) return null;
            var match = Regex.Match(title.Trim(), @"^(?<name>[\p{L}\p{N}_\-\. ][\p{L}\p{N}_\-\. ]*?)\s*\[(?:OB|FB|FC|DB)\s*\d+\]\s*\*?$",RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["name"].Value.Trim() : null;
        }
    }
}
