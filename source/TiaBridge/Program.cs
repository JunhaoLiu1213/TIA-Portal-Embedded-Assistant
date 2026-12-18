using System;
using System.Threading;

namespace TiaAssistant.AddIn
{
    internal static class Program
    {
        private static int Main()
        {
            try
            {
                AppPaths.Ensure();
                OpennessAssemblyResolver.Register();
                bool created;
                using (var mutex = new Mutex(false, BridgeProtocolNames.MutexName, out created))
                {
                    if (!created)
                    {
                        return 0;
                    }

                    new BridgeServer().Run();
                    return 0;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("TiaBridge 启动失败", ex);
                return 1;
            }
        }
    }
}
