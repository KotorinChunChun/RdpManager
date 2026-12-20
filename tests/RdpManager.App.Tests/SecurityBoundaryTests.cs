using System.Diagnostics;
using System.Drawing.Imaging;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifySecurityBoundaries(string directory)
    {
        // 1. LocalDirectorySecurity constructs a protected user-only DACL and rejects invalid/UNC paths.
        SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User!;
        DirectorySecurity constructed = LocalDirectorySecurity.CreateUserDirectorySecurity(currentUser);
        Require(constructed.AreAccessRulesProtected, "Constructed DirectorySecurity must disable ACL inheritance.");
        var allowedSids = new HashSet<SecurityIdentifier>
        {
            currentUser,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        var rules = constructed.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToArray();
        Require(rules.Length == allowedSids.Count &&
            rules.All(r => r.AccessControlType == AccessControlType.Allow && allowedSids.Contains((SecurityIdentifier)r.IdentityReference)),
            "Constructed DirectorySecurity contains unexpected principals or deny rules.");

        string secured = LocalDirectorySecurity.EnsureUserDirectory(Path.Combine(directory, "acl-check"));
        Require(Directory.Exists(secured), "EnsureUserDirectory did not create target directory.");
        DirectorySecurity applied = new DirectoryInfo(secured).GetAccessControl();
        if (applied.AreAccessRulesProtected)
        {
            foreach (FileSystemAccessRule rule in applied.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
                Require(allowedSids.Contains((SecurityIdentifier)rule.IdentityReference),
                    $"Unexpected principal {rule.IdentityReference} on protected directory.");
        }
        ExpectRejected(() => LocalDirectorySecurity.EnsureUserDirectory(@"\\attacker.invalid\share\data"));

        // 2. ExplorerSelection rejects executable files and device paths. User-chosen folders may be shares or links.
        string badExe = Path.Combine(directory, "payload.exe");
        File.WriteAllText(badExe, "not-an-exe");
        ExpectRejected(() => ExplorerSelection.OpenPath(badExe));
        ExpectRejected(() => ExplorerSelection.Open([badExe]));
        ExpectRejected(() => ExplorerSelection.OpenPath(@"\\?\" + badExe));

        string realDir = Path.Combine(directory, "real-captures");
        Directory.CreateDirectory(realDir);
        string realPng = Path.Combine(realDir, "shot.png");
        using (var bmp = new Bitmap(8, 8))
            bmp.Save(realPng, ImageFormat.Png);
        string junctionDir = Path.Combine(directory, "junction-captures");
        bool junctionCreated;
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "/c", "mklink", "/J", junctionDir, realDir }
        })!)
        {
            mklink.WaitForExit(5000);
            junctionCreated = mklink.ExitCode == 0 && Directory.Exists(junctionDir);
        }
        if (junctionCreated)
        {
            try
            {
                ExpectRejected(() => CapturePathSafety.EnsureNoReparsePoint(junctionDir));
                ExpectRejected(() => CapturePathSafety.EnsureNoReparsePoint(Path.Combine(junctionDir, "shot.png")));
                Require(CapturePathSafety.IsAllowedCaptureFile(Path.Combine(junctionDir, "shot.png"), false),
                    "A capture inside a linked folder chosen by the user was refused.");
                ExpectRejected(() => LocalDirectorySecurity.EnsureUserDirectory(junctionDir));
            }
            finally
            {
                Directory.Delete(junctionDir);
            }
        }

        // 3. DualMonitorClipboard wipes temporary received text/image files immediately and cleans owned temp dir on Dispose.
        var clipSink = new SecurityClipboardSink();
        string ownedDir;
        using (var clipboard = new DualMonitorClipboard(ClipboardMode.AutomaticAll, _ => true, clipSink))
        {
            ownedDir = clipboard.DirectoryPath;
            Require(Directory.Exists(ownedDir), "Owned clipboard directory was not created.");
            clipboard.Receive(JsonSerializer.SerializeToUtf8Bytes(new { kind = "ready", id = 0u, offer = 0u, paths = Array.Empty<string>() }));

            string textDir = Path.Combine(ownedDir, "received-1", "0");
            Directory.CreateDirectory(textDir);
            string textFile = Path.Combine(textDir, "内容.txt");
            File.WriteAllText(textFile, "機密テキスト");
            MethodInfo apply = typeof(DualMonitorClipboard).GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Type noticeType = typeof(DualMonitorClipboard).GetNestedType("Notice", BindingFlags.NonPublic)!;
            object DecodeNotice(string kind, uint id, string file) => JsonSerializer.Deserialize(
                JsonSerializer.SerializeToUtf8Bytes(new { kind, id, offer = id, paths = new[] { file } }),
                noticeType, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            object textNotice = DecodeNotice("text", 1, textFile);
            apply.Invoke(clipboard, [textNotice, false]);
            Require(clipSink.Text == "機密テキスト" && !File.Exists(textFile) && !Directory.Exists(Path.Combine(ownedDir, "received-1")),
                "Received clipboard text file remained on disk after copying to clipboard.");

            string empty = Path.Combine(Directory.CreateDirectory(Path.Combine(ownedDir, "received-3", "0")).FullName, "empty.txt");
            File.WriteAllText(empty, string.Empty);
            uint sequence = clipSink.Sequence;
            Require(apply.Invoke(clipboard, [DecodeNotice("text", 3, empty), false]) is false &&
                clipSink.Sequence == sequence && clipSink.Text == "機密テキスト" && !File.Exists(empty),
                "An empty remote text offer must leave the local clipboard intact and release its temporary file.");
            string imgDir = Path.Combine(ownedDir, "received-2", "0");
            Directory.CreateDirectory(imgDir);
            string imgFile = Path.Combine(imgDir, "画像.png");
            using (var img = new Bitmap(4, 4))
                img.Save(imgFile, ImageFormat.Png);
            object imgNotice = DecodeNotice("image", 2, imgFile);
            apply.Invoke(clipboard, [imgNotice, false]);
            Require(clipSink.HasImage && !File.Exists(imgFile) && !Directory.Exists(Path.Combine(ownedDir, "received-2")),
                "Received clipboard image file remained on disk after copying to clipboard.");
        }
        Require(!Directory.Exists(ownedDir), "Owned DualMonitorClipboard temp directory was not removed on Dispose.");

        // 4. Paste overwrite preserves local AutoRecording while discarding pasted AutoRecording.
        string profileFile = Path.Combine(directory, "paste-sec", "profiles.json");
        var store = new ProfileStore(profileFile);
        var localAutoRec = new RecordingPreference(realDir, RecordingFormat.Apng, 5, false);
        var existing = new Profile { Name = "本番接続", Host = "127.0.0.1", AutoRecording = localAutoRec };
        store.Save([existing]);
        var maliciousIncoming = existing with
        {
            Host = "::1",
            AutoRecording = new RecordingPreference(Path.Combine(directory, "other"), RecordingFormat.Mp4, 30, true)
        };
        var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string clipboardText = "RdpManager Profiles v1\n" + JsonSerializer.Serialize(new[] { maliciousIncoming }, webJson);
        var resolutions = new ResolutionPresetStore(Path.Combine(directory, "paste-sec", "resolutions.json"));
        using var manager = new MainForm(store, resolutions, isTest: true, profileClipboard: (() => clipboardText, _ => { }));
        MethodInfo paste = typeof(MainForm).GetMethod("PasteProfiles", BindingFlags.Instance | BindingFlags.NonPublic)!;
        UseModal<NoticeDialog>(() => paste.Invoke(manager, null),
            dialog => ButtonNamed(dialog, "上書き").PerformClick());
        Profile afterOverwrite = store.Load().Single();
        Require(afterOverwrite.Host == "::1" && afterOverwrite.AutoRecording == localAutoRec,
            "Clipboard overwrite did not preserve local AutoRecording or accepted external AutoRecording.");

        static void ExpectRejected(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return;
            }
            throw new InvalidOperationException("Disallowed path operation was not rejected.");
        }
    }

    private sealed class SecurityClipboardSink : IClipboardDataSource
    {
        public uint Sequence { get; private set; }
        internal string? Text { get; private set; }
        internal bool HasImage { get; private set; }
        public IDataObject? Read() => null;
        public void Write(DataObject data)
        {
            if (data.ContainsText()) Text = data.GetText();
            if (data.ContainsImage()) HasImage = true;
            Sequence++;
        }
    }
}
