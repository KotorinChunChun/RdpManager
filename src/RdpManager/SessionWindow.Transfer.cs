using RdpManager.Core;
using RdpManager.FileTransfer;

namespace RdpManager;

internal static class TransferOptions
{
    internal static readonly string[] Names = ["RDP 標準", "自動（現在は RDP 標準）", "ストリーミング", "ZIP 一括"];
    internal static ComboBox Choices(bool inherit)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        if (inherit) box.Items.Add("アプリ共通設定に従う");
        box.Items.AddRange(Names);
        return box;
    }
}

internal sealed partial class SessionWindow
{
    private FileTransferMode? _transferOverride;
    private TransferWindow? _transferWindow;
    private FileTransferMode TransferChoice => _transferOverride ?? _profile.TransferMode ?? _preferences().TransferMode;

    private string? DedicatedUnavailable =>
        !HasConnection ? "接続が必要です。" :
        PreferredClipboardMode != ClipboardMode.AutomaticAll ? "ファイルを含む常時双方向同期が必要です。" :
        ClipboardUnavailableReason ?? (!AutomaticClipboardEnabled ? "ファイル同期を開始できません。" : null);

    private void AppendTransferCommands()
    {
        var choice = TransferChoice;
        var methods = new ToolStripMenuItem("転送方式　" + TransferOptions.Names[(int)choice]);
        foreach (var mode in Enum.GetValues<FileTransferMode>())
        {
            var entry = new ToolStripMenuItem(TransferOptions.Names[(int)mode]) { Checked = _transferOverride == mode };
            entry.Click += (_, _) => _transferOverride = mode;
            methods.DropDownItems.Add(entry);
        }
        methods.DropDownItems.Add(new ToolStripSeparator());
        methods.DropDownItems.Add(new ToolStripMenuItem("接続先の設定に従う", null, (_, _) => _transferOverride = null)
            { Checked = _transferOverride is null });
        _clipboardMenu.Items.Add(methods);
        if (choice is FileTransferMode.Stream or FileTransferMode.Zip)
        {
            if (DedicatedUnavailable is { } reason) _clipboardMenu.Items.Add(reason).Enabled = false;
            else _clipboardMenu.Items.Add("送信を準備・受信を再開…", null, (_, _) => OpenTransfer());
        }
        _clipboardMenu.Items.Add("ファイル転送の設定…", null, (_, _) => ShowTransferSettings());
    }

    private void OpenTransfer()
    {
        if (DedicatedUnavailable is { } reason) { ReportError(reason); return; }
        if (_transferWindow is { IsDisposed: false }) { _transferWindow.Activate(); return; }
        _selectClipboardTarget?.Invoke(this, false);
        var peer = $"{ProfileId}/{_profile.Host}/{_profile.Port}/{_profile.UserName}/{_profile.GatewayHost}";
        _transferWindow = new TransferWindow(ProfileName, peer, TransferChoice == FileTransferMode.Zip,
            _preferences().TransferLimitMiB, _ => !IsDisposed && DedicatedUnavailable is null &&
            _isClipboardTarget?.Invoke(this) != false);
        _transferWindow.Show(_presentation.FindForm() ?? this);
    }

    internal void ShowTransferSettings()
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "RdpManager.Helper.exe");
        var reason = DedicatedUnavailable;
        var ready = File.Exists(helper);
        using var dialog = new Form
        {
            Text = WindowTitle.Create("ファイル転送の設定"), StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(530, 292), Font = Ui.Body, MinimizeBox = false, MaximizeBox = false
        };
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12) };
        dialog.Controls.Add(layout);
        var method = TransferOptions.Choices(false);
        method.Width = 250;
        method.SelectedIndex = (int)TransferChoice;
        method.SelectedIndexChanged += (_, _) => _transferOverride = (FileTransferMode)method.SelectedIndex;
        layout.Controls.Add(method);
        var version = ready ? System.Diagnostics.FileVersionInfo.GetVersionInfo(helper).FileVersion : "未配置";
        ready &= version == System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(SessionWindow).Assembly.Location).FileVersion;
        var summary = new Label { AutoSize = true, MaximumSize = new Size(486, 0),
            Text = $"\n手元の Helper　{version}（{(ready ? "利用可" : "本体と同じ版が必要")}）　接続先は現地で確認\n" +
                   (reason ?? "通常の Ctrl+C／Ctrl+V は RDP 標準です。専用転送は両側で開きます。") +
                   "\n\n① Helper を接続先の専用フォルダーへ貼り付けます。\n② 接続先で RdpManager.Helper.exe を開きます。\n③ 両側で同じ方式を選び、送信の準備後に受信します。\n④ 接続先の「終了して保存場所を開く」で不要な EXE を選んで削除できます。\n" };
        layout.Controls.Add(summary);
        layout.SetFlowBreak(summary, true);
        var copy = new Button { Text = "Helper をコピー", AutoSize = true, Enabled = ready && reason is null };
        copy.Click += (_, _) =>
        {
            if (DedicatedUnavailable is not null || !File.Exists(helper)) return;
            try
            {
                _selectClipboardTarget?.Invoke(this, false);
                if (_isClipboardTarget?.Invoke(this) == false) { ReportError("操作対象の接続を確認してください。"); return; }
                Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { helper });
                dialog.Close();
            }
            catch (System.Runtime.InteropServices.ExternalException ex) { ReportError(ex.Message); }
        };
        var open = new Button { Text = "転送を開く", AutoSize = true, DialogResult = DialogResult.OK };
        void Update() => open.Enabled = reason is null && method.SelectedIndex >= (int)FileTransferMode.Stream;
        method.SelectedIndexChanged += (_, _) => Update();
        Update();
        layout.Controls.AddRange([copy, open, new Button { Text = "閉じる", AutoSize = true, DialogResult = DialogResult.Cancel }]);
        if (dialog.ShowDialog(_presentation.FindForm() ?? this) == DialogResult.OK) OpenTransfer();
    }
}
