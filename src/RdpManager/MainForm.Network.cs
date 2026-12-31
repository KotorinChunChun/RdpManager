using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private LocalRdpTarget _localTarget = new();

    private bool IsLocalTarget(Profile profile) =>
        _localTarget.Matches(profile, _reachability.GetResult(profile.ProbeEndpoint)?.Addresses);

    private bool RejectLocalTarget(Profile profile)
    {
        _localTarget = new();
        if (!IsLocalTarget(profile)) return false;
        ShowFailure(LocalRdpTarget.Message);
        return true;
    }

    private string? _catalogSortColumn;
    private bool _catalogSortDescending;
    private readonly Queue<(Guid ProfileId, DateTimeOffset Time, string Text)> _sessionNetworkLog = new();

    private string? CatalogValue(ConnectionEntry entry, string column)
    {
        Profile? target = entry.Target;
        var observation = column is "ip" or "ping" or "status" && target is not null
            ? _reachability.GetResult(target.ProbeEndpoint) : null;
        return column switch
        {
            "name" when target is not null && IsLocalTarget(target) =>
                $"【自端末】{(entry.Profile?.Favorite == true ? "★  " : "")}{entry.Name}",
            "name" => entry.Profile?.Favorite == true ? $"★  {entry.Name}" : entry.Name,
            "group" => target is null ? "" : GroupDisplayName(target.Group),
            "host" => target is { Port: not 3389 } ? $"{target.Host} : {target.Port}" : entry.Host,
            "ip" => observation is null ? "—" : observation.Addresses.Length == 0 ? "取得できません" : observation.Addresses,
            "ping" => observation is null ? "—" : observation.PingMilliseconds is long ms ? $"{ms} ms" : observation.Ping,
            "account" => _global.ShowCatalogAccounts ? target?.UserName : null,
            "tags" => target?.Tags ?? "RDP取込",
            "resolution" => entry.Session?.Managed is { HasConnection: true } managed ? $"{managed.DesktopSize.Width} × {managed.DesktopSize.Height}" :
                target is not null ? CatalogResolution(target) : "",
            _ => entry.Session is null && entry.LanConnected is null && observation?.TcpReachable == false ? "到達不可" : entry.Status
        };
    }

    private void SortCatalog(DataGridViewColumn column)
    {
        _catalogSortDescending = _catalogSortColumn == column.Name && !_catalogSortDescending;
        _catalogSortColumn = column.Name;
        foreach (DataGridViewColumn item in _catalog.Columns)
            item.HeaderCell.SortGlyphDirection = item != column ? SortOrder.None :
                _catalogSortDescending ? SortOrder.Descending : SortOrder.Ascending;
        RefreshCatalog();
    }

    private IReadOnlyList<ConnectionEntry> SortEntries(List<ConnectionEntry> entries)
    {
        if (_catalogSortColumn is not { } column) return entries;
        if (column == "ping")
        {
            var measured = entries.Select(entry => (Entry: entry, Ping: entry.Target is { } target
                ? _reachability.GetResult(target.ProbeEndpoint)?.PingMilliseconds : null));
            return measured.OrderBy(item => item.Ping is null)
                .ThenBy(item => _catalogSortDescending ? -item.Ping : item.Ping)
                .Select(item => item.Entry).ToArray();
        }
        string? Key(ConnectionEntry entry) => column == "name" ? entry.Name : CatalogValue(entry, column);
        if (column == "resolution")
        {
            long ResolutionKey(ConnectionEntry entry)
            {
                if (entry.Session?.Managed is { HasConnection: true } session)
                    return (long)session.DesktopSize.Width * (SessionOptions.MaxDimension + 1) + session.DesktopSize.Height;
                if (entry.Target is not { } target) return -1;
                var effective = EffectiveConnection(target);
                return effective.AutomaticResolution ? 0 : (long)effective.Profile.Options.Width *
                    (SessionOptions.MaxDimension + 1) + effective.Profile.Options.Height;
            }
            return (_catalogSortDescending ? entries.OrderByDescending(ResolutionKey) : entries.OrderBy(ResolutionKey)).ToArray();
        }
        return (_catalogSortDescending ? entries.OrderByDescending(Key, StringComparer.CurrentCultureIgnoreCase) :
            entries.OrderBy(Key, StringComparer.CurrentCultureIgnoreCase)).ToArray();
    }

    private void AppendSessionNetworkLog(Guid id, DateTimeOffset time, string action, string detail)
    {
        if (_sessionNetworkLog.Count == 240) _sessionNetworkLog.Dequeue();
        _sessionNetworkLog.Enqueue((id, time, detail.Length == 0 ? action : $"{action}　{detail}"));
    }

    private void ShowNetworkLog(string title, Profile[] profiles) => ShowNetworkLogFor(this, title, profiles);

    private void ShowNetworkLogFor(Form owner, string title, Profile[] profiles)
    {
        var workArea = Screen.FromControl(owner).WorkingArea;
        using var dialog = new Form
        {
            Text = WindowTitle.Create($"通信ログ - {title}"), StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(Math.Min(820, workArea.Width - 48), Math.Min(520, workArea.Height - 80)),
            Font = Ui.Body, BackColor = Ui.Canvas, MinimizeBox = false, ShowInTaskbar = false
        };
        var log = new TextBox
        {
            ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            Dock = DockStyle.Fill, Font = Ui.Body, AccessibleName = "直近の通信ログ"
        };
        var close = Ui.Button("閉じる", primary: true);
        close.DialogResult = DialogResult.Cancel;
        var copy = Ui.Button("テキストをコピー");
        copy.AutoSize = true;
        copy.Click += (_, _) =>
        {
            try { _profileClipboard.Write(log.Text); copy.Text = "コピーしました"; }
            catch (ExternalException ex)
            {
                copy.Text = "コピーできません";
                copy.AccessibleDescription = ex.Message;
            }
        };
        var refresh = Ui.Button("更新", (_, _) => { RefreshLog(); copy.Text = "テキストをコピー"; });
        var layout = Ui.Vertical(SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(10);
        layout.Controls.Add(log, 0, 0);
        layout.Controls.Add(Ui.Row(copy, refresh, close), 0, 1);
        dialog.Controls.Add(layout);
        dialog.CancelButton = close;
        RefreshLog();
        dialog.ShowDialog(owner);

        void RefreshLog()
        {
            var logs = profiles.SelectMany(profile =>
            {
                var endpoint = profile.ProbeEndpoint;
                var probes = _reachability.GetLog(endpoint).Select(probe => (probe.Time,
                    $"{profile.Name} [{endpoint.Host}:{endpoint.Port}] {(probe.Retry ? "再確認　" : "")}" +
                    $"{probe.Result.NameResolution}　Ping {probe.Result.Ping}　{probe.Result.Tcp}"));
                return probes.Concat(_sessionNetworkLog.Where(item => item.ProfileId == profile.Id)
                    .Select(item => (item.Time, $"{profile.Name}　{item.Text}")));
            });
            string[] lines = logs.OrderByDescending(item => item.Time).Take(500)
                .Select(item => $"{item.Time:HH:mm:ss}　{item.Item2}").ToArray();
            log.Text = lines.Length == 0 ? "通信ログはまだありません。" : string.Join(Environment.NewLine, lines);
            log.Select(0, 0);
        }
    }
}
