namespace RdpManager.RemoteDesktop;

internal sealed record RemoteHelperStatus(string Summary, string Details, bool Send = false, bool Receive = false)
{
    internal static RemoteHelperStatus Parse(string payload)
    {
        string[] fields = payload.Split(',');
        if (fields.Length != 5 || fields[0] != "1" ||
            fields.Skip(1).Any(field => field is not ("ok" or "off" or "blocked")))
            return UpdateRequired;

        return new("補助プログラムに接続済み",
            $"ファイル　手元 → 接続先　{Label(fields[1], "--file-drop")}\n" +
            $"ファイル　接続先 → 手元　{Label(fields[2], "--file-drop")}\n" +
            $"テキスト　手元 → 接続先　{Label(fields[3], "--clipboard-text")}\n" +
            $"テキスト　接続先 → 手元　{Label(fields[4], "--clipboard-text")}",
            fields[1] == "ok", fields[2] == "ok");
    }

    internal static RemoteHelperStatus UpdateRequired =>
        new("補助プログラムの更新が必要", "接続先で同梱の最新版を起動してください。");

    private static string Label(string value, string option) => value switch
    {
        "ok" => "利用可能",
        "blocked" => "Windows のポリシーで禁止",
        _ => $"{option} が未指定"
    };
}
