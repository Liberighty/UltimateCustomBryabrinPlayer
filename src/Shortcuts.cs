using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Windows.Input;

namespace Bryabrin
{
    [DataContract]
    internal sealed class MuteBinding
    {
        [DataMember] public string App;
        [DataMember] public string Name;
        [DataMember] public int[] Keys;
    }

    [DataContract]
    internal sealed class PanelPosition
    {
        [DataMember] public string Monitor;
        [DataMember] public double X;
        [DataMember] public double Y;
    }

    [DataContract]
    internal sealed class Preferences
    {
        [DataMember] public int History = 3;
        [DataMember] public bool ShowMedia = true;
        [DataMember] public int[] Overlay = { 20, 9 };
        [DataMember] public List<MuteBinding> Mutes = new List<MuteBinding>();
        [DataMember] public PanelPosition Position;
        [DataMember] public bool RecentOnly;
        [DataMember] public int Columns = 1;

        private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UltimateCustomBryabrinPlayer", "settings.json");

        public static Preferences Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new Preferences();
                using (var file = File.OpenRead(FilePath))
                {
                    var value = (Preferences)new DataContractJsonSerializer(typeof(Preferences)).ReadObject(file);
                    value.History = Math.Min(60, Math.Max(1, value.History));
                    value.Columns = Math.Min(3, Math.Max(1, value.Columns));
                    if (!KeyboardShortcuts.IsValid(value.Overlay)) value.Overlay = new[] { 20, 9 };
                    value.Mutes = (value.Mutes ?? new List<MuteBinding>()).Where(binding => binding != null
                        && !string.IsNullOrEmpty(binding.App) && KeyboardShortcuts.IsValid(binding.Keys)).ToList();
                    return value;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                return new Preferences();
            }
        }

        public void Save()
        {
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + ".tmp";
            using (var file = File.Create(temporary))
                new DataContractJsonSerializer(typeof(Preferences)).WriteObject(file, this);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }

        public Preferences Copy() => new Preferences
        {
            History = History, ShowMedia = ShowMedia, Overlay = Overlay.ToArray(), Position = Position, RecentOnly = RecentOnly, Columns = Columns,
            Mutes = Mutes.Select(m => new MuteBinding { App = m.App, Name = m.Name, Keys = m.Keys.ToArray() }).ToList()
        };
    }

    internal sealed class KeyboardShortcuts : IDisposable
    {
        private delegate IntPtr KeyboardProc(int code, IntPtr message, IntPtr data);
        private readonly KeyboardProc callback;
        private readonly IntPtr hook;
        private readonly HashSet<int> down = new HashSet<int>();
        private readonly HashSet<int> held = new HashSet<int>();
        private readonly HashSet<int> suppressed = new HashSet<int>();
        private readonly HashSet<int> recordingDown = new HashSet<int>();
        private readonly List<int> recorded = new List<int>();
        private readonly Action<string> trigger;
        private readonly Action<int> navigate;
        private readonly Func<bool> overlayVisible;
        public Preferences Settings;
        public bool Editing;
        private Action<int[]> recording;
        private bool altTap;

        public KeyboardShortcuts(Preferences settings, Action<string> trigger, Func<bool> overlayVisible, Action<int> navigate)
        {
            Settings = settings;
            this.trigger = trigger;
            this.overlayVisible = overlayVisible;
            this.navigate = navigate;
            callback = OnKey;
            hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) throw new Win32Exception();
        }

        private IntPtr OnKey(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0)
            {
                int type = message.ToInt32();
                if (HandleKey(Marshal.ReadInt32(data), type == 0x100 || type == 0x104))
                    return new IntPtr(1);
            }
            return CallNextHookEx(hook, code, message, data);
        }

        internal bool HandleKey(int raw, bool pressed)
        {
            int key = Normalize(raw);
            bool newPress = pressed && down.Add(raw);
            if (newPress) held.Add(key);
            if (!pressed)
            {
                down.Remove(raw);
                if (!down.Any(codeDown => Normalize(codeDown) == key)) held.Remove(key);
                if (recordingDown.Remove(raw) && recordingDown.Count == 0)
                    FinishRecording(IsValid(recorded.ToArray()) ? recorded.ToArray() : Array.Empty<int>());
                if (suppressed.Remove(raw)) return true;
                if (key == 18 && !held.Contains(18) && altTap)
                {
                    altTap = false;
                    if (recording == null) DispatchShortcut(AltOnly, out _);
                }
            }
            else if (suppressed.Contains(raw)) return true;
            else if (recording != null && newPress)
            {
                suppressed.Add(raw);
                if (key == 27) FinishRecording(null);
                else
                {
                    recordingDown.Add(raw);
                    if (!recorded.Contains(key)) recorded.Add(key);
                }
                return true;
            }
            else if (newPress)
            {
                altTap = key == 18 && down.Count == 1;
                if (key == 27 && overlayVisible() && down.Count == 1)
                {
                    trigger("");
                    suppressed.Add(raw);
                    return true;
                }
                // A plain Alt press may be the start of Alt+Tab or another chord.
                if (altTap) return false;
                if (DispatchShortcut(held, out bool suppress))
                {
                    if (suppress) suppressed.Add(raw);
                    return suppress;
                }
                if (!Editing && overlayVisible() && IsPanelKey(key) && down.Count == 1)
                {
                    navigate(key);
                    suppressed.Add(raw);
                    return true;
                }
            }
            return false;
        }

        private static readonly HashSet<int> AltOnly = new HashSet<int> { 18 };

        private bool DispatchShortcut(HashSet<int> keys, out bool suppress)
        {
            if (Matches(Settings.Overlay, keys))
            {
                trigger(null);
                suppress = Settings.Overlay.Length > 1;
                return true;
            }
            foreach (var binding in Settings.Mutes)
            {
                if (!Matches(binding.Keys, keys)) continue;
                trigger(binding.App);
                suppress = true;
                return true;
            }
            suppress = false;
            return false;
        }

        private static bool IsPanelKey(int key) =>
            key == 32 || (key >= 37 && key <= 40) || key == 77 || key == 78;

        public void Record(Action<int[]> onComplete)
        {
            CancelRecording();
            altTap = false;
            recording = onComplete;
        }

        public void CancelRecording() => FinishRecording(null);

        private void FinishRecording(int[] keys)
        {
            var complete = recording;
            recording = null;
            recordingDown.Clear();
            recorded.Clear();
            complete?.Invoke(keys);
        }

        internal static bool Matches(int[] chord, HashSet<int> held) => chord.Length == held.Count && held.SetEquals(chord);

        internal static bool IsValid(int[] chord) => chord != null && chord.Length > 0 && chord.Length <= 4
            && !chord.Contains(27) && ((chord.Length == 1 && chord[0] == 18)
                || chord.Any(key => key != 16 && key != 17 && key != 18 && key != 91));

        public static int Normalize(int key)
        {
            switch (key)
            {
                case 160: case 161: return 16;
                case 162: case 163: return 17;
                case 164: case 165: return 18;
                case 92: return 91;
                default: return key;
            }
        }

        public static string Describe(int[] keys) => keys.Length == 0 ? "Не назначено" :
            string.Join(" + ", keys.Select(k =>
            {
                switch (k)
                {
                    case 16: return "Shift";
                    case 17: return "Ctrl";
                    case 18: return "Alt";
                    case 20: return "Caps Lock";
                    case 91: return "Win";
                    default: return KeyInterop.KeyFromVirtualKey(k).ToString();
                }
            }));

        public void Dispose()
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int type, KeyboardProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);
    }
}
