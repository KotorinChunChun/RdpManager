using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager.Rdp.Tests;

internal static class Program
{
    private static readonly Profile Fixture = new()
    {
        Name = "試験用PC",
        Host = "rdp.test.invalid",
        Port = 3391,
        UserName = @"WORKGROUP\fixture",
    };

    [STAThread]
    private static int Main()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("Microsoft RDP control and connection settings", ConnectionSettings),
            ("Independent RDP control settings", IndependentControls),
            ("RD Gateway uses explicit transport without a direct fallback", GatewayConfiguration),
            ("Native clipboard modes and helper text framing", ClipboardModes),
            ("RDP shortcuts keep the intended virtual keys and scans", ShortcutInput),
            ("AI diagnostic copy keeps only shareable connection facts", DiagnosticCopyPrivacy),
            ("Installed RDP ActiveX accepts smart-sizing enlargement", DisplayZoom),
            ("Windows audio endpoints and RDP selection", AudioChoices),
            ("RDP plays on the remote computer without redirecting microphone", RemoteAudioWithoutRecording),
            ("Unavailable audio device rejected before connection", UnavailableDevice),
            ("RDP audio channel correlates segmented device replies", RemoteAudioChannelResponses),
            ("RDP audio channel times out and ignores late replies", RemoteAudioChannelLifetime),
            ("Remote compression uses fixed commands and correlates policy reports", CompressionChannel),
        };

        var failures = 0;
        foreach (var (name, test) in tests)
        {
            try
            {
                test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"FAIL {name}: {exception}");
                failures++;
            }
        }

        Console.WriteLine($"{tests.Length - failures}/{tests.Length} offline tests passed");
        return failures == 0 ? 0 : 1;
    }

    private static void GatewayConfiguration()
    {
        using var form = new Form();
        using var view = CreateView(form);
        Profile profile = Fixture with { GatewayHost = "gateway.test.invalid" };
        dynamic control = view.Configure(profile, profile.Options);
        dynamic settings = control.TransportSettings;
        Check((string)settings.GatewayHostname == profile.GatewayHost &&
            (uint)settings.GatewayUsageMethod == 1 && (uint)settings.GatewayProfileUsageMethod == 1,
            "The ActiveX did not retain explicit RD Gateway transport.");
        string configuration = OfficialRdpLaunch.MakeConfiguration(profile);
        Check(configuration.Contains("gatewayhostname:s:gateway.test.invalid") &&
            configuration.Contains("gatewayusagemethod:i:1"), "The standard RDP launch lost its gateway.");
        Check(new RdpDisconnectInfo(1028, 0, null).Retryable &&
            !new RdpDisconnectInfo(1028, 2, null).Retryable && !new RdpDisconnectInfo(2055, 0, null).Retryable &&
            new RdpDisconnectInfo(6919, 0, null).Detail.Contains("証明書"), "Network and authentication reasons were not distinguished.");
        RemoteHelperStatus helper = RemoteHelperStatus.Parse("1,ok,blocked,off,ok");
        Check(helper.Send && !helper.Receive && helper.Details.Contains("ポリシー") &&
            RemoteHelperStatus.Parse("0,ok,ok,ok,ok").Summary.Contains("更新"), "Helper capability states were merged.");
    }

    private static void ConnectionSettings()
    {
        using var form = new Form();
        using var view = CreateView(form);
        var options = SessionOptions.Default with { Width = 1280, Height = 720 };
        dynamic client = view.Configure(Fixture, options);
        Check((string)client.Server == Fixture.Host, "RDP host differs");
        Check((string)client.Domain == "WORKGROUP", "RDP domain differs");
        Check((string)client.UserName == "fixture", "RDP username differs");
        Check((int)client.DesktopWidth == 1280 && (int)client.DesktopHeight == 720, "RDP size differs");
        dynamic advanced = client.AdvancedSettings9;
        Check((int)advanced.RDPPort == Fixture.Port, "RDP port differs");
        Check((uint)advanced.AuthenticationLevel == 2 && (bool)advanced.EnableCredSspSupport,
            "Windows certificate prompting and CredSSP must be enabled");
        Check((bool)advanced.SmartSizing, "Local window resizing must use SmartSizing");
        Check((int)client.SecuredSettings2.KeyboardHookMode == 1, "Windows shortcuts must default to the remote computer");
        Check(!(bool)advanced.RedirectDrives && !(bool)advanced.RedirectClipboard, "Drives and clipboard must stay local");
        Check(view.RemoteAudioChannelRegistered, "The installed ActiveX refused to register the rdpaud channel before connecting");
        int channelOptions = (int)client.GetVirtualChannelOptions(RemoteAudioChannel.Name);
        Console.WriteLine($"  ActiveX options for the new static channel: 0x{channelOptions:X8}");
        Check(!view.IsConnected && !view.TryResize(1920, 1080), "Preparing settings must not initiate a connection");
        view.Disconnect();
    }

    private static void ClipboardModes()
    {
        using var form = new Form();
        using var manual = CreateView(form);
        dynamic native = manual.Configure(Fixture, Fixture.Options, clipboardMode: ClipboardMode.Manual);
        Check(manual.ClipboardMode == ClipboardMode.Manual && (bool)native.AdvancedSettings9.RedirectClipboard &&
              RdpClipboard.SupportsManualSync(native), "The installed ActiveX did not provide manual clipboard sync.");
        using var text = CreateView(form);
        dynamic filtered = text.Configure(Fixture, Fixture.Options, clipboardMode: ClipboardMode.AutomaticText);
        Check(!(bool)filtered.AdvancedSettings9.RedirectClipboard, "Text-only mode enabled file/image redirection.");
        using var automatic = CreateView(form);
        dynamic all = automatic.Configure(Fixture, Fixture.Options, clipboardMode: ClipboardMode.AutomaticAll);
        Check((bool)all.AdvancedSettings9.RedirectClipboard && !(bool)all.AdvancedSettings9.RedirectDrives,
            "Automatic clipboard sync should not mount local drives.");

        string fixture = "42\n実験テキスト";
        RemoteAudioChannel channel = null!;
        channel = new RemoteAudioChannel(frame =>
        {
            string id = frame.TrimEnd().Split('|')[1];
            string reply = $"TEXT|{id}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(fixture))}\n";
            channel.Receive(reply[..8]);
            channel.Receive(reply[8..]);
        });
        Check(channel.ClipboardAsync("TGET").GetAwaiter().GetResult() == fixture,
            "A segmented Japanese text reply was not decoded.");
    }

    private static void IndependentControls()
    {
        using var firstForm = new Form();
        using var secondForm = new Form();
        using var first = CreateView(firstForm);
        using var second = CreateView(secondForm);

        dynamic firstClient = first.Configure(Fixture, SessionOptions.Default);
        dynamic secondClient = second.Configure(Fixture with { Host = "other.test.invalid", UserName = "" },
            SessionOptions.Default with { Width = 1280, Height = 720, Speaker = AudioChoice.Disabled }, shortcutsToRemote: false);

        Check((int)firstClient.DesktopWidth == 1920 && (int)firstClient.DesktopHeight == 1080, "Other control size changed");
        Check((string)secondClient.UserName == "" && (string)secondClient.Domain == "", "Other control retained first account");
        Check(ReadOption((object)firstClient, "AudioPlaybackDevice") == AudioChoice.Default.Id, "Other control playback changed");
        Check(ReadOption((object)secondClient, "AudioPlaybackDevice") == AudioChoice.Disabled.Id, "Muted entry was not applied");
        Check((uint)firstClient.AdvancedSettings9.AudioRedirectionMode == 0u, "Local playback redirection was not enabled");
        Check((uint)secondClient.AdvancedSettings9.AudioRedirectionMode == 2u, "Muted playback mode was not applied");
        Check((int)firstClient.SecuredSettings2.KeyboardHookMode == 1 &&
              (int)secondClient.SecuredSettings2.KeyboardHookMode == 0, "Shortcut routing is not independent per connection");
    }

    private static void AudioChoices()
    {
        var inputs = AudioDevices.List(capture: true);
        var outputs = AudioDevices.List(capture: false);
        foreach (var devices in new[] { inputs, outputs })
        {
            Check(devices.All(choice => !string.IsNullOrWhiteSpace(choice.Id) && !string.IsNullOrWhiteSpace(choice.Name)),
                "Windows audio devices must have both IDs and display names");
            Check(devices.Select(choice => choice.Id).Distinct().Count() == devices.Count, "Duplicate Windows audio endpoint ID");
        }

        using var form = new Form();
        using var view = CreateView(form);
        var options = SessionOptions.Default with
        {
            Microphone = inputs.FirstOrDefault() ?? AudioChoice.Disabled,
            Speaker = outputs.FirstOrDefault() ?? AudioChoice.Default,
        };
        var client = view.Configure(Fixture, options);
        Check(ReadOption(client, "AudioCaptureDevice") == options.Microphone.Id, "ActiveX input device differs");
        Check(ReadOption(client, "AudioPlaybackDevice") == options.Speaker.Id, "ActiveX output device differs");
        Console.WriteLine($"  Active hardware available to this Windows session: {inputs.Count} input, {outputs.Count} output");
    }

    private static void ShortcutInput()
    {
        using var form = new Form();
        using var view = CreateView(form);
        view.Configure(Fixture, SessionOptions.Default, shortcutsToRemote: false);
        bool rejected = false;
        try
        {
            view.SendShortcut(RemoteShortcut.SecureAttention, form.Handle);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Check(rejected, "The session allowed a secure attention request before connecting.");

        var cases = new (RemoteShortcut Shortcut, KeyboardScan[] Presses)[]
        {
            (RemoteShortcut.Windows, [new(Keys.LWin, 0x15b)]),
            (RemoteShortcut.Run, [new(Keys.LWin, 0x15b), new(Keys.R, 0x13)]),
            (RemoteShortcut.TaskManager, [new(Keys.LControlKey, 0x1d), new(Keys.LShiftKey, 0x2a), new(Keys.Escape, 0x01)]),
            (RemoteShortcut.CopyActiveWindow, [new(Keys.Menu, 0x38), new(Keys.Snapshot, 0x137)]),
            (RemoteShortcut.SnipRegion, [new(Keys.LWin, 0x15b), new(Keys.ShiftKey, 0x2a), new(Keys.S, 0x1f)])
        };
        foreach (var (shortcut, presses) in cases)
            Check(RdpView.ShortcutChord(shortcut).SequenceEqual(presses), $"Incorrect key sequence for {shortcut}.");
        Check(NativeInput.KeyboardHookScan(Keys.LWin, 0x5b, 1) == 0xe05b, "The Windows key lost its extended flag.");
        Check(NativeInput.KeyboardHookScan(Keys.Snapshot, 0x54, 0x20) == 0xe037, "Alt+PrintScreen was treated as a legacy key.");
        Check(NativeInput.KeyboardHookScan(Keys.LShiftKey, 0x2a, 0) == 0x2a &&
            NativeInput.KeyboardHookScan(Keys.Packet, 0x3042, 0) == 0, "Keyboard scan conversion changed the fallback rules.");
        Check(NativeInput.KeyboardHookScan(Keys.NumLock, 0x45, 1) == 0 && NativeInput.KeyboardHookScan(Keys.CapsLock, 0x3a, 0) == 0 &&
            NativeInput.KeyboardHookScan(Keys.Scroll, 0x46, 0) == 0, "Lock keys must reach the local PC so lock sync stays consistent.");
        Check(NativeInput.KeyboardHookScan((Keys)0xf3, 0x29, 0) == 0x29, "The Hankaku/Zenkaku key was not forwarded by scan code.");
        Check(NativeInput.KeyMessageScan(Keys.NumLock, 0x01450001) == 0x45, "NumLock kept the extended flag that RDP does not expect.");
        Check(NativeInput.KeyMessageScan(Keys.Pause, 0x00450001) == 0, "Pause was sent as the NumLock scan code.");
        Check(NativeInput.KeyMessageScan(Keys.Right, 0x014d0001) == 0xe04d && NativeInput.KeyMessageScan(Keys.ProcessKey, 0x00290001) == 0x29,
            "Window message scan conversion changed for extended or IME-processed keys.");
        Check(NativeInput.LockKeyFlags() is >= 0 and <= 15, "Lock key flags exceeded the RDP synchronize bits.");
        Check(System.Text.RegularExpressions.Regex.IsMatch(NativeInput.KeyboardDescription(), "^[0-9]+,[0-9]+,[0-9]+,[0-9a-f]{8}$"),
            $"Unexpected keyboard description: {NativeInput.KeyboardDescription()}");

        Check(RdpManager.AiDiagnosticReport.DescribeHost("192.168.0.5") == "IPv4（LAN）" &&
            RdpManager.AiDiagnosticReport.DescribeHost("[::1]") == "IPv6（ループバック）" &&
            RdpManager.AiDiagnosticReport.DescribeHost("203.0.113.9") == "IPv4（グローバル）" &&
            RdpManager.AiDiagnosticReport.LockKeys(2) == "NumLock がオン", "Host or lock key descriptions changed.");
        Check(!view.IsConnected, "The offline input check must not initiate a session.");
    }

    private static void DiagnosticCopyPrivacy()
    {
        var target = new Profile
        {
            Name = "一", Host = "current-host.example.invalid", Port = 3390,
            GatewayHost = "current-gateway.example.invalid", UserName = "registered@current-domain.example.invalid"
        };
        var when = new DateTimeOffset(2026, 12, 9, 12, 34, 0, TimeSpan.Zero);
        var failure = new ConnectionHistoryEntry(target.Id, when, "接続失敗",
            "接続先への接続を確立できません（RDP 516/0）　old-host.example.invalid old-gateway.example.invalid");
        var monitors = new MonitorSelection(MonitorMode.EmbeddedDual, Layout: new(
            [new(0, 0, new(1280, 720)), new(1280, 0, new(1024, 768))], ["private-display-A", "private-display-B"]));
        var options = SessionOptions.Default with
        {
            Microphone = new("private-mic-id", "private-mic-name"),
            Speaker = AudioChoice.RemotePlayback,
            RemoteSpeaker = new("private-speaker-id", "private-speaker-name")
        };
        var connection = new RdpManager.AiDiagnosticReport.Connection(target, "資格情報の確認が必要", "テスト方式",
            new Size(1280, 720), monitors, options,
            @"認証の失敗または追加確認が必要（RDP 2055/0）　旧表示名　一　MANUAL\operator user@old-domain.example.invalid", failure);
        string report = RdpManager.AiDiagnosticReport.Format(connection, ["環境A"]);
        foreach (string identifier in new[] { "一", "旧表示名", "example.invalid", "MANUAL", "operator", "registered", "private-" })
            Check(!report.Contains(identifier, StringComparison.OrdinalIgnoreCase), "The AI diagnostic copy exposed a fixture identifier.");
        Check(report.Contains("名前（FQDN）、ポート 3390") && report.Contains("RD Gateway: あり") &&
            report.Contains("登録あり（UPN形式）") && report.Contains("資格情報の確認が必要") &&
            report.Contains("認証の失敗または追加確認が必要（RDP 2055/0）") && report.Contains("接続失敗　接続先への接続を確立できません（RDP 516/0）") &&
            report.Contains(FormattableString.Invariant($"{when.ToLocalTime():yyyy/MM/dd HH:mm}")) &&
            report.Contains("画面 2 1024×768") && report.Contains("手元のマイクを指定・接続先の再生機器を指定") &&
            report.Contains("キーを接続先へ オン") && report.Contains("- 環境A"), "The AI diagnostic copy lost shareable connection facts.");

        string unknown = RdpManager.AiDiagnosticReport.Format(connection with
        {
            DisconnectDetail = "private-host（RDP 516/0）　説明", LatestFailure = null, HistoryUnavailable = true
        }, []);
        Check(unknown.Contains("詳細は接続診断で確認できます") && unknown.Contains("接続履歴を読み込めません") &&
            !unknown.Contains("RDP 516/0") && !unknown.Contains("private-host"), "Unexpected text was treated as a trusted failure summary.");

        string start = RdpManager.AiDiagnosticReport.Format(connection with
        {
            Target = target with { Host = "[::1]", UserName = @"Z\x" }, DisconnectDetail = "RDPの開始に失敗（0x80004005）",
            LatestFailure = null
        }, []);
        Check(start.Contains("IPv6（ループバック）") && start.Contains("登録あり（ドメイン指定）") &&
            start.Contains("RDPの開始に失敗（0x80004005）") && start.Contains("直近の失敗履歴: なし"),
            "An initialization HRESULT or the empty history was lost.");
    }


    private static void DisplayZoom()
    {
        using var form = new Form();
        using var view = CreateView(form);
        view.Configure(Fixture, SessionOptions.Default, scaleToFit: true);
        Check(view.SupportsEnlargement, "The installed ActiveX rejected EnableZoom during connection setup.");
        Check(!view.IsConnected, "The zoom check must not initiate a session.");
    }

    private static void RemoteAudioWithoutRecording()
    {
        var options = SessionOptions.Default with { Speaker = AudioChoice.RemotePlayback, Microphone = AudioChoice.Disabled };
        using var form = new Form();
        using var view = CreateView(form);
        dynamic client = view.Configure(Fixture, options);
        dynamic advanced = client.AdvancedSettings9;
        Check((uint)advanced.AudioRedirectionMode == 1u, "RDP playback mode does not select the remote computer");
        Check(!(bool)advanced.AudioCaptureRedirectionMode, "RDP microphone redirection must be disabled");
        Check(ReadOption((object)client, "AudioCaptureDevice") == AudioChoice.Disabled.Id, "ActiveX input device was not disabled");
        Check(ReadOption((object)client, "AudioPlaybackDevice") == AudioChoice.Default.Id, "Remote playback set a local endpoint");
        Check(!view.IsConnected, "Preparing remote audio must not initiate a connection");

        bool rejected = false;
        try
        {
            RdpView.ValidateAudioDevices(options with { Microphone = AudioChoice.RemotePlayback });
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Check(rejected, "The remote speaker mode cannot be used as a microphone");
    }

    private static void UnavailableDevice()
    {
        using var form = new Form();
        using var view = CreateView(form);
        var options = SessionOptions.Default with { Microphone = new AudioChoice("fixture-missing-endpoint", "試験用マイク") };
        try
        {
            view.Configure(Fixture, options);
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains(options.Microphone.Name, StringComparison.Ordinal))
        {
            Check(!view.IsConnected, "Missing endpoint validation must precede connection");
            return;
        }

        throw new InvalidOperationException("Missing microphone did not produce a device-specific error");
    }

    private static void RemoteAudioChannelResponses() => RunOnUiContext(async () =>
    {
        var sent = new List<string>();
        var channel = new RemoteAudioChannel(sent.Add);
        Task<RemoteAudioSnapshot> listing = channel.ListAsync();
        Task<RemoteAudioSnapshot> selecting = channel.SelectAsync("endpoint-2");
        var first = sent[0].TrimEnd().Split('|');
        var second = sent[1].TrimEnd().Split('|');
        Check(first.Length == 2 && first[0] == "LIST" && Guid.TryParseExact(first[1], "N", out _),
            "List request has an invalid wire format");
        Check(second.Length == 3 && second[0] == "SET" && second[1] != first[1] && second[2] == Field("endpoint-2"),
            "Set request did not carry a unique request ID and UTF-8 device ID");

        string firstDevice = Device(first[1], "endpoint-1", "CABLE 入力", "1");
        channel.Receive(firstDevice[..8]);
        channel.Receive(string.Concat(firstDevice[8..].Select(character => $"{character}\0")));
        channel.Receive(Device(first[1], "endpoint-1", "重複", "0") +
            Device(first[1], "invalid-flag", "対象外", "true") +
            new string('X', 4097) + "\n" +
            Device(first[1], "endpoint-2", "CABLE In 16ch", "1") +
            $"DONE|{first[1]}\n");
        var list = await listing;
        Check(list.Devices.Count == 2 && list.Devices[0].Name == "CABLE 入力" && list.DefaultId == "endpoint-1",
            "The list did not preserve valid devices, unique IDs, and the first reported default");
        Check(!selecting.IsCompleted, "A reply for the list completed the select request");

        string reply = Device(second[1], "endpoint-2", "CABLE In 16ch", "1") + $"DONE|{second[1]}\n";
        if (reply.Length % 2 != 0)
        {
            reply += '\0';
        }
        channel.Receive(Encoding.Unicode.GetString(Encoding.ASCII.GetBytes(reply)));
        var selected = await selecting;
        Check(selected.Devices.Count == 1 && selected.DefaultId == "endpoint-2", "Packed reply did not confirm the selected device");
    });

    private static void RemoteAudioChannelLifetime() => RunOnUiContext(async () =>
    {
        var sent = new List<string>();
        var channel = new RemoteAudioChannel(sent.Add, TimeSpan.FromMilliseconds(150));
        var expired = channel.ListAsync();
        await CheckFailureAsync<TimeoutException>(expired);
        string expiredId = sent[0].TrimEnd().Split('|')[1];

        var pending = channel.ListAsync();
        string activeId = sent[1].TrimEnd().Split('|')[1];
        channel.Receive($"DONE|{expiredId}\n");
        Check(!pending.IsCompleted, "An expired response matched a new request");
        channel.Receive($"ERR|{activeId}|{Field("出力機器が見つかりません。")}\n");
        await CheckFailureAsync<InvalidOperationException>(pending, "出力機器が見つかりません。");

        var abandoned = channel.ListAsync();
        channel.ConnectionClosed();
        await CheckFailureAsync<InvalidOperationException>(abandoned, "RDP接続が切断されたため");
    });

    private static void CompressionChannel() => RunOnUiContext(async () =>
    {
        var sent = new List<string>();
        var channel = new RemoteAudioChannel(sent.Add);
        foreach (var (action, command) in new[]
        {
            (CompressionAction.Status, "PSTATUS"),
            (CompressionAction.Apply, "PAPPLY"),
            (CompressionAction.Restore, "PRESTORE")
        })
        {
            Task<string> request = channel.CompressionAsync(action);
            string[] frame = sent[^1].TrimEnd().Split('|');
            Check(frame.Length == 2 && frame[0] == command && Guid.TryParseExact(frame[1], "N", out _),
                "The compression request included more than a fixed command and request ID");
            const string report = "変更後の有効値　MaxCompressionLevel = 3";
            channel.Receive($"FILE|{frame[1]}|{Field(report)}\n");
            Check(!request.IsCompleted, "A file response was accepted as a policy result");
            channel.Receive($"POLICY|{frame[1]}|{Field(report)}\n");
            Check(await request == report, "The compression policy response did not retain its UTF-8 text");
        }
    });

    private static void RunOnUiContext(Func<Task> test)
    {
        using var control = new Control();
        using var context = new ApplicationContext();
        ExceptionDispatchInfo? failure = null;
        _ = control.Handle;
        control.BeginInvoke(async () =>
        {
            try
            {
                await test();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                context.ExitThread();
            }
        });
        Application.Run(context);
        failure?.Throw();
    }

    private static async Task CheckFailureAsync<T>(Task<RemoteAudioSnapshot> action, string? message = null) where T : Exception
    {
        try
        {
            _ = await action;
        }
        catch (T exception) when (message is null || exception.Message.Contains(message, StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static string Device(string requestId, string id, string name, string isDefault) =>
        $"DEV|{requestId}|{Field(id)}|{Field(name)}|{isDefault}\n";

    private static string Field(string data) => Convert.ToBase64String(Encoding.UTF8.GetBytes(data));

    private static RdpView CreateView(Form form)
    {
        var view = new RdpView { Dock = DockStyle.Fill };
        form.Controls.Add(view);
        _ = form.Handle;
        return view;
    }

    private static string? ReadOption(object client, string option)
    {
        var settings = (IRdpExtendedSettings)client;
        settings.GetProperty(option, out var value);
        return value as string;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRdpExtendedSettings
    {
        void SetProperty([MarshalAs(UnmanagedType.BStr)] string propertyName,
            [In, MarshalAs(UnmanagedType.Struct)] ref object value);

        void GetProperty([MarshalAs(UnmanagedType.BStr)] string propertyName,
            [MarshalAs(UnmanagedType.Struct)] out object value);
    }
}
