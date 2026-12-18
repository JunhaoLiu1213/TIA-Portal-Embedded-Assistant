using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace TiaAssistant.AddIn
{
    public partial class PetWindow
    {
        private TaskCompletionSource<bool> _reviewResult;
        private DispatcherTimer _reviewTimer;

        internal Task<bool> ReviewAsync(string label, string preview)
        {
            if (!IsLoaded || !IsEnabled || _reviewResult != null || string.IsNullOrWhiteSpace(preview))
                return Task.FromResult(false);
            OpenPanel();
            return BeginReview(label, preview);
        }

        private Task<bool> BeginReview(string label, string preview)
        {
            if (_reviewResult != null || string.IsNullOrWhiteSpace(preview)) return Task.FromResult(false);
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _reviewResult = pending;
            ReviewTitle.Text = label + " · 请核对";
            ReviewText.Text = preview;
            ReviewText.ScrollToHome();
            ChatBody.IsEnabled = false;
            ReviewLayer.Visibility = Visibility.Visible;
            CancelReview.Focus();
            StatusText.Text = "等待确认（90 秒后自动取消）";
            _reviewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(90) };
            _reviewTimer.Tick += ReviewExpired;
            _reviewTimer.Start();
            return pending.Task;
        }

        private void ReviewExpired(object sender, EventArgs e)
        {
            if (ReferenceEquals(sender, _reviewTimer)) CompleteReview(false);
        }
        private void ApproveOnce(object sender, RoutedEventArgs e) => CompleteReview(true);
        private void DeclineChange(object sender, RoutedEventArgs e) => CompleteReview(false);

        private void ReviewKey(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            CompleteReview(false);
        }

        private void CompleteReview(bool approved)
        {
            var pending = _reviewResult;
            if (pending == null) return;
            _reviewResult = null;
            _reviewTimer.Stop();
            _reviewTimer.Tick -= ReviewExpired;
            ReviewLayer.Visibility = Visibility.Collapsed;
            ReviewText.Clear();
            ChatBody.IsEnabled = true;
            StatusText.Text = approved ? "已确认，执行中…" : "已取消，未写入";
            pending.TrySetResult(approved);
        }
    }
}
