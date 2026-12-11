using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyPerProfileClipboard()
    {
        Require(SessionWindow.ResolveClipboardMode(ClipboardMode.Off, true) == ClipboardMode.Off &&
            SessionWindow.ResolveClipboardMode(ClipboardMode.AutomaticAll, null) == ClipboardMode.AutomaticAll &&
            SessionWindow.ResolveClipboardMode(ClipboardMode.AutomaticAll, false) == ClipboardMode.Manual &&
            SessionWindow.ResolveClipboardMode(ClipboardMode.AutomaticText, false) == ClipboardMode.ManualText &&
            SessionWindow.ResolveClipboardMode(ClipboardMode.Manual, true) == ClipboardMode.AutomaticText,
            "The profile clipboard override ignored the global permission or the allowed data type.");
        using var window = new SessionWindow(new Profile { Name = "Clipboard QA", Host = "127.0.0.1" },
            SessionOptions.Default, false, _ => {}, (_, _) => false, () => {},
            preferences: () => new GlobalPreferences(ClipboardMode.AutomaticAll));
        typeof(SessionWindow).GetField("_initialStarted", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
        window.Show();
        var toggle = ButtonNamed(window, "クリップボードの常時双方向同期");
        var send = ButtonNamed(window, "クリップボードを手元から接続先へ");
        var receive = ButtonNamed(window, "クリップボードを接続先から手元へ");
        Require(toggle.AccessibleDescription == "オン" && !send.Visible && !receive.Visible,
            "Automatic clipboard shows the explicit transfer commands.");
        toggle.PerformClick();
        Require(toggle.AccessibleDescription == "オフ" && send.Visible && receive.Visible && !send.Enabled && !receive.Enabled,
            "Manual clipboard did not expose both transfer directions.");
    }
    private static void VerifyGlobalNewDefaultsAndWindowClose(string parent)
    {
        string directory = Path.Combine(parent, "defaults-qa");
        Directory.CreateDirectory(directory);
        try
        {
            var preferences = new GlobalPreferenceStore(Path.Combine(directory, "application-settings.json"));
            var initial = preferences.Load();
            Require(!initial.FullScreenOnMaximize && initial.Clipboard == ClipboardMode.AutomaticAll && initial.ConfirmReconnect,
                "The application defaults did not enable maximize, full clipboard and reconnect confirmation.");
            string legacy = Path.Combine(directory, "legacy-settings.json");
            File.WriteAllText(legacy, """{"clipboard":0,"fullScreenOnMaximize":false}""");
            var old = new GlobalPreferenceStore(legacy).Load();
            Require(old.Clipboard == ClipboardMode.Manual && !old.FullScreenOnMaximize && old.ConfirmReconnect,
                "Loading saved options changed prior explicit choices.");
            var profiles = new ProfileStore(Path.Combine(directory, "profiles.json"));
            var existing = new Profile { Name = "確定済み", Host = "fixture.invalid" };
            profiles.Save([existing]);
            var presetStore = new ResolutionPresetStore(Path.Combine(directory, "resolution-presets.json"));
            ResolutionPreset custom = new(1512, 945);
            ResolutionPreset favorite = new(1024, 768);
            ResolutionPreset hidden = new(800, 600);
            presetStore.SaveOrderedChoices([hidden, favorite, custom], [favorite, custom], favoritesOnly: true, ["16:10", "4:3"]);
            UseModal<GlobalSettingsEditor>(() =>
            {
                using var global = new GlobalSettingsEditor(preferences, initial, resolutions: presetStore);
                global.ShowDialog();
            }, dialog =>
            {
                var candidateButton = ButtonNamed(dialog, "候補を編集");
                var defaultsButton = ButtonNamed(dialog, "初期値を編集");
                Require(candidateButton.Parent == defaultsButton.Parent && candidateButton.Top < defaultsButton.Top,
                    "Resolution candidates should appear above new connection defaults.");
                UseModal<NewConnectionDefaultsEditor>(() => defaultsButton.PerformClick(), defaults =>
                {
                    var resolution = ControlOf<ResolutionComboBox>(defaults, box => box.AccessibleName == "解像度");
                    RequireInsideEditor(defaults, resolution);
                    ResolutionPreset saved = new(SessionOptions.Default.Width, SessionOptions.Default.Height);
                    Require(resolution.DropDownStyle == ComboBoxStyle.DropDownList && Equals(resolution.SelectedItem, saved) &&
                        resolution.Items.OfType<ResolutionPreset>().Take(2).SequenceEqual([custom, favorite]) &&
                        resolution.Items.Contains(ResolutionComboBox.ShowAllChoice) && !resolution.Items.Contains(hidden) && !Children(defaults).OfType<NumericUpDown>().Any(),
                        "The defaults picker must honor favorites and group order and preserve the current size.");
                    resolution.SelectedItem = custom;
                    ControlOf<CheckBox>(defaults, box => box.Text == "縦横比を固定").Checked = false;
                    ControlOf<ComboBox>(defaults, combo => combo.AccessibleName == "スピーカー").SelectedIndex = 0;
                    ControlOf<CheckBox>(defaults, box => box.Text == "拡大表示").Checked = true;
                    ButtonNamed(defaults, "保存").PerformClick();
                });
                ButtonNamed(dialog, "保存").PerformClick();
            });
            Require(profiles.Load().Single() == existing, "Saving common settings changed a registered profile.");
            Require(preferences.Load().NewConnectionOptions is { Width: 1512, Height: 945, LockAspectRatio: false, EnlargeToFit: true, Speaker.Id: "none" },
                "New profile defaults did not persist.");

            using var manager = new MainForm(profiles);
            manager.Show();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var add = ButtonNamed(manager, "追加");
            add.PerformClick();
            var menu = (ContextMenuStrip)typeof(MainForm).GetField("_tileMenu", flags)!.GetValue(manager)!;
            UseModal<ProfileEditor>(() => menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "新規").PerformClick(), dialog =>
            {
                Require(dialog.Result.Options == preferences.Load().NewConnectionOptions,
                    "The New menu did not use the saved initial values.");
                Require(ControlOf<CheckBox>(dialog, box => box.Text == "拡大表示").Checked,
                    "The saved scaling choice was not shown in the new-profile editor.");
                Require(ControlOf<NumericUpDown>(dialog, box => box.AccessibleName == "横幅").Value == custom.Width &&
                    ControlOf<NumericUpDown>(dialog, box => box.AccessibleName == "高さ").Value == custom.Height,
                    "The new-profile editor no longer shows the saved default in its editable size fields.");
                ButtonNamed(dialog, "キャンセル").PerformClick();
            });
            menu.Close();

            int clipboardSaves = 0;
            using var detached = new SessionWindow(existing, existing.Options, false, _ => { }, (_, _) => false, () => { },
                preferences: () => new GlobalPreferences(ClipboardMode.AutomaticAll),
                closeDetached: current => typeof(MainForm).GetMethod("ChooseDetachedClose", flags)!.Invoke(manager, [current]),
                saveClipboardOverride: (_, _) => { clipboardSaves++; return true; });
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(detached, true);
            detached.Show();
            var original = new RdpView();
            var info = typeof(SessionWindow).GetField("_view", flags)!;
            var connected = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!;
            info.SetValue(detached, original);
            connected.SetValue(detached, true);
            typeof(SessionWindow).GetField("_working", flags)!.SetValue(detached, existing.Options);
            typeof(RdpView).GetProperty(nameof(RdpView.ClipboardMode), flags)!.SetValue(original, ClipboardMode.AutomaticAll);
            CheckReconnect(detached.ReconnectFromMenu);
            CheckReconnect(() => detached.ChangeSettings(existing.Options with
            {
                Microphone = AudioChoice.Default,
                Speaker = AudioChoice.Disabled,
                Width = 1280,
                Height = 960
            }, false), "マイク　録音しない → Windows の既定", "スピーカー　Windows の既定 → 再生しない",
                "解像度　1920 × 1080 → 1280 × 960");
            var clipboardToggle = ButtonNamed(detached, "クリップボードの常時双方向同期");
            CheckReconnect(clipboardToggle.PerformClick,
                "クリップボード　常時双方向同期（テキスト・画像・ファイル） → ボタンで同期");
            Require(clipboardSaves == 0 && clipboardToggle.AccessibleDescription == "オン",
                "Cancelling the clipboard change saved it or toggled its current state.");
            detached.RefreshPlacementTools();
            var endSession = ButtonNamed(detached, "格納または切断");
            UseModal<SessionCloseDialog>(endSession.PerformClick, dialog => ButtonNamed(dialog, "キャンセル").PerformClick());
            Require(detached.Visible && detached.HasConnection, "Cancelling the toolbar close changed the session.");
            UseModal<SessionCloseDialog>(endSession.PerformClick, dialog => ButtonNamed(dialog, "メインウィンドウに格納").PerformClick());
            Application.DoEvents();
            Require(!detached.Visible && detached.HasConnection && ControlOf<SessionPanes>(manager).LeftTabs.SelectedTab?.Tag == detached,
                "The toolbar close did not move the same live session to the main window.");
            connected.SetValue(detached, false);
            detached.DisconnectAndClose();
            manager.Close();

            void CheckReconnect(Action action, params string[] changes)
            {
                UseModal<NoticeDialog>(action, dialog =>
                {
                    string message = ControlOf<Label>(dialog).Text;
                    int question = message.IndexOf("現在の接続をいったん切断して再接続しますか？", StringComparison.Ordinal);
                    Require(message.StartsWith($"接続先「{existing.Name}」", StringComparison.Ordinal) && question > 0 &&
                        changes.All(change => message[..question].Contains(change, StringComparison.Ordinal)),
                        "Reconnect confirmation did not identify the target and changes before asking.");
                    var cancel = ButtonNamed(dialog, "キャンセル");
                    var reconnect = ButtonNamed(dialog, "再接続");
                    Require(dialog.AcceptButton == reconnect && dialog.ActiveControl == reconnect && cancel.Visible,
                        "The reconnect confirmation did not focus Reconnect or display Cancel.");
                    cancel.PerformClick();
                });
                Require(detached.HasConnection && ReferenceEquals(original, info.GetValue(detached)),
                    "Cancelling reconnect ended or replaced the live view.");
            }
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }
}
