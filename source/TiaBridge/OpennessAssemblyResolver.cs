using System;
using System.IO;
using System.Reflection;

namespace TiaAssistant.AddIn
{
    internal static class OpennessAssemblyResolver
    {
        private const string PublicApiDirectory = @"D:\TIA-V21\Portal V21\PublicAPI\V21\net48";

        public static void Register()
        {
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            if (string.IsNullOrWhiteSpace(name)
                || !name.StartsWith("Siemens.Engineering", StringComparison.Ordinal))
            {
                return null;
            }

            var path = Path.Combine(PublicApiDirectory, name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
    }
}
