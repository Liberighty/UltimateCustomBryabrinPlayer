using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Bryabrin
{
    internal static class ExtensionFiles
    {
        private static readonly string[] Names = { "manifest.json", "player.js", "worker.js" };

        internal static void Extract(string directory)
        {
            Directory.CreateDirectory(directory);
            foreach (var name in Names)
            {
                var path = Path.Combine(directory, name);
                using (var original = typeof(ExtensionFiles).Assembly.GetManifestResourceStream("BrowserExtension." + name))
                using (var buffer = new MemoryStream())
                {
                    if (original == null) throw new IOException("Ресурс не найден — " + name);
                    original.CopyTo(buffer);
                    var data = buffer.ToArray();
                    if (File.Exists(path))
                    {
                        if (File.ReadAllBytes(path).SequenceEqual(data)) continue;
                        throw new IOException("Файл изменён. Сохрани свою копию и переименуй его перед повторной распаковкой.\n" + path);
                    }
                    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                        output.Write(data, 0, data.Length);
                }
            }
        }

        private static ExtensionSetup setup;

        internal static void Show(BrowserBridge bridge, string app = null)
        {
            if (setup != null)
            {
                setup.WindowState = WindowState.Normal;
                setup.SelectApp(app);
                setup.Activate();
                return;
            }
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "UltimateCustomBryabrinPlayer", "BrowserExtension", "2.5.0");
                Extract(folder);
                setup = new ExtensionSetup(folder, bridge);
                setup.SelectApp(app);
                setup.Closed += (_, __) => setup = null;
                setup.Show();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
            {
                MessageBox.Show(ex.Message, "Брябрин · VK и YouTube", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    internal sealed class ExtensionSetup : Window
    {
        private static readonly string[] Apps = { "Яндекс Браузер", "Google Chrome", "Opera" };
        private static readonly string[] Addresses = { "browser://extensions/", "chrome://extensions/", "opera://extensions/" };
        private static readonly string[] Executables = { "browser.exe", "chrome.exe", "opera.exe" };
        private readonly string folder;
        private readonly BrowserBridge bridge;
        private readonly Button[] choices = new Button[3];
        private readonly TextBlock status = Text("", 13, true);
        private readonly TextBlock address = Text("", 13);
        private readonly TextBlock notice = Text("", 12);
        private int selected;

        public ExtensionSetup(string folder, BrowserBridge bridge)
        {
            this.folder = folder;
            this.bridge = bridge;
            Title = "Брябрин · VK и YouTube";
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            SizeToContent = SizeToContent.Height;
            Width = Math.Min(500, SystemParameters.WorkArea.Width);
            MaxHeight = SystemParameters.WorkArea.Height;
            ResizeMode = ResizeMode.CanMinimize;
            Background = Theme.Surface;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
            var body = new StackPanel { Margin = new Thickness(18, 12, 18, 14) };
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            body.Children.Add(Text("Подключить VK и YouTube", 20, true));
            var tabs = new UniformGrid { Rows = 1, Margin = new Thickness(0, 6, 0, 8) };
            for (int i = 0; i < Apps.Length; i++)
            {
                var current = i;
                choices[i] = ActionButton(Apps[i], () => SelectBrowser(current));
                tabs.Children.Add(choices[i]);
            }
            body.Children.Add(tabs);
            body.Children.Add(Theme.Card(status));
            body.Children.Add(Text("1   Открой страницу расширений", 14, true));
            body.Children.Add(address);
            body.Children.Add(Pair("Открыть в браузере ↗", Launch, "Копировать адрес", () => Copy(Addresses[selected], "Адрес скопирован. Вставь его в адресную строку браузера.")));
            body.Children.Add(Text("2   Включи режим разработчика", 14, true));
            body.Children.Add(Text("Нажми «Загрузить распакованное расширение» и вставь путь к этой папке. Файлы уже распакованы из EXE.", 13));
            var path = Text(folder, 12);
            path.Foreground = Theme.Accent;
            body.Children.Add(Theme.Card(path));
            body.Children.Add(Pair("Копировать путь", () => Copy(folder, "Путь скопирован. Вставь его в поле «Папка» при загрузке."), "Открыть папку ↗", () => Run(folder, null)));
            body.Children.Add(Text("3   Обнови вкладку VK или YouTube", 14, true));
            body.Children.Add(Text("Запусти трек или видео. Статус сверху обновится автоматически. В микшере включи «Медиа».", 13));
            notice.Foreground = Theme.Accent;
            body.Children.Add(notice);
            SelectBrowser(Math.Max(0, Array.FindIndex(Apps, app => bridge.Status(app) != null)));
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, __) => RefreshStatus();
            timer.Start();
            Closed += (_, __) => timer.Stop();
            PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); };
        }

        private static TextBlock Text(string text, double size, bool bold = false)
        {
            var label = Theme.Label(text, size, bold ? Theme.Text : Theme.Muted, bold);
            label.TextWrapping = TextWrapping.Wrap;
            label.TextTrimming = TextTrimming.None;
            label.Margin = new Thickness(2, bold ? 8 : 4, 2, 6);
            return label;
        }

        private static Button ActionButton(string caption, Action handler)
        {
            var button = Theme.Button(caption, handler);
            button.Focusable = true;
            button.Height = 32;
            return button;
        }

        private static UniformGrid Pair(string primary, Action click, string secondary, Action other)
        {
            var grid = new UniformGrid { Rows = 1, Margin = new Thickness(0, 3, 0, 5) };
            var action = ActionButton(primary, click);
            action.Background = Theme.Selected;
            grid.Children.Add(action);
            grid.Children.Add(ActionButton(secondary, other));
            return grid;
        }

        internal void SelectApp(string app)
        {
            int index = Array.IndexOf(Apps, app);
            if (index >= 0) SelectBrowser(index);
        }

        private void SelectBrowser(int index)
        {
            selected = index;
            for (int i = 0; i < choices.Length; i++)
                choices[i].Background = i == index ? Theme.Selected : Theme.Control;
            address.Text = Addresses[index];
            notice.Text = "";
            RefreshStatus();
        }

        private void RefreshStatus()
        {
            var state = bridge.Status(Apps[selected]);
            status.Foreground = state == null ? Theme.Muted : Theme.Accent;
            status.Text = !bridge.Listening ? "Локальный порт 48923 недоступен. Закрой другую копию микшера и перезапусти эту."
                : state == null ? "Жду данные от вкладки VK или YouTube"
                : state.Browser == null ? "Подключена старая версия. Загрузи папку 2.5.0 и обнови вкладки."
                : state.Idle ? "Связь есть · пока нет активного плеера"
                : state.Site + (state.Playing ? " · играет · " : " · на паузе · ") + state.Title;
        }

        private void Copy(string value, string success)
        {
            try { Clipboard.SetText(value); notice.Text = success; }
            catch (System.Runtime.InteropServices.ExternalException) { notice.Text = "Буфер обмена занят. Попробуй ещё раз."; }
        }

        private void Launch()
        {
            var path = FindBrowser(selected);
            if (path == null)
            {
                Copy(Addresses[selected], "Браузер не найден. Адрес скопирован, вставь его в браузере вручную.");
                return;
            }
            Run(path, Addresses[selected]);
        }

        private void Run(string path, string arguments)
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(path, arguments ?? "") { UseShellExecute = true })) { }
                notice.Text = arguments == null ? "Папка открыта." : "Если страница не открылась, скопируй адрес и вставь его в браузер.";
            }
            catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is UnauthorizedAccessException)
            {
                notice.Text = "Не удалось открыть. Используй кнопку копирования.";
            }
        }

        internal static string FindBrowser(int index)
        {
            var exe = Executables[index];
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using (var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exe))
                    {
                        var registered = (key?.GetValue(null) as string)?.Trim('"');
                        if (!string.IsNullOrEmpty(registered) && Path.IsPathRooted(registered) &&
                            string.Equals(Path.GetFileName(registered), exe, StringComparison.OrdinalIgnoreCase) &&
                            File.Exists(registered)) return registered;
                    }
                }
                catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException ||
                    ex is IOException || ex is ArgumentException) { }
            }
            var subpaths = index == 0 ? new[] { @"Yandex\YandexBrowser\Application\browser.exe" }
                : index == 1 ? new[] { @"Google\Chrome\Application\chrome.exe" }
                : new[] { @"Programs\Opera\opera.exe", @"Opera\opera.exe", @"Programs\Opera GX\opera.exe",
                    @"Opera GX\opera.exe", @"Programs\Opera\launcher.exe", @"Opera\launcher.exe", @"Programs\Opera GX\launcher.exe" };
            foreach (var special in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                var directory = Environment.GetFolderPath(special);
                if (string.IsNullOrEmpty(directory)) continue;
                foreach (var subpath in subpaths)
                {
                    var path = Path.Combine(directory, subpath);
                    if (File.Exists(path)) return path;
                }
            }
            return null;
        }
    }
}
