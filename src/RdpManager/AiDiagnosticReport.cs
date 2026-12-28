using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

// Text for pasting into an AI assistant when reporting a problem. Names, hosts and accounts are masked.
internal static partial class AiDiagnosticReport
{
    internal sealed record Connection(Profile Target, string Mode, string Transport, Size? DesktopSize, MonitorSelection Monitors,
        SessionOptions Options, string? DisconnectDetail, ConnectionHistoryEntry? LatestFailure, bool HistoryUnavailable = false);

    internal static string Create(Connection connection) => Format(connection, LocalEnvironment());

    internal static string Format(Connection connection, IReadOnlyList<string> environment)
    {
        Profile target = connection.Target;
        var text = new StringBuilder();
        text.AppendLine("# RdpManager 接続診断情報");
        text.AppendLine("アドレスやアカウントは種別のみを表示します。");
        text.AppendLine();
        text.AppendLine("## 接続");
        text.AppendLine($"- 状態: {connection.Mode}");
        text.AppendLine($"- 接続方式: {connection.Transport}");
        text.AppendLine($"- 接続先: {DescribeHost(target.Host)}、ポート {target.Port.ToString(CultureInfo.InvariantCulture)}");
        text.AppendLine($"- RD Gateway: {(target.GatewayHost.Length == 0 ? "なし" : "あり")}");
        text.AppendLine($"- アカウント: {DescribeAccount(target.UserName)}");
        if (connection.DesktopSize is { } size)
            text.AppendLine(FormattableString.Invariant($"- 接続中の解像度: {size.Width}×{size.Height}"));
        text.AppendLine($"- モニター: {DescribeMonitors(connection.Monitors)}");
        text.AppendLine($"- 切断・失敗の詳細: {(connection.DisconnectDetail is { } detail ? DescribeFailure(detail) : "なし")}");
        text.AppendLine($"- 直近の失敗履歴: {DescribeLatestFailure(connection)}");
        text.AppendLine();
        text.AppendLine("## 接続設定");
        SessionOptions options = connection.Options;
        text.AppendLine(FormattableString.Invariant($"- 解像度: {options.Width} × {options.Height}"));
        text.AppendLine($"- 音声: {DescribeMicrophone(options.Microphone)}・{DescribeSpeaker(options)}");
        text.AppendLine($"- 縮小 {State(options.ShrinkToFit)}　拡大 {State(options.EnlargeToFit)}　キーを接続先へ {State(options.ShortcutsToRemote)}");
        text.AppendLine();
        text.AppendLine("## 手元の環境");
        foreach (string line in environment)
            text.AppendLine($"- {line}");
        return text.ToString();

        static string State(bool on) => on ? "オン" : "オフ";
    }

    private static string DescribeFailure(string detail)
    {
        var disconnect = DisconnectCode().Match(detail);
        if (disconnect.Success &&
            int.TryParse(disconnect.Groups[1].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int reason) &&
            int.TryParse(disconnect.Groups[2].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int extended))
        {
            // Verify the prefix this app writes, then rebuild it from the numeric fields.
            string summary = new RdpDisconnectInfo(reason, extended, null).Detail;
            if (detail.Equals(summary, StringComparison.Ordinal) || detail.StartsWith(summary + "　", StringComparison.Ordinal))
                return summary;
        }

        var start = StartErrorCode().Match(detail);
        if (start.Success && uint.TryParse(start.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint error))
            return $"RDPの開始に失敗（0x{error:X8}）";

        return "詳細は接続診断で確認できます";
    }

    private static string DescribeLatestFailure(Connection connection)
    {
        if (connection.HistoryUnavailable)
            return "接続履歴を読み込めません";
        if (connection.LatestFailure is not { } entry)
            return "なし";

        string action = entry.Action is "接続中断" or "通信断" or "認証失敗" or "アカウントロック" or "再起動後の接続待ち終了"
            ? entry.Action : "接続失敗";
        return FormattableString.Invariant($"{entry.When.ToLocalTime():yyyy/MM/dd HH:mm}　{action}　{DescribeFailure(entry.Detail)}");
    }

    private static string DescribeMonitors(MonitorSelection monitors)
    {
        if (monitors.Mode == MonitorMode.All)
            return "標準RDP・全モニター";
        if (monitors.Mode == MonitorMode.Selected)
        {
            int selected = monitors.Displays?.Length ?? monitors.Ids?.Split(',').Length ?? 0;
            return $"標準RDP・{selected}枚を指定";
        }

        int count = monitors.Layout?.Screens.Length ?? monitors.Displays?.Length ??
            (monitors.Mode == MonitorMode.EmbeddedDual ? 2 : 1);
        var resolutions = monitors.Layout?.Screens.Select(screen => (ResolutionPreset?)screen.Resolution) ??
            monitors.Displays?.Select(display => display.Resolution);
        var sizes = resolutions?.Select((size, index) => size is { } resolution ?
            FormattableString.Invariant($"画面 {index + 1} {resolution.Width}×{resolution.Height}") : $"画面 {index + 1} 既定") ?? [];
        return string.Join("・", new[] { $"アプリ内・{count}画面" }.Concat(sizes));
    }

    private static string DescribeMicrophone(AudioChoice microphone) => microphone.Id switch
    {
        "none" => "録音なし",
        "default" => "既定マイク",
        _ => "手元のマイクを指定"
    };

    private static string DescribeSpeaker(SessionOptions options) => options.Speaker.Id switch
    {
        "none" => "再生なし",
        "default" => "既定スピーカー",
        "remote" => options.RemoteSpeaker is null ? "接続先で再生" : "接続先の再生機器を指定",
        _ => "手元の再生機器を指定"
    };

    [GeneratedRegex(@"\A[^（\r\n]+（RDP (-?[0-9]{1,10})/(-?[0-9]{1,10})）(?:　|\z)")]
    private static partial Regex DisconnectCode();

    [GeneratedRegex(@"\ARDPの開始に失敗（0x([0-9A-Fa-f]{8})）\z")]
    private static partial Regex StartErrorCode();


    internal static string DescribeHost(string host)
    {
        if (!IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address))
            return host.Contains('.') ? "名前（FQDN）" : "名前（単一ラベル）";
        string scope = IPAddress.IsLoopback(address) ? "ループバック" :
            address.AddressFamily == AddressFamily.InterNetworkV6 && (address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal) ? "LAN" :
            address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(address.GetAddressBytes()) ? "LAN" : "グローバル";
        return $"{(address.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4")}（{scope}）";

        static bool IsPrivate(byte[] bytes) => bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 169 && bytes[1] == 254 || bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
    }

    internal static string DescribeAccount(string account) => account.Length == 0 ? "接続時に入力" :
        account.Contains('\\') ? "登録あり（ドメイン指定）" : account.Contains('@') ? "登録あり（UPN形式）" : "登録あり";

    private static IReadOnlyList<string> LocalEnvironment()
    {
        var lines = new List<string>
        {
            $"RdpManager: {Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "不明"}",
            $"OS: {RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}）",
            $".NET: {RuntimeInformation.FrameworkDescription}",
            $"Windows RDPコントロール (mstscax.dll): {FileVersion(Path.Combine(System.Environment.SystemDirectory, "mstscax.dll"))}",
            $"複数画面・録画用の接続部品: {FileVersion(DualMonitorView.Executable)}",
            $"キーボード（種類,サブタイプ,ファンクションキー数,配列）: {NativeInput.KeyboardDescription()}",
            $"ロックキー: {LockKeys(NativeInput.LockKeyFlags())}"
        };
        Screen[] screens = Screen.AllScreens;
        for (int index = 0; index < screens.Length; index++)
        {
            Rectangle bounds = screens[index].Bounds;
            lines.Add(FormattableString.Invariant(
                $"手元のモニター{index + 1}/{screens.Length}: {(screens[index].Primary ? "主" : "副")} ({bounds.X},{bounds.Y}) {bounds.Width}×{bounds.Height}、作業領域 {screens[index].WorkingArea.Width}×{screens[index].WorkingArea.Height}"));
        }
        lines.Add(System.Windows.Forms.SystemInformation.TerminalServerSession ? "この PC 自体がリモート デスクトップ経由で操作されています" :
            "この PC はローカルのコンソールで操作されています");
        return lines;
    }

    internal static string LockKeys(int flags)
    {
        string[] names = ["ScrollLock", "NumLock", "CapsLock", "カナ"];
        string on = string.Join("・", names.Where((_, index) => (flags & 1 << index) != 0));
        return on.Length == 0 ? "すべてオフ" : $"{on} がオン";
    }

    private static string FileVersion(string path)
    {
        if (!File.Exists(path))
            return "見つかりません";
        var info = FileVersionInfo.GetVersionInfo(path);
        return info.FileVersion is { Length: > 0 } version ? version :
            $"版情報なし（更新 {File.GetLastWriteTime(path):yyyy-MM-dd HH:mm}）";
    }
}
