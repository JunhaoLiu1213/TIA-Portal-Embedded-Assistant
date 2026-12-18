using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace TiaAssistant.AddIn
{
    [DataContract]
    internal sealed class PipeMessage
    {
        [DataMember(Name = "type")]
        public string Type { get; set; }

        [DataMember(Name = "label")]
        public string Label { get; set; }

        [DataMember(Name = "objectType")]
        public string ObjectType { get; set; }

        [DataMember(Name = "path")]
        public string Path { get; set; }

        [DataMember(Name = "project")]
        public string Project { get; set; }

        [DataMember(Name = "projectKey")]
        public string ProjectKey { get; set; }

        [DataMember(Name = "text")]
        public string Text { get; set; }
    }

    internal static class PipeServer
    {
        public const string MutexName = @"Local\TiaAssistant.Embedded.PetHost";
        private const string PipeName = "TiaAssistant.Embedded.PetHost";

        private static PetWindow _window;

        public static void Start(PetWindow window)
        {
            _window = window;
            Task.Run((Action)Loop);
        }

        public static void PingExisting()
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    pipe.Connect(2000);
                    using (var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        writer.WriteLine("{\"type\":\"show\"}");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("通知已有宠物实例失败", ex);
            }
        }

        private static void Loop()
        {
            while (true)
            {
                try
                {
                    var server = new NamedPipeServerStream(PipeName, PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    try
                    {
                        server.WaitForConnection();
                        // The Add-In keeps its stream open. A second launcher still needs a listener.
                        _ = ReadClientAsync(server);
                    }
                    catch { server.Dispose(); throw; }
                }
                catch (Exception ex)
                {
                    AppLog.Error("管道服务异常", ex);
                    Thread.Sleep(500);
                }
            }
        }

        private static async Task ReadClientAsync(NamedPipeServerStream server)
        {
            try
            {
                using (server)
                using (var reader = new StreamReader(server, Encoding.UTF8))
                {
                    string line;
                    while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null) Handle(line);
                }
            }
            catch (Exception ex) { AppLog.Error("读取宠物消息失败", ex); }
        }

        private static void Handle(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            PipeMessage message;
            try
            {
                message = Json.Read<PipeMessage>(line);
            }
            catch (Exception ex)
            {
                AppLog.Error("解析管道消息失败", ex);
                return;
            }

            if (message == null || string.IsNullOrWhiteSpace(message.Type))
            {
                return;
            }

            var dispatcher = Application.Current == null ? null : Application.Current.Dispatcher;
            if (dispatcher == null)
            {
                return;
            }

            dispatcher.BeginInvoke(new Action(() => Dispatch(message)));
        }

        private static void Dispatch(PipeMessage message)
        {
            var window = _window;
            if (window == null)
            {
                return;
            }

            switch (message.Type)
            {
                case "show":
                    window.ShowPet();
                    break;

                case "selection":
                    window.ApplySelection(new SelectionInfo
                    {
                        Label = message.Label,
                        Type = message.ObjectType,
                        Path = message.Path,
                        ProjectKey = message.ProjectKey,
                        Project = message.Project
                    });
                    window.ShowPet();
                    break;

                case "result":
                    window.ShowResult(message.Text);
                    break;

                case "shutdown":
                    Application.Current.Shutdown();
                    break;
            }
        }
    }
}
