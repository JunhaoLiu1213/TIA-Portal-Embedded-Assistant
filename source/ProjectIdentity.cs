using System;
using System.Security.Cryptography;
using System.Text;

namespace TiaAssistant.AddIn
{
    internal static class ProjectIdentity
    {
        internal static string FromPath(string file)
        {
            if (string.IsNullOrWhiteSpace(file)) return null;
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(file.ToUpperInvariant())));
        }

        internal static bool Matches(string expected, string current) =>
            !string.IsNullOrWhiteSpace(expected) && string.Equals(expected, current, StringComparison.Ordinal);
    }
}
