using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace RdpManager.RemoteAudio
{
    internal static class CompressionPolicy
    {
        private const string StatePath = @"SOFTWARE\RdpManager\CompressionPolicy";
        private const string BackupName = "Baseline";
        private const string ReportName = "LastResult";
        private const int Bandwidth = 3;
        private const string UpdateCommand = "gpupdate.exe /force";

        internal static string Status()
        {
            using (var root = OpenMachine())
            using (var effective = new LocalCompressionPolicy(false))
            using (var state = root.OpenSubKey(StatePath))
            {
                var status = MachineInfo(root) + "\n現在の有効値　" + Describe(effective.Read()) + "\n復元用の記録　";
                var backup = state == null ? null : state.GetValue(BackupName) as string;
                if (backup == null)
                    return status + "なし";
                string[] parts = backup.Split('|');
                if (parts.Length != 3)
                    return status + "読み取れません。";
                return status + "あり\n変更前の保存値　" + Describe(ParseValue(parts[1])) +
                    "\n変更前の有効値　" + Describe(ParseValue(parts[2]));
            }
        }

        internal static string Change(bool restore)
        {
            Guid operation = Guid.NewGuid();
            if (IsAdministrator())
                return Execute(restore, operation);
            try
            {
                var launch = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                    (restore ? "--compression-worker-restore " : "--compression-worker-apply ") + operation.ToString("N"))
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Environment.SystemDirectory
                };
                using (var worker = Process.Start(launch))
                {
                    if (worker == null || !worker.WaitForExit(240000))
                        throw new InvalidOperationException("接続先の管理者承認または処理結果を待っています。現在値を確認してください。");
                }
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException(ex.NativeErrorCode == 1223
                    ? "接続先で管理者権限の要求がキャンセルされました。"
                    : "接続先で管理者権限を取得できません。" + ex.Message, ex);
            }

            using (var root = OpenMachine())
            using (var state = root.OpenSubKey(StatePath))
            {
                var report = state == null ? null : state.GetValue(ReportName) as string;
                string prefix = operation.ToString("N") + "|";
                if (report == null || !report.StartsWith(prefix, StringComparison.Ordinal))
                    throw new InvalidOperationException("管理者プロセスの結果を取得できません。接続先の現在値を確認してください。");
                return report.Substring(prefix.Length);
            }
        }

        internal static string Execute(bool restore, Guid operation)
        {
            if (!IsAdministrator())
                throw new UnauthorizedAccessException("接続先で管理者権限が必要です。");
            using (var mutex = new Mutex(false, @"Global\RdpManager.CompressionPolicy"))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                    throw new InvalidOperationException("接続先で別の圧縮設定操作を処理中です。");
                try
                {
                    using (var root = OpenMachine())
                    using (var state = root.CreateSubKey(StatePath))
                    {
                        string report = Update(root, state, restore);
                        state.SetValue(ReportName, operation.ToString("N") + "|" + report, RegistryValueKind.String);
                        return report;
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static string Update(RegistryKey root, RegistryKey state, bool restore)
        {
            var report = new StringBuilder(MachineInfo(root));
            bool refreshed = false;
            try
            {
                string backup = state.GetValue(BackupName) as string;
                bool groupPolicy = File.Exists(Path.Combine(Environment.SystemDirectory, "gpedit.msc"));
                using (var effective = new LocalCompressionPolicy(false))
                {
                    int? before = effective.Read();
                    report.AppendLine().Append("変更前の有効値　").Append(Describe(before));
                    using (var policy = new LocalCompressionPolicy(groupPolicy))
                    {
                        int? configured = policy.Read();
                        report.AppendLine().Append(groupPolicy ? "対象　ローカル グループ ポリシー" : "対象　レジストリ");
                        report.AppendLine().Append("変更前の保存値　").Append(Describe(configured));
                        int? desired = Bandwidth;
                        int? expected = Bandwidth;
                        if (backup != null)
                        {
                            string[] fields = backup.Split('|');
                            if (fields.Length != 3 || fields[0] != (groupPolicy ? "gpo" : "registry"))
                                throw new InvalidOperationException("復元用の記録と現在の設定方式が一致しません。");
                            int? original = ParseValue(fields[1]);
                            if (configured != Bandwidth && configured != original)
                                throw new InvalidOperationException("別の操作で保存値が変更されました。現在の設定を確認してください。");
                            if (restore)
                            {
                                desired = original;
                                expected = ParseValue(fields[2]);
                            }
                        }
                        else if (restore)
                            throw new InvalidOperationException("このPCには復元用の記録がありません。");
                        else if (configured != desired)
                        {
                            // Verify the effective state before retaining a baseline that can be restored.
                            if (groupPolicy && configured != before)
                                throw new InvalidOperationException("ローカルGPOと有効値が異なります。上位ポリシーか直接設定を確認してください。");
                            state.SetValue(BackupName, (groupPolicy ? "gpo" : "registry") + "|" +
                                FormatValue(configured) + "|" + FormatValue(before), RegistryValueKind.String);
                            state.Flush();
                        }

                        if (configured != desired)
                            policy.Write(desired);
                        report.AppendLine().Append("変更後の保存値　").Append(Describe(desired));
                        report.AppendLine().Append("実行したコマンド　").Append(UpdateCommand);
                        refreshed = true;
                        var refresh = Refresh();
                        report.AppendLine().Append(refresh.Details);
                        int? after = effective.Read();
                        report.AppendLine().Append("変更後の有効値　").Append(Describe(after));
                        bool success = refresh.Success && after == expected;
                        report.AppendLine().Append("結果　").Append(success ? "成功" : "失敗");
                        if (after != expected)
                            report.AppendLine().Append("有効値が期待値と一致しません。上位ポリシーや更新結果を確認してください。");
                        if (restore && success)
                            state.DeleteValue(BackupName, false);
                        report.AppendLine().Append("再起動　").Append(refresh.Restart);
                    }
                }
            }
            catch (Exception ex)
            {
                report.AppendLine().Append("結果　失敗　").Append(ex.Message);
                if (!refreshed)
                    report.AppendLine().Append("gpupdate　未実行");
                try
                {
                    using (var effective = new LocalCompressionPolicy(false))
                        report.AppendLine().Append("処理後の有効値　").Append(Describe(effective.Read()));
                }
                catch (Exception readError) { report.AppendLine().Append("有効値の再取得に失敗　").Append(readError.Message); }
                report.AppendLine().Append("再起動　判定できません。");
            }
            return report.ToString();
        }

        private static RefreshResult Refresh()
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "gpupdate.exe"), "/force")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.GetEncoding((int)GetOEMCP()),
                StandardErrorEncoding = Encoding.GetEncoding((int)GetOEMCP())
            };
            using (var process = Process.Start(start))
            {
                if (process == null)
                    throw new InvalidOperationException("gpupdate を開始できません。");
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(120000))
                    return new RefreshResult(false, "gpupdate　応答待ちがタイムアウトしました。", "判定できません。");
                var details = (output.GetAwaiter().GetResult() + "\n" + error.GetAwaiter().GetResult()).Trim();
                bool restart = Regex.IsMatch(details, "再起動する必要|再起動が必要|再起動しますか|restart required|requires a restart|must restart|restart now|reboot required",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                string restartStatus = restart ? "必要（gpupdate の出力）" : process.ExitCode == 0
                    ? "gpupdate による再起動要求なし。RDPへは次回の新規接続で確認してください。" : "判定できません。";
                return new RefreshResult(process.ExitCode == 0, "gpupdate 終了コード　" + process.ExitCode +
                    (details.Length == 0 ? "" : "\n" + details.Substring(0, Math.Min(details.Length, 1800))), restartStatus);
            }
        }

        private static string MachineInfo(RegistryKey root)
        {
            using (var current = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                if (current == null)
                    return "接続先　" + Environment.MachineName + "\nOS　" + Environment.OSVersion.Version;
                string build = Convert.ToString(current.GetValue("CurrentBuildNumber"), CultureInfo.InvariantCulture);
                string product = Convert.ToString(current.GetValue("ProductName"), CultureInfo.InvariantCulture);
                int number;
                if (int.TryParse(build, out number) && number >= 22000 && product.StartsWith("Windows 10 ", StringComparison.Ordinal))
                    product = "Windows 11 " + product.Substring("Windows 10 ".Length);
                return "接続先　" + Environment.MachineName + "\nOS　" + product + " " +
                    current.GetValue("DisplayVersion", "") + "（" + build + "." + current.GetValue("UBR", 0) + "）";
            }
        }

        private static bool IsAdministrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static RegistryKey OpenMachine()
        {
            return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,
                Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default);
        }

        private static string FormatValue(int? value)
        {
            return value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "-";
        }

        private static int? ParseValue(string value)
        {
            return value == "-" ? (int?)null : int.Parse(value, CultureInfo.InvariantCulture);
        }

        private static string Describe(int? value)
        {
            if (!value.HasValue) return "未設定";
            string name;
            switch (value.Value)
            {
                case 0: name = "RDP圧縮を使用しない"; break;
                case 1: name = "メモリ使用量を節約"; break;
                case 2: name = "メモリと帯域幅のバランス"; break;
                case Bandwidth: name = "ネットワーク帯域幅を節約"; break;
                default: name = "未定義の値"; break;
            }
            return name + "（" + LocalCompressionPolicy.ValueName + " = " +
                unchecked((uint)value.Value).ToString(CultureInfo.InvariantCulture) + "）";
        }

        private sealed class RefreshResult
        {
            internal readonly bool Success;
            internal readonly string Details;
            internal readonly string Restart;

            internal RefreshResult(bool success, string details, string restart)
            {
                Success = success;
                Details = details;
                Restart = restart;
            }
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetOEMCP();
    }
}
