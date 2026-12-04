using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 下载管理页：从标题栏那个按钮进来，看当前下载的进度、速度，也能取消。
    /// 数据全在 DownloadCenter 里，页面只管画。
    /// </summary>
    public sealed partial class Page8 : Page
    {
        private bool _subscribed;

        public Page8()
        {
            this.InitializeComponent();
            this.Loaded += Page8_Loaded;
            this.Unloaded += Page8_Unloaded;
        }

        private void Page8_Loaded(object sender, RoutedEventArgs e)
        {
            if (!_subscribed)
            {
                DownloadCenter.Changed += OnDownloadChanged;
                _subscribed = true;
            }
            Refresh();
        }

        private void Page8_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_subscribed)
            {
                DownloadCenter.Changed -= OnDownloadChanged;
                _subscribed = false;
            }
        }

        private void OnDownloadChanged()
        {
            DispatcherQueue.TryEnqueue(Refresh);
        }

        private void Refresh()
        {
            var hasTask = DownloadCenter.IsRunning || !string.IsNullOrEmpty(DownloadCenter.TaskName);

            if (!hasTask)
            {
                TaskCard.Visibility = Visibility.Collapsed;
                EmptyPanel.Visibility = Visibility.Visible;
                return;
            }

            TaskCard.Visibility = Visibility.Visible;
            EmptyPanel.Visibility = Visibility.Collapsed;

            TaskNameText.Text = string.IsNullOrEmpty(DownloadCenter.TaskName) ? "下载任务" : DownloadCenter.TaskName;
            FileInfoText.Text = DownloadCenter.FileInfo;
            StatusText.Text = DownloadCenter.Status;
            SpeedText.Text = DownloadCenter.SpeedText;
            PercentText.Text = $"{DownloadCenter.Percent:F0}%";
            TaskProgressBar.Value = DownloadCenter.Percent;

            TaskRing.IsActive = DownloadCenter.IsRunning;
            TaskRing.Visibility = DownloadCenter.IsRunning ? Visibility.Visible : Visibility.Collapsed;

            CancelDownloadButton.IsEnabled = DownloadCenter.IsRunning;
            CancelDownloadButton.Visibility = DownloadCenter.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            BackToDownloadButton.Visibility = DownloadCenter.IsRunning ? Visibility.Collapsed : Visibility.Visible;
        }

        private void CancelDownload_Click(object sender, RoutedEventArgs e)
        {
            DownloadCenter.Cancel();
            CancelDownloadButton.IsEnabled = false;
            StatusText.Text = "正在取消…";
        }

        private void BackToDownload_Click(object sender, RoutedEventArgs e)
        {
            Frame?.Navigate(typeof(Page2));
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (Frame != null && Frame.CanGoBack) Frame.GoBack();
            else Frame?.Navigate(typeof(Page1));
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            Refresh();
        }
    }
}
