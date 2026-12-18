using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TiaAssistant.AddIn
{
    internal static partial class TiaBridgeClient
    {
        public static Task<BridgeResponse> ExecuteAsync(string operation, BridgeRequestData data) =>
            RunAsync(operation, data, Execute, ReviewAsync);

        private static async Task<bool> ReviewAsync(string label, string text, CancellationToken session)
        {
            var app = System.Windows.Application.Current;
            if (app == null || app.Dispatcher.HasShutdownStarted)
                return false;
            return await app.Dispatcher.InvokeAsync(() =>
            {
                var pet = app.MainWindow as PetWindow;
                return session.IsCancellationRequested || pet == null ? Task.FromResult(false) : pet.ReviewAsync(label, text);
            }).Task.Unwrap().ConfigureAwait(false);
        }

        public static void Shutdown()
        {
            try
            {
                using (var pipe = TryConnect(500))
                {
                    if (pipe == null)
                    {
                        return;
                    }

                    var request = new BridgeRequest
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Operation = "shutdown",
                        Data = new BridgeRequestData()
                    };
                    using (var reader = Reader(pipe))
                    {
                        WriteRequest(pipe, request);
                        reader.ReadLine();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("关闭 TiaBridge 失败", ex);
            }
        }

        private static BridgeResponse Execute(BridgeRequest request, CancellationToken token)
        {
            bool sentWrite = false;
            try
            {
                using (var pipe = Connect())
                using (var registration = token.Register(() => DisposePipe(pipe)))
                using (var reader = Reader(pipe))
                {
                    token.ThrowIfCancellationRequested();
                    sentWrite = !request.Preview && ChangeReview.Label(request.Operation) != null;
                    WriteRequest(pipe, request);
                    var line = reader.ReadLine();
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        return sentWrite ? UnknownWrite(request.Id) : Error(request.Id, "网关没有返回结果，请重试。");
                    }

                    var response = Json.Read<BridgeResponse>(line);
                    if (response == null || !string.Equals(response.Id, request.Id, StringComparison.Ordinal))
                    {
                        return sentWrite ? UnknownWrite(request.Id) : Error(request.Id, "网关响应标识不匹配，请重试。");
                    }

                    return response;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("调用 TiaBridge 失败：" + request.Operation, ex);
                return sentWrite ? UnknownWrite(request.Id) : Error(request.Id, "无法连接 TiaBridge，请重试或重新运行安装脚本。详细信息：" + ex.Message);
            }
        }

        private static void DisposePipe(NamedPipeClientStream pipe)
        {
            try { pipe.Dispose(); } catch { }
        }

        private static NamedPipeClientStream Connect()
        {
            var existing = TryConnect(600);
            if (existing != null)
            {
                return existing;
            }

            StartBridge();
            for (var attempt = 0; attempt < 20; attempt++)
            {
                Thread.Sleep(250);
                var pipe = TryConnect(500);
                if (pipe != null)
                {
                    return pipe;
                }
            }

            throw new TimeoutException("TiaBridge 启动后仍未建立连接。");
        }

        private static NamedPipeClientStream TryConnect(int timeoutMs)
        {
            var pipe = new NamedPipeClientStream(
                ".",
                BridgeProtocolNames.PipeName,
                PipeDirection.InOut);
            try
            {
                pipe.Connect(timeoutMs);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                return null;
            }
        }

        private static void StartBridge()
        {
            var installed = Path.Combine(AppPaths.Dir, "TiaAssistant.TiaBridge.exe");
            var local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TiaAssistant.TiaBridge.exe");
            var exe = File.Exists(local) ? local : installed;
            if (!File.Exists(exe))
            {
                throw new FileNotFoundException("找不到 TiaAssistant.TiaBridge.exe，请重新运行安装脚本。", exe);
            }

            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe)
            });
        }

        private static StreamReader Reader(NamedPipeClientStream pipe)
        {
            return new StreamReader(pipe, Encoding.UTF8, true, 1024, true);
        }

        private static void WriteRequest(NamedPipeClientStream pipe, BridgeRequest request)
        {
            // A StreamWriter disposed after the reply can flush a pipe already closed by the peer.
            var bytes = Encoding.UTF8.GetBytes(Json.Write(request) + "\r\n");
            pipe.Write(bytes, 0, bytes.Length);
        }

    }
}
