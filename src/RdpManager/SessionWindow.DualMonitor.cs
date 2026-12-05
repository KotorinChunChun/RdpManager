using System.ComponentModel;
using System.Security;
using System.Security.Cryptography;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private int _selectedRemoteMonitor = -1;
    private bool _promptForPassword;
    private sealed record DualConnection(byte[] Pin, byte[] Password, EmbeddedMonitorLayout Layout,
        bool SavePassword = false, bool FromStore = false);

    private DualConnection? PrepareDualConnection(SettingsRequest request)
    {
        try
        {
            if (!File.Exists(DualMonitorView.Executable))
                throw new InvalidOperationException("複数画面接続の補助プログラムが見つかりません。");
            if (_profile.GatewayHost.Length != 0)
                throw new InvalidOperationException("アプリ内の複数画面接続は、接続先に直接つなぐ場合に使えます。");
            var layout = request.MonitorLayout ?? EmbeddedMonitorLayout.FromSession(_profile.Monitors,
                new Size(request.Options.Width, request.Options.Height), null, DesktopMonitorMap.Read());
            byte[] pin = DualMonitorView.FindTrustedCertificate(_profile);
            return ReadDualConnection(pin, layout);
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException or SecurityException)
        {
            if (HasConnection)
                ReportError(ex.Message);
            else if (_credentialRecovery)
                WaitForCredentials(ex.Message);
            else if (IsRestarting)
                SetStatus("再起動中", ex.Message);
            else
                SetStatus("接続できません", ex.Message);
        }
        return null;
    }

    private DualConnection? ReadDualConnection(byte[] pin, EmbeddedMonitorLayout layout)
    {
        string? notice = _promptForPassword ? "保存した情報で接続できませんでした。現在のパスワードを入力してください。" : null;
        if (!_promptForPassword)
        {
            try
            {
                if (_passwords.Read(_profile) is { } password)
                    return new(pin, password, layout, FromStore: true);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
            {
                notice = $"保存したパスワードを利用できません。{ex.Message}";
            }
        }
        using var editor = new DualMonitorPasswordDialog(_profile, notice);
        if (editor.ShowDialog(_presentation.FindForm() ?? this) == DialogResult.OK)
            return new(pin, editor.PasswordBytes, layout, SavePassword: editor.SavePassword);
        if (!HasConnection && !_credentialRecovery)
            DisconnectAndClose();
        return null;
    }

    private async Task StartDualConnectionAsync(SettingsRequest request, DualConnection connection)
    {
        DualMonitorView? view = null;
        byte[]? passwordToSave = null;
        try
        {
            if (_closing || IsDisposed)
                return;
            if (connection.SavePassword)
                passwordToSave = connection.Password.ToArray();
            view = new DualMonitorView(connection.Layout,
                RdpView.LocalClipboardIsDisabled() ? ClipboardMode.Off : PreferredClipboardMode);
            _dualView = view;
            if (view.NativeClipboard is { } clipboard)
                clipboard.ReadyChanged += () =>
                {
                    if (_dualView == view && !_closing)
                        UpdateClipboardTools(busy: !HasConnection);
                };
            if (_selectedRemoteMonitor >= connection.Layout.Monitors.Length)
                _selectedRemoteMonitor = -1;
            if (request.FullScreenDestinations is { } destinations)
                _fullScreenDestinations = destinations;
            view.SelectMonitor(_selectedRemoteMonitor);
            view.Enter += (_, _) => view.BeginInvoke(() =>
            {
                if (_dualView == view && HasRemoteFocus(NativeInput.FocusedWindow))
                    RemoteInputFocused?.Invoke();
            });
            _surface.Controls.Add(view);
            if (_fullScreen)
                UpdateFullScreenOutputs();
            UpdateDualDesktopSize();
            RdpDisconnectInfo? result = await view.RunAsync(_profile, connection.Pin, connection.Password, () =>
            {
                if (_dualView != view || _closing)
                    return;
                LoginCompleted();
                FinishSettings(request);
                _ = StartAutomaticRecordingAsync();
                if (passwordToSave is not null)
                {
                    try
                    {
                        _passwords.Save(_profile, passwordToSave);
                        _promptForPassword = false;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
                    {
                        ReportError($"パスワードを保存できませんでした。{ex.Message}");
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(passwordToSave);
                        passwordToSave = null;
                    }
                }
            });
            if (result is not null && _dualView == view && !IsDisposed)
            {
                if (connection.FromStore && result.LogonUnconfirmed)
                {
                    _promptForPassword = true;
                    result = result with { Description = "保存した情報で接続できませんでした。「再接続」でパスワードを入力し直せます。" };
                }
                Disconnected(result);
            }
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException)
        {
            if (!_closing && !IsDisposed && _dualView == view)
            {
                if (_credentialRecovery)
                    WaitForCredentials(ex.Message);
                else
                {
                    ReleaseView();
                    SetStatus("接続できません", ex.Message);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(connection.Password);
            if (passwordToSave is not null)
                CryptographicOperations.ZeroMemory(passwordToSave);
        }
    }

    private void SelectMonitorResolution(int index, ResolutionPreset size)
    {
        if (!HasConnection || !_settings.Enabled || _dualView is not { } view)
            return;
        var current = view.MonitorLayout.Monitors[index];
        var previous = new ResolutionPreset(current.Width, current.Height);
        _monitorResolutions[index].ShowCurrent(previous);
        if (previous == size)
            return;
        var sizes = view.MonitorLayout.Resolutions;
        sizes[index] = size;
        try
        {
            Reconnect(_request with { Options = CurrentOptions, SaveDefault = false, MonitorLayout = view.MonitorLayout.WithResolutions(sizes) },
                change: $"画面 {index + 1} の解像度　{previous} → {size}");
        }
        catch (InvalidDataException ex) { ReportError(ex.Message); }
    }

    private void ShowMonitorResolutionMenu(Control anchor)
    {
        while (_monitorResolutionMenu.Items.Count > 0)
            _monitorResolutionMenu.Items[0].Dispose();
        foreach (var field in _monitorResolutions.Take(RemoteMonitorCount))
            _monitorResolutionMenu.Items.Add(field.CreateMenuItem());
        _monitorResolutionMenu.Show(anchor, new Point(0, anchor.Height));
    }

    private void AddDualLayoutChoice(string label, int index)
    {
        var item = new ToolStripMenuItem(label) { Checked = index == _selectedRemoteMonitor };
        item.Click += (_, _) =>
        {
            _selectedRemoteMonitor = index;
            _dualView?.SelectMonitor(index);
            foreach (ToolStripMenuItem choice in _dualLayoutMenu.Items)
                choice.Checked = choice == item;
            if (_fullScreen)
                UpdateFullScreenOutputs();
            UpdateDualDesktopSize();
        };
        _dualLayoutMenu.Items.Add(item);
    }

    private void UpdateDualDesktopSize()
    {
        if (_dualView is not { } view)
            return;
        UpdateRemoteMonitorCommands();
        for (int index = 0; index < Math.Min(_monitorResolutions.Length, view.MonitorLayout.Monitors.Length); index++)
        {
            var monitor = view.MonitorLayout.Monitors[index];
            _monitorResolutions[index].ShowCurrent(new ResolutionPreset(monitor.Width, monitor.Height));
        }
        SetDesktopSize(view.DisplayedSize.Width, view.DisplayedSize.Height);
    }

    private EmbeddedMonitorLayout? CurrentMonitorLayout => UsesDualMonitor ? _request.MonitorLayout ?? _dualView?.MonitorLayout : null;

    private int RemoteMonitorCount => UsesDualMonitor
        ? CurrentMonitorLayout?.Monitors.Length ?? _profile.Monitors.Layout?.Screens.Length ?? _profile.Monitors.Displays?.Length ?? 2 : 1;

    private void UpdateRemoteMonitorCommands()
    {
        int count = RemoteMonitorCount;
        bool embedded = UsesDualMonitor;
        _toolbar.SetAvailable(!embedded, _resolution.Input, _audio.Microphone, _audio.Speaker, _keyButton);
        _toolbar.SetAvailable(count > 1, _dualLayoutButton);
        _toolbar.SetRemoteResolutionCount(embedded ? count : 0);
        if (_dualLayoutMenu.Items.Count == count + 1)
            return;
        while (_dualLayoutMenu.Items.Count > 0)
            _dualLayoutMenu.Items[0].Dispose();
        bool pair = count == 2 && _profile.Monitors.Displays is null;
        AddDualLayoutChoice(pair ? "左右表示" : "すべての画面", -1);
        for (int index = 0; index < count; index++)
            AddDualLayoutChoice(pair ? index == 0 ? "左画面" : "右画面" : $"画面 {index + 1}", index);
    }
}
