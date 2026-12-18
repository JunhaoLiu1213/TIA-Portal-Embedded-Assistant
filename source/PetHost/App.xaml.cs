using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace TiaAssistant.AddIn
{
    public partial class App : Application
    {
        private Mutex _mutex;
        private bool _mounted;

        protected override async void OnStartup(StartupEventArgs e)
        {
            bool created;
            _mutex = new Mutex(false, PipeServer.MutexName, out created);
            if (!created)
            {
                PipeServer.PingExisting();
                Shutdown();
                return;
            }

            base.OnStartup(e);

            try
            {
                var parent = PetWindow.ResolveOwner();
                for (int attempt = 0; parent == IntPtr.Zero && attempt < 24; attempt++)
                {
                    await System.Threading.Tasks.Task.Delay(400);
                    parent = PetWindow.ResolveOwner();
                }
                if (parent == IntPtr.Zero) throw new InvalidOperationException("未找到博途主窗口");
                var window = new PetWindow { StartExpanded = e.Args.Contains("--expand") };
                MainWindow = window;
                window.Mount(parent);
                _mounted = true;
                PipeServer.Start(window);
                if (e.Args.Contains("--settings"))
                    await Dispatcher.BeginInvoke(new Action(window.ShowSettings), DispatcherPriority.ApplicationIdle);
            }
            catch (Exception ex)
            {
                AppLog.Error("内嵌启动失败", ex);
                Shutdown(2);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_mounted) TiaBridgeClient.Shutdown();
            _mutex?.Dispose();
            base.OnExit(e);
        }
    }
}
