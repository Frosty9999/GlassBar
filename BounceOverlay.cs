using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ManagedShell.Common.Helpers;

namespace GlassBar
{
    /// <summary>
    /// Makes a dock icon hop, the way a Mac dock asks you to look at an app. The dock window is exactly the size of
    /// its glass panel, so an icon can't rise above it; instead this clear, click-through window sits over the icon,
    /// taller by the hop height, and carries a copy of the icon while the real one is hidden. It closes itself when
    /// the hops are done.
    /// </summary>
    internal sealed class BounceOverlay : Window
    {
        private readonly Image _image;
        private readonly TranslateTransform _move = new TranslateTransform();
        private readonly double _hop;
        private Action _done;

        /// <param name="iconRect">The icon on screen, in physical pixels.</param>
        /// <param name="scale">The dock's DPI scale (pixels per WPF unit).</param>
        public BounceOverlay(ImageSource icon, Rect iconRect, double scale)
        {
            double width = iconRect.Width / scale;
            double height = iconRect.Height / scale;
            _hop = Math.Round(Math.Max(16, height * 0.75));

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            IsHitTestVisible = false;

            Left = iconRect.Left / scale;
            Top = iconRect.Top / scale - _hop;
            Width = width;
            Height = height + _hop;

            _image = new Image
            {
                Source = icon,
                Width = width,
                Height = height,
                VerticalAlignment = VerticalAlignment.Bottom,
                RenderTransform = _move
            };
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
            Content = _image;

            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                WindowHelper.HideWindowFromTasks(hwnd);

                // Clicks and the mouse pass straight through to the dock underneath.
                int style = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            };
        }

        /// <summary>Shows the overlay and hops the icon three times; <paramref name="done"/> runs when it has closed.</summary>
        public void Run(Action done)
        {
            _done = done;
            Show();

            // Up quickly, down with a little settle, three times; the last hop a bit lower.
            DoubleAnimationUsingKeyFrames hops = new DoubleAnimationUsingKeyFrames();
            double t = 0;
            double[] heights = { 1, 1, 0.7 };
            foreach (double h in heights)
            {
                hops.KeyFrames.Add(new EasingDoubleKeyFrame(-_hop * h, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t += 230)),
                    new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                hops.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(t += 260)),
                    new QuadraticEase { EasingMode = EasingMode.EaseIn }));
            }

            hops.Completed += (s, e) => Finish();
            _move.BeginAnimation(TranslateTransform.YProperty, hops);
        }

        private void Finish()
        {
            Action done = _done;
            _done = null;
            Close();
            done?.Invoke();
        }

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    }
}
