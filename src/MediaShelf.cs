using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Bryabrin
{
    internal sealed class MediaCard
    {
        public GlobalSystemMediaTransportControlsSession Session;
        public string App, Title, Artist;
        public MixerRow Browser;
        public BrowserPlayer Page;
        public BrowserBridge Bridge;
        public PageState Web;
        public bool Playing, CanPlayPause, CanNext;
        public BitmapSource Art;
    }

    internal sealed class MediaShelf : IDisposable
    {
        public const int Limit = 2;
        private GlobalSystemMediaTransportControlsSessionManager manager;
        private List<MediaCard> cards = new List<MediaCard>();
        private Task<MediaCard> lookup;
        private readonly BrowserBridge bridge = new BrowserBridge();
        private MediaCard lastPage;

        public static MediaCard[] VisibleCards(MediaCard[] system, MixerRow[] audio)
        {
            var browser = audio.Where(row => row.Available && row.IsRecent)
                .OrderByDescending(row => row.Peak > 0.001f)
                .Select(row => new MediaCard { App = BrowserName(row.Id), Browser = row })
                .Where(card => card.App != null && !system.Any(item => item.App == card.App))
                .GroupBy(card => card.App).Select(group => group.First());
            return system.Concat(browser).Take(Limit).ToArray();
        }

        internal BrowserBridge Bridge => bridge;

        public async Task<MediaCard[]> Refresh(MixerRow[] audio = null)
        {
            var current = bridge.Current;
            var connected = current.Where(x => x.Playing || audio == null || !audio.Any(row => row.Available &&
                row.IsRecent && BrowserName(row.Id) == x.App && row.Peak > 0.001f)).Select(x => x.App).ToArray();
            bool native = connected.Length == 0 || (audio != null && audio.Any(row =>
                row.Available && row.IsRecent && BrowserName(row.Id) is string name && !connected.Contains(name)));
            if (native && lookup == null) lookup = Task.Run(() => BrowserPlayer.Find(connected));
            var selected = new List<MediaCard>();
            try { selected = await ReadSystem(); }
            catch (Exception ex) when (IsMediaFailure(ex))
            {
                manager = null;
                if (bridge.Current.Length == 0 && !native) throw;
            }

            if (lookup != null && await Task.WhenAny(lookup, Task.Delay(350)) == lookup)
            {
                var finished = lookup;
                lookup = null;
                lastPage = await finished;
            }
            if (!native) lastPage = null;
            var web = bridge.Current.Select(state => new MediaCard
            {
                App = state.App, Artist = state.Site, Title = state.Title, Playing = state.Playing,
                CanPlayPause = true, CanNext = state.Next, Web = state, Bridge = bridge
            }).ToList();
            if (lastPage != null && native && !connected.Contains(lastPage.App))
            {
                if (lastPage.Playing) web.RemoveAll(c => c.App == lastPage.App && !c.Playing);
                if (!web.Any(c => c.App == lastPage.App)) web.Add(lastPage);
            }
            cards = Merge(selected, web);
            return cards.ToArray();
        }

        internal static List<MediaCard> Merge(List<MediaCard> sessions, List<MediaCard> web)
        {
            // Keep the order stable when pausing one of two visible players.
            var distinct = sessions.Where(s => !web.Any(p => p.App == s.App && (p.Playing || !s.Playing))).ToList();
            distinct.AddRange(web.Where(p => !distinct.Any(s => s.App == p.App)));
            var first = distinct.OrderByDescending(c => c.Playing).Take(Limit).ToList();
            return distinct.Where(first.Contains).ToList();
        }

        private async Task<List<MediaCard>> ReadSystem()
        {
            if (manager == null) manager = await Complete(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
            var list = new List<MediaCard>();
            var sessions = manager.GetSessions().ToList();
            var current = manager.GetCurrentSession();
            if (current != null && !sessions.Any(session => session.SourceAppUserModelId == current.SourceAppUserModelId))
                sessions.Insert(0, current);
            foreach (var session in sessions)
            {
                try
                {
                    var playback = session.GetPlaybackInfo();
                    var controls = playback?.Controls;
                    bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    string app = FriendlySource(session.SourceAppUserModelId);
                    GlobalSystemMediaTransportControlsSessionMediaProperties properties = null;
                    try { properties = await Complete(session.TryGetMediaPropertiesAsync()); }
                    catch (Exception ex) when (IsMediaFailure(ex)) { }
                    var card = new MediaCard
                    {
                        Session = session, App = app, Title = string.IsNullOrWhiteSpace(properties?.Title) ? app : properties.Title,
                        Artist = properties?.Artist, Playing = playing,
                        CanPlayPause = controls != null && (controls.IsPlayPauseToggleEnabled || (playing ? controls.IsPauseEnabled : controls.IsPlayEnabled)),
                        CanNext = controls?.IsNextEnabled == true
                    };
                    var previous = cards.FirstOrDefault(c => c.App == card.App && c.Title == card.Title && c.Artist == card.Artist);
                    card.Art = previous != null ? previous.Art : await ReadArt(properties?.Thumbnail);
                    list.Add(card);
                }
                catch (Exception ex) when (IsMediaFailure(ex)) { }
            }
            return list.OrderByDescending(card => card.Playing).ToList();
        }

        public static async Task<bool> Send(MediaCard card, bool next)
        {
            if (card.Web != null) return await card.Bridge.Send(card.Web, next);
            if (card.Page != null) return await card.Page.Send(next);
            try
            {
                if (next) return await Complete(card.Session.TrySkipNextAsync());
                var playback = card.Session.GetPlaybackInfo();
                if (playback?.Controls == null) return false;
                bool playing = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var controls = playback.Controls;
                if (playing && controls.IsPauseEnabled) return await Complete(card.Session.TryPauseAsync());
                if (!playing && controls.IsPlayEnabled) return await Complete(card.Session.TryPlayAsync());
                if (controls.IsPlayPauseToggleEnabled) return await Complete(card.Session.TryTogglePlayPauseAsync());
                return false;
            }
            catch (Exception ex) when (IsMediaFailure(ex)) { return false; }
        }

        public void Dispose() => bridge.Dispose();

        public static string BrowserName(string id)
        {
            string value = (id ?? "").ToLowerInvariant();
            if (value.Contains("yandexbrowser") || (value.Contains("yandex.") && !value.Contains("yandex.music"))) return "Яндекс Браузер";
            if (value.Contains("chrome")) return "Google Chrome";
            if (value.Contains("firefox")) return "Firefox";
            if (value.Contains("msedge") || value.Contains("microsoftedge")) return "Microsoft Edge";
            if (value.Contains("opera")) return "Opera";
            if (value.Contains("brave")) return "Brave";
            if (value.Contains("vivaldi")) return "Vivaldi";
            return null;
        }

        private static string FriendlySource(string id)
        {
            string value = (id ?? "").ToLowerInvariant();
            if (value.Contains("spotify")) return "Spotify";
            if (value.Contains("yandex.music") || value.Contains("yandexmusic")) return "Яндекс Музыка";
            string browser = BrowserName(id);
            if (browser != null) return browser;
            if (value.Contains("vlc")) return "VLC";
            return string.IsNullOrWhiteSpace(id) ? "Медиа" : Path.GetFileNameWithoutExtension(id.Split('!')[0]);
        }

        private static async Task<BitmapSource> ReadArt(IRandomAccessStreamReference art)
        {
            if (art == null) return null;
            try
            {
                using (var stream = await Complete(art.OpenReadAsync()))
                {
                    if (stream.Size == 0 || stream.Size > 2 * 1024 * 1024) return null;
                    using (var reader = new DataReader(stream))
                    {
                        uint length = await Complete(reader.LoadAsync((uint)stream.Size));
                        var bytes = new byte[length];
                        reader.ReadBytes(bytes);
                        using (var buffer = new MemoryStream(bytes, false))
                        {
                            var bitmap = new BitmapImage();
                            bitmap.BeginInit();
                            bitmap.StreamSource = buffer;
                            bitmap.DecodePixelWidth = 72;
                            bitmap.CacheOption = BitmapCacheOption.OnLoad;
                            bitmap.EndInit();
                            bitmap.Freeze();
                            return bitmap;
                        }
                    }
                }
            }
            catch (Exception ex) when (IsMediaFailure(ex) || ex is NotSupportedException || ex is IOException)
            {
                return null;
            }
        }

        private static async Task<T> Complete<T>(IAsyncOperation<T> operation)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            operation.Completed = (op, status) =>
            {
                try { completion.TrySetResult(op.GetResults()); }
                catch (Exception ex) { completion.TrySetException(ex); }
            };
            if (await Task.WhenAny(completion.Task, Task.Delay(1500)) == completion.Task)
                return await completion.Task;
            operation.Cancel();
            throw new TimeoutException();
        }

        public static bool IsMediaFailure(Exception ex) =>
            ex is System.Runtime.InteropServices.COMException || ex is UnauthorizedAccessException ||
            ex is InvalidOperationException || ex is ArgumentException || ex is OperationCanceledException || ex is TimeoutException;
    }
}
