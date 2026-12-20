using RdpManager.RemoteDesktop;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private const string LockedStatus = "アカウントロック中";
    private const string LockNotice = "Windowsアカウントがロックされています。解除時刻は不明です。";
    private bool _accountLocked;
    private long? _reservation;
    private readonly Button _schedule;
    // Only touched on the shared UI thread. Never retain credentials or closed windows.
    private static readonly Dictionary<string, SessionWindow> Retrying = new(StringComparer.OrdinalIgnoreCase);
    private string RetryEndpoint => $"{_profile.Host.TrimEnd('.')}|{_profile.Port}|{_profile.GatewayHost.TrimEnd('.')}";
    private bool ClaimRetry()
    {
        if (Retrying.TryGetValue(RetryEndpoint, out var other)) return other == this;
        Retrying.Add(RetryEndpoint, this);
        return true;
    }

    private void ReleaseRetry()
    {
        if (Retrying.GetValueOrDefault(RetryEndpoint) == this) Retrying.Remove(RetryEndpoint);
    }

    private void AccountLocked()
    {
        _networkRetryTimer.Stop();
        _afterDisconnect = null;
        _restartDeadline = 0;
        _retryAt = long.MaxValue;
        _retryAttempt = 0;
        _reservation = null;
        _credentialRecovery = false;
        _promptForPassword = false;
        _accountLocked = true;
        ReleaseRetry();
        ReleaseView();
        if (_fullScreen) LeaveFullScreen();
        _recordHistory?.Invoke("アカウントロック", "Windowsによる認証拒否");
        SetStatus(LockedStatus, LockNotice);
    }

    private void ScheduleRetry()
    {
        if (_reservation.HasValue) { ReserveRetry(null); return; }
        using var dialog = new DelayEditor();
        if (dialog.ShowDialog(PlacementOwner) == DialogResult.OK && !_closing && _accountLocked)
            ReserveRetry(dialog.Minutes);
    }

    internal void ReserveRetry(int? minutes)
    {
        if (!_accountLocked || _closing) return;
        _networkRetryTimer.Stop();
        _reservation = null;
        ReleaseRetry();
        if (minutes is > 0)
        {
            if (!ClaimRetry()) { SetStatus(LockedStatus, LockNotice + " 同じ接続先で再接続を予約または実行中です。"); return; }
            _reservation = Environment.TickCount64 + minutes.Value * 60000L;
            SetStatus(LockedStatus, $"{LockNotice}\n再接続予定　{DateTime.Now.AddMinutes(minutes.Value):M/d HH:mm:ss}（1回）");
            _networkRetryTimer.Start();
        }
        else SetStatus(LockedStatus, LockNotice);
    }

    private sealed class DelayEditor : EditorForm
    {
        private readonly NumericUpDown _minutes = new() { Minimum = 1, Maximum = 525600, Value = 10 };
        internal int Minutes => (int)_minutes.Value;
        internal DelayEditor() : base("再接続の予約", "予約する", 370) => AddField("待ち時間（分）", _minutes);
        protected override void ReadValues() { }
    }
}
