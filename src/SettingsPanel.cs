using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Bryabrin
{
    internal sealed class SettingsPanel : StackPanel
    {
        private readonly Preferences draft;
        private readonly KeyboardShortcuts keyboard;
        private readonly Action<Preferences> apply;
        private readonly Func<Preferences, string> saveShortcuts;
        private readonly StackPanel appList = new StackPanel();
        private readonly TextBlock status = Theme.Label("", 12, Theme.Accent);
        private readonly Button overlayKeys;
        private readonly Button cancelRecording;
        private readonly DockPanel recordingLine;
        private MixerRow[] shownApps = Array.Empty<MixerRow>();
        private int recordingVersion;

        public SettingsPanel(Preferences draft, KeyboardShortcuts keyboard, Action<Preferences> apply,
            Func<Preferences, string> saveShortcuts, Action configureBrowser)
        {
            this.draft = draft;
            this.keyboard = keyboard;
            this.apply = apply;
            this.saveShortcuts = saveShortcuts;

            var overlayLine = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            overlayKeys = Theme.Button(KeyboardShortcuts.Describe(draft.Overlay),
                () => RecordOverlay(), "Изменить клавиши открытия");
            overlayKeys.IsEnabled = keyboard != null;
            DockPanel.SetDock(overlayKeys, Dock.Right);
            overlayLine.Children.Add(overlayKeys);
            overlayLine.Children.Add(Theme.Label("Открыть или скрыть микшер", 13, Theme.Text, true));
            Children.Add(Theme.Card(overlayLine));

            recordingLine = new DockPanel { Margin = new Thickness(0, 3, 0, 5), Visibility = Visibility.Collapsed };
            cancelRecording = Theme.Button("Отменить запись", CancelRecording);
            cancelRecording.Visibility = Visibility.Collapsed;
            DockPanel.SetDock(cancelRecording, Dock.Right);
            recordingLine.Children.Add(cancelRecording);
            status.TextWrapping = TextWrapping.Wrap;
            recordingLine.Children.Add(status);
            Children.Add(recordingLine);

            var historyLine = new DockPanel();
            var value = Theme.Label(draft.History + " мин", 12, Theme.Accent, true);
            value.Width = 53;
            value.TextAlignment = TextAlignment.Right;
            DockPanel.SetDock(value, Dock.Right);
            historyLine.Children.Add(value);
            var label = Theme.Label("История звука", 13, Theme.Text, true);
            label.Width = 115;
            DockPanel.SetDock(label, Dock.Left);
            historyLine.Children.Add(label);
            var history = new Slider
            {
                Minimum = 1, Maximum = 60, Value = draft.History, TickFrequency = 1, IsSnapToTickEnabled = true,
                IsMoveToPointEnabled = true, Focusable = false, Margin = new Thickness(8, 0, 4, 0),
                Template = Theme.SliderTemplate, MinHeight = 28
            };
            System.Windows.Automation.AutomationProperties.SetName(history, "Длительность истории звука");
            history.ValueChanged += (_, __) =>
            {
                draft.History = (int)Math.Round(history.Value);
                value.Text = draft.History + " мин";
            };
            historyLine.Children.Add(history);
            Children.Add(Theme.Card(historyLine));

            var columnsLine = new DockPanel();
            var columnButtons = new StackPanel { Orientation = Orientation.Horizontal };
            for (int i = 1; i <= 3; i++)
            {
                int count = i;
                var button = Theme.Button(count.ToString(), () =>
                {
                    draft.Columns = count;
                    foreach (Button choice in columnButtons.Children)
                        choice.Background = (int)choice.Tag == count ? Theme.Selected : Theme.Control;
                }, "Столбцов в микшере: " + count);
                button.Tag = count;
                if (draft.Columns == count) button.Background = Theme.Selected;
                columnButtons.Children.Add(button);
            }
            DockPanel.SetDock(columnButtons, Dock.Right);
            columnsLine.Children.Add(columnButtons);
            columnsLine.Children.Add(Theme.Label("Столбцы приложений", 13, Theme.Text, true));
            Children.Add(Theme.Card(columnsLine));

            var browserLine = new DockPanel();
            var setup = Theme.Button("Подключить браузер", configureBrowser, "Установка расширения и проверка связи");
            DockPanel.SetDock(setup, Dock.Right);
            browserLine.Children.Add(setup);
            browserLine.Children.Add(Theme.Label("VK и YouTube", 13, Theme.Text, true));
            Children.Add(Theme.Card(browserLine));

            var muteHeading = Theme.Label("Клавиши мута приложений", 13, Theme.Text, true);
            muteHeading.Margin = new Thickness(0, 9, 0, 4);
            Children.Add(muteHeading);
            Children.Add(appList);
            var save = Theme.Button("Сохранить и закрыть", () => this.apply(this.draft));
            save.Background = Theme.Selected;
            save.HorizontalAlignment = HorizontalAlignment.Right;
            save.MinWidth = 100;
            save.Margin = new Thickness(0, 6, 0, 0);
            Children.Add(save);
            DrawBindings();
        }

        public void SetApps(MixerRow[] rows)
        {
            if (shownApps.Select(row => row.Id).SequenceEqual(rows.Select(row => row.Id), StringComparer.OrdinalIgnoreCase)) return;
            shownApps = rows;
            DrawBindings();
        }

        public void SelectApp(string id)
        {
            foreach (var card in appList.Children.OfType<Border>())
            {
                bool selected = StringComparer.OrdinalIgnoreCase.Equals(card.Tag as string, id) && id != null;
                card.Background = selected ? Theme.Selected : Theme.CardColor;
                if (selected) Dispatcher.BeginInvoke(new Action(() => card.BringIntoView()));
            }
        }

        public void SetStatus(string message)
        {
            status.Text = message;
            recordingLine.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            if (recordingLine.IsVisible) Dispatcher.BeginInvoke(new Action(() => recordingLine.BringIntoView()));
        }

        private void CancelRecording()
        {
            recordingVersion++;
            keyboard.CancelRecording();
            cancelRecording.Visibility = Visibility.Collapsed;
            SetStatus("Запись отменена. Прежние клавиши сохранены.");
        }

        private void DrawBindings()
        {
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in shownApps) options[row.Id] = row.Name;
            foreach (var binding in draft.Mutes) options[binding.App] = binding.Name;
            appList.Children.Clear();
            foreach (var app in options.OrderBy(pair => pair.Value, StringComparer.CurrentCultureIgnoreCase))
            {
                var existing = draft.Mutes.FirstOrDefault(b => StringComparer.OrdinalIgnoreCase.Equals(b.App, app.Key));
                var row = new DockPanel();
                var remove = Theme.Button("×", () =>
                {
                    if (cancelRecording.Visibility == Visibility.Visible) CancelRecording();
                    var update = draft.Copy();
                    update.Mutes.RemoveAll(binding => StringComparer.OrdinalIgnoreCase.Equals(binding.App, app.Key));
                    CommitShortcuts(update, "Бинд снят.");
                }, "Снять назначение · " + app.Value);
                remove.IsEnabled = existing != null;
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                var bind = Theme.Button(existing == null ? "Назначить" : KeyboardShortcuts.Describe(existing.Keys),
                    () => RecordMute(app.Key, app.Value), "Изменить клавиши мута · " + app.Value);
                bind.IsEnabled = keyboard != null;
                DockPanel.SetDock(bind, Dock.Right);
                row.Children.Add(bind);
                row.Children.Add(Theme.Label(app.Value, 12, Theme.Text, true));
                var card = Theme.Card(row);
                card.Tag = app.Key;
                appList.Children.Add(card);
            }
            if (options.Count == 0)
                appList.Children.Add(Theme.Label("Включи звук в приложении, чтобы оно появилось здесь.", 12, Theme.Muted));
        }

        private void RecordOverlay() => Record(null, (update, keys) => update.Overlay = keys);

        private void RecordMute(string app, string name)
        {
            Record(app, (update, keys) =>
            {
                update.Mutes.RemoveAll(binding => StringComparer.OrdinalIgnoreCase.Equals(binding.App, app));
                update.Mutes.Add(new MuteBinding { App = app, Name = name, Keys = keys });
            });
        }

        private void CommitShortcuts(Preferences update, string success)
        {
            string error = saveShortcuts(update);
            if (error != null)
            {
                SetStatus(error);
                return;
            }
            draft.Overlay = update.Overlay;
            draft.Mutes = update.Mutes;
            overlayKeys.Content = KeyboardShortcuts.Describe(draft.Overlay);
            DrawBindings();
            SetStatus(success);
        }

        private void Record(string app, Action<Preferences, int[]> assign)
        {
            int version = ++recordingVersion;
            keyboard.CancelRecording();
            cancelRecording.Visibility = Visibility.Visible;
            SetStatus("Нажми и отпусти сочетание. Esc отменяет запись.");
            keyboard.Record(keys => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsVisible || recordingVersion != version) return;
                cancelRecording.Visibility = Visibility.Collapsed;
                if (keys == null) { SetStatus("Запись отменена. Прежние клавиши сохранены."); return; }
                if (keys.Length == 0) { SetStatus("Выбери Alt или сочетание до четырёх клавиш с обычной клавишей."); return; }
                var held = new HashSet<int>(keys);
                bool conflict = app != null && KeyboardShortcuts.Matches(draft.Overlay, held)
                    || draft.Mutes.Any(b => !StringComparer.OrdinalIgnoreCase.Equals(b.App, app)
                        && KeyboardShortcuts.Matches(b.Keys, held));
                if (conflict) { SetStatus("Это сочетание уже назначено другому действию."); return; }
                var update = draft.Copy();
                assign(update, keys);
                CommitShortcuts(update, "Сохранено · " + KeyboardShortcuts.Describe(keys));
            })));
        }
    }
}
