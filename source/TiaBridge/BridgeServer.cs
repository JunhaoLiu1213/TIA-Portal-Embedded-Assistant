using System;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace TiaAssistant.AddIn
{
    internal sealed class BridgeServer
    {
        private bool _shutdown;

        public void Run()
        {
            while (!_shutdown)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(
                        BridgeProtocolNames.PipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.None))
                    {
                        server.WaitForConnection();
                        using (var reader = new StreamReader(server, Encoding.UTF8))
                        using (var writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true })
                        {
                            var line = reader.ReadLine();
                            if (line == null)
                            {
                                continue;
                            }

                            var response = Handle(line);
                            writer.WriteLine(Json.Write(response));
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Error("TiaBridge 管道服务异常", ex);
                }
            }
        }

        private BridgeResponse Handle(string line)
        {
            BridgeRequest request;
            try
            {
                request = Json.Read<BridgeRequest>(line);
            }
            catch (Exception ex)
            {
                AppLog.Error("TiaBridge 请求解析失败", ex);
                return Error(null, "BAD_REQUEST", "请求不是有效的 JSON。");
            }

            if (request == null || string.IsNullOrWhiteSpace(request.Operation))
            {
                return Error(null, "BAD_REQUEST", "请求缺少操作类型。");
            }

            if (string.Equals(request.Operation, "shutdown", StringComparison.OrdinalIgnoreCase))
            {
                _shutdown = true;
                return Ok(request.Id, "TiaBridge 已关闭。");
            }

            return TiaGateway.Execute(request);
        }

        private static BridgeResponse Ok(string id, string text)
        {
            return new BridgeResponse
            {
                Id = id,
                Ok = true,
                Data = new BridgeResultData { Text = text }
            };
        }

        private static BridgeResponse Error(string id, string code, string message)
        {
            return new BridgeResponse
            {
                Id = id,
                Ok = false,
                Error = new BridgeError { Code = code, Message = message }
            };
        }
    }
}
