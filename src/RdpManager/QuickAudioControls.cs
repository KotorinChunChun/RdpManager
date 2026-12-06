using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class QuickAudioControls : IDisposable
{
    private readonly Func<SessionOptions> _current;
    private readonly Control _desktop;
    private readonly Func<Task<RemoteAudioSnapshot>> _listRemote;
    private readonly Func<bool> _canListRemote;
    private readonly Action<SessionOptions> _apply;
    private readonly ToolTip _hint = new();
    private ContextMenuStrip? _menu;

    internal ToolbarButton Microphone { get; }
    internal ToolbarButton Speaker { get; }
    internal bool IsOpen => _menu?.Visible == true;

    internal QuickAudioControls(Control desktop, Func<SessionOptions> current, Func<Task<RemoteAudioSnapshot>> listRemote,
        Action<SessionOptions> apply, Func<bool>? canListRemote = null)
    {
        _desktop = desktop;
        _current = current;
        _listRemote = listRemote;
        _canListRemote = canListRemote ?? (() => true);
        _apply = apply;
        Microphone = new ToolbarButton("マイク", ToolbarIcon.Microphone, _hint, opensMenu: true);
        Speaker = new ToolbarButton("スピーカー", ToolbarIcon.Speaker, _hint, opensMenu: true);
        Microphone.AccessibleDescription = Speaker.AccessibleDescription = "機器の選択メニューを開く";
        Microphone.Click += async (_, _) => await OpenAsync(Microphone.CommandAnchor, capture: true);
        Speaker.Click += async (_, _) => await OpenAsync(Speaker.CommandAnchor, capture: false);
    }

    internal void Sync(bool enabled)
    {
        if (!enabled)
            _menu?.Close();
        Microphone.Enabled = Speaker.Enabled = enabled;
        var options = _current();
        _hint.SetToolTip(Microphone, $"マイク　{(options.Microphone.Id == AudioChoice.Disabled.Id ? "録音しない" : options.Microphone.Name)}");
        string speaker = (_canListRemote() ? options.RemoteSpeaker?.Name : null) ??
            (options.Speaker.Id == AudioChoice.Disabled.Id ? "再生しない" : options.Speaker.Name);
        _hint.SetToolTip(Speaker, $"スピーカー　{speaker}");
    }

    private async Task OpenAsync(Control anchor, bool capture)
    {
        _menu?.Dispose();
        var menu = new ContextMenuStrip { Font = Ui.Body, ShowItemToolTips = true };
        _menu = menu;
        new RemoteClickMenuDismissal(menu, _desktop);
        SessionOptions options = _current();
        AudioChoice choice = capture ? options.Microphone : options.Speaker;
        foreach (var (device, label) in OptionsFields.AvailableDevices(capture))
        {
            bool selected = device.Id == choice.Id && (capture || options.RemoteSpeaker is null || !_canListRemote());
            menu.Items.Add(Choice(label, selected, value => capture ? value with { Microphone = device } :
                value with { Speaker = device, RemoteSpeaker = null }));
        }
        bool remote = !capture && choice.Id == AudioChoice.RemotePlayback.Id && _canListRemote();
        ToolStripMenuItem? placeholder = null;
        if (remote)
        {
            menu.Items.Add(new ToolStripSeparator());
            placeholder = new ToolStripMenuItem("接続先の機器一覧を取得中") { Enabled = false };
            menu.Items.Add(placeholder);
        }
        menu.Show(anchor, new Point(0, anchor.Height));
        if (placeholder is null)
            return;

        try
        {
            var snapshot = await _listRemote();
            if (_menu != menu || !menu.Visible)
                return;
            if (snapshot.Devices.Count == 0)
            {
                placeholder.Text = "接続先に再生機器がありません";
                return;
            }
            menu.Items.Remove(placeholder);
            placeholder.Dispose();
            foreach (var device in snapshot.Devices)
            {
                string state = device.Id == snapshot.DefaultId ? "（現在の既定）" : "";
                menu.Items.Add(Choice($"接続先の {device.Name}{state}", device.Id == options.RemoteSpeaker?.Id,
                    value => value with { RemoteSpeaker = device }));
            }
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or OperationCanceledException or IOException or COMException)
        {
            if (_menu == menu && menu.Visible)
            {
                placeholder.Text = "接続先の機器一覧を取得できません";
                placeholder.ToolTipText = ex.Message;
            }
        }
    }

    private ToolStripMenuItem Choice(string label, bool selected, Func<SessionOptions, SessionOptions> change)
    {
        var item = new ToolStripMenuItem(label) { Checked = selected };
        item.Click += (_, _) =>
        {
            var before = _current();
            var after = change(before);
            if (after != before)
                _apply(after);
        };
        return item;
    }

    public void Dispose()
    {
        var menu = _menu;
        _menu = null;
        menu?.Dispose();
        _hint.Dispose();
    }

}
