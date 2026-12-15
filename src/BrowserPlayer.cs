using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Bryabrin
{
    // Resolve only the page's main player. Feed and recommendation buttons are unrelated.
    internal sealed class BrowserPlayer
    {
        private readonly IntPtr window;
        private readonly string host;
        private readonly string title;
        private readonly bool playing;
        private readonly AutomationElement toggle, next;

        private BrowserPlayer(IntPtr window, string host, string title, bool playing,
            AutomationElement toggle, AutomationElement next)
        {
            this.window = window;
            this.host = host;
            this.title = title;
            this.playing = playing;
            this.toggle = toggle;
            this.next = next;
        }

        internal static MediaCard Find(string[] connected)
        {
            MediaCard paused = null;
            foreach (var processName in new[] { "browser", "chrome", "opera" })
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    try
                    {
                        var handle = process.MainWindowHandle;
                        if (handle == IntPtr.Zero) continue;
                        var app = MediaShelf.BrowserName(process.MainModule.FileName);
                        if (app == null || connected.Contains(app)) continue;
                        var player = Read(handle);
                        if (player == null) continue;
                        var card = new MediaCard
                        {
                            App = app, Artist = player.host, Title = player.title, Page = player,
                            Playing = player.playing, CanPlayPause = true, CanNext = player.next != null
                        };
                        if (card.Playing) return card;
                        paused = card;
                    }
                    catch (Exception ex) when (Unavailable(ex)) { }
                }
            }
            return paused;
        }

        internal Task<bool> Send(bool skip) => Task.Run(() =>
        {
            try
            {
                var current = Read(window);
                if (current == null || current.host != host || current.title != title) return false;
                if (!skip && current.playing != playing) return true;
                var button = skip ? current.next : current.toggle;
                if (button == null || !button.Current.IsEnabled ||
                    !button.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern)) return false;
                ((InvokePattern)pattern).Invoke();
                return true;
            }
            catch (Exception ex) when (Unavailable(ex)) { return false; }
        });

        private static BrowserPlayer Read(IntPtr handle)
        {
            var root = AutomationElement.FromHandle(handle);
            var doc = root?.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            if (doc == null || !Uri.TryCreate(doc.GetCurrentPropertyValue(ValuePattern.ValueProperty) as string,
                UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps) return null;
            switch (url.Host)
            {
                case "vk.com": case "vk.ru": case "www.vk.com": case "www.vk.ru":
                    var header = ById(doc, "page_header");
                    if (header == null) return null;
                    var player = header.FindAll(TreeScope.Children, Condition.TrueCondition)
                        .Cast<AutomationElement>().FirstOrDefault(element =>
                            element.Current.ClassName.StartsWith("TopNavigation__player", StringComparison.Ordinal));
                    if (player == null) return null;
                    var buttons = Buttons(player);
                    var toggle = buttons.FirstOrDefault(b => IsPlayback(b.Current.Name));
                    if (toggle == null) return null;
                    var next = buttons.FirstOrDefault(b => Starts(b.Current.Name, "Следующ", "Next"));
                    string title = player.Current.Name;
                    foreach (var button in buttons)
                    {
                        var caption = button.Current.Name;
                        if (string.IsNullOrEmpty(caption)) continue;
                        int marker = title.IndexOf(caption, StringComparison.Ordinal);
                        if (marker > 0) title = title.Substring(0, marker).Trim();
                    }
                    if (string.IsNullOrWhiteSpace(title)) return null;
                    return new BrowserPlayer(handle, "VK", title, IsPause(toggle.Current.Name), toggle, next);
                case "youtube.com": case "www.youtube.com":
                    if (url.AbsolutePath != "/watch" && !url.AbsolutePath.StartsWith("/live/")) return null;
                    var movie = ById(doc, "movie_player");
                    if (movie == null) return null;
                    var controls = Buttons(movie);
                    var play = controls.FirstOrDefault(b => b.Current.ClassName.Contains("ytp-play-button") && IsPlayback(b.Current.Name))
                        ?? controls.FirstOrDefault(b => IsPlayback(b.Current.Name) && b.Current.Name.EndsWith("(k)", StringComparison.OrdinalIgnoreCase));
                    if (play == null) return null;
                    var forward = controls.FirstOrDefault(b => b.Current.ClassName.Contains("ytp-next-button"));
                    return new BrowserPlayer(handle, "YouTube", doc.Current.Name, IsPause(play.Current.Name), play, forward);
                default: return null;
            }
        }

        private static AutomationElement ById(AutomationElement parent, string id) =>
            parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));

        private static List<AutomationElement> Buttons(AutomationElement parent) =>
            parent.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().ToList();

        private static bool Starts(string value, params string[] prefixes) =>
            prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        private static bool IsPause(string text) => Starts(text, "Пауза", "Приостанов", "Остановить", "Pause");
        private static bool IsPlayback(string text) => IsPause(text) || Starts(text, "Воспроиз", "Слушать", "Продолжить", "Смотреть", "Запустить", "Play");
        private static bool Unavailable(Exception ex) => ex is ElementNotAvailableException || ex is ElementNotEnabledException
            || ex is COMException || ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException
            || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception || ex is NotSupportedException;
    }
}
