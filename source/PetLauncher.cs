using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 拉起独立的宠物进程，并通过命名管道发送消息。
    /// 用「管道探活」判断是否已运行，绝不在启动期间持有任何互斥量，
    /// 否则子进程会误判为已有实例而立即退出。
    /// </summary>
    internal static class PetLauncher
    {
        private const string PipeName = "TiaAssistant.Embedded.PetHost";
        private const string ExeName = "TiaAssistant.PetHost.exe";

        private static readonly object SyncRoot = new object();
        private static NamedPipeClientStream _pipe;
        private static StreamWriter _writer;

        public static void EnsureRunning()
        {
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(600).ConfigureAwait(false);
                    StartIfNeeded();
                    Send("{\"type\":\"show\"}");
                }
                catch (Exception ex)
                {
                    AppLog.Error("启动宠物进程失败", ex);
                }
            });
        }

        public static void SendSelection(string label, string type, string path, string project, string projectKey = null)
        {
            Send("{\"type\":\"selection\",\"label\":" + Quote(label)
                 + ",\"objectType\":" + Quote(type)
                 + ",\"path\":" + Quote(path)
                 + ",\"project\":" + Quote(project) + ",\"projectKey\":" + Quote(projectKey) + "}");
        }

        public static void SendResult(string text)
        {
            Send("{\"type\":\"result\",\"text\":" + Quote(text) + "}");
        }

        public static void SendShutdown()
        {
            Send("{\"type\":\"shutdown\"}");
        }

        private static void StartIfNeeded()
        {
            if (TryConnect(400))
            {
                return;
            }

            var exe = Path.Combine(AppPaths.Dir, ExeName);
            if (!File.Exists(exe))
            {
                AppLog.Error("找不到 " + exe + "，请重新运行 install.bat", null);
                return;
            }

            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = AppPaths.Dir
            });
            AppLog.Info("已启动宠物进程：" + exe);

            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(300);
                if (TryConnect(500))
                {
                    AppLog.Info("宠物进程管道已就绪");
                    return;
                }
            }

            AppLog.Error("宠物进程启动后 20 秒内未建立管道连接", null);
        }

        private static bool TryConnect(int timeoutMs)
        {
            lock (SyncRoot)
            {
                if (_pipe != null && _pipe.IsConnected)
                {
                    return true;
                }

                DisposePipe();

                try
                {
                    var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                    _pipe = pipe;
                    pipe.Connect(timeoutMs);
                    _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                    return true;
                }
                catch
                {
                    DisposePipe();
                    return false;
                }
            }
        }

        private static void Send(string json)
        {
            lock (SyncRoot)
            {
                try
                {
                    if (!TryConnect(500))
                    {
                        AppLog.Error("宠物进程未就绪，消息被丢弃", null);
                        return;
                    }

                    _writer.WriteLine(json);
                }
                catch (Exception ex)
                {
                    AppLog.Error("发送宠物消息失败", ex);
                    DisposePipe();
                }
            }
        }

        private static void DisposePipe()
        {
            try { _writer?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _writer = null;
            _pipe = null;
        }

        private static string Quote(string value)
        {
            if (value == null)
            {
                return "null";
            }

            return "\"" + value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n") + "\"";
        }
    }
}
