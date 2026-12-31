using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Recording;
using RdpManager.Windows;

namespace RdpManager;

internal abstract class EditorForm : Form
{
    private readonly TableLayoutPanel _layout = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize);
    private readonly TableLayoutPanel _fields = new() { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(590, 0) };

    private bool _hasCustomPlacement;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Control? PlacementAnchor { get; set; }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!_hasCustomPlacement)
            DialogPlacement.Move(this, Owner, PlacementAnchor);
    }

    protected EditorForm(string title, string apply = "保存", int width = 620)
    {
        Text = WindowTitle.Create(title);
        StartPosition = FormStartPosition.CenterParent;
        Font = Ui.Body;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        Width = width;
        MinimumSize = new Size(width, 0);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 132));
        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width - 184));
        _layout.Dock = DockStyle.Top;
        _layout.AutoSize = true;
        _layout.Padding = new Padding(15);
        var save = Ui.Button(apply, Apply, primary: true);
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        cancel.Click += (_, _) => { if (!Modal) Close(); };
        _layout.Controls.Add(_fields, 0, 0);
        _layout.Controls.Add(_error, 0, 1);
        _layout.Controls.Add(Ui.Row(save, cancel), 0, 2);
        Controls.Add(_layout);
        AcceptButton = save;
        CancelButton = cancel;
    }

    protected void UseResizableContent(Control content, Size preferredClientSize, Size minimumClientSize)
    {
        AutoSize = false;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = SizeFromClientSize(minimumClientSize);
        ClientSize = preferredClientSize;

        _layout.AutoSize = false;
        _layout.Dock = DockStyle.Fill;
        _layout.RowStyles[0] = new RowStyle(SizeType.Percent, 100);
        if (!ReferenceEquals(content, _fields))
        {
            _fields.Dispose();
            _layout.Controls.Add(content, 0, 0);
        }

        _hasCustomPlacement = true;
        Load += (_, _) => DialogPlacement.Move(this, Owner, PlacementAnchor);
    }

    protected void UseResizableFields(Size preferred, Size minimum, params Control[] growingFields)
    {
        UseResizableContent(_fields, preferred, minimum);
        _fields.AutoSize = false;
        _fields.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100);
        foreach (Control field in growingFields)
        {
            field.Dock = DockStyle.Fill;
            _fields.RowStyles[_fields.GetRow(field)] = new RowStyle(SizeType.Percent, 100f / growingFields.Length);
        }
        _layout.GetControlFromPosition(0, 2)!.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
    }

    protected void UseScrollableFields(Rectangle? testArea = null)
    {
        AutoSize = false;
        StartPosition = FormStartPosition.Manual;
        _layout.AutoSize = false;
        _layout.Dock = DockStyle.Fill;
        _layout.RowStyles[0] = new RowStyle(SizeType.Percent, 100);
        _fields.Dock = DockStyle.Top;
        _fields.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100);
        _layout.Controls.Remove(_fields);
        var viewport = new Panel { AutoScroll = true, Dock = DockStyle.Fill, Margin = Padding.Empty,
            AccessibleName = "設定項目" };
        viewport.Controls.Add(_fields);
        _layout.Controls.Add(viewport, 0, 0);
        _hasCustomPlacement = true;
        Load += (_, _) =>
        {
            Rectangle area = testArea ?? DialogPlacement.WorkArea(Owner, PlacementAnchor, this);
            MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), 0);
            int width = Math.Min(Width, area.Width);
            int innerWidth = Math.Max(1, width - (Width - ClientSize.Width) - _layout.Padding.Horizontal -
                SystemInformation.VerticalScrollBarWidth);
            int content = _fields.GetPreferredSize(new Size(innerWidth, 0)).Height;
            int footer = _layout.GetControlFromPosition(0, 2)!.PreferredSize.Height + _error.PreferredSize.Height;
            int height = Math.Min(SizeFromClientSize(new Size(innerWidth, content + footer + _layout.Padding.Vertical)).Height,
                area.Height);
            Size = new Size(width, height);
            DialogPlacement.Move(this, Owner, PlacementAnchor, area);
        };
    }

    protected void AddField(string caption, Control input)
    {
        int row = _fields.RowCount++;
        _fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _fields.Controls.Add(Ui.Label(caption), 0, row);
        input.AccessibleName ??= caption;
        input.Margin = new Padding(0, 3, 0, 5);
        input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _fields.Controls.Add(input, 1, row);
    }

    protected void SetFieldVisible(Control input, bool visible)
    {
        input.Visible = visible;
        _fields.GetControlFromPosition(0, _fields.GetRow(input))!.Visible = visible;
    }

    protected static NumericUpDown Number(int value, int min, int max) => new()
    {
        Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 105
    };

    protected abstract void ReadValues();

    protected void ShowError(string message) => _error.Text = message;

    private void Apply(object? sender, EventArgs e)
    {
        try
        {
            ReadValues();
            DialogResult = DialogResult.OK;
            if (!Modal) Close();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            ShowError(ex.Message);
        }
    }
}

internal sealed class ProfileEditor : EditorForm
{
    private readonly TextBox _name;
    private readonly TextBox _host;
    private readonly TextBox _user;
    private readonly TextBox _group;
    private readonly TextBox _tags;
    private readonly CheckBox _favorite;
    private readonly CheckBox _remember = new() { Text = "直前の接続方法を記憶する", AccessibleDescription = "接続に成功した方式（RDP・LAN 申請・招待）と接続中の設定を記憶します。", AutoSize = true };
    private readonly ResolutionComboBox _resolutionChoice = new() { DropDownStyle = ComboBoxStyle.DropDownList,
        DropDownWidth = 320, AccessibleName = "解像度の候補" };
    private readonly ComboBox _transferMethod = TransferOptions.Choices(true);
    private readonly ComboBox _clipboard = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ClipboardMode? _originalClipboard;
    private readonly NumericUpDown _port;
    private readonly OptionsFields _options;
    private readonly CheckBox _shrink = new() { Text = "縮小表示", AutoSize = true };
    private readonly CheckBox _enlarge = new() { Text = "拡大表示", AutoSize = true };
    private readonly Func<Profile, string?>? _save;
    private readonly bool _isNew;
    private readonly CheckBox? _reconnect;
    private readonly Dictionary<InheritedSettings, CheckBox> _inherit = new();
    internal bool ReconnectAfterImport => _reconnect?.Checked == true;
    internal Profile Result { get; private set; }

    internal ProfileEditor(Profile profile, bool lockTarget = false, Func<Profile, string?>? save = null, bool isNew = false,
        string? importSource = null, ClipboardMode globalClipboard = ClipboardMode.AutomaticAll,
        ResolutionPresetStore? resolutions = null, RdpPasswordStore? passwords = null, Rectangle? workArea = null,
        Func<Form, Task>? enterCredentials = null)
        : base(importSource is null ? "接続先の設定" : "RDP取込：接続設定の確認")
    {
        Result = profile;
        _save = save;
        _isNew = isNew;
        _originalClipboard = profile.Clipboard ?? (profile.AutomaticClipboard is { } legacy
            ? SessionWindow.ResolveClipboardMode(globalClipboard, legacy) : null);
        _clipboard.Items.Add("アプリ共通設定に従う");
        foreach (ClipboardMode mode in Enum.GetValues<ClipboardMode>())
            _clipboard.Items.Add(SessionWindow.DescribeClipboardMode(mode));
        _transferMethod.SelectedIndex = profile.TransferMode is { } selectedMethod ? (int)selectedMethod + 1 : 0;
        _clipboard.SelectedIndex = _originalClipboard is { } clipboard ? (int)clipboard + 1 : 0;
        _name = new TextBox { Text = profile.Name };
        if (isNew)
            _name.PlaceholderText = "空欄ならPC名またはIPv4の末尾";
        _host = new TextBox { Text = profile.Host };
        _user = new TextBox { Text = profile.UserName };
        _group = new TextBox { Text = profile.Group, PlaceholderText = "例　検証用" };
        _tags = new TextBox { Text = profile.Tags };
        _favorite = new CheckBox { Text = "お気に入り", Checked = profile.Favorite, AutoSize = true };
        _port = Number(profile.Port, 1, 65535);
        _host.ReadOnly = lockTarget;
        _user.ReadOnly = lockTarget;
        _port.Enabled = !lockTarget;
        _options = new OptionsFields(profile.Options, inlineAspect: true);
        _remember.Checked = profile.RememberLastConnection;
        _shrink.Checked = profile.Options.ShrinkToFit;
        _enlarge.Checked = profile.Options.EnlargeToFit;
        if (importSource is not null)
            AddField("取込元", new Label { Text = importSource, AutoSize = true, MaximumSize = new Size(430, 0) });
        AddField("表示名", _name);
        AddField("PC名・IPアドレス", _host);
        AddField("ポート", _port);
        var route = Ui.Button("RD Gateway・Wake-on-LAN", (_, _) =>
        {
            var editor = new ConnectionRouteEditor(Result, lockTarget);
            SettingsWindow.Show(this, editor, result =>
            {
                if (result == DialogResult.OK)
                {
                    Result = editor.Result;
                    _refreshPasswordStatus?.Invoke();
                }
            });
        });
        AddField("接続経路・起動", route);
        AddField("利用アカウント", _user);
        if (!isNew && passwords is not null)
            AddSavedPasswordField(passwords, enterCredentials);
        AddField("グループ", _group);
        AddField("タグ", _tags);
        var presets = resolutions ?? new ResolutionPresetStore();
        _resolutionChoice.Width = 158;
        var resolutionFields = Ui.Row(_resolutionChoice, _options.SizeInput);
        AddField("解像度", resolutionFields);
        AddField("", _remember);
        var resolutionSummary = new Label { AutoSize = true, MaximumSize = new Size(420, 0),
            AccessibleName = "画面別の解像度" };
        AddField("解像度", resolutionSummary);
        _resolutionChoice.SelectionChangeCommitted += (_, _) =>
        {
            if (_resolutionChoice.SelectedItem is ResolutionPreset size)
                _options.SetResolution(size, _options.AspectLock.Checked);
            SetCustomAvailable();
        };
        void SetCustomAvailable()
        {
            bool custom = Equals(_resolutionChoice.SelectedItem, ResolutionComboBox.CustomChoice);
            _resolutionChoice.SetCustomExpansion(custom);
            _options.SetSizeEditable(custom);
        }
        void RefreshResolutionFields(bool automatic)
        {
            SessionOptions options = _options.Read();
            string? summary = FullScreenDestinationEditor.DescribeResolutions(Result.Monitors, options);
            resolutionSummary.Text = summary ?? "";
            SetFieldVisible(resolutionSummary, summary is not null);
            SetFieldVisible(resolutionFields, summary is null);
            if (summary is not null) return;
            _resolutionChoice.LoadChoices(presets, new(options.Width, options.Height), includeCustom: true, includeAutomatic: true);
            if (automatic) _resolutionChoice.SelectedItem = ResolutionComboBox.AutomaticChoice;
            SetCustomAvailable();
        }
        var autoRecording = Ui.Button("");
        var monitors = Ui.Button(FullScreenDestinationEditor.Describe(profile.Monitors));
        monitors.AccessibleName = "画面構成・表示先";
        monitors.Click += async (_, _) =>
        {
            using var editor = new FullScreenDestinationEditor(Result.Monitors, _options.Read(),
                resolutions ?? new ResolutionPresetStore()) { GatewayConfigured = Result.GatewayHost.Length > 0 };
            if (await SettingsWindow.ShowAsync(this, editor) == DialogResult.OK && !IsDisposed)
            {
                Result = Result with { Monitors = editor.SelectionResult };
                if (editor.LayoutResult is { } layout)
                    _options.SetResolution(editor.SelectedResolution, layout.RatioLocks[0]);
                monitors.Text = FullScreenDestinationEditor.Describe(Result.Monitors);
                RefreshResolutionFields(automatic: false);
                RefreshAutoRecording();
                _refreshPasswordStatus?.Invoke();
            }
        };
        RefreshResolutionFields(profile.AutomaticResolution);
        AddField("使用するモニター", monitors);
        AddField("表示", Ui.Row(_shrink, _enlarge));
        AddField("マイク", _options.Input);
        AddField("スピーカー", _options.Output);
        AddField("接続先の再生機器", _options.RemoteOutput.Control);
        AddField("クリップボード", _clipboard);
        AddField("転送方式", _transferMethod);
        RefreshAutoRecording();
        void RefreshAutoRecording()
        {
            MonitorSelection selected = Result.Monitors;
            int limit = VirtualMonitorLimits.MaximumRecordingCount;
            bool unavailable = selected.Mode == MonitorMode.EmbeddedDual &&
                (selected.Layout?.Screens.Length ?? selected.Displays?.Length ?? 2) > limit;
            autoRecording.Enabled = !unavailable;
            autoRecording.Text = unavailable ? $"{limit + 1}画面以上は対象外" : Result.AutoRecording is null ? "無効" : "有効";
            autoRecording.AccessibleDescription = unavailable ? $"録画するには{limit}画面以下を選んでください。" : null;
        }
        autoRecording.Click += async (_, _) =>
        {
            autoRecording.Enabled = false;
            string? ffmpeg = null, encoderIssue = null, microphoneIssue = null;
            string[] microphones = [];
            try { ffmpeg = FfmpegRecording.Find(); }
            catch (InvalidOperationException ex) { encoderIssue = ex.Message; }
            if (ffmpeg is not null)
            {
                try { microphones = await FfmpegRecording.MicrophonesAsync(ffmpeg); }
                catch (IOException ex) { microphoneIssue = ex.Message; }
            }
            if (IsDisposed) return;
            autoRecording.Enabled = true;
            EmbeddedMonitorLayout? layout = null;
            try
            {
                if (Result.Monitors.Mode == MonitorMode.EmbeddedDual)
                    layout = EmbeddedMonitorLayout.FromSession(Result.Monitors, new(Result.Options.Width, Result.Options.Height),
                        null, DesktopMonitorMap.Read());
            }
            catch (InvalidDataException ex) { ShowError(ex.Message); return; }
            using var editor = new RecordingEditor(_name.Text, true, ffmpeg, encoderIssue, microphones, microphoneIssue,
                configureAuto: true, saved: Result.AutoRecording, monitors: layout?.Monitors, screenIds: layout?.ScreenIds);
            if (await SettingsWindow.ShowAsync(this, editor) != DialogResult.OK || IsDisposed) return;
            Result = Result with { AutoRecording = editor.AutoEnabled ? editor.Result?.ToPreference() : null };
            RefreshAutoRecording();
        };
        AddField("自動録画", autoRecording);
        var inheritance = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        foreach (var (field, title) in new (InheritedSettings, string)[]
        {
            (InheritedSettings.Resolution, "解像度"), (InheritedSettings.Microphone, "マイク"),
            (InheritedSettings.Speaker, "スピーカー"), (InheritedSettings.Scaling, "縮小・拡大"),
            (InheritedSettings.Clipboard, "クリップボード")
        })
        {
            var check = new CheckBox { Text = title, AutoSize = true, Checked = profile.InheritFromGroup.HasFlag(field),
                AccessibleName = $"{title}はグループに従う" };
            _inherit.Add(field, check);
            inheritance.Controls.Add(check);
        }
        AddField("グループに従う", inheritance);
        AddField("", _favorite);
        if (importSource is not null)
        {
            _reconnect = new CheckBox { Text = "元の標準RDPを閉じ、保存した設定で再接続する", Checked = true, AutoSize = true };
            AddField("保存後の操作", _reconnect);
        }
        UseScrollableFields(workArea);
    }

    private Action? _refreshPasswordStatus;

    private void AddSavedPasswordField(RdpPasswordStore passwords, Func<Form, Task>? enterCredentials)
    {
        Profile registered = Result;
        var state = Ui.Label("");
        state.AccessibleName = "保存したパスワードの状態";
        var remove = Ui.Button("保存を削除");
        var windowsState = Ui.Label("");
        windowsState.AccessibleName = "Windowsに保存した資格情報の状態";
        var removeWindows = Ui.Button("Windowsの保存を削除");
        WindowsRdpCredential? windowsCredential = null;
        RdpPasswordStore.SavedEntry? appCredential = null;
        Button? enter = null;
        remove.Click += (_, _) =>
        {
            if (appCredential is not { } credential)
                return;
            string when = credential.Matches(registered) ? "" : "\n以前の接続情報で保存したパスワードが対象です。";
            string account = credential.Account.Length == 0 ? "" : $"\n保存されたユーザー名　{credential.Account}";
            ConfirmDelete($"「{registered.Name}」のRdpManagerに保存したパスワードを削除しますか？{when}{account}",
                () => passwords.DeleteEntry(registered.Id, credential));
        };
        removeWindows.Click += (_, _) =>
        {
            if (windowsCredential is not { } credential)
                return;
            string account = credential.Account.Length == 0 ? "" : $"\nWindowsに保存されたユーザー名　{credential.Account}";
            ConfirmDelete($"Windowsの保存資格情報を削除しますか？\n{credential.Target}（{credential.Kind}）{account}\n同じ保存先を使うWindows標準RDPにも反映されます。",
                () => credential.DeleteFor(registered));
        };
        if (enterCredentials is not null)
        {
            enter = Ui.Button(SessionWindow.CredentialEntryCommand);
            enter.Click += async (_, _) => await enterCredentials(this);
            AddField("資格情報", enter);
        }
        AddField("RdpManagerの保存", Ui.Row(state, remove));
        AddField("Windowsの保存", Ui.Row(windowsState, removeWindows));
        _host.TextChanged += (_, _) => Refresh();
        _user.TextChanged += (_, _) => Refresh();
        _port.ValueChanged += (_, _) => Refresh();
        _refreshPasswordStatus = Refresh;
        Refresh();

        bool IsRegisteredTarget() => string.Equals(_host.Text.Trim(), registered.Host, StringComparison.OrdinalIgnoreCase) &&
            (int)_port.Value == registered.Port &&
            string.Equals(Result.GatewayHost, registered.GatewayHost, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_user.Text.Trim(), registered.UserName, StringComparison.OrdinalIgnoreCase);

        void ConfirmDelete(string message, Func<bool> delete)
        {
            var confirmation = new NoticeDialog(message, true, "削除");
            confirmation.AcceptButton = confirmation.CancelButton;
            confirmation.ActiveControl = (Control?)confirmation.CancelButton;
            SettingsWindow.Show(this, confirmation, result =>
            {
                if (result == DialogResult.OK && IsRegisteredTarget())
                    Delete(delete);
            });
        }

        void Delete(Func<bool> delete)
        {
            try
            {
                if (!delete())
                    ShowError("保存内容が変わりました。表示を確認してやり直してください。");
                Refresh();
            }
            catch (Win32Exception ex)
            {
                ShowError($"保存した資格情報を削除できませんでした。{ex.Message}");
            }
        }

        void Refresh()
        {
            windowsCredential = null;
            appCredential = null;
            remove.Enabled = removeWindows.Enabled = false;
            bool isRegistered = IsRegisteredTarget();
            if (enter is not null)
                enter.Enabled = isRegistered;
            if (!isRegistered)
            {
                state.Text = windowsState.Text = "接続先を保存して確認";
                return;
            }

            try
            {
                appCredential = passwords.FindEntry(registered.Id);
                remove.Enabled = appCredential is not null;
                state.Text = appCredential is null ? "保存なし" :
                    appCredential.Matches(registered) ? "保存済み" : "以前の接続情報で保存済み";
            }
            catch (Win32Exception) { state.Text = "保存状態を確認できません"; }

            try
            {
                windowsCredential = WindowsRdpCredential.Find(registered);
                removeWindows.Enabled = windowsCredential is not null;
                windowsState.Text = windowsCredential is { } entry ? $"保存済み（{entry.Kind}）" : "保存なし";
            }
            catch (Win32Exception) { windowsState.Text = "保存状態を確認できません"; }
        }
    }

    protected override void ReadValues()
    {
        if (Result.GatewayHost.Length > 0 && Result.Monitors.Mode == MonitorMode.EmbeddedDual)
            throw new InvalidDataException("RD Gatewayでは「画面構成・表示先」でWindows標準（ActiveX）を選択してください。");
        if (string.IsNullOrWhiteSpace(_host.Text))
            throw new InvalidDataException("PC名またはIPアドレスを入力してください。");
        string host = _host.Text.Trim();
        string name = _name.Text.Trim();
        if (name.Length == 0)
        {
            name = _isNew && host.Count(ch => ch == '.') == 3 &&
                IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork
                    ? host[(host.LastIndexOf('.') + 1)..] : host;
        }
        string group = _group.Text.Trim();
        if (group != Result.Group && GroupMoveEditor.IsReserved(group))
            throw new InvalidDataException("このグループ名は予約されています。");
        var edited = Result with
        {
            Name = name, Host = host, UserName = _user.Text.Trim(),
            Group = group, Tags = _tags.Text.Trim(),
            Favorite = _favorite.Checked, Port = (int)_port.Value,
            RememberLastConnection = _remember.Checked,
            AutomaticResolution = Result.Monitors.Mode == MonitorMode.Single &&
                Equals(_resolutionChoice.SelectedItem, ResolutionComboBox.AutomaticChoice),
            Options = _options.Read() with { ShrinkToFit = _shrink.Checked, EnlargeToFit = _enlarge.Checked },
            InheritFromGroup = _inherit.Where(pair => pair.Value.Checked)
                .Aggregate(InheritedSettings.None, (fields, pair) => fields | pair.Key)
        };
        if (edited.Monitors is { Mode: MonitorMode.Single, Layout: { } layout })
        {
            var screen = layout.Screens[0] with { Resolution = new(edited.Options.Width, edited.Options.Height),
                LockAspectRatio = edited.Options.LockAspectRatio };
            edited = edited with { Monitors = edited.Monitors with { Layout = layout with { Screens = [screen] } } };
        }
        var clipboard = _clipboard.SelectedIndex > 0 ? (ClipboardMode?)(_clipboard.SelectedIndex - 1) : null;
        edited = edited with { TransferMode = _transferMethod.SelectedIndex > 0 ? (FileTransferMode?)(_transferMethod.SelectedIndex - 1) : null };
        if (clipboard != _originalClipboard)
            edited = edited with { Clipboard = clipboard, AutomaticClipboard = null };
        edited.Validate();
        if (_save?.Invoke(edited) is string error)
            throw new IOException(error);
        Result = edited;
    }
}

internal sealed class ConnectionRouteEditor : EditorForm
{
    private readonly TextBox _gateway;
    private readonly TextBox _mac;
    private readonly TextBox _broadcast;
    internal Profile Result { get; private set; }

    internal ConnectionRouteEditor(Profile profile, bool lockTarget) : base("接続経路・起動")
    {
        Result = profile;
        _gateway = new TextBox { Text = profile.GatewayHost, ReadOnly = lockTarget, PlaceholderText = "空欄なら直接接続" };
        _mac = new TextBox { Text = profile.WakeMac, PlaceholderText = "例　00-11-22-33-44-55" };
        _broadcast = new TextBox { Text = profile.WakeBroadcast, PlaceholderText = "空欄なら 255.255.255.255" };
        AddField("RD Gateway", _gateway);
        AddField("起動先のMAC", _mac);
        AddField("起動パケット送信先", _broadcast);
    }

    protected override void ReadValues()
    {
        string mac = _mac.Text.Trim();
        var updated = Result with { GatewayHost = _gateway.Text.Trim(), WakeMac = mac, WakeBroadcast = _broadcast.Text.Trim() };
        updated.ValidateRoute();
        Result = updated;
    }
}

internal sealed class NameEditor : EditorForm
{
    private readonly TextBox _name = new();
    internal string Value => _name.Text.Trim();

    internal NameEditor(string title, string label, string initial) : base(title)
    {
        _name.Text = initial;
        AddField(label, _name);
    }

    protected override void ReadValues()
    {
        if (Value.Length == 0)
            throw new InvalidDataException("名前を入力してください。");
    }
}

internal sealed record SessionDisplaySettings(bool Shrink, bool Enlarge, bool ShortcutsToRemote, bool ReleaseFocusWithAltCtrl);

internal sealed class SessionOptionsEditor : EditorForm
{
    private readonly OptionsFields _fields;
    private readonly bool _embeddedMonitor;
    private readonly ResolutionPresetStore? _resolutions;
    private readonly CheckBox _addResolution = new() { Text = "解像度の候補に追加する", AutoSize = true };
    private readonly CheckBox _save = new() { Text = "有効にすると次回もこの設定で接続します", AutoSize = true };
    private readonly CheckBox _shrink = new() { Text = "縮小表示", AutoSize = true };
    private readonly CheckBox _enlarge = new() { Text = "拡大表示", AutoSize = true };
    private readonly CheckBox _shortcuts = new() { Text = "キーを接続先へ", AutoSize = true };
    private readonly CheckBox _releaseFocus = new()
    {
        Text = "Alt+Ctrlで手元に戻る", AccessibleName = "Alt+Ctrlで手元に戻る", AutoSize = true,
        AccessibleDescription = "AltとCtrlだけを押して離すと接続先から手元にフォーカスが戻ります。"
    };
    internal SessionOptions Result { get; private set; }
    internal bool SaveDefault => _save.Checked;
    internal SessionDisplaySettings Display => new(_shrink.Checked, _enlarge.Checked, _shortcuts.Checked, _releaseFocus.Checked);

    internal SessionOptionsEditor(string target, SessionOptions options, Func<Task<RemoteAudioSnapshot>>? loadRemoteOutput = null,
        SessionDisplaySettings? display = null, ScreenshotPreferences? screenshots = null, ResolutionPresetStore? resolutions = null,
        bool embeddedMonitor = false)
        : base("現在の接続設定", "適用")
    {
        Result = options;
        _embeddedMonitor = embeddedMonitor;
        _resolutions = resolutions;
        _fields = new OptionsFields(options, loadRemoteOutput);
        AddField("変更する接続", new Label { Text = target, AutoSize = true, MaximumSize = new Size(430, 0) });
        AddField(embeddedMonitor ? "各画面の解像度" : "解像度", _fields.SizeInput);
        AddField("", _fields.AspectLock);
        if (_resolutions is not null)
        {
            AddField("解像度の候補", _fields.CreatePresetPicker(_resolutions));
            AddField("", _addResolution);
        }
        if (!embeddedMonitor)
        {
            AddField("マイク", _fields.Input);
            AddField("スピーカー", _fields.Output);
            AddField("接続先の再生機器", _fields.RemoteOutput.Control);
        }
        if (display is not null)
        {
            _shrink.Checked = display.Shrink;
            _enlarge.Checked = display.Enlarge;
            _shortcuts.Checked = display.ShortcutsToRemote;
            _releaseFocus.Checked = display.ReleaseFocusWithAltCtrl;
            _shortcuts.AccessibleDescription = "変更するとこの接続を再接続します。";
            if (embeddedMonitor)
                AddField("画面", Ui.Row(_shrink, _enlarge));
            else
                AddField("画面と入力", Ui.Row(_shrink, _enlarge, _shortcuts));
            AddField(embeddedMonitor ? "入力" : "", _releaseFocus);
        }
        if (screenshots is not null)
        {
            var configure = Ui.Button("保存先を設定", async (_, _) =>
            {
                using var editor = new ScreenshotFolderEditor(screenshots);
                await SettingsWindow.ShowAsync(this, editor);
            });
            AddField("スクリーンショット", configure);
        }
        AddField("次回からも使う", _save);
        if (!embeddedMonitor)
            Shown += async (_, _) => await _fields.RemoteOutput.RefreshAsync();
    }

    protected override void ReadValues()
    {
        if (!_embeddedMonitor)
            _fields.CheckAvailable();
        SessionOptions options = _fields.Read();
        if (_embeddedMonitor)
            options = Result with { Width = options.Width, Height = options.Height, LockAspectRatio = options.LockAspectRatio };
        if (_addResolution.Checked)
            _resolutions?.Add(new ResolutionPreset(options.Width, options.Height));
        Result = options;
    }
}

internal sealed class ScreenshotFolderEditor : EditorForm
{
    private readonly ScreenshotPreferences _preferences;
    private readonly TextBox _folder = new() { PlaceholderText = @"例　C:\Screenshots" };

    internal ScreenshotFolderEditor(ScreenshotPreferences preferences) : base("スクリーンショットの設定")
    {
        _preferences = preferences;
        try
        {
            _folder.Text = preferences.Folder();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            AddField("設定の読み込み", new Label { Text = ex.Message, AutoSize = true, MaximumSize = new Size(420, 0) });
        }
        AddField("PNG保存先", _folder);
        AddField("", Ui.Label("空欄の場合はクリップボードのみ。"));
    }

    protected override void ReadValues() => _preferences.Save(_folder.Text);
}

internal sealed class AccountEditor : EditorForm
{
    private readonly TextBox _user = new();
    private readonly CheckBox _save = new() { Text = "この接続先にアカウント名を保存する", AutoSize = true };
    internal string UserName { get; private set; } = "";
    internal bool SaveAccount => _save.Checked;

    internal AccountEditor(Profile profile, bool allowSave = false) : base("RDPに使うアカウント", "接続")
    {
        AddField("接続先", new Label { Text = profile.Host, AutoSize = true });
        AddField("利用アカウント", _user);
        if (allowSave)
            AddField("", _save);
    }

    protected override void ReadValues()
    {
        UserName = _user.Text.Trim();
        if (UserName.Length == 0)
            throw new InvalidDataException("接続先のWindowsアカウントを入力してください。");
    }
}

internal sealed class OptionsFields
{
    private readonly SessionOptions _original;
    private readonly AspectResolutionFields _size;
    internal Control SizeInput { get; }
    internal CheckBox AspectLock => _size.Lock;
    internal ComboBox Input { get; }
    internal ComboBox Output { get; }
    internal RemoteOutputField RemoteOutput { get; }

    internal OptionsFields(SessionOptions options, Func<Task<RemoteAudioSnapshot>>? loadRemoteOutput = null, bool inlineAspect = false)
    {
        _original = options;
        _size = new AspectResolutionFields(new(options.Width, options.Height), options.LockAspectRatio);
        SizeInput = inlineAspect ? Ui.Row(_size.Lock, _size.Width, Ui.Label("×"), _size.Height) :
            Ui.Row(_size.Width, Ui.Label("×"), _size.Height);
        Input = DeviceList(capture: true, options.Microphone);
        Output = DeviceList(capture: false, options.Speaker);
        RemoteOutput = new RemoteOutputField(options.RemoteSpeaker, loadRemoteOutput);
        RemoteOutput.Control.Enabled = IsRemotePlayback;
        Output.SelectedIndexChanged += (_, _) => RemoteOutput.Control.Enabled = IsRemotePlayback;
    }

    private bool IsRemotePlayback => ((DeviceItem)Output.SelectedItem!).Choice.Id == AudioChoice.RemotePlayback.Id;

    internal SessionOptions Read() => _original with
    {
        Width = _size.Size.Width,
        Height = _size.Size.Height,
        LockAspectRatio = AspectLock.Checked,
        Microphone = ((DeviceItem)Input.SelectedItem!).Choice,
        Speaker = ((DeviceItem)Output.SelectedItem!).Choice,
        RemoteSpeaker = IsRemotePlayback ? RemoteOutput.Selected : null
    };

    internal void CheckAvailable()
    {
        if (Input.SelectedItem is DeviceItem { Available: false } microphone)
            throw new InvalidDataException($"マイク「{microphone.Choice.Name}」を利用できません。機器を選び直してください。");
        if (Output.SelectedItem is DeviceItem { Available: false } speaker)
            throw new InvalidDataException($"スピーカー「{speaker.Choice.Name}」を利用できません。機器を選び直してください。");
        if (IsRemotePlayback)
            RemoteOutput.CheckAvailable();
    }

    internal static IEnumerable<(AudioChoice Choice, string Label)> AvailableDevices(bool capture)
    {
        yield return (AudioChoice.Disabled, capture ? "録音しない" : "再生しない");
        yield return (AudioChoice.Default, "Windowsの既定");
        if (!capture)
            yield return (AudioChoice.RemotePlayback, AudioChoice.RemotePlayback.Name);
        foreach (var device in ListDevices(capture).Where(device => device.Id != AudioChoice.Default.Id &&
                     device.Id != AudioChoice.Disabled.Id && device.Id != AudioChoice.RemotePlayback.Id))
            yield return (device, device.Name);
    }

    private static IReadOnlyList<AudioChoice> ListDevices(bool capture)
    {
        try
        {
            return AudioDevices.List(capture);
        }
        catch (COMException)
        {
            return [];
        }
    }

    internal void SetSizeEditable(bool editable) => _size.Width.Enabled = _size.Height.Enabled = editable;

    internal void SetResolution(ResolutionPreset size, bool lockAspectRatio)
    {
        _size.SetPreset(size);
        AspectLock.Checked = lockAspectRatio;
    }

    internal ComboBox CreatePresetPicker(ResolutionPresetStore store)
    {
        var picker = new ResolutionComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 260 };
        picker.LoadChoices(store);
        picker.SelectionChangeCommitted += (_, _) =>
        {
            if (picker.SelectedItem is ResolutionPreset preset)
                _size.SetPreset(preset);
        };
        return picker;
    }

    private static ComboBox DeviceList(bool capture, AudioChoice current)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (var (choice, label) in AvailableDevices(capture))
            box.Items.Add(new DeviceItem(choice, label));
        int index = box.Items.Cast<DeviceItem>().ToList().FindIndex(item => item.Choice.Id == current.Id);
        if (index < 0)
            index = box.Items.Add(new DeviceItem(current, $"{current.Name}（利用不可）", false));
        box.SelectedIndex = index;
        return box;
    }

    private sealed record DeviceItem(AudioChoice Choice, string Text, bool Available = true)
    {
        public override string ToString() => Text;
    }
}
