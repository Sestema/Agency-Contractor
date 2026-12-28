using System;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Win11DesktopApp.Services;

namespace Win11DesktopApp.Views
{
    public partial class SplashWindow : Window
    {
        private bool _closing;

        public SplashWindow()
        {
            InitializeComponent();
            try
            {
                VersionText.Text = $"v{AppSettingsService.CurrentAppVersion}";
            }
            catch
            {
                VersionText.Text = string.Empty;
            }
        }

        private readonly DispatcherTimer _patience = new() { Interval = TimeSpan.FromSeconds(3) };
        private Action? _chooseOther;

        /// <summary>Until <see cref="ShowLoading"/>. After three seconds the user need not wait to the end.</summary>
        public void ShowConnecting(string folder, Action chooseOther)
        {
            _chooseOther = chooseOther;
            StateText.Text = string.Format(DataFolder.Res("ConnectSplashFmt"), folder);
            _patience.Tick += ShowOtherWay;
            _patience.Start();
        }

        public void ShowLoading()
        {
            _patience.Stop();
            _chooseOther = null;
            OtherWayButton.Visibility = Visibility.Hidden;
            StateText.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "DashLoading");
        }

        private void ShowOtherWay(object? sender, EventArgs e)
        {
            _patience.Stop();
            OtherWayButton.Visibility = Visibility.Visible;
        }

        private void OtherWay_Click(object sender, RoutedEventArgs e) => _chooseOther?.Invoke();

        /// <summary>
        /// Fades the splash out smoothly and closes it. Safe to call multiple times.
        /// </summary>
        public void FadeOutAndClose()
        {
            if (_closing)
                return;
            _closing = true;
            _patience.Stop();

            try
            {
                var fade = new DoubleAnimation
                {
                    From = Opacity,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(380)
                };
                fade.Completed += (_, _) => SafeClose();
                BeginAnimation(OpacityProperty, fade);
            }
            catch
            {
                SafeClose();
            }
        }

        private void SafeClose()
        {
            try { Close(); }
            catch { /* window may already be closed */ }
        }
    }
}
