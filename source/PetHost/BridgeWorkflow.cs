using System;
using System.Threading;
using System.Threading.Tasks;

namespace TiaAssistant.AddIn
{
    internal static partial class TiaBridgeClient
    {
        private static readonly SemaphoreSlim OperationLock = new SemaphoreSlim(1, 1);

        internal static async Task<BridgeResponse> RunAsync(
            string operation,
            BridgeRequestData data,
            Func<BridgeRequest, CancellationToken, BridgeResponse> exchange,
            Func<string, string, CancellationToken, Task<bool>> review,
            int previewTimeout = 30000,
            int? operationTimeout = null)
        {
            var session = ProjectSession.Active.Value;
            var label = ChangeReview.Label(operation);
            var expected = ProjectSession.Expected.Value;
            if (operation != "project_identity" && string.IsNullOrWhiteSpace(expected))
                return Error(Guid.NewGuid().ToString("N"), "未确认工程，请重新发送。", "PROJECT_CHANGED");
            await OperationLock.WaitAsync(session).ConfigureAwait(false);
            var request = new BridgeRequest
            {
                Id = Guid.NewGuid().ToString("N"),
                Operation = operation,
                ExpectedProject = expected,
                Data = data ?? new BridgeRequestData()
            };
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(session);
            var token = cancellation.Token;
            try
            {
                if (label != null)
                {
                    request.Preview = true;
                    var preparing = Task.Run(() => exchange(request, token));
                    if (await Task.WhenAny(preparing, Task.Delay(previewTimeout)).ConfigureAwait(false) != preparing)
                    {
                        cancellation.Cancel();
                        return Error(request.Id, "准备确认超时，未发出写入。", "REVIEW_TIMEOUT");
                    }
                    var preview = await preparing.ConfigureAwait(false);
                    if (preview == null || !preview.Ok)
                    {
                        if (preview?.Error == null)
                            preview = Error(request.Id, "没有收到有效预览，未提交写入。", "BRIDGE_UNAVAILABLE");
                        preview.Error.PreviewOnly = true;
                        return preview;
                    }
                    if (session.IsCancellationRequested || string.IsNullOrWhiteSpace(preview.Data?.Text))
                        return Error(request.Id, "工程已切换或缺少预览，已取消。", "USER_CANCELLED");
                    var allowed = await review(label, preview.Data.Text, session).ConfigureAwait(false);
                    if (!allowed) return Error(request.Id, "未批准本次修改，未发出写入。", "USER_CANCELLED");
                    request.Preview = false;
                }
                session.ThrowIfCancellationRequested();
                var work = Task.Run(() => exchange(request, token));
                var timeout = operationTimeout ?? GetTimeoutMilliseconds(operation);
                if (timeout <= 0)
                {
                    return await work.ConfigureAwait(false);
                }

                var completed = await Task.WhenAny(work, Task.Delay(timeout)).ConfigureAwait(false);
                if (completed == work)
                {
                    return await work.ConfigureAwait(false);
                }

                cancellation.Cancel();
                await Task.WhenAny(work, Task.Delay(1000)).ConfigureAwait(false);
                if (label != null) return UnknownWrite(request.Id);
                return Error(
                    request.Id,
                    "等待网关响应超时，网关可能仍在处理。请稍后重试，或重启学习助手后再试。",
                    "BRIDGE_TIMEOUT");
            }
            finally
            {
                cancellation.Dispose();
                OperationLock.Release();
            }
        }

        private static BridgeResponse UnknownWrite(string id) =>
            Error(id, "写入结果未知，已停止自动重试。请在博途中核对目标块与编译结果。", "WRITE_UNCERTAIN");

        private static int GetTimeoutMilliseconds(string operation)
        {
            // First attachment can require the interactive Openness permission prompt.
            if (operation == "project_identity") return 60000;
            if (string.Equals(operation, "status", StringComparison.OrdinalIgnoreCase))
            {
                return 20000;
            }

            if (string.Equals(operation, "compile_plc", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            // 外部源生成 + 整 PLC 编译可能比普通 XML 导入更慢；给足 3 分钟。
            if (string.Equals(operation, "write_scl_source", StringComparison.OrdinalIgnoreCase))
            {
                return 180000;
            }

            return 60000;
        }

        private static BridgeResponse Error(string id, string message, string code = "BRIDGE_UNAVAILABLE")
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
