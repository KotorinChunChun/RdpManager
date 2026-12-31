using System.Net;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

public sealed record AudioChoice(string Id, string Name)
{
    public static AudioChoice Default { get; } = new("default", "Windows の既定");
    public static AudioChoice Disabled { get; } = new("none", "使わない");
    public static AudioChoice RemotePlayback { get; } = new("remote", "リモート コンピューターで再生する");

    internal bool IsValid => !string.IsNullOrWhiteSpace(Id) && !string.IsNullOrWhiteSpace(Name) &&
        Id.Length <= 1024 && Name.Length <= 1024 && !Id.Any(char.IsControl) && !Name.Any(char.IsControl);
}

public sealed record SessionOptions(int Width, int Height, AudioChoice Microphone, AudioChoice Speaker)
{
    public const int MinDimension = 200;
    public const int MaxDimension = 8192;

    public static SessionOptions Default { get; } = new(1920, 1080, AudioChoice.Disabled, AudioChoice.Default);

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AudioChoice? RemoteSpeaker { get; init; }
    public bool ShrinkToFit { get; init; } = true;
    public bool EnlargeToFit { get; init; }
    public bool LockAspectRatio { get; init; } = true;
    public bool ShortcutsToRemote { get; init; } = true;
    public bool ReleaseFocusWithAltCtrl { get; init; } = true;

    internal bool IsValid =>
        Width is >= MinDimension and <= MaxDimension &&
        Height is >= MinDimension and <= MaxDimension &&
        Microphone?.IsValid == true &&
        Microphone.Id != AudioChoice.RemotePlayback.Id &&
        Speaker?.IsValid == true &&
        (RemoteSpeaker is null ||
            (Speaker.Id == AudioChoice.RemotePlayback.Id &&
                RemoteSpeaker.IsValid &&
                RemoteSpeaker.Id != AudioChoice.Default.Id &&
                RemoteSpeaker.Id != AudioChoice.Disabled.Id &&
                RemoteSpeaker.Id != AudioChoice.RemotePlayback.Id));
}

public enum ConnectionMethod { Rdp, LanRequest, LanInvite }

public sealed record Profile
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 3389;
    public string GatewayHost { get; init; } = "";
    public string WakeMac { get; init; } = "";
    public string WakeBroadcast { get; init; } = "";
    [JsonIgnore]
    public string Address => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    [JsonIgnore]
    public (string Host, int Port) ProbeEndpoint => GatewayHost.Length == 0 ? (Host, Port) : (GatewayHost, 443);
    public string UserName { get; init; } = "";
    public string Group { get; init; } = "";
    public string Tags { get; init; } = "";
    public bool Favorite { get; init; }
    public bool RememberLastConnection { get; init; } = true;
    public bool? LastWindowDetached { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ConnectionMethod LastMethod { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutomaticResolution { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutomaticClipboard { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClipboardMode? Clipboard { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileTransferMode? TransferMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public InheritedSettings InheritFromGroup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FullScreenPinRgb { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordingPreference? AutoRecording { get; init; }
    public DateTimeOffset? LastConnectedAt { get; init; }
    public SessionOptions Options { get; init; } = SessionOptions.Default;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public MonitorSelection Monitors { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException("接続先の表示名を入力してください。");

        if (!IsValidHost(Host) || Port is < 1 or > 65535)
            throw new InvalidDataException("有効なPC名またはIPアドレスとポートを指定してください。");
        ValidateRoute();
        Monitors.Validate();
        AutoRecording?.Validate();

        if (Options?.IsValid != true)
            throw new InvalidDataException($"解像度は縦横ともに {SessionOptions.MinDimension}～{SessionOptions.MaxDimension} ピクセルで指定してください。音声機器の指定も確認してください。");

        if (Id == Guid.Empty || UserName is null || Group is null || Tags is null)
            throw new InvalidDataException("接続先データに未設定の項目があります。");
        if (Name.Length > 512 || UserName.Length > 512 || Group.Length > 512 || Tags.Length > 2048 ||
            Name.Any(char.IsControl) || UserName.Any(char.IsControl) || Group.Any(char.IsControl) || Tags.Any(char.IsControl))
            throw new InvalidDataException("接続先データの文字数または制御文字を確認してください。");
        if (!Enum.IsDefined(LastMethod))
            throw new InvalidDataException("前回の接続方式を確認してください。");
        if (TransferMode is { } transfer && !Enum.IsDefined(transfer))
            throw new InvalidDataException("ファイル転送方式を確認してください。");
        if (Clipboard is { } clipboard && !Enum.IsDefined(clipboard))
            throw new InvalidDataException("クリップボードの同期方法を確認してください。");
        if ((InheritFromGroup & ~InheritedSettings.All) != InheritedSettings.None)
            throw new InvalidDataException("グループから継承する項目を確認してください。");
    }

    public void ValidateRoute()
    {
        if (GatewayHost is null || (GatewayHost.Length > 0 && !IsValidHost(GatewayHost)))
            throw new InvalidDataException("RD Gateway のホスト名またはIPアドレスを指定してください。");
        if (WakeMac is null || WakeBroadcast is null)
            throw new InvalidDataException("Wake-on-LAN の設定が正しくありません。");
        if (WakeMac.Length > 0)
        {
            _ = WakeOnLan.CreatePacket(WakeMac);
            _ = WakeOnLan.GetDestination(WakeBroadcast);
        }

    }

    private static bool IsValidHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace))
            return false;

        if (host.Contains(':'))
            return !host.Contains('[') && !host.Contains(']') && IPAddress.TryParse(host, out _);

        return Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4;
    }
}
