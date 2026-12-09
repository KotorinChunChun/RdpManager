using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

// Text for pasting into an AI assistant when reporting a problem. Names, hosts and accounts are masked.
internal static class AiDiagnosticReport
{
    internal sealed record Connection(Profile Target, string Mode, string Transport, Size? DesktopSize, string Monitors,
        string Settings, string? DisconnectDetail, string? LatestFailure);

    internal static string Create(Connection connection) => Format(connection, LocalEnvironment());

    internal static string Format(Connection connection, IReadOnlyList<string> environment)
    {
        Profile target = connection.Target;
        var text = new StringBuilder();
        text.AppendLine("# RdpManager 接続診断情報");
        text.AppendLine("接続先名・PC名・アカウント名・RD Gateway名は伏せています。");
        text.AppendLine();
        text.AppendLine("## 接続");
        text.AppendLine($"- 状態: {Mask(connection.Mode, target)}");
        text.AppendLine($"- 接続方式: {connection.Transport}");
        text.AppendLine($"- 接続先: {DescribeHost(target.Host)}、ポート {target.Port.ToString(CultureInfo.InvariantCulture)}");
        text.AppendLine($"- RD Gateway: {(target.GatewayHost.Length == 0 ? "なし" : "あり")}");
        text.AppendLine($"- アカウント: {DescribeAccount(target.UserName)}");
        if (connection.DesktopSize is { } size)
            text.AppendLine(FormattableString.Invariant($"- 接続中の解像度: {size.Width}×{size.Height}"));
        text.AppendLine($"- モニター: {Mask(connection.Monitors, target)}");
        text.AppendLine($"- 切断・失敗の詳細: {Mask(connection.DisconnectDetail ?? "なし", target)}");
        text.AppendLine($"- 直近の失敗履歴: {Mask(connection.LatestFailure ?? "なし", target)}");
        text.AppendLine();
        text.AppendLine("## 接続設定");
        foreach (string line in Mask(connection.Settings, target).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            text.AppendLine($"- {line}");
        text.AppendLine();
        text.AppendLine("## 手元の環境");
        foreach (string line in environment)
            text.AppendLine($"- {line}");
        return text.ToString();
    }

    // Status and failure texts can quote the host or account, so remove the registered identifiers from them.
    private static string Mask(string text, Profile target)
    {
        string account = target.UserName;
        int separator = account.IndexOf('\\');
        var values = new (string Value, string Label)[]
        {
            (target.GatewayHost, "（RD Gateway名）"), (target.Host, "（PC名）"), (account, "（アカウント）"),
            (separator < 0 ? "" : account[(separator + 1)..], "（アカウント）"),
            (separator < 0 ? "" : account[..separator], "（ドメイン）"), (target.Name, "（接続先名）")
        };
        foreach (var (value, label) in values.Where(item => item.Value.Trim().Length >= 2).OrderByDescending(item => item.Value.Length))
            text = text.Replace(value.Trim(), label, StringComparison.OrdinalIgnoreCase);
        return text;
    }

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
