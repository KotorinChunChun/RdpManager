using System.Diagnostics;
using System.Globalization;

namespace RdpManager.RemoteDesktop;

internal sealed class RdpConnectionProgress(Action<string>? report)
{
    private const string Prefix = "RDPMANAGER_STAGE ";
    private const string LayoutReceived = "monitor-layout-received";
    private const string DisplayControlLimit = "display-control-limit";
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly HashSet<string> _seen = [];

    private static readonly HashSet<string> HelperStages =
    [
        "negotiation-started", "nla-started", "nla-exchange-completed", "activated", "server-logon-notified",
        "monitor-layout-matched", "monitor-layout-mismatch", "first-engine-image",
        "redraw-suppress-resume", "redraw-refresh-rectangle", "redraw-unsupported", "post-logon-redraw-sent",
        "wire-slow-path-graphics", "wire-fast-path-graphics", "wire-egfx-graphics", "graphics-update-decoded",
        "egfx-capabilities-confirmed", "egfx-output-reset", "egfx-output-reset-rejected",
        "certificate-rejected", "network-failed", "authentication-rejected", "negotiation-failed", "session-ended"
    ];

    internal void Receive(string? line)
    {
        if (line is null || !line.StartsWith(Prefix, StringComparison.Ordinal))
            return;
        string stage = line[Prefix.Length..];
        if (HelperStages.Contains(stage))
            Observe(stage);
        else
        {
            int separator = stage.IndexOf(' ');
            if (separator > 0 && stage[..separator] is LayoutReceived or DisplayControlLimit &&
                int.TryParse(stage.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                Observe(stage[..separator], count);
        }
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
            if (_seen.Contains("graphics-update-decoded"))
                return "復号した画像の内蔵エンジンからの出力";
            if (_seen.Contains("wire-slow-path-graphics") || _seen.Contains("wire-fast-path-graphics") ||
                _seen.Contains("wire-egfx-graphics"))
                return "受信した最初の画像更新の復号";
            if (_seen.Contains("post-logon-redraw-sent"))
                return "再描画を要求した後の最初の画像更新";
            if (_seen.Contains("monitor-layout-matched") || _seen.Contains("activated"))
                return "最初の画像の受信";
            if (_seen.Contains("nla-exchange-completed"))
                return "認証交換後の接続の有効化";
            return _seen.Contains("nla-started") ? "NLA認証の応答" : "接続の開始";
        }
    }
}
