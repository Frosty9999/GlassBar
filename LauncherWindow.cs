using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlassBar
{
    /// <summary>
    /// Quick search: a glass search box near the top of the screen (Alt+Space by default). Type to find apps,
    /// settings pages and files, or type a sum ("12*34") or a conversion ("5 km to mi"). Up/Down pick a result,
    /// Enter opens it, Ctrl+Enter shows a file in its folder, Esc closes.
    /// </summary>
    internal sealed class LauncherWindow : GlassPopup
    {
        private const double BoxWidth = 640;
        private const int IconSize = 32;
        private const int MaxResults = 9;

        private readonly TextBox _input;
        private readonly TextBlock _placeholder;
        private readonly StackPanel _list;
        private readonly Border _divider;
        private readonly DispatcherTimer _fileTimer;

        private List<SearchResult> _results = new List<SearchResult>();
        private readonly List<Border> _rows = new List<Border>();
        private int _selected;
        private CancellationTokenSource _fileSearch;
        private int _queryNumber;

        public LauncherWindow()
            : base(closeWhenDeactivated: true)
        {
            Title = "GlassBar quick search";
            Panel.Padding = new Thickness(10, 8, 10, 8);
            Panel.CornerRadius = new CornerRadius(12);

            TextBlock searchIcon = new TextBlock
            {
                Text = "",
                FontFamily = (FontFamily)Application.Current.FindResource("IconFont"),
                FontSize = 18,
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 10, 0)
            };

            _input = new TextBox
            {
                FontSize = 20,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = S.TextBrush,
                CaretBrush = S.TextBrush,
                SelectionBrush = S.TextBrush,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0),
                FocusVisualStyle = null
            };
            _input.TextChanged += Input_TextChanged;

            _placeholder = new TextBlock
            {
                Text = "Search apps, settings and files, or type a sum",
                FontSize = 20,
                Opacity = 0.45,
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };

            Grid inputArea = new Grid();
            inputArea.Children.Add(_placeholder);
            inputArea.Children.Add(_input);

            DockPanel top = new DockPanel { Height = 40 };
            DockPanel.SetDock(searchIcon, Dock.Left);
            top.Children.Add(searchIcon);
            top.Children.Add(inputArea);

            _divider = new Border
            {
                Height = 1,
                Background = S.DockEdgeBrush,
                Margin = new Thickness(-10, 6, -10, 6),
                Visibility = Visibility.Collapsed
            };

            _list = new StackPanel();

            StackPanel content = new StackPanel { Width = BoxWidth };
            content.Children.Add(top);
            content.Children.Add(_divider);
            content.Children.Add(_list);
            Panel.Child = content;

            PreviewKeyDown += Window_PreviewKeyDown;

            _fileTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            _fileTimer.Tick += (s, e) =>
            {
                _fileTimer.Stop();
                StartFileSearch();
            };
        }

        /// <summary>Opens on the monitor with the mouse, or closes if already open.</summary>
        public void Toggle()
        {
            if (IsVisible)
            {
                HidePopup();
                return;
            }

            QuickSearch.RefreshApps();

            // A fifth of the way down the monitor with the mouse, like Spotlight.
            System.Drawing.Rectangle screen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).Bounds;
            Rect anchor = new Rect(screen.Left + screen.Width / 2.0, screen.Top + screen.Height * 0.2, 1, 1);

            _input.Foreground = S.TextBrush;
            _input.CaretBrush = S.TextBrush;
            _divider.Background = S.DockEdgeBrush;
            ShowAt(anchor, false);

            // A shortcut press lets us take the foreground; make sure typing goes into the box.
            Native.ForceForeground(Hwnd);
            Activate();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                _input.Focus();
                Keyboard.Focus(_input);
                _input.SelectAll();
            }));

            if (_input.Text.Length > 0)
            {
                Refresh(); // the app list may have changed since last time
            }
        }

        public override void HidePopup()
        {
            _fileTimer.Stop();
            _fileSearch?.Cancel();
            base.HidePopup();
        }

        #region Searching

        private void Input_TextChanged(object sender, TextChangedEventArgs e)
        {
            _placeholder.Visibility = _input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Refresh();
        }

        private void Refresh()
        {
            _queryNumber++;
            _fileSearch?.Cancel();
            _fileTimer.Stop();

            string text = _input.Text;
            _results = QuickSearch.Search(text, S.LauncherUsage);
            _selected = 0;
            ShowResults();

            if (S.LauncherSearchFiles && text.Trim().Length >= 2 && !(_results.Count > 0 && _results[0].Kind == SearchKind.Calculator))
            {
                _fileTimer.Start();
            }
        }

        private void StartFileSearch()
        {
            string text = _input.Text;
            int query = _queryNumber;
            int room = Math.Max(3, MaxResults - _results.Count);

            _fileSearch = new CancellationTokenSource();
            CancellationToken cancel = _fileSearch.Token;

            Task.Run(() => QuickSearch.SearchFiles(text, room, cancel), cancel).ContinueWith(task =>
            {
                if (task.Status != TaskStatus.RanToCompletion || query != _queryNumber || !IsVisible || task.Result.Count == 0)
                {
                    return;
                }

                SearchResult selected = _selected < _results.Count ? _results[_selected] : null;
                _results = _results.Concat(task.Result).Take(MaxResults).ToList();
                _selected = selected != null ? Math.Max(0, _results.IndexOf(selected)) : 0;
                ShowResults();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        #endregion

        #region Results list

        private void ShowResults()
        {
            _list.Children.Clear();
            _rows.Clear();

            for (int i = 0; i < _results.Count; i++)
            {
                Border row = MakeRow(_results[i], i);
                _rows.Add(row);
                _list.Children.Add(row);
            }

            bool empty = _results.Count == 0;
            _divider.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            if (empty && _input.Text.Trim().Length > 0)
            {
                _divider.Visibility = Visibility.Visible;
                _list.Children.Add(new TextBlock
                {
                    Text = S.LauncherSearchFiles ? "Searching..." : "No results",
                    Opacity = 0.55,
                    FontSize = 13,
                    Margin = new Thickness(8, 4, 8, 6)
                });
            }

            UpdateSelection();
        }

        private Border MakeRow(SearchResult result, int index)
        {
            Image icon = new Image { Width = IconSize, Height = IconSize };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);

            TextBlock glyph = new TextBlock
            {
                Text = result.Glyph ?? "",
                FontFamily = (FontFamily)Application.Current.FindResource("IconFont"),
                FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.85
            };

            Grid iconArea = new Grid { Width = IconSize, Height = IconSize, Margin = new Thickness(0, 0, 12, 0) };
            iconArea.Children.Add(glyph);
            iconArea.Children.Add(icon);

            if (result.IconSource != null)
            {
                int scaledSize = (int)Math.Round(IconSize * Scale);
                QuickSearch.LoadIcon(result, Math.Max(32, scaledSize)).ContinueWith(task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion && task.Result != null)
                    {
                        icon.Source = task.Result;
                        glyph.Visibility = Visibility.Collapsed;
                    }
                }, TaskScheduler.FromCurrentSynchronizationContext());
            }

            TextBlock title = new TextBlock
            {
                Text = result.Title,
                FontSize = result.Kind == SearchKind.Calculator ? 18 : 14,
                FontWeight = result.Kind == SearchKind.Calculator ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            TextBlock subtitle = new TextBlock
            {
                Text = result.Subtitle,
                FontSize = 11.5,
                Opacity = 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            StackPanel text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(title);
            if (!string.IsNullOrEmpty(result.Subtitle))
            {
                text.Children.Add(subtitle);
            }

            DockPanel line = new DockPanel();
            DockPanel.SetDock(iconArea, Dock.Left);
            line.Children.Add(iconArea);
            line.Children.Add(text);

            Border row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 5, 8, 5),
                Child = line,
                Cursor = Cursors.Hand
            };
            row.MouseEnter += (s, e) =>
            {
                _selected = index;
                UpdateSelection();
            };
            row.MouseLeftButtonUp += (s, e) =>
            {
                _selected = index;
                OpenSelected(Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
            };
            return row;
        }

        private void UpdateSelection()
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                _rows[i].Background = i == _selected ? S.HoverBrush : Brushes.Transparent;
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    HidePopup();
                    e.Handled = true;
                    break;
                case Key.Down:
                case Key.Tab when Keyboard.Modifiers == ModifierKeys.None:
                    Move(1);
                    e.Handled = true;
                    break;
                case Key.Up:
                case Key.Tab when Keyboard.Modifiers == ModifierKeys.Shift:
                    Move(-1);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    OpenSelected(Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
                    e.Handled = true;
                    break;
            }
        }

        private void Move(int step)
        {
            if (_results.Count == 0)
            {
                return;
            }

            _selected = (_selected + step + _results.Count) % _results.Count;
            UpdateSelection();
        }

        private void OpenSelected(bool showInFolder)
        {
            if (_selected < 0 || _selected >= _results.Count)
            {
                return;
            }

            SearchResult result = _results[_selected];
            HidePopup();
            QuickSearch.Open(result, showInFolder);

            if (result.Kind != SearchKind.Calculator)
            {
                Dictionary<string, int> usage = S.LauncherUsage;
                usage.TryGetValue(result.UsageKey, out int count);
                usage[result.UsageKey] = count + 1;

                // Keep the list small: forget the least used once it grows.
                if (usage.Count > 300)
                {
                    foreach (string key in usage.OrderBy(p => p.Value).Take(100).Select(p => p.Key).ToList())
                    {
                        usage.Remove(key);
                    }
                }

                S.Save();
            }
            else
            {
                _input.Clear();
            }
        }

        #endregion
    }
}
