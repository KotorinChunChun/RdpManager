using System.Diagnostics;
using System.Globalization;

namespace RdpManager.RemoteDesktop;

internal sealed class RdpConnectionProgress(Action<string>? report)
{
    private const string Prefix = "RDPMANAGER_STAGE ";
    private const string LayoutReceived = "monitor-layout-received";
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly HashSet<string> _seen = [];

    private static readonly HashSet<string> HelperStages =
    [
        "negotiation-started", "nla-started", "nla-exchange-completed", "activated", "server-logon-notified",
        "monitor-layout-matched", "monitor-layout-mismatch", "first-engine-image",
        "certificate-rejected", "network-failed", "authentication-rejected", "negotiation-failed", "session-ended"
    ];

    internal void Receive(string? line)
    {
        if (line is null || !line.StartsWith(Prefix, StringComparison.Ordinal))
            return;
        string stage = line[Prefix.Length..];
        if (HelperStages.Contains(stage))
            Observe(stage);
        else if (stage.StartsWith(LayoutReceived + " ", StringComparison.Ordinal) &&
                 int.TryParse(stage.AsSpan(LayoutReceived.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture,
                     out int count))
            Observe(LayoutReceived, count);
    }

    internal void Observe(string stage, int? monitorCount = null)
    {
        lock (_seen)
        {
            if (!_seen.Add(stage))
                return;
        }
        string monitors = monitorCount is { } count ? $" monitors={count}" : "";
        report?.Invoke(FormattableString.Invariant($"stage={stage} elapsed_ms={_elapsed.ElapsedMilliseconds}{monitors}"));
    }

    internal string DescribeWait(bool multipleMonitors)
    {
        lock (_seen)
        {
            if (_seen.Contains("frame-buffered"))
                return "本体での初回描画";
            if (multipleMonitors && !_seen.Contains("monitor-layout-matched") &&
                (_seen.Contains("activated") || _seen.Contains("first-engine-image")))
                return "接続先からの画面構成の通知";
            if (_seen.Contains("monitor-layout-matched") || _seen.Contains("activated"))
                return "最初の画像の受信";
            if (_seen.Contains("nla-exchange-completed"))
                return "認証交換後の接続の有効化";
            return _seen.Contains("nla-started") ? "NLA認証の応答" : "接続の開始";
        }
    }
}
