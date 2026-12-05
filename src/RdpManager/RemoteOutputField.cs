using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

namespace RdpManager;

internal sealed class RemoteOutputField
{
    private readonly ComboBox _devices = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 316, AccessibleName = "接続先の再生機器"
    };
    private readonly Label _status = Ui.Label("");
    private readonly Button _refresh;
    private readonly Func<Task<RemoteAudioSnapshot>>? _load;

    internal Control Control { get; }
    internal AudioChoice? Selected => (_devices.SelectedItem as DeviceItem)?.Choice;

    internal RemoteOutputField(AudioChoice? selected, Func<Task<RemoteAudioSnapshot>>? load)
    {
        _load = load;
        _refresh = Ui.Button("機器一覧を更新", async (_, _) => await RefreshAsync());
        _refresh.Visible = load is not null;
        _status.MaximumSize = new Size(424, 0);
        _status.ForeColor = Ui.Muted;
        _status.Text = load is null ? "接続後に選択できます。" : "";
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize);
        layout.AutoSize = true;
        _devices.Margin = new Padding(0, 0, 5, 0);
        var deviceRow = Ui.Row(_devices, _refresh);
        deviceRow.Padding = new Padding(0, 4, 0, 2);
        void FitDeviceRow()
        {
            int buttonHeight = _refresh.Visible ? _refresh.PreferredSize.Height : 0;
            deviceRow.MinimumSize = new Size(0, Math.Max(_devices.PreferredHeight, buttonHeight) + deviceRow.Padding.Vertical);
        }
        _devices.FontChanged += (_, _) => FitDeviceRow();
        _refresh.VisibleChanged += (_, _) => FitDeviceRow();
        deviceRow.DpiChangedAfterParent += (_, _) => FitDeviceRow();
        FitDeviceRow();
        layout.Controls.Add(deviceRow, 0, 0);
        layout.Controls.Add(_status, 0, 1);
        Control = layout;
        Populate(selected, null);
    }

    internal async Task RefreshAsync()
    {
        if (_load is null || !Control.Enabled || !_refresh.Enabled)
            return;
        _refresh.Enabled = false;
        _status.Text = "接続先の機器一覧を取得中";
        try
        {
            RemoteAudioSnapshot snapshot = await _load();
            if (Control.IsDisposed)
                return;
            Populate(Selected, snapshot);
            _status.Text = snapshot.Devices.Count == 0 ? "利用できる再生機器がありません。" : "";
        }
        catch (Exception exception) when (exception is TimeoutException or InvalidOperationException or
                                           OperationCanceledException or IOException or COMException)
        {
            if (!Control.IsDisposed)
                _status.Text = exception.Message;
        }
        finally
        {
            if (!Control.IsDisposed)
                _refresh.Enabled = true;
        }
    }

    internal void CheckAvailable()
    {
        if (_devices.SelectedItem is DeviceItem { Available: false })
            throw new InvalidDataException("接続先の再生機器を選び直してください。");
    }

    private void Populate(AudioChoice? selected, RemoteAudioSnapshot? snapshot)
    {
        _devices.BeginUpdate();
        try
        {
            _devices.Items.Clear();
            _devices.Items.Add(new DeviceItem(null, "接続先の現在の既定を使う", true));
            if (snapshot is not null)
            {
                foreach (var device in snapshot.Devices)
                {
                    string text = device.Id == snapshot.DefaultId ? $"{device.Name}（現在の既定）" : device.Name;
                    _devices.Items.Add(new DeviceItem(device, text, true));
                }
            }
            if (selected is null)
            {
                _devices.SelectedIndex = 0;
                return;
            }
            int index = _devices.Items.Cast<DeviceItem>().ToList().FindIndex(item => item.Choice?.Id == selected.Id);
            if (index < 0)
            {
                string state = snapshot is null ? "保存済み" : "利用不可";
                index = _devices.Items.Add(new DeviceItem(selected, $"{selected.Name}（{state}）", snapshot is null));
            }
            _devices.SelectedIndex = index;
        }
        finally
        {
            _devices.EndUpdate();
        }
    }

    private sealed record DeviceItem(AudioChoice? Choice, string Text, bool Available)
    {
        public override string ToString() => Text;
    }
}
