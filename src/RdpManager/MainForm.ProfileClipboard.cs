using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private readonly (Func<string> Read, Action<string> Write) _profileClipboard;

    private void AddProfileClipboardCommands(ContextMenuStrip menu, Control source, Profile? profile)
    {
        menu.Items.Add(new ToolStripMenuItem("接続先をコピー", null, (_, _) => CopyProfiles(source, profile))
        {
            Enabled = profile is not null,
            ShortcutKeyDisplayString = "Ctrl+C"
        });
        menu.Items.Add(new ToolStripMenuItem("接続先を貼り付け", null, (_, _) => PasteProfiles())
        {
            Enabled = _loadError is null,
            ShortcutKeyDisplayString = "Ctrl+V"
        });
    }

    private void CopyProfiles(Control source, Profile? profile)
    {
        if (profile is null)
            return;
        var selected = source == _catalog ? SelectedCatalogProfileIds() : [];
        var profiles = selected.Contains(profile.Id) ? _profiles.Where(item => selected.Contains(item.Id)) : [profile];
        try
        {
            _profileClipboard.Write(ProfileClipboard.Format(profiles));
            _status.Text = "接続先をコピーしました。";
        }
        catch (Exception ex) when (ex is InvalidDataException or ExternalException)
        {
            ShowFailure($"接続先をコピーできません。{ex.Message}");
        }
    }

    private void PasteProfiles()
    {
        if (_loadError is not null)
            return;
        try
        {
            var incoming = ProfileClipboard.Parse(_profileClipboard.Read());
            var original = _profiles.ToArray();
            var updated = original.ToList();
            var overwritten = new HashSet<Guid>();
            Guid? first = null;
            foreach (var copied in incoming)
            {
                string name = copied.Name;
                var matches = updated.Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length > 0)
                {
                    string? duplicate = ProfileClipboard.AvailableDuplicateName(name, updated.Select(item => item.Name), 9);
                    bool canOverwrite = matches.Length == 1 && !IsClipboardTargetInUse(matches[0]);
                    string action = $"「{name}」は登録済みです。";
                    if (!canOverwrite)
                        action += "\n使用中、または同名が複数あるため上書きできません。";
                    if (duplicate is null)
                        action += "\n_2～_9 はすべて使用中です。";
                    else
                        action += $"\n別名で追加する場合は「{duplicate}」になります。";
                    using var dialog = new NoticeDialog(action, confirm: true, confirmText: "上書き",
                        alternative: duplicate is null ? null : "別名で追加", allowConfirmation: canOverwrite, defaultToCancel: true);
                    DialogResult choice = dialog.ShowDialog(this);
                    if (choice == DialogResult.OK && canOverwrite)
                    {
                        Profile match = matches[0];
                        if (original.Any(item => item.Id == match.Id))
                            overwritten.Add(match.Id);
                        updated[updated.IndexOf(match)] = copied with
                        {
                            Id = match.Id,
                            LastConnectedAt = match.LastConnectedAt,
                            LastWindowDetached = match.LastWindowDetached,
                            LastMethod = SameRegistration(match, copied with { Id = match.Id }) ? match.LastMethod : default,
                            AutoRecording = match.AutoRecording
                        };
                        first ??= match.Id;
                        continue;
                    }
                    if (choice != DialogResult.Yes || duplicate is null)
                        return;
                    name = duplicate;
                }
                var added = copied with { Id = Guid.NewGuid(), Name = name, LastConnectedAt = null, LastWindowDetached = null, LastMethod = default };
                updated.Add(added);
                first ??= added.Id;
            }

            if (!_profiles.SequenceEqual(original) || _profiles.Any(item => overwritten.Contains(item.Id) && IsClipboardTargetInUse(item)))
            {
                ShowFailure("接続先の状態が変わりました。もう一度貼り付けてください。");
                return;
            }
            if (SaveCatalog(updated, first))
                _status.Text = $"接続先を {incoming.Count:N0} 件貼り付けました。";
        }
        catch (Exception ex) when (ex is InvalidDataException or ExternalException)
        {
            ShowFailure($"接続先を貼り付けられません。{ex.Message}");
        }
    }

    private bool IsClipboardTargetInUse(Profile profile) => IsProfileInUse(profile.Id) ||
        _opening.Contains(Endpoint(profile)) || _launchingOfficial.ContainsKey(Endpoint(profile));
}
