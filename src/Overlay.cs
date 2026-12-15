using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Bryabrin
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool setup = args.Contains("--browser-setup", StringComparer.OrdinalIgnoreCase);
            using (var mutex = new Mutex(true, "Local\\UltimateCustomBryabrinPlayer", out bool first))
            {
                if (!first)
                {
                    IntPtr existing = Native.FindWindow(null, Overlay.WindowTitle);
                    if (existing != IntPtr.Zero)
                    {
                        if (Native.SendMessageTimeout(existing, Native.GetVersion, IntPtr.Zero, IntPtr.Zero, 2, 650, out var version) != IntPtr.Zero
                            && version.ToInt64() < Native.Version)
                            MessageBox.Show("В трее работает предыдущая сборка. Выбери «Выход» в её меню и запусти новый EXE снова.",
                                Overlay.WindowTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                        else Native.PostMessage(existing, setup ? Native.ShowBrowserSetup : Native.ShowMixer, IntPtr.Zero, IntPtr.Zero);
                    }
                    return;
                }
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var overlay = new Overlay();
                    app.Exit += (_, __) => overlay.Release();
                    overlay.Open();
                    if (setup) overlay.OpenBrowserSetup();
                    app.Run();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "startup-error.log"), ex.ToString()); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    Environment.ExitCode = 1;
                }
            }
        }
    }

    internal sealed class Overlay : Window
    {
        internal const string WindowTitle = "UltimateCustomBryabrinPlayer";
        private Preferences preferences = Preferences.Load();
        private readonly AudioMixer mixer;
        private readonly KeyboardShortcuts keyboard;
        private readonly MediaShelf media = new MediaShelf();
        private readonly Forms.NotifyIcon tray;
        private readonly DispatcherTimer mediaTimer;
        private readonly DispatcherTimer noticeTimer;
        private readonly TextBlock audioState, audioNotice, heading, hint, mediaMessage;
        private readonly UniformGrid audioList;
        private readonly StackPanel mediaList, mediaSection, mixerPage;
        private readonly ScrollViewer audioScroll, settingsScroll;
        private readonly Button mediaToggle, filterButton, gear, back;
        private readonly Border grip;
        private readonly Dictionary<string, AudioStrip> strips = new Dictionary<string, AudioStrip>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, AudioStrip> browserStrips = new Dictionary<string, AudioStrip>(StringComparer.OrdinalIgnoreCase);
        private MixerRow[] rows = Array.Empty<MixerRow>(), recent = Array.Empty<MixerRow>();
        private MediaCard[] displayedMedia = Array.Empty<MediaCard>();
        private MediaCard[] systemMedia = Array.Empty<MediaCard>();
        private string audioError, mediaError;
        private Forms.Screen monitor;
        private SettingsPanel settings;
        private System.Drawing.Point? dragOffset, dragStart;
        private readonly Random headlineRandom = new Random();
        private string headline;
        private bool updatingMedia;
        private bool mediaRefreshPending;
        private bool positionQueued;
        private int keyboardSelection = -1;
        private readonly IntPtr handle;

        public Overlay()
        {
            Title = WindowTitle;
            Width = 560;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            UseLayoutRounding = true;
            FontFamily = new FontFamily("Segoe UI");
            Foreground = Theme.Text;

            var body = new StackPanel { Margin = new Thickness(12, 12, 14, 12) };
            Content = new Border
            {
                Child = body, Background = Theme.Surface, CornerRadius = new CornerRadius(17),
                BorderThickness = new Thickness(1), BorderBrush = Theme.Line
            };
            var header = new DockPanel { LastChildFill = true };
            grip = new Border
            {
                Width = 25, Height = 25, Margin = new Thickness(0, 0, 7, 0), Background = Theme.Control,
                VerticalAlignment = VerticalAlignment.Top, CornerRadius = new CornerRadius(6),
                Cursor = System.Windows.Input.Cursors.SizeAll, ToolTip = "Перетащить панель · двойной щелчок возвращает вниз по центру"
            };
            var dots = Theme.Label("⠿", 16, Theme.Muted);
            dots.HorizontalAlignment = HorizontalAlignment.Center;
            grip.Child = dots;
            DockPanel.SetDock(grip, Dock.Left);
            header.Children.Add(grip);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(actions, Dock.Right);
            header.Children.Add(actions);
            mediaToggle = Theme.Button("Медиа", ToggleMedia, "Показать или скрыть медиапанель");
            actions.Children.Add(mediaToggle);
            gear = Theme.Button("⚙", () => OpenSettings(null), "Настройки");
            actions.Children.Add(gear);
            back = Theme.Button("← Назад", CloseSettings, "Вернуться к микшеру");
            back.Visibility = Visibility.Collapsed;
            actions.Children.Add(back);
            actions.Children.Add(Theme.Button("×", ClosePanel, "Скрыть панель"));
            var title = new StackPanel();
            headline = Headlines.Pick(headlineRandom, null);
            heading = Theme.Label(headline, 17, Theme.Text, true);
            heading.TextWrapping = TextWrapping.Wrap;
            title.Children.Add(heading);
            hint = Theme.Label("", 11, Theme.Muted);
            hint.Margin = new Thickness(0, 3, 0, 0);
            title.Children.Add(hint);
            header.Children.Add(title);
            body.Children.Add(header);

            mixerPage = new StackPanel();
            body.Children.Add(mixerPage);
            var audioHeader = new DockPanel { Margin = new Thickness(0, 12, 0, 5) };
            filterButton = Theme.Button("Все", ToggleFilter, "Показать все приложения с аудиосессиями или только недавние");
            DockPanel.SetDock(filterButton, Dock.Right);
            audioHeader.Children.Add(filterButton);
            audioState = Theme.Label("Громкость приложений", 13, Theme.Text, true);
            audioHeader.Children.Add(audioState);
            mixerPage.Children.Add(audioHeader);
            audioNotice = Theme.Label("", 12, Theme.Muted);
            audioNotice.TextWrapping = TextWrapping.Wrap;
            mixerPage.Children.Add(audioNotice);
            audioList = new UniformGrid { Columns = 1 };
            audioScroll = new ScrollViewer
            {
                Content = audioList, MaxHeight = 250, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
            };
            mixerPage.Children.Add(audioScroll);

            mediaSection = new StackPanel();
            mediaSection.Children.Add(SectionLabel("Сейчас в медиа"));
            mediaMessage = Theme.Label("", 12, Theme.Muted);
            mediaMessage.Margin = new Thickness(0, 3, 0, 2);
            mediaSection.Children.Add(mediaMessage);
            mediaList = new StackPanel();
            mediaSection.Children.Add(new ScrollViewer
            {
                Content = mediaList, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
            });
            mixerPage.Children.Add(mediaSection);
            settingsScroll = new ScrollViewer
            {
                Visibility = Visibility.Collapsed, MaxHeight = 340, Focusable = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            body.Children.Add(settingsScroll);

            handle = new WindowInteropHelper(this).EnsureHandle();
            HwndSource.FromHwnd(handle).AddHook(WindowMessage);
            long style = Native.GetWindowLongPtr(handle, -20).ToInt64();
            Native.SetWindowLongPtr(handle, -20, new IntPtr(style | 0x08000000 | 0x80));
            grip.MouseLeftButtonDown += StartDrag;
            grip.MouseMove += (_, __) => MoveDrag();
            grip.MouseLeftButtonUp += (_, __) => StopDrag();
            grip.LostMouseCapture += (_, __) => StopDrag();
            SizeChanged += (_, __) => QueuePosition();
            Closing += (_, args) =>
            {
                if (Application.Current.ShutdownMode == ShutdownMode.OnExplicitShutdown && !quitting)
                {
                    args.Cancel = true;
                    ClosePanel();
                }
            };

            noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            noticeTimer.Tick += (_, __) => { noticeTimer.Stop(); UpdateHint(); };
            mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1250) };
            mediaTimer.Tick += async (_, __) => await RefreshMedia();
            try
            {
                keyboard = new KeyboardShortcuts(preferences,
                    app => Dispatcher.BeginInvoke(new Action(() => InvokeShortcut(app))), () => IsVisible,
                    key => Dispatcher.BeginInvoke(new Action(() => NavigatePanel(key))));
            }
            catch (System.ComponentModel.Win32Exception) { }
            mixer = new AudioMixer(preferences.History, (rows, error) =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => UpdateAudio(rows, error)));
            });

            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть микшер", null, (_, __) => Open());
            menu.Items.Add("Настройки", null, (_, __) => OpenSettings(null));
            menu.Items.Add("Расширение для VK и YouTube…", null, (_, __) => ExtensionFiles.Show(media.Bridge));
            menu.Items.Add("Выход", null, (_, __) => { quitting = true; Application.Current.Shutdown(); });
            tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "Микшер звука 2.5", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (_, __) => TogglePanel();
            ApplyMediaVisibility();
            UpdateHint();
            DrawAudio();
        }

        private bool quitting;

        internal void OpenBrowserSetup() => ExtensionFiles.Show(media.Bridge);

        public void Open()
        {
            if (IsVisible) return;
            headline = Headlines.Pick(headlineRandom, headline);
            heading.Text = headline;
            var foreground = Native.GetForegroundWindow();
            monitor = SavedMonitor() ?? Forms.Screen.FromHandle(foreground);
            ApplyMonitorSize();
            Position();
            Show();
            Position();
            QueuePosition();
            DrawAudio();
            if (preferences.ShowMedia)
            {
                mediaTimer.Start();
                _ = RefreshMedia();
            }
        }

        private void TogglePanel() { if (IsVisible) ClosePanel(); else Open(); }
        private void ClosePanel()
        {
            StopDrag();
            CloseSettings();
            mediaTimer.Stop();
            Hide();
            HighlightSelection(-1, false);
        }

        private void InvokeShortcut(string app)
        {
            if (app == null) TogglePanel();
            else if (app.Length == 0)
            {
                if (settings != null) CloseSettings();
                else ClosePanel();
            }
            else
            {
                var target = preferences.Mutes.FirstOrDefault(b => StringComparer.OrdinalIgnoreCase.Equals(b.App, app));
                if (target != null) mixer.ToggleMute(target.App, target.Name, Report);
            }
        }

        private void NavigatePanel(int key)
        {
            if (!IsVisible) return;
            int count = recent.Length + (preferences.ShowMedia ? displayedMedia.Length : 0);
            if (count == 0) return;
            int index = Math.Min(keyboardSelection, count - 1);
            if (key == 38) index = index < 0 ? count - 1 : (index + count - 1) % count;
            else if (key == 40) index = (index + 1) % count;
            else if (index < 0) index = 0;
            HighlightSelection(index, true);
            if (index < recent.Length)
            {
                var row = recent[index];
                if (key == 77) mixer.ToggleMute(row.Id, row.Name, Report);
                else if (row.Available && (key == 37 || key == 39))
                    strips[row.Id].Adjust(key == 37 ? -5 : 5);
            }
            else
            {
                var mediaCard = displayedMedia[index - recent.Length];
                if (mediaCard.Browser != null)
                {
                    if (key == 77) mixer.ToggleMute(mediaCard.Browser.Id, mediaCard.App, Report);
                    else if (key == 37 || key == 39) browserStrips[mediaCard.Browser.Id].Adjust(key == 37 ? -5 : 5);
                }
                else if (key == 32 || key == 78) _ = MediaCommand(mediaCard, key == 78);
            }
        }

        private void HighlightSelection(int index, bool scroll)
        {
            keyboardSelection = index;
            int offset = 0;
            foreach (var row in audioList.Children.OfType<Border>().Concat(mediaList.Children.OfType<Border>()))
            {
                bool selected = offset++ == index;
                row.Background = selected ? Theme.Selected : Theme.CardColor;
                if (selected && scroll) row.BringIntoView();
            }
        }

        private void ApplyMonitorSize()
        {
            double scale = Native.ScaleFor(monitor.Bounds);
            double width = monitor.WorkingArea.Width / scale;
            double height = monitor.WorkingArea.Height / scale;
            double available = Math.Max(280, width - 32);
            int columns = Math.Min(preferences.Columns, Math.Max(1, (int)(available / 300)));
            Width = Math.Min(560 + (columns - 1) * 345, available);
            audioList.Columns = columns;
            audioScroll.MaxHeight = Math.Min(236, Math.Max(70, (height - 180) * 0.43));
            settingsScroll.MaxHeight = Math.Min(380, Math.Max(115, height * 0.55));
            ((ScrollViewer)mediaList.Parent).MaxHeight = Math.Min(160, Math.Max(55, (height - 180) * 0.34));
        }

        private void Position()
        {
            if (monitor == null || dragOffset.HasValue) return;
            var area = monitor.WorkingArea;
            double scale = Native.ScaleFor(monitor.Bounds);
            int width = (int)Math.Ceiling(Width * scale);
            int height = (int)Math.Ceiling((ActualHeight > 0 ? ActualHeight : 175) * scale);
            var stored = preferences.Position;
            bool useSaved = stored?.Monitor == monitor.DeviceName;
            int x = useSaved ? Place(area.Left, area.Width, width, stored.X) : area.Left + Math.Max(0, area.Width - width) / 2;
            int y = useSaved ? Place(area.Top, area.Height, height, stored.Y) : Math.Max(area.Top, area.Bottom - height - (int)(15 * scale));
            Native.SetWindowPos(handle, new IntPtr(-1), x, y, width, height, 0x0010 | 0x0200);
        }

        private static int Place(int start, int area, int size, double fraction) =>
            start + (int)Math.Round(Math.Max(0, area - size) * Math.Max(0, Math.Min(1, fraction)));

        private Forms.Screen SavedMonitor() => Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == preferences.Position?.Monitor);

        private void StartDrag(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                ResetPosition();
                e.Handled = true;
                return;
            }
            if (!Native.GetCursorPos(out var cursor) || !Native.GetWindowRect(handle, out var rect) || !grip.CaptureMouse()) return;
            dragStart = cursor;
            dragOffset = new System.Drawing.Point(cursor.X - rect.Left, cursor.Y - rect.Top);
            e.Handled = true;
        }

        private void MoveDrag()
        {
            if (!dragOffset.HasValue || !Native.GetCursorPos(out var cursor)) return;
            if (dragStart.HasValue && Math.Abs(cursor.X - dragStart.Value.X) < 4 && Math.Abs(cursor.Y - dragStart.Value.Y) < 4)
                return;
            dragStart = null;
            var offset = dragOffset.Value;
            Native.SetWindowPos(handle, new IntPtr(-1), cursor.X - offset.X, cursor.Y - offset.Y, 0, 0, 0x0010 | 0x0001 | 0x0200);
        }

        private void StopDrag()
        {
            if (!dragOffset.HasValue) return;
            dragOffset = null;
            if (grip.IsMouseCaptured) grip.ReleaseMouseCapture();
            if (dragStart.HasValue)
            {
                dragStart = null;
                return;
            }
            if (!Native.GetWindowRect(handle, out var rect)) return;
            monitor = Native.GetCursorPos(out var cursor) ? Forms.Screen.FromPoint(cursor) : Forms.Screen.FromHandle(handle);
            var area = monitor.WorkingArea;
            var updated = preferences.Copy();
            updated.Position = new PanelPosition
            {
                Monitor = monitor.DeviceName,
                X = Fraction(rect.Left - area.Left, area.Width - (rect.Right - rect.Left)),
                Y = Fraction(rect.Top - area.Top, area.Height - (rect.Bottom - rect.Top))
            };
            if (SavePreferences(updated) != null) preferences.Position = updated.Position;
            ApplyMonitorSize();
            QueuePosition();
        }

        private void ResetPosition()
        {
            var updated = preferences.Copy();
            updated.Position = null;
            if (SavePreferences(updated) != null) return;
            monitor = Forms.Screen.FromHandle(Native.GetForegroundWindow());
            ApplyMonitorSize();
            Position();
            QueuePosition();
        }

        private static double Fraction(int distance, int range) => range > 0 ? Math.Max(0, Math.Min(1, distance / (double)range)) : 0;

        private void QueuePosition()
        {
            if (!IsVisible || positionQueued) return;
            positionQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                positionQueued = false;
                if (IsVisible) Position();
            }));
        }

        private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x21)
            {
                handled = true;
                return new IntPtr(3);
            }
            if (message == Native.ShowBrowserSetup)
            {
                handled = true;
                Dispatcher.BeginInvoke(new Action(OpenBrowserSetup));
            }
            if (message == Native.ShowMixer)
            {
                handled = true;
                Dispatcher.BeginInvoke(new Action(Open));
            }
            if (message == Native.GetVersion)
            {
                handled = true;
                return new IntPtr(Native.Version);
            }
            return IntPtr.Zero;
        }

        private static TextBlock SectionLabel(string value)
        {
            var text = Theme.Label(value, 12, Theme.Muted, true);
            text.Margin = new Thickness(0, 14, 0, 5);
            return text;
        }

        private void UpdateHint()
        {
            hint.Text = keyboard == null ? "Горячие клавиши недоступны · открытие из трея"
                : settings != null ? "Сочетания клавиш и история звука"
                : KeyboardShortcuts.Describe(preferences.Overlay) + " · ↑↓ выбор   ←→ громкость";
            hint.Foreground = Theme.Muted;
        }

        private void Report(string message)
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() => Report(message)));
                return;
            }
            hint.Text = message;
            hint.Foreground = Theme.Accent;
            noticeTimer.Stop();
            noticeTimer.Start();
        }

        private void UpdateAudio(MixerRow[] rows, string error)
        {
            this.rows = rows;
            audioError = error;
            if (!IsVisible) return;
            if (settings != null) settings.SetApps(rows);
            else
            {
                DrawAudio();
                if (preferences.ShowMedia) DrawMedia(MediaShelf.VisibleCards(systemMedia, rows), mediaError);
            }
        }

        private void DrawAudio()
        {
            recent = preferences.RecentOnly ? rows.Where(row => row.IsRecent).ToArray() : rows;
            audioState.Text = "Громкость приложений" + (recent.Length == 0 ? "" : " · " + recent.Length);
            filterButton.Content = preferences.RecentOnly ? "За " + preferences.History + " мин" : "Все приложения";
            filterButton.Background = preferences.RecentOnly ? Theme.Selected : Theme.Control;
            audioNotice.Visibility = recent.Length == 0 || audioError != null ? Visibility.Visible : Visibility.Collapsed;
            audioNotice.Text = audioError != null ? "Windows не вернула список аудиосессий. Повторяем подключение…"
                : preferences.RecentOnly ? "За последние " + preferences.History + " мин звук не обнаружен."
                : "Запусти звук в приложении, чтобы появился его ползунок.";
            audioNotice.ToolTip = audioError == null ? null : "Windows Core Audio · 0x" + audioError;
            var ids = recent.Select(r => r.Id).ToArray();
            if (!strips.Keys.SequenceEqual(ids, StringComparer.OrdinalIgnoreCase))
            {
                var next = new List<AudioStrip>();
                foreach (var row in recent)
                    next.Add(strips.TryGetValue(row.Id, out var strip) ? strip : new AudioStrip(row, mixer, Report, OpenSettings));
                audioList.Children.Clear();
                strips.Clear();
                foreach (var strip in next)
                {
                    strips.Add(strip.Id, strip);
                    audioList.Children.Add(strip.View);
                }
                HighlightSelection(keyboardSelection, false);
            }
            foreach (var row in recent) strips[row.Id].Update(row, FindMuteBinding(row.Id));
        }

        private void ToggleFilter()
        {
            var updated = preferences.Copy();
            updated.RecentOnly = !updated.RecentOnly;
            SavePreferences(updated);
        }

        private void ToggleMedia()
        {
            var updated = preferences.Copy();
            updated.ShowMedia = !updated.ShowMedia;
            SavePreferences(updated);
        }

        private void ApplyMediaVisibility()
        {
            mediaSection.Visibility = preferences.ShowMedia ? Visibility.Visible : Visibility.Collapsed;
            mediaToggle.Background = preferences.ShowMedia ? Theme.Selected : Theme.Control;
            if (!preferences.ShowMedia || settings != null) mediaTimer.Stop();
            else if (IsVisible)
            {
                mediaTimer.Start();
                _ = RefreshMedia();
            }
        }

        private async Task RefreshMedia(bool force = false)
        {
            if (!IsVisible || !preferences.ShowMedia || settings != null) return;
            if (updatingMedia)
            {
                mediaRefreshPending |= force;
                return;
            }
            updatingMedia = true;
            try
            {
                var cards = await media.Refresh(rows);
                if (!Dispatcher.HasShutdownStarted)
                {
                    systemMedia = cards;
                    if (IsVisible && preferences.ShowMedia && settings == null)
                        DrawMedia(MediaShelf.VisibleCards(cards, rows), null);
                }
            }
            catch (Exception ex) when (MediaShelf.IsMediaFailure(ex))
            {
                if (!Dispatcher.HasShutdownStarted && IsVisible && preferences.ShowMedia && settings == null)
                    DrawMedia(MediaShelf.VisibleCards(systemMedia, rows), "Медиасессии недоступны · " + ex.HResult.ToString("X8"));
            }
            finally
            {
                updatingMedia = false;
                if (mediaRefreshPending)
                {
                    mediaRefreshPending = false;
                    _ = RefreshMedia();
                }
            }
        }

        private void DrawMedia(MediaCard[] cards, string error)
        {
            mediaMessage.Text = error ?? "Плееры и видео появятся здесь при воспроизведении";
            mediaMessage.Visibility = cards.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            bool identical = error == mediaError && cards.Length == displayedMedia.Length &&
                cards.Zip(displayedMedia, SameMedia).All(equal => equal);
            displayedMedia = cards;
            if (identical)
            {
                foreach (var card in cards.Where(item => item.Browser != null))
                    browserStrips[card.Browser.Id].Update(card.Browser, FindMuteBinding(card.Browser.Id));
                return;
            }
            mediaError = error;
            mediaList.Children.Clear();
            browserStrips.Clear();
            foreach (var card in cards)
            {
                if (card.Browser != null)
                {
                    var strip = new AudioStrip(card.Browser, mixer, Report, OpenSettings, card.App);
                    strip.View.ToolTip = "Громкость браузера · управление воспроизведением недоступно через Windows";
                    strip.Update(card.Browser, FindMuteBinding(card.Browser.Id));
                    browserStrips.Add(card.Browser.Id, strip);
                    if (card.App == "Яндекс Браузер" || card.App == "Google Chrome" || card.App == "Opera")
                    {
                        var line = new DockPanel();
                        var connect = Theme.Button("VK / YouTube", () => ExtensionFiles.Show(media.Bridge, card.App),
                            "Подключить плеер браузера и проверить связь");
                        DockPanel.SetDock(connect, Dock.Right);
                        line.Children.Add(connect);
                        line.Children.Add(strip.View);
                        mediaList.Children.Add(line);
                    }
                    else mediaList.Children.Add(strip.View);
                    continue;
                }
                var row = new DockPanel { LastChildFill = true };
                int cardIndex = mediaList.Children.Count;
                var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(controls, Dock.Right);
                var play = Theme.Button(card.Playing ? "Ⅱ" : "▶", async () => await MediaCommand(displayedMedia[cardIndex], false),
                    card.Playing ? "Пауза · " + card.Title : "Воспроизвести · " + card.Title);
                play.IsEnabled = card.CanPlayPause;
                controls.Children.Add(play);
                var next = Theme.Button("⏭", async () => await MediaCommand(displayedMedia[cardIndex], true), "Далее · " + card.Title);
                next.IsEnabled = card.CanNext;
                controls.Children.Add(next);
                row.Children.Add(controls);
                var art = new Border
                {
                    Width = 36, Height = 36, CornerRadius = new CornerRadius(6), Background = Theme.Selected,
                    Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center
                };
                if (card.Art != null) art.Background = new ImageBrush(card.Art) { Stretch = Stretch.UniformToFill };
                else
                {
                    var symbol = Theme.Label("♫", 17, Theme.Accent);
                    symbol.HorizontalAlignment = HorizontalAlignment.Center;
                    symbol.VerticalAlignment = VerticalAlignment.Center;
                    art.Child = symbol;
                }
                DockPanel.SetDock(art, Dock.Left);
                row.Children.Add(art);
                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var title = Theme.Label(card.Title, 13, Theme.Text, true);
                title.ToolTip = card.Title;
                labels.Children.Add(title);
                labels.Children.Add(Theme.Label(string.IsNullOrWhiteSpace(card.Artist) ? card.App : card.App + " · " + card.Artist, 11, Theme.Muted));
                row.Children.Add(labels);
                mediaList.Children.Add(Theme.Card(row));
            }
            HighlightSelection(keyboardSelection, false);
        }

        private static bool SameMedia(MediaCard a, MediaCard b) =>
            a.Browser?.Id == b.Browser?.Id && a.Title == b.Title && a.Artist == b.Artist &&
            a.App == b.App && a.Playing == b.Playing && a.CanPlayPause == b.CanPlayPause && a.CanNext == b.CanNext && a.Art == b.Art;

        private MuteBinding FindMuteBinding(string id) =>
            preferences.Mutes.FirstOrDefault(b => StringComparer.OrdinalIgnoreCase.Equals(b.App, id));

        private async Task MediaCommand(MediaCard card, bool next)
        {
            if (!await MediaShelf.Send(card, next)) Report("Источник не выполнил команду");
            await RefreshMedia(true);
        }

        private void OpenSettings(string app)
        {
            Open();
            if (settings == null)
            {
                settings = new SettingsPanel(preferences.Copy(), keyboard, updated =>
                {
                    updated.Position = preferences.Position;
                    if (SavePreferences(updated) == null) CloseSettings();
                    else settings.SetStatus("Не удалось сохранить настройки Windows.");
                }, shortcuts =>
                {
                    var updated = preferences.Copy();
                    updated.Overlay = shortcuts.Overlay;
                    updated.Mutes = shortcuts.Mutes;
                    return SavePreferences(updated);
                }, () => ExtensionFiles.Show(media.Bridge));
                settingsScroll.Content = settings;
                settingsScroll.ScrollToTop();
                settingsScroll.Visibility = Visibility.Visible;
                mixerPage.Visibility = Visibility.Collapsed;
                back.Visibility = Visibility.Visible;
                gear.Visibility = mediaToggle.Visibility = Visibility.Collapsed;
                heading.Text = "Настройки";
                if (keyboard != null) keyboard.Editing = true;
                mediaTimer.Stop();
                UpdateHint();
            }
            settings.SetApps(rows);
            settings.SelectApp(app);
        }

        private void CloseSettings()
        {
            if (settings == null) return;
            keyboard?.CancelRecording();
            if (keyboard != null) keyboard.Editing = false;
            settingsScroll.Content = null;
            settingsScroll.Visibility = back.Visibility = Visibility.Collapsed;
            mixerPage.Visibility = gear.Visibility = mediaToggle.Visibility = Visibility.Visible;
            heading.Text = headline;
            settings = null;
            ApplyMediaVisibility();
            DrawAudio();
            UpdateHint();
        }

        private string SavePreferences(Preferences updated)
        {
            try { updated.Save(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                const string message = "Не удалось сохранить настройки Windows";
                Report(message);
                return message;
            }
            preferences = updated;
            if (monitor != null) ApplyMonitorSize();
            if (keyboard != null) keyboard.Settings = updated;
            mixer.SetHistory(updated.History);
            ApplyMediaVisibility();
            UpdateHint();
            if (IsVisible && settings == null) DrawAudio();
            return null;
        }

        public void Release()
        {
            mediaTimer.Stop();
            noticeTimer.Stop();
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            keyboard?.Dispose();
            media.Dispose();
            mixer.Dispose();
        }
    }

    internal sealed class AudioStrip
    {
        public string Id { get; }
        public Border View { get; }
        private readonly TextBlock name, level, meter;
        private readonly Slider slider;
        private readonly Button mute, shortcut;
        private bool updating;
        private int pendingVolume = -1;
        private DateTime pendingUntil;

        public AudioStrip(MixerRow row, AudioMixer mixer, Action<string> feedback, Action<string> settings, string displayName = null)
        {
            Id = row.Id;
            var layout = new Grid();
            foreach (double width in new[] { 10d, -1d, -2d, 36d, 48d, 29d })
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = width < 0 ? new GridLength(-width, GridUnitType.Star) : new GridLength(width) });
            meter = Theme.Label("●", 8, Theme.Muted);
            name = Theme.Label(displayName ?? row.Name, 12, Theme.Text, true);
            name.Margin = new Thickness(5, 0, 8, 0);
            name.ToolTip = row.Name;
            slider = new Slider
            {
                Minimum = 0, Maximum = 100, IsMoveToPointEnabled = true, Focusable = false,
                VerticalAlignment = VerticalAlignment.Center, Template = Theme.SliderTemplate, MinHeight = 24
            };
            System.Windows.Automation.AutomationProperties.SetName(slider, "Громкость · " + row.Name);
            slider.ValueChanged += (_, __) =>
            {
                if (updating) return;
                pendingVolume = (int)Math.Round(slider.Value);
                pendingUntil = DateTime.UtcNow.AddMilliseconds(700);
                level.Text = pendingVolume + "%";
                mixer.SetVolume(Id, pendingVolume / 100f);
            };
            slider.PreviewMouseWheel += (_, e) =>
            {
                if (slider.IsEnabled) slider.Value = Math.Max(0, Math.Min(100, slider.Value + Math.Sign(e.Delta) * 5));
                e.Handled = true;
            };
            level = Theme.Label("", 11, Theme.Muted);
            level.HorizontalAlignment = HorizontalAlignment.Right;
            level.Margin = new Thickness(0, 0, 5, 0);
            mute = Theme.Button("Мут", () => mixer.ToggleMute(Id, row.Name, feedback), "Включить или выключить звук · " + row.Name);
            shortcut = Theme.Button("⌨", () => settings(Id), "Назначить клавиши мута · " + row.Name);
            var widgets = new UIElement[] { meter, name, slider, level, mute, shortcut };
            for (int i = 0; i < widgets.Length; i++)
            {
                Grid.SetColumn(widgets[i], i);
                layout.Children.Add(widgets[i]);
            }
            View = Theme.Card(layout);
            View.Margin = new Thickness(0, 0, 4, 4);
        }

        public void Update(MixerRow row, MuteBinding binding)
        {
            meter.Foreground = row.Peak > 0.001f ? Theme.Accent : Theme.Muted;
            name.Foreground = row.Available ? Theme.Text : Theme.Muted;
            slider.IsEnabled = row.Available;
            slider.ToolTip = row.Available ? null : "Аудиосессия завершена";
            mute.Content = row.Muted ? "Вкл." : "Мут";
            mute.Background = row.Muted ? Theme.Selected : Theme.Control;
            shortcut.Background = binding == null ? Theme.Control : Theme.Selected;
            shortcut.ToolTip = binding == null ? "Назначить клавиши мута · " + row.Name : KeyboardShortcuts.Describe(binding.Keys);
            int volume = (int)Math.Round(row.Volume * 100);
            if (slider.IsMouseCaptureWithin || (pendingVolume >= 0 && volume != pendingVolume && DateTime.UtcNow < pendingUntil)) return;
            pendingVolume = -1;
            updating = true;
            slider.Value = volume;
            level.Text = volume + "%";
            updating = false;
        }

        public void Adjust(int change) => slider.Value = Math.Max(0, Math.Min(100, slider.Value + change));
    }

    internal static class Theme
    {
        public static readonly Brush Surface = ColorOf("#171822");
        public static readonly Brush CardColor = ColorOf("#232538");
        public static readonly Brush Control = ColorOf("#303248");
        public static readonly Brush Selected = ColorOf("#464477");
        public static readonly Brush Line = ColorOf("#41445D");
        public static readonly Brush Text = ColorOf("#F6F5FF");
        public static readonly Brush Muted = ColorOf("#B6B8D0");
        public static readonly Brush Accent = ColorOf("#C9F572");

        private static Brush ColorOf(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        public static TextBlock Label(string value, double size, Brush color, bool bold = false) => new TextBlock
        {
            Text = value, FontSize = size, Foreground = color, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
        };

        public static Border Card(UIElement contents) => new Border
        {
            Child = contents, Background = CardColor, CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 0, 4), Padding = new Thickness(8, 5, 7, 5)
        };

        public static Button Button(string caption, Action click, string tooltip = null)
        {
            var button = new Button
            {
                Content = caption, Background = Control, Foreground = Text, Template = ButtonTemplate,
                MinWidth = 28, Height = 28, Margin = new Thickness(3, 0, 0, 0), Padding = new Thickness(5, 0, 5, 0),
                Cursor = System.Windows.Input.Cursors.Hand, ToolTip = tooltip, FontSize = 12, Focusable = false
            };
            if (tooltip != null) System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
            button.Click += (_, __) => click();
            return button;
        }

        private static readonly ControlTemplate ButtonTemplate = (ControlTemplate)XamlReader.Parse(@"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>
  <Border x:Name='surface' Background='{TemplateBinding Background}' CornerRadius='6' Padding='{TemplateBinding Padding}'>
    <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center' />
  </Border>
  <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='surface' Property='Background' Value='#514D81'/></Trigger>
    <Trigger Property='IsPressed' Value='True'><Setter TargetName='surface' Property='Background' Value='#625C98'/></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter TargetName='surface' Property='Opacity' Value='0.35'/></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='surface' Property='BorderBrush' Value='#C9F572'/><Setter TargetName='surface' Property='BorderThickness' Value='1'/></Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>");

        public static readonly ControlTemplate SliderTemplate = (ControlTemplate)XamlReader.Parse(@"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Slider'>
  <Grid Background='Transparent'>
    <Border Height='5' CornerRadius='2' Background='#41445D' />
    <Track x:Name='PART_Track' Focusable='False'>
      <Track.DecreaseRepeatButton>
        <RepeatButton Command='Slider.DecreaseLarge' Focusable='False'>
          <RepeatButton.Template><ControlTemplate TargetType='RepeatButton'>
            <Grid Background='Transparent'><Border Height='5' Background='#C9F572' CornerRadius='2'/></Grid>
          </ControlTemplate></RepeatButton.Template>
        </RepeatButton>
      </Track.DecreaseRepeatButton>
      <Track.Thumb>
        <Thumb Width='12' Height='12' Focusable='False'>
          <Thumb.Template><ControlTemplate TargetType='Thumb'><Ellipse Fill='#F6F5FF'/></ControlTemplate></Thumb.Template>
        </Thumb>
      </Track.Thumb>
      <Track.IncreaseRepeatButton>
        <RepeatButton Command='Slider.IncreaseLarge' Focusable='False'>
          <RepeatButton.Template><ControlTemplate TargetType='RepeatButton'><Grid Background='Transparent'/></ControlTemplate></RepeatButton.Template>
        </RepeatButton>
      </Track.IncreaseRepeatButton>
    </Track>
  </Grid>
  <ControlTemplate.Triggers><Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger></ControlTemplate.Triggers>
</ControlTemplate>");
    }

    internal static class Native
    {
        internal const int Version = 9;
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        internal const int ShowMixer = 0x8001;
        internal const int GetVersion = 0x8002;
        internal const int ShowBrowserSetup = 0x8003;
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindow(string className, string title);
        [DllImport("user32.dll")] internal static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] internal static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr wParam,
            IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] internal static extern bool GetCursorPos(out System.Drawing.Point cursor);
        internal static IntPtr GetWindowLongPtr(IntPtr hwnd, int index) =>
            IntPtr.Size == 8 ? GetStyle64(hwnd, index) : GetStyle32(hwnd, index);
        internal static IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value) =>
            IntPtr.Size == 8 ? SetStyle64(hwnd, index, value) : SetStyle32(hwnd, index, value);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetStyle64(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetStyle64(IntPtr hwnd, int index, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern IntPtr GetStyle32(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern IntPtr SetStyle32(IntPtr hwnd, int index, IntPtr value);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

        internal static double ScaleFor(System.Drawing.Rectangle bounds)
        {
            var center = new System.Drawing.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var monitor = MonitorFromPoint(center, 2);
            return GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96d : 1;
        }
    }
}
