using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bryabrin
{
    internal sealed class MixerRow
    {
        public string Id, Name;
        public float Volume, Peak;
        public bool Available, Muted, IsRecent;
    }

    internal sealed class AudioMixer : IDisposable
    {
        private sealed class Session
        {
            public IAudioSessionControl2 Control;
            public string App;
        }

        private sealed class Recent
        {
            public string Name;
            public long LastSound;
            public float Volume;
            public bool Muted;
        }

        private readonly BlockingCollection<Action> work = new BlockingCollection<Action>();
        private readonly Dictionary<string, Recent> history = new Dictionary<string, Recent>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        private readonly Dictionary<string, bool> requestedMutes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly Thread thread;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private IMMDeviceEnumerator devices;
        private volatile int minutes;

        public AudioMixer(int minutes, Action<MixerRow[], string> publish)
        {
            this.minutes = minutes;
            thread = new Thread(() => Run(publish)) { IsBackground = true, Name = "Core Audio mixer" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void SetHistory(int value) => minutes = value;

        public void SetVolume(string app, float volume) => Enqueue(() =>
        {
            foreach (var s in ForApp(app))
                ((ISimpleAudioVolume)s.Control).SetMasterVolume(volume, IntPtr.Zero);
        });

        public void ToggleMute(string app, string name, Action<string> feedback) => Enqueue(() =>
        {
            var matches = ForApp(app).ToArray();
            if (matches.Length == 0)
            {
                bool previous = requestedMutes.TryGetValue(app, out bool pending)
                    ? pending : history.TryGetValue(app, out var item) && item.Muted;
                requestedMutes[app] = !previous;
                if (history.TryGetValue(app, out var recent)) recent.Muted = !previous;
                feedback(name + (!previous ? " · мут при появлении звука" : " · звук включён"));
                return;
            }
            bool muted = !matches.All(s => IsMuted(s.Control));
            int changed = matches.Count(s => ((ISimpleAudioVolume)s.Control).SetMute(muted, IntPtr.Zero) >= 0);
            if (changed > 0) requestedMutes[app] = muted;
            feedback(changed == 0 ? "Не удалось переключить звук"
                : name + (muted ? " · звук выключен" : " · звук включён"));
        });

        private IEnumerable<Session> ForApp(string app) => sessions.Values.Where(s => StringComparer.OrdinalIgnoreCase.Equals(s.App, app));
        private void Enqueue(Action action)
        {
            if (!work.IsAddingCompleted) work.Add(action);
        }

        private void Run(Action<MixerRow[], string> publish)
        {
            long nextScan = 0, nextSample = 0, nextPublish = 0;
            while (!work.IsCompleted)
            {
                long now = clock.ElapsedMilliseconds;
                if (now >= nextSample)
                {
                    try
                    {
                        if (now >= nextScan)
                        {
                            Refresh();
                            nextScan = now + 1400;
                        }
                        var rows = Sample(now, now >= nextPublish);
                        if (rows != null)
                        {
                            publish(rows, null);
                            nextPublish = now + 300;
                        }
                    }
                    catch (Exception ex) when (ex is COMException || ex is UnauthorizedAccessException || ex is InvalidCastException)
                    {
                        ResetSessions();
                        Release(devices);
                        devices = null;
                        nextScan = 0;
                        nextSample = now + 1400;
                        publish(Sample(now, true), ex.HResult.ToString("X8"));
                        continue;
                    }
                    nextSample = now + 120;
                }
                if (work.TryTake(out var action, (int)Math.Max(0, nextSample - clock.ElapsedMilliseconds)))
                {
                    try { action(); }
                    catch (COMException) { nextScan = 0; }
                }
            }
            ResetSessions();
            Release(devices);
        }

        private void Refresh()
        {
            if (devices == null)
                devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            Marshal.ThrowExceptionForHR(devices.EnumAudioEndpoints(0, 1, out var endpoints));
            var seen = new HashSet<string>();
            try
            {
                Marshal.ThrowExceptionForHR(endpoints.GetCount(out uint count));
                COMException error = null;
                int scanned = 0;
                for (uint i = 0; i < count; i++)
                {
                    if (endpoints.Item(i, out var endpoint) < 0) continue;
                    try { ReadEndpoint(endpoint, seen); scanned++; }
                    catch (COMException ex) { error = ex; }
                    finally { Release(endpoint); }
                }
                if (scanned == 0 && error != null) throw error;
                foreach (string key in sessions.Keys.Where(key => !seen.Contains(key)).ToArray())
                {
                    Release(sessions[key].Control);
                    sessions.Remove(key);
                }
            }
            finally { Release(endpoints); }
        }

        private void ReadEndpoint(IMMDevice endpoint, HashSet<string> seen)
        {
            Guid iid = typeof(IAudioSessionManager2).GUID;
            Marshal.ThrowExceptionForHR(endpoint.GetId(out string endpointId));
            Marshal.ThrowExceptionForHR(endpoint.Activate(ref iid, 23, IntPtr.Zero, out object instance));
            try
            {
                var manager = (IAudioSessionManager2)instance;
                Marshal.ThrowExceptionForHR(manager.GetSessionEnumerator(out var list));
                try
                {
                    Marshal.ThrowExceptionForHR(list.GetCount(out int count));
                    for (int i = 0; i < count; i++)
                    {
                        if (list.GetSession(i, out var control) < 0) continue;
                        if (!(control is IAudioSessionControl2 extended) || !AddSession(extended, endpointId, seen)) Release(control);
                    }
                }
                finally { Release(list); }
            }
            finally { Release(instance); }
        }

        private bool AddSession(IAudioSessionControl2 control, string endpoint, HashSet<string> seen)
        {
            if (control.GetState(out int state) < 0 || state == 2 ||
                control.GetSessionInstanceIdentifier(out string id) < 0) return false;
            string key = endpoint + "|" + id;
            seen.Add(key);
            if (sessions.ContainsKey(key)) return false;
            if (control.GetProcessId(out uint pid) < 0 || !(control is ISimpleAudioVolume)) return false;

            control.GetDisplayName(out string display);
            var app = Identify(pid, display, control.IsSystemSoundsSession() == 0, key);
            if (!history.ContainsKey(app.Key)) history[app.Key] = new Recent { Name = app.Value };
            if (requestedMutes.TryGetValue(app.Key, out bool muted))
                ((ISimpleAudioVolume)control).SetMute(muted, IntPtr.Zero);
            sessions.Add(key, new Session { Control = control, App = app.Key });
            return true;
        }

        private MixerRow[] Sample(long now, bool buildRows)
        {
            if (!buildRows)
            {
                foreach (var s in sessions.Values)
                    if (Peak(s.Control) > 0.00001f) history[s.App].LastSound = Math.Max(1L, now);
                return null;
            }
            long earliest = now - minutes * 60000L;
            var live = new Dictionary<string, MixerRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in sessions.Values)
            {
                var recent = history[s.App];
                if (((ISimpleAudioVolume)s.Control).GetMasterVolume(out float volume) < 0) continue;
                bool muted = IsMuted(s.Control);
                float peak = Peak(s.Control);
                if (peak > 0.00001f) recent.LastSound = Math.Max(1L, now);
                if (live.TryGetValue(s.App, out var row))
                {
                    row.Volume = Math.Max(row.Volume, volume);
                    row.Peak = Math.Max(row.Peak, peak);
                    row.Muted &= muted;
                }
                else
                {
                    live.Add(s.App, new MixerRow
                    {
                        Id = s.App, Name = recent.Name, Available = true,
                        Volume = volume, Muted = muted, Peak = peak
                    });
                }
            }
            var result = new List<MixerRow>();
            foreach (var entry in history.ToArray())
            {
                Recent item = entry.Value;
                if (live.TryGetValue(entry.Key, out var row))
                {
                    item.Volume = row.Volume;
                    item.Muted = row.Muted;
                    row.IsRecent = item.LastSound > 0 && item.LastSound >= earliest;
                    result.Add(row);
                }
                else if (item.LastSound > 0 && item.LastSound >= earliest)
                {
                    result.Add(new MixerRow { Id = entry.Key, Name = item.Name, Volume = item.Volume, Muted = item.Muted, IsRecent = true });
                }
                else if (now - item.LastSound > 60 * 60000L && !requestedMutes.ContainsKey(entry.Key)
                    && !sessions.Values.Any(s => StringComparer.OrdinalIgnoreCase.Equals(s.App, entry.Key)))
                {
                    history.Remove(entry.Key);
                }
            }
            return result.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }

        private static bool IsMuted(IAudioSessionControl2 control) =>
            ((ISimpleAudioVolume)control).GetMute(out bool muted) >= 0 && muted;

        private static float Peak(IAudioSessionControl2 control) =>
            control is IAudioMeterInformation meter && meter.GetPeakValue(out float measured) >= 0 ? measured : 0;

        private static KeyValuePair<string, string> Identify(uint pid, string display, bool system, string sessionKey)
        {
            if (system) return new KeyValuePair<string, string>("system-sounds", "Системные звуки");
            string name = string.IsNullOrWhiteSpace(display) || display.StartsWith("@", StringComparison.Ordinal)
                ? (pid == 0 ? "Аудиосессия Windows" : "Процесс " + pid) : display;
            if (pid == 0) return new KeyValuePair<string, string>(sessionKey, name);
            string id = "pid:" + pid;
            try
            {
                using (var process = Process.GetProcessById((int)pid))
                {
                    id = process.ProcessName + ".exe";
                    string friendly = process.ProcessName;
                    try
                    {
                        string path = process.MainModule.FileName;
                        id = path.IndexOf("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase) >= 0
                            ? Path.GetFileName(path) : path;
                        var description = FileVersionInfo.GetVersionInfo(path).FileDescription;
                        if (!string.IsNullOrWhiteSpace(description)) friendly = description;
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                    if (string.IsNullOrWhiteSpace(display) || display.StartsWith("@", StringComparison.Ordinal)) name = friendly;
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return new KeyValuePair<string, string>(id, name);
        }

        private void ResetSessions()
        {
            foreach (var session in sessions.Values) Release(session.Control);
            sessions.Clear();
        }

        private static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }

        public void Dispose()
        {
            work.CompleteAdding();
            if (thread.Join(1500)) work.Dispose();
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumerator { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IMMDeviceCollection devices);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsContext, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(uint mode, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    internal interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    internal interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl session);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    internal interface IAudioSessionControl { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    internal interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid group);
        [PreserveSig] int SetGroupingParam(ref Guid group, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    internal interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, IntPtr context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    internal interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
