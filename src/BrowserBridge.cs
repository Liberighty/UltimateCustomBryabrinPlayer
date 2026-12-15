using System;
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
        [DataMember(Name = "token")] public string Token { get; set; }
        [DataMember(Name = "site")] public string Site { get; set; }
        [DataMember(Name = "title")] public string Title { get; set; }
        [DataMember(Name = "playing")] public bool Playing { get; set; }
        [DataMember(Name = "next")] public bool Next { get; set; }

        public bool SameTrack(PageState other) => other != null && other.Token == Token && other.Title == Title;
    }

    // The extension polls a loopback-only endpoint. An unclaimed command expires after two seconds.
    internal sealed class BrowserBridge : IDisposable
    {
        private const int Port = 48923;
        private const string Origin = "chrome-extension://lpmhjedhmppecfkfhcelfmldeliignfa";
        private readonly TcpListener server = new TcpListener(IPAddress.Loopback, Port);
        private readonly object gate = new object();
        private volatile bool closed;
        private PageState latest;
        private DateTime updated, expires;
        private string pending, lastCommand;
        private TaskCompletionSource<bool> completion;

        public BrowserBridge()
        {
            try
            {
                server.ExclusiveAddressUse = true;
                server.Start(4);
                _ = Task.Run(Listen);
            }
            catch (SocketException) { server.Stop(); }
        }

        public PageState Current
        {
            get { lock (gate) return DateTime.UtcNow - updated < TimeSpan.FromSeconds(5) ? latest : null; }
        }

        public async Task<bool> Send(PageState state, bool next)
        {
            var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (!state.SameTrack(Current) || completion != null || (next && !state.Next)) return false;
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
                bool same = state.SameTrack(latest);
                bool sameTab = state.Token == latest?.Token;
                updated = DateTime.UtcNow;
                latest = state;
                if (completion == null) return "";
                if (pending == null)
                {
                    if (!same || (state.Playing ? "play" : "pause") == lastCommand)
                    {
                        completion.TrySetResult(same || (lastCommand == "next" && sameTab));
                        completion = null;
                    }
                    return "";
                }
                if (!same || updated >= expires)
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
                if (state == null || !Guid.TryParse(state.Token, out _) || string.IsNullOrWhiteSpace(state.Title)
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
            server.Stop();
            lock (gate) completion?.TrySetResult(false);
        }
    }
}
