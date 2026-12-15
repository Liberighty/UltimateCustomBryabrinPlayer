using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;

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

        internal static void Show()
        {
            const string caption = "Брябрин · VK и YouTube";
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "UltimateCustomBryabrinPlayer", "BrowserExtension", typeof(ExtensionFiles).Assembly.GetName().Version.ToString(3));
                Extract(folder);
                MessageBox.Show("Для управления фоновыми вкладками VK и YouTube открой browser://extensions в Яндекс Браузере.\n\n" +
                    "Включи режим разработчика, нажми «Загрузить распакованное расширение» и выбери папку, которая сейчас откроется.\n\n" +
                    folder + "\n\nЗатем обнови вкладки VK и YouTube.", caption, MessageBoxButton.OK, MessageBoxImage.Information);
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
            {
                MessageBox.Show(ex.Message, caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
