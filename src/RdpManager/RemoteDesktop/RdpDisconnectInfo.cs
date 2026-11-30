namespace RdpManager.RemoteDesktop;

internal sealed record RdpDisconnectInfo(int Reason, int Extended, string? Description)
{
    internal bool Retryable => Extended == 0 && Reason is 264 or 516 or 772 or 1028 or 1796 or 2308;

    internal string Detail
    {
        get
        {
            string category = Reason switch
            {
                1 => "手元から切断",
                2 or 3 => "接続先で切断",
                260 or 520 or 1288 or 1540 => "接続先の名前解決に失敗",
                516 => "接続先への接続を確立できません",
                264 or 1796 => "通信がタイムアウト",
                772 or 1028 or 2308 => "通信が中断",
                1798 or 6919 => "接続先の証明書を確認できません",
                2055 or 2567 or 2823 or 3079 or 3335 or 3591 or 3847 or 4615 or 8455 => "認証の失敗または追加確認が必要",
                _ => "RDP接続が終了"
            };
            return $"{category}（RDP {Reason}/{Extended}）{(string.IsNullOrWhiteSpace(Description) ? "" : $"　{Description.Trim()}")}";
        }
    }
}
