using System.Globalization;
using RdpManager.Core;

namespace RdpManager;

internal sealed class StorageInfoDialog : Form
{
    internal StorageInfoDialog(bool isTest, string path, int count, string result, Action editGlobal)
    {
        Text = WindowTitle.Create("接続先データの設定");
        Font = Ui.Body;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(610, 244);
        MinimumSize = new Size(480, 265);
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize,
            SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(16);
        var edition = Ui.Label(isTest ? $"検証版　登録 {count:N0} 件" : $"通常版　登録 {count:N0} 件");
        edition.Font = Ui.Bold;
        edition.Margin = new Padding(0, 0, 0, 10);
        var folder = new TextBox { Text = path, ReadOnly = true, Anchor = AnchorStyles.Left | AnchorStyles.Right,
            AccessibleName = "接続先の保存先", Margin = new Padding(0, 0, 8, 0) };
        var global = Ui.Button("アプリ共通設定", (_, _) => editGlobal());
        global.Margin = Padding.Empty;
        var storage = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 9)
        };
        storage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        storage.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        storage.Controls.Add(folder, 0, 0);
        storage.Controls.Add(global, 1, 0);
        var status = new Label { Text = result, Dock = DockStyle.Fill, AccessibleName = "保存結果の詳細" };
        var close = Ui.Button("閉じる", primary: true);
        close.DialogResult = DialogResult.OK;
        var restore = Ui.Button("バックアップから復元");
        restore.DialogResult = DialogResult.Retry;
        var backup = Ui.Button("バックアップを作成");
        backup.DialogResult = DialogResult.Yes;
        foreach (Button action in new[] { close, restore, backup })
            action.Click += (_, _) => { if (!Modal) Close(); };
        layout.Controls.Add(edition, 0, 0);
        layout.Controls.Add(Ui.Label("接続先の保存先"), 0, 1);
        layout.Controls.Add(storage, 0, 2);
        layout.Controls.Add(Ui.Label("保存結果"), 0, 3);
        layout.Controls.Add(status, 0, 4);
        layout.Controls.Add(Ui.Row(close, backup, restore), 0, 5);
        Controls.Add(layout);
        AcceptButton = close;
        CancelButton = close;
    }
}

internal sealed class BackupSelectionDialog : EditorForm
{
    private readonly Dictionary<string, CheckBox> _choices = [];
    internal string[] SelectedItems { get; private set; } = [];

    internal BackupSelectionDialog(IEnumerable<string> included, bool restoring)
        : base(restoring ? "復元する項目" : "バックアップする項目", restoring ? "復元" : "続ける")
    {
        foreach (string name in included)
        {
            var option = new CheckBox { Text = SettingsBackup.Items[name], Checked = true, AutoSize = true };
            _choices.Add(name, option);
            AddField("", option);
        }
    }

    protected override void ReadValues()
    {
        SelectedItems = _choices.Where(choice => choice.Value.Checked).Select(choice => choice.Key).ToArray();
        if (SelectedItems.Length == 0)
            throw new InvalidDataException("項目を1つ以上選んでください。");
    }
}

internal sealed class GlobalSettingsEditor : EditorForm
{
    private static readonly (string Name, int? Rgb)[] BackgroundChoices =
    [
        ("濃紺（標準）", null),
        ("黒", 0x000000),
        ("濃いグレー", 0x282828),
        ("グレー", 0x707070),
        ("白", 0xFFFFFF)
    ];
    private readonly ComboBox _background = new() { Width = 152, AccessibleName = "接続画面の余白色" };
    private readonly Panel _backgroundPreview = new()
    {
        Size = new Size(36, 24), BorderStyle = BorderStyle.FixedSingle, AccessibleName = "余白色のプレビュー"
    };
    private readonly ComboBox _clipboard = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _fullScreen = new() { AutoSize = true, Text = "独立ウィンドウを最大化したら全画面にする" };
    private readonly CheckBox _reconnect = new() { AutoSize = true, Text = "一時的な通信断から自動で再接続する" };
    private readonly CheckBox _confirmReconnect = new() { AutoSize = true, Text = "接続中の設定変更などで再接続する前に確認する" };
    private readonly TextBox _sourceName = new() { Width = 200 };
    private bool _useMachineName;
    private readonly CheckBox _showAccounts = new() { AutoSize = true, Text = "接続先一覧にアカウント名を表示する" };
    private SessionOptions? _newConnectionOptions;
    private readonly GlobalPreferenceStore _store;
    internal GlobalPreferences Settings { get; private set; }

    internal GlobalSettingsEditor(GlobalPreferenceStore store, GlobalPreferences settings, string? loadFailure = null,
        ResolutionPresetStore? resolutions = null, Action? resolutionsSaved = null)
        : base("アプリ共通設定")
    {
        _store = store;
        Settings = settings;
        _newConnectionOptions = settings.NewConnectionOptions;
        _clipboard.Items.AddRange(["ボタンで同期", "常時双方向・テキストのみ", "常時双方向・テキスト、画像、ファイル", "同期しない"]);
        _clipboard.SelectedIndex = (int)settings.Clipboard;
        _fullScreen.Checked = settings.FullScreenOnMaximize;
        _reconnect.Checked = settings.AutoReconnect;
        _confirmReconnect.Checked = settings.ConfirmReconnect;
        if (loadFailure is not null)
            AddField("読み込み失敗", new TextBox
            {
                Text = loadFailure.Replace("\n", Environment.NewLine), Multiline = true, ReadOnly = true, Height = 88,
                ScrollBars = ScrollBars.Vertical, AccessibleName = "アプリ共通設定の読み込み失敗の詳細"
            });
        AddField("新規接続先", Ui.Button("初期値を編集", (_, _) =>
        {
            var editor = new NewConnectionDefaultsEditor(_newConnectionOptions ?? SessionOptions.Default);
            SettingsWindow.Show(this, editor, result =>
            {
                if (result == DialogResult.OK) _newConnectionOptions = editor.Options;
            });
        }));
        if (resolutions is not null)
            AddField("解像度の候補", Ui.Button("候補を編集", (_, _) => EditResolutions(resolutions, resolutionsSaved)));
        AddField("クリップボード", _clipboard);
        AddField("", new Label
        {
            AutoSize = true, MaximumSize = new Size(400, 0),
            Text = "次回接続から適用。テキスト限定モードや標準の手動同期が使えないときは、接続先で音声補助プログラムを --clipboard-text 付きで起動してください。"
        });
        _sourceName.Text = settings.FullScreenSourceName ?? Environment.MachineName;
        _useMachineName = settings.FullScreenSourceName is null;
        _sourceName.TextChanged += (_, _) => _useMachineName = false;
        AddField("接続元の表示名", Ui.Row(_sourceName, Ui.Button("PC名に戻す", (_, _) =>
        {
            _sourceName.Text = Environment.MachineName;
            _useMachineName = true;
        })));
        AddField("最大化時の動作", _fullScreen);
        _showAccounts.Checked = settings.ShowCatalogAccounts;
        AddField("接続先一覧", _showAccounts);
        AddField("通信断", _reconnect);
        AddField("再接続の確認", _confirmReconnect);
        _background.Items.AddRange(BackgroundChoices.Select(choice => choice.Name).ToArray());
        _background.TextChanged += (_, _) => _backgroundPreview.BackColor = TryReadBackground(out int? rgb)
            ? Ui.DesktopBackground(rgb) : SystemColors.Control;
        _background.Text = BackgroundChoices.FirstOrDefault(choice => choice.Rgb == settings.DesktopBackgroundRgb).Name ??
            $"#{settings.DesktopBackgroundRgb:X6}";
        AddField("接続画面の余白色", Ui.Row(_background, _backgroundPreview, Ui.Label("#RRGGBB も指定可")));
    }

    private void EditResolutions(ResolutionPresetStore store, Action? saved)
    {
        try
        {
            SettingsWindow.Show(this, new ResolutionPresetsEditor(store, store.List()), result =>
            {
                if (result == DialogResult.OK) saved?.Invoke();
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowError($"解像度の候補を読み込めません。\n{store.FilePath}\n{ex.Message}");
        }
    }

    protected override void ReadValues()
    {
        if (!TryReadBackground(out int? rgb))
            throw new InvalidDataException("余白色は一覧から選ぶか、#RRGGBB の形式で指定してください。");
        var settings = new GlobalPreferences((ClipboardMode)_clipboard.SelectedIndex, _fullScreen.Checked, _reconnect.Checked,
            _confirmReconnect.Checked, _newConnectionOptions, rgb)
        {
            GroupDefaults = Settings.GroupDefaults,
            ShowCatalogAccounts = _showAccounts.Checked,
            FullScreenSourceName = _useMachineName ? null : _sourceName.Text.Trim()
        };
        _store.Save(settings);
        Settings = settings;
    }

    private bool TryReadBackground(out int? rgb)
    {
        string text = _background.Text.Trim();
        foreach (var choice in BackgroundChoices)
        {
            if (choice.Name == text)
            {
                rgb = choice.Rgb;
                return true;
            }
        }
        if (text.Length == 7 && text[0] == '#' &&
            int.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int value))
        {
            rgb = value;
            return true;
        }
        rgb = null;
        return false;
    }
}

internal sealed class NewConnectionDefaultsEditor : EditorForm
{
    private readonly OptionsFields _fields;
    private readonly CheckBox _shrink = new() { Text = "縮小表示", AutoSize = true };
    private readonly CheckBox _enlarge = new() { Text = "拡大表示", AutoSize = true };
    internal SessionOptions Options { get; private set; }

    internal NewConnectionDefaultsEditor(SessionOptions options) : base("新規接続先の初期値")
    {
        Options = options;
        _fields = new OptionsFields(options);
        _shrink.Checked = options.ShrinkToFit;
        _enlarge.Checked = options.EnlargeToFit;
        AddField("解像度", _fields.SizeInput);
        AddField("", _fields.AspectLock);
        AddField("マイク", _fields.Input);
        AddField("スピーカー", _fields.Output);
        AddField("表示", Ui.Row(_shrink, _enlarge));
    }

    protected override void ReadValues()
    {
        _fields.CheckAvailable();
        Options = _fields.Read() with { ShrinkToFit = _shrink.Checked, EnlargeToFit = _enlarge.Checked, RemoteSpeaker = null };
    }
}

internal sealed class DataPathEditor : EditorForm
{
    private readonly TextBox _path = new();
    internal string SelectedPath { get; private set; } = "";

    internal DataPathEditor(string title, string action, string initialPath, string? columns = null, string hintLabel = "CSVの列")
        : base(title, action)
    {
        _path.Text = initialPath;
        AddField("ファイルパス", _path);
        if (columns is not null)
            AddField(hintLabel, new Label { Text = columns, AutoSize = true, MaximumSize = new Size(400, 0) });
    }

    protected override void ReadValues()
    {
        string raw = _path.Text.Trim().Trim('"');
        if (raw.Length == 0)
            throw new InvalidDataException("ファイルパスを入力してください。");
        SelectedPath = Path.GetFullPath(raw);
    }
}

internal sealed class ConnectionDiagnosticsDialog : Form
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Label _resolution = ResultLabel();
    private readonly Label _ping = ResultLabel();
    private readonly Label _tcp = ResultLabel();

    internal ConnectionDiagnosticsDialog(Profile target, Action<Form>? history = null, Action<string>? log = null,
        string? latestFailure = null)
    {
        Text = WindowTitle.Create("接続診断");
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ForeColor = Ui.Ink;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(650, 332);
        MinimumSize = new Size(480, 306);
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(16);
        bool viaGateway = target.GatewayHost.Length > 0;
        var heading = Ui.Label($"{target.Name}　{target.Address}");
        heading.Font = Ui.Bold;
        var results = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = viaGateway ? 6 : 4, Padding = new Padding(0, 10, 0, 6) };
        results.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        results.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddResult("名前解決", _resolution, 0);
        AddResult("Ping", _ping, 1);
        AddResult(viaGateway ? "Gatewayポート" : "RDPポート", _tcp, 2);
        AddResult("直近の接続失敗", new TextBox { Text = latestFailure ?? "失敗の履歴なし", ReadOnly = true, Dock = DockStyle.Fill }, 3);
        if (viaGateway)
        {
            AddResult("診断先", Ui.Label($"RD Gateway {target.GatewayHost}（TCP 443）"), 4);
            AddResult("接続先PCの到達", Ui.Label("未確認（Gateway 経由）"), 5);
        }
        var close = Ui.Button("閉じる", (_, _) => Close(), primary: true);
        close.DialogResult = DialogResult.Cancel;
        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(results, 0, 1);
        var actions = Ui.Row(close);
        if (history is not null) actions.Controls.Add(Ui.Button("接続履歴", (_, _) => history(this)));
        layout.Controls.Add(actions, 0, 2);
        Controls.Add(layout);
        CancelButton = close;
        Shown += async (_, _) => await RunAsync(target, log);

        void AddResult(string title, Control label, int row)
        {
            results.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / results.RowCount));
            results.Controls.Add(Ui.Label(title), 0, row);
            results.Controls.Add(label, 1, row);
        }
    }

    private static Label ResultLabel() => new() { Text = "確認中", Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };

    private async Task RunAsync(Profile target, Action<string>? log)
    {
        CancellationToken token = _cancel.Token;
        try
        {
            var result = await ConnectionDiagnostics.CheckAsync(target, token);
            if (token.IsCancellationRequested || IsDisposed)
                return;
            _resolution.Text = result.NameResolution;
            _ping.Text = result.Ping;
            _tcp.Text = result.Tcp;
            log?.Invoke($"{result.NameResolution}　{result.Tcp}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            _cancel.Cancel();
            _cancel.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class ConnectionHistoryDialog : Form
{
    internal ConnectionHistoryDialog(Profile profile, IReadOnlyList<ConnectionHistoryEntry> entries)
    {
        Text = WindowTitle.Create("接続履歴");
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ClientSize = new Size(880, 450);
        MinimumSize = new Size(620, 300);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;
        var root = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize);
        root.Padding = new Padding(12);
        var title = Ui.Label($"{profile.Name}　{profile.Address}");
        title.Font = Ui.Bold;
        root.Controls.Add(title, 0, 0);
        var list = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, RowHeadersVisible = false, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, BackgroundColor = Color.White,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders
        };
        list.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        list.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "時刻", Width = 160 });
        list.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "結果", Width = 155 });
        list.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "詳細", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        foreach (var entry in entries)
            list.Rows.Add(entry.When.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss"), entry.Action, entry.Detail);
        if (entries.Count == 0)
            list.Rows.Add("", "履歴はありません", "");
        root.Controls.Add(list, 0, 1);
        var close = Ui.Button("閉じる", (_, _) => Close(), primary: true);
        close.DialogResult = DialogResult.Cancel;
        root.Controls.Add(Ui.Row(close), 0, 2);
        Controls.Add(root);
        CancelButton = close;
    }
}
