using System.ComponentModel;
using System.Security;
using System.Security.Cryptography;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private int[]? _selectedRemoteScreens;
    private Guid[]? _selectedRemoteScreenIds;
    private int _selectedRemoteMonitor => _selectedRemoteScreens is [int screen] ? screen : -1;
    private ResolutionPreset[] _layoutMenuResolutions = [];
    private bool _promptForPassword;
    private string? _monitorSwitchOrigin;

    private void ShowMonitorSwitch(ToolbarButton button)
    {
        Control anchor = button.CommandAnchor;
        _monitorSwitchOrigin = _fullScreen ? Screen.FromControl(anchor).DeviceName : null;
        _dualLayoutMenu.Show(anchor, new Point(0, anchor.Height));
    }
    private sealed record DualConnection(byte[] Pin, byte[] Password, EmbeddedMonitorLayout Layout,
        bool SavePassword = false, bool FromStore = false, string? ManualAccount = null);

    private DualConnection? PrepareDualConnection(SettingsRequest request, (string Account, byte[] Password)? manual = null)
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
            return manual is { } supplied
                ? new(pin, supplied.Password.ToArray(), layout, ManualAccount: supplied.Account)
                : ReadDualConnection(pin, layout);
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
            {
                _clipboardWarnings.ForgetRemote();
                clipboard.AllowClipboard = () => HasConnection && _dualView == view &&
                    PreferredClipboardMode != ClipboardMode.Off && !RdpView.LocalClipboardIsDisabled();
                clipboard.ReadyChanged += () =>
                {
                    if (_dualView == view && !_closing)
                        UpdateClipboardTools(busy: !HasConnection);
                };
                clipboard.ProgressChanged += progress =>
                {
                    if (_dualView == view && !_closing) ShowClipboardProgress(progress);
                };
                clipboard.TransferFailed += reason =>
                {
                    if (_dualView == view && !_closing) ClipboardTransferFailed(clipboard, reason);
                };
            }
            if (_selectedRemoteScreenIds is { } selectedIds)
            {
                _selectedRemoteScreens = selectedIds.Select(id => Array.IndexOf(connection.Layout.ScreenIds, id))
                    .Where(index => index >= 0).ToArray();
                if (_selectedRemoteScreens.Length == 0)
                {
                    _selectedRemoteScreens = null;
                    _selectedRemoteScreenIds = null;
                }
            }
            else if (_selectedRemoteScreens?.Any(index => index >= connection.Layout.Monitors.Length) == true)
                _selectedRemoteScreens = null;
            if (request.FullScreenDestinations is { } destinations)
                RememberFullScreenDestinations(destinations);
            view.SelectMonitors(_selectedRemoteScreens);
            view.GotFocus += (_, _) =>
            {
                if (_dualView != view) return;
                ActivateClipboardInput();
                RemoteInputFocused?.Invoke();
            };
            _surface.Controls.Add(view);
            if (_fullScreen)
                UpdateFullScreenOutputs();
            UpdateDualDesktopSize();
            var target = connection.ManualAccount is { } account ? _profile with { UserName = account } : _profile;
            RdpDisconnectInfo? result = await view.RunAsync(target, connection.Pin, connection.Password, () =>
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
            }, request.Options);
            if (result is not null && _dualView == view && !IsDisposed)
            {
                if (connection.FromStore && result.LogonUnconfirmed)
                {
                    _promptForPassword = true;
                    result = result with { Description = "保存した情報で接続できませんでした。ユーザー名とパスワードを入力し直してください。" };
                }
                Disconnected(result);
            }
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException)
        {
            if (!_closing && !IsDisposed && _dualView == view)
                HandleConnectionStartFailure(ex);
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
        ShowMonitorResolution(index, previous);
        if (previous == size)
            return;
        var sizes = view.MonitorLayout.Resolutions;
        sizes[index] = size;
        try
        {
            Reconnect(_request with { Options = CurrentOptions, SaveDefault = false,
                MonitorLayout = view.MonitorLayout.WithResolutions(sizes), ResolutionOnly = true, RememberLayout = true },
                change: $"画面 {index + 1} の解像度　{previous} → {size}");
        }
        catch (InvalidDataException ex)
        {
            string? available = null;
            foreach (ResolutionPreset candidate in ResolutionPresetStore.DefaultSizes.OrderByDescending(item => (long)item.Width * item.Height))
            {
                sizes[index] = candidate;
                try { _ = view.MonitorLayout.WithResolutions(sizes); available = candidate.ToString(); break; }
                catch (InvalidDataException) { }
            }
            ReportError(available is null ? ex.Message : $"{ex.Message}\n現在の配置での最大候補　{available}");
        }
    }

    private void ShowMonitorResolutionMenu(Control anchor, IReadOnlyList<QuickResolutionField>? fields = null)
    {
        while (_monitorResolutionMenu.Items.Count > 0)
            _monitorResolutionMenu.Items[0].Dispose();
        if (!UsesDualMonitor && fields is null) fields = [_resolution];
        fields ??= _fullScreenOutputs is { Length: > 0 } outputs
            ? outputs[0].Sources.Select(index => _monitorResolutions[index]).ToArray()
            : _monitorResolutions.Take(RemoteMonitorCount).ToArray();
        foreach (var field in fields)
            _monitorResolutionMenu.Items.Add(field.CreateMenuItem());
        _monitorResolutionMenu.Show(anchor, new Point(0, anchor.Height));
    }

    private const int MaximumCombinationScreens = 4;

    private void AddDualLayoutChoice(string label, int[]? screens, ToolStripItemCollection? menu = null)
    {
        var item = new ToolStripMenuItem(label)
        {
            Checked = screens is null ? _selectedRemoteScreens is null : screens.SequenceEqual(_selectedRemoteScreens ?? [])
        };
        item.Tag = screens;
        item.Click += (_, _) => SelectRemoteScreens(screens);
        (menu ?? _dualLayoutMenu.Items).Add(item);
    }

    private void SelectRemoteScreens(int[]? screens)
    {
        if (_fullScreen && screens is [int])
            _singleOutputMonitor = _monitorSwitchOrigin ?? _fullScreenAnchor;
        else
            _singleOutputMonitor = null;
        if (screens is not null && _dualView is { } current && screens.Length == current.MonitorLayout.Monitors.Length)
            screens = null;
        _selectedRemoteScreens = screens;
        _selectedRemoteScreenIds = screens is null || _dualView is not { } activeView ? null :
            screens.Select(index => activeView.MonitorLayout.ScreenIds[index]).ToArray();
        _dualLayoutMenu.Close();
        _dualView?.SelectMonitors(screens);
        SyncDualLayoutChecks();
        if (_fullScreen)
            UpdateFullScreenOutputs();
        UpdateDualDesktopSize();
    }

    private void SyncDualLayoutChecks()
    {
        bool Matches(ToolStripMenuItem choice) => choice.Name == MultipleScreensChoice
            ? _selectedRemoteScreens is { Length: > 1 } selected && !_dualLayoutMenu.Items.OfType<ToolStripMenuItem>()
                .Any(other => other.Tag is int[] screens && screens.SequenceEqual(selected))
            : choice.Tag is int[] screens ? screens.SequenceEqual(_selectedRemoteScreens ?? []) : _selectedRemoteScreens is null;
        foreach (var choice in _dualLayoutMenu.Items.OfType<ToolStripMenuItem>())
        {
            choice.Checked = choice.DropDownItems.Count == 0 && Matches(choice);
            foreach (var nested in choice.DropDownItems.OfType<ToolStripMenuItem>())
                nested.Checked = Matches(nested);
        }
    }

    private const string MultipleScreensChoice = "MultipleScreens";

    private void ChooseMultipleScreens(IReadOnlyList<ResolutionPreset> resolutions)
    {
        _dualLayoutMenu.Close();
        using var dialog = new ScreenSelectionDialog(resolutions, _selectedRemoteScreens);
        if (dialog.ShowDialog(this) == DialogResult.OK)
            SelectRemoteScreens(dialog.SelectedScreens);
    }

    private void UpdateDualDesktopSize()
    {
        if (_dualView is not { } view)
            return;
        UpdateRemoteMonitorCommands();
        for (int index = 0; index < Math.Min(_monitorResolutions.Length, view.MonitorLayout.Monitors.Length); index++)
        {
            var monitor = view.MonitorLayout.Monitors[index];
            ShowMonitorResolution(index, new ResolutionPreset(monitor.Width, monitor.Height));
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
        _toolbar.SetAvailable(!embedded, _resolution.Input);
        _toolbar.SetAvailable(count > 1, _dualLayoutButton);
        if (embedded && _fullScreenOutputs is { Length: > 0 } outputs)
            _toolbar.SetRemoteResolutionScreens(outputs[0].Sources);
        else
            _toolbar.SetRemoteResolutionCount(embedded ? count : 0);
        SyncAdditionalMonitorTools();
        var resolutions = CurrentMonitorLayout?.Resolutions ??
            Enumerable.Repeat(new ResolutionPreset(CurrentOptions.Width, CurrentOptions.Height), count).ToArray();
        if (_layoutMenuResolutions.SequenceEqual(resolutions))
            return;
        _layoutMenuResolutions = resolutions;
        while (_dualLayoutMenu.Items.Count > 0)
            _dualLayoutMenu.Items[0].Dispose();
        // All screens, single screens and combinations are separated by one non-selectable line between non-empty groups.
        AddDualLayoutChoice("すべての画面", null);
        if (resolutions.Length > 0)
            _dualLayoutMenu.Items.Add(new ToolStripSeparator());
        for (int index = 0; index < resolutions.Length; index++)
            AddDualLayoutChoice($"画面 {index + 1}（{resolutions[index]}）", [index]);
        if (resolutions.Length > 2)
            _dualLayoutMenu.Items.Add(new ToolStripSeparator());
        if (resolutions.Length > MaximumCombinationScreens)
        {
            // Five or more screens have 25 or more combinations; one checklist replaces the shortcuts.
            var multiple = new ToolStripMenuItem("複数選択…") { Name = MultipleScreensChoice };
            multiple.Click += (_, _) => ChooseMultipleScreens(resolutions);
            _dualLayoutMenu.Items.Add(multiple);
            SyncDualLayoutChecks();
            return;
        }
        for (int countSelected = 2; countSelected < resolutions.Length; countSelected++)
        {
            var group = resolutions.Length == 4 ? new ToolStripMenuItem($"{countSelected}画面を表示") : null;
            if (group is not null)
                _dualLayoutMenu.Items.Add(group);
            for (int mask = 1; mask < 1 << resolutions.Length; mask++)
            {
                int[] screens = Enumerable.Range(0, resolutions.Length).Where(index => (mask & (1 << index)) != 0).ToArray();
                if (screens.Length == countSelected)
                    AddDualLayoutChoice(string.Join(" ＋ ", screens.Select(index => $"画面 {index + 1}（{resolutions[index]}）")),
                        screens, group?.DropDownItems);
            }
        }
    }
}
