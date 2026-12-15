using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bryabrin
{
    [DataContract]
    internal sealed class PageState
    {
        [DataMember(Name = "browser")] public string Browser { get; set; }
        [DataMember(Name = "idle")] public bool Idle { get; set; }
        public string App => Browser == "chrome" ? "Google Chrome" : Browser == "opera" ? "Opera" : "Яндекс Браузер";
        public DateTime Updated, Changed;
        [DataMember(Name = "token")] public string Token { get; set; }
        [DataMember(Name = "site")] public string Site { get; set; }
        [DataMember(Name = "title")] public string Title { get; set; }
        [DataMember(Name = "playing")] public bool Playing { get; set; }
        [DataMember(Name = "next")] public bool Next { get; set; }

        public bool SameTrack(PageState other) => other != null && other.App == App && other.Token == Token && other.Title == Title && other.Site == Site;
    }

    // The extension polls a loopback-only endpoint. An unclaimed command expires after two seconds.
    internal sealed class BrowserBridge : IDisposable
    {
        private const int Port = 48923;
        private const string Origin = "chrome-extension://lpmhjedhmppecfkfhcelfmldeliignfa";
        private readonly TcpListener server = new TcpListener(IPAddress.Loopback, Port);
        private readonly object gate = new object();
        private volatile bool closed;
        private readonly Dictionary<string, PageState> sources = new Dictionary<string, PageState>();
        private DateTime expires;
        private string pending, lastCommand, target;
        public bool Listening { get; private set; }
        private TaskCompletionSource<bool> completion;

        public BrowserBridge()
        {
            try
            {
                server.ExclusiveAddressUse = true;
                server.Start(4);
                Listening = true;
                _ = Task.Run(Listen);
            }
            catch (SocketException) { server.Stop(); }
        }

        public PageState[] Current
        {
            get
            {
                lock (gate) return sources.Values.Where(x => !x.Idle && Fresh(x))
                    .OrderByDescending(x => x.Playing).ThenByDescending(x => x.Changed).ToArray();
            }
        }

        private static bool Fresh(PageState state) => DateTime.UtcNow - state.Updated < TimeSpan.FromSeconds(state.Idle ? 12 : 5);

        public PageState Status(string app)
        {
            lock (gate) return sources.TryGetValue(app, out var state) && Fresh(state) ? state : null;
        }

        public async Task<bool> Send(PageState state, bool next)
        {
            var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                var now = Status(state.App);
                if (!state.SameTrack(now) || completion != null || (next && !now.Next)) return false;
                target = state.App;
                pending = next ? "next" : state.Playing ? "pause" : "play";
                completion = request;
                expires = DateTime.UtcNow.AddSeconds(2);
            }
            await Task.WhenAny(request.Task, Task.Delay(3500));
            lock (gate)
            {
                if (completion == request) completion = null;
                return request.Task.IsCompleted && request.Task.Result;
            }
        }

        private string Exchange(PageState state)
        {
            lock (gate)
            {
                sources.TryGetValue(state.App, out var latest);
                bool same = state.SameTrack(latest);
                bool sameTab = state.Token == latest?.Token;
                state.Updated = DateTime.UtcNow;
                state.Changed = same && latest.Playing == state.Playing ? latest.Changed : state.Updated;
                sources[state.App] = state;
                if (completion == null || state.App != target) return "";
                if (pending == null)
                {
                    if (!same || (state.Playing ? "play" : "pause") == lastCommand)
                    {
                        completion.TrySetResult(same || (lastCommand == "next" && sameTab));
                        completion = null;
                    }
                    return "";
                }
                if (!same || state.Updated >= expires)
                {
                    completion.TrySetResult(false);
                    completion = null;
                    return "";
                }
                lastCommand = pending;
                pending = null;
                return lastCommand;
            }
        }

        private async Task Listen()
        {
            while (!closed)
            {
                try
                {
                    using (var client = await server.AcceptTcpClientAsync().ConfigureAwait(false))
                    {
                        client.ReceiveTimeout = 1500;
                        client.SendTimeout = 1500;
                        Serve(client.GetStream());
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException
                    || ex is SerializationException || ex is System.Xml.XmlException || ex is InvalidOperationException)
                {
                    if (closed) return;
                }
            }
        }

        private void Serve(NetworkStream stream)
        {
            var buffer = new byte[12288];
            int count = 0, end = -1;
            while (count < 8192 && end < 0)
            {
                int n = stream.Read(buffer, count, 8192 - count);
                if (n == 0) return;
                count += n;
                end = Encoding.ASCII.GetString(buffer, 0, count).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }
            if (end < 0) return;
            var lines = Encoding.ASCII.GetString(buffer, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines[0] != "POST /ucbp/player HTTP/1.1") return;
            bool host = false, origin = false;
            int length = 0;
            foreach (var line in lines)
            {
                int separator = line.IndexOf(':');
                if (separator <= 0) continue;
                string value = line.Substring(separator + 1).Trim();
                switch (line.Substring(0, separator).ToLowerInvariant())
                {
                    case "host": host = value == "127.0.0.1:" + Port; break;
                    case "origin": origin = value == Origin; break;
                    case "content-length": if (!int.TryParse(value, out length)) return; break;
                    case "transfer-encoding": return;
                }
            }
            if (!host || !origin || length <= 0 || length > 4096) return;
            int offset = end + 4;
            while (count < offset + length)
            {
                int n = stream.Read(buffer, count, offset + length - count);
                if (n == 0) return;
                count += n;
            }
            using (var json = new MemoryStream(buffer, offset, length, false))
            {
                var state = (PageState)new DataContractJsonSerializer(typeof(PageState)).ReadObject(json);
                if (state == null || (state.Browser != null && state.Browser != "yandex" &&
                    state.Browser != "chrome" && state.Browser != "opera")) return;
                if (state.Idle)
                {
                    if (state.Browser == null || state.Token != null || state.Title != null || state.Playing) return;
                }
                else if (!Guid.TryParse(state.Token, out _) || string.IsNullOrWhiteSpace(state.Title)
                    || state.Title.Length > 170 || (state.Site != "VK" && state.Site != "YouTube")) return;
                var body = Exchange(state);
                var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\nContent-Length: "
                    + body.Length + "\r\n\r\n" + body);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        public void Dispose()
        {
            closed = true;
            Listening = false;
            server.Stop();
            lock (gate) completion?.TrySetResult(false);
        }
    }
}
