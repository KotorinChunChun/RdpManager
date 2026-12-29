namespace RdpManager.RemoteDesktop;

internal sealed record RdpDisconnectInfo(int Reason, int Extended, string? Description, bool LogonUnconfirmed = false)
{
    // ERRINFO_SERVER_REBOOT from the server's Set Error Info PDU.
    internal const int LockedNtStatus = unchecked((int)0xc0000234);
    internal static bool IsLockCode(int code) => code is LockedNtStatus or unchecked((int)0x80070775) or 1909;
    internal bool AccountLocked => IsLockCode(Reason) || Extended == LockedNtStatus;
    internal bool IsServerReboot => Extended == 0x1a;
    internal bool AuthenticationRejected => LogonUnconfirmed ||
        Reason is 2055 or 2567 or 2823 or 3079 or 3335 or 3591 or 3847 or 4615 or 8455;
    internal bool RemoteLogoff => Extended == 12;
    internal bool IsUserDisconnect => Extended == 11 || RemoteLogoff || Extended == 0 && Reason is 1 or 2;
    internal bool ReplacedByAnotherConnection => Extended == 5;
    internal bool NameResolutionFailed => Extended == 0 && Reason is 260 or 520 or 1288 or 1540;
    internal bool Retryable => Extended == 0 && Reason is 264 or 516 or 772 or 1028 or 1796 or 2308;

    internal string Detail
    {
        get
        {
            if (IsUserDisconnect)
            {
                string label = RemoteLogoff ? "接続先からサインアウト" :
                    Extended == 0 && Reason == 1 ? "手元から切断" : "接続先で切断";
                return $"{label}（RDP {Reason}/{Extended}）";
            }
            string category = IsServerReboot ? "接続先が再起動中" : ReplacedByAnotherConnection ? "別の接続に切り替わりました" : Reason switch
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
