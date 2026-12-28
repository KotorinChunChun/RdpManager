using System.Text;
using System.Net;
using System.Net.Sockets;
using RdpManager.Core;

var testDirectory = Directory.CreateTempSubdirectory("RdpManager-core-");
try
{
    (string Name, Action Test)[] tests =
    [
        ("New store is empty", () =>
        {
            var store = new ProfileStore(Path.Combine(testDirectory.FullName, "new", "profiles.json"));
            Equal(0, store.Load().Count);
        }),
        ("New group names match exactly and migrated nested groups retain inherited defaults", () =>
        {
            var group = new GroupConnectionDefaults(SessionOptions.Default with { Width = 1024, Height = 768 },
                true, ClipboardMode.ManualText);
            var settings = new GlobalPreferences { GroupDefaults = new() { ["Lab"] = group } };
            var store = new GlobalPreferenceStore(Path.Combine(testDirectory.FullName, "group-defaults.json"));
            var saved = Entry("Fixture", 1) with { Group = "lab/West", Clipboard = ClipboardMode.Off };
            store.Save(settings.CaptureLegacyGroups([saved.Group]));
            var loaded = store.Load();
            Equal(null, loaded.DefaultsFor("lab/East"));
            Equal(group, loaded.DefaultsFor("LAB"));
            Equal(group, (loaded with { GroupDefaults = new() { ["QA/Remote"] = group } }).DefaultsFor("qa/remote"));
            var defaults = loaded.DefaultsFor(saved.Group)!;
            Equal((saved, false), defaults.Apply(saved));
            var inheriting = saved with { InheritFromGroup = InheritedSettings.Resolution | InheritedSettings.Clipboard };
            var effective = defaults.Apply(inheriting);
            Equal(1024, effective.Profile.Options.Width);
            True(effective.AutomaticResolution, "Group automatic resolution was not applied.");
            Equal(ClipboardMode.ManualText, effective.Profile.Clipboard);
            Equal(ClipboardMode.Off, inheriting.Clipboard);
            Equal(SessionOptions.Default.Width, inheriting.Options.Width);
        }),
        ("RDG imports nested groups and inherited public fields and rejects invalid XML", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "rdcman-fixture.rdg");
            File.WriteAllText(path, """
                <RDCMan schemaVersion="3"><file>
                  <properties><name>Fixture</name></properties>
                  <connectionSettings inherit="None"><port>3391</port></connectionSettings>
                  <logonCredentials inherit="None"><userName>tester</userName><domain>LAB</domain><password>NOT_IMPORTED</password></logonCredentials>
                  <remoteDesktopSettings inherit="None"><desktopSize>1280, 960</desktopSize></remoteDesktopSettings>
                  <group><properties><name>West</name></properties>
                    <server><properties><name>qa.example</name><displayName>QA</displayName></properties></server>
                    <server><properties><name>invalid host</name></properties></server>
                  </group>
                </file></RDCMan>
                """);
            var read = RdgProfileImport.Read(path);
            var profile = read.Profiles.Single();
            Equal("Fixture/West", profile.Group);
            Equal("QA", profile.Name);
            Equal("LAB\\tester", profile.UserName);
            Equal(3391, profile.Port);
            Equal((1280, 960), (profile.Options.Width, profile.Options.Height));
            Equal(1, read.Problems.Count);
            True(!System.Text.Json.JsonSerializer.Serialize(profile).Contains("NOT_IMPORTED"), "Imported a password.");
            File.WriteAllText(path, "<!DOCTYPE RDCMan><RDCMan><file/></RDCMan>");
            Throws<InvalidDataException>(() => RdgProfileImport.Read(path));
        }),
        ("Workspace persistence preserves host, split, order and bounds and rejects duplicates", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "workspace.json");
            var store = new WorkspaceLayoutStore(path);
            Guid left = Guid.NewGuid(), right = Guid.NewGuid(), floating = Guid.NewGuid();
            var host = new WorkspaceHost(WorkspaceHostKind.Main, [left], [right], 0.35);
            var detached = new WorkspaceHost(WorkspaceHostKind.Detached, [floating], [], 0.5, new(-800, 50, 900, 560));
            store.Save(new([host, detached]));
            var saved = store.Load()!;
            Equal(left, saved.Hosts[0].Left.Single());
            Equal(right, saved.Hosts[0].Right.Single());
            Equal(0.35, saved.Hosts[0].Split);
            Equal(detached.Bounds, saved.Hosts[1].Bounds);
            Throws<InvalidDataException>(() => store.Save(new([host with { Right = [left] }])));
            Equal(right, store.Load()!.Hosts[0].Right.Single());
        }),
        ("Wake-on-LAN packet and route settings use the recorded endpoint", () =>
        {
            byte[] packet = WakeOnLan.CreatePacket("02-11-22-33-44-55");
            byte[] mac = [2, 0x11, 0x22, 0x33, 0x44, 0x55];
            True(packet.Take(6).All(value => value == 255) && packet.AsSpan(6).ToArray().Chunk(6).Count() == 16 &&
                packet.Skip(6).Chunk(6).All(block => block.SequenceEqual(mac)), "Malformed magic packet.");
            Throws<InvalidDataException>(() => WakeOnLan.CreatePacket("FF-FF-FF-FF-FF-FF"));
            Throws<InvalidDataException>(() => WakeOnLan.GetDestination("::1"));
            var path = Path.Combine(testDirectory.FullName, "route.rdp");
            File.WriteAllText(path, "full address:s:internal.example:3391\ngatewayhostname:s:gateway.example\ngatewayusagemethod:i:1\n");
            var profile = RdpImport.Read(path) with { WakeMac = "02-11-22-33-44-55", WakeBroadcast = "192.0.2.255" };
            var store = new ProfileStore(Path.Combine(testDirectory.FullName, "route.json"));
            store.Save([profile]);
            Equal(profile, store.Load().Single());
            Equal(("gateway.example", 443), profile.ProbeEndpoint);
            Equal(("internal.example", 3391), (profile with { GatewayHost = "" }).ProbeEndpoint);
            Throws<InvalidDataException>(() => (profile with { GatewayHost = "https://gateway.example" }).Validate());
        }),
        ("Connection history persists in reverse order and keeps histories separate", () =>
        {
            string historyPath = Path.Combine(testDirectory.FullName, "connection-history.json");
            Guid id = Guid.NewGuid();
            var history = new ConnectionHistoryStore(historyPath);
            var first = new ConnectionHistoryEntry(id, DateTimeOffset.UtcNow, "接続を開始", "");
            var last = first with { When = first.When.AddSeconds(4), Action = "接続失敗", Detail = "証明書" };
            history.Add(first);
            history.Add(first with { ProfileId = Guid.NewGuid() });
            history.Add(last);
            True(new ConnectionHistoryStore(historyPath).ForProfile(id).SequenceEqual([last, first]),
                "History included another profile or reordered its entries.");
            history.Add(last with { Action = "ログオン成功" });
            Equal(last, history.LatestFailure(id));
            foreach (var action in new[] { "通信断", "認証失敗", "アカウントロック", "再起動後の接続待ち終了" })
            {
                var latest = last with { Action = action, Detail = "RDP 516/0" };
                history.Add(latest);
                history.Add(last with { Action = "接続診断" });
                history.Add(last with { ProfileId = Guid.NewGuid() });
                Equal(latest, history.LatestFailure(id));
            }
        }),
        ("Profile clipboard round trips portable text without the connection date", () =>
        {
            var profile = Entry("端末", 1) with { Clipboard = ClipboardMode.AutomaticText, LastConnectedAt = DateTimeOffset.UtcNow };
            string clipboard = ProfileClipboard.Format([profile]).Replace("\n", "\r\n");
            Equal(profile with { LastConnectedAt = null }, ProfileClipboard.Parse(clipboard).Single());
            Equal("端末_3", ProfileClipboard.AvailableDuplicateName(profile.Name, ["端末_2"], 9));
            Equal<string?>(null, ProfileClipboard.AvailableDuplicateName(profile.Name, Enumerable.Range(2, 8).Select(i => $"端末_{i}"), 9));
            Throws<InvalidDataException>(() => ProfileClipboard.Parse("普通のテキスト"));
            Throws<InvalidDataException>(() => (profile with { Clipboard = (ClipboardMode)42 }).Validate());
        }),
        ("Settings templates round trip and reject duplicate or damaged data", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "templates.json");
            var templates = new SettingsTemplateStore(path);
            Equal(0, templates.Load().Count);
            var item = new SettingsTemplate("Desk", SessionOptions.Default with { Width = 800, Height = 600 });
            templates.Save([item]);
            Equal(item, templates.Load().Single());
            Throws<InvalidDataException>(() => templates.Save([item, item with { Name = "desk" }]));
            Equal(item, templates.Load().Single());
            File.WriteAllText(path, "[null]");
            Throws<InvalidDataException>(() => templates.Load());
        }),
        ("CSV imports quoted names and IPv6, reports invalid rows, and ignores passwords", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "catalog.csv");
            File.WriteAllText(path, "host,name,port,username,group,password\n[::1],\"LAN, A\",3390,lsv,Lab/Test,ignored\nbad host,,3389,,Lab,unused\n");
            var import = CsvProfileImport.Read(path);
            var profile = import.Profiles.Single();
            Equal("LAN, A", profile.Name);
            Equal("::1", profile.Host);
            Equal(3390, profile.Port);
            Equal("Lab/Test", profile.Group);
            Equal(1, import.Problems.Count);
            File.WriteAllText(path, "host,name\na,\"unterminated\n");
            Throws<InvalidDataException>(() => CsvProfileImport.Read(path));
        }),
        ("Backups preserve IDs, protect existing files and restore after damaged data", () =>
        {
            string catalog = Path.Combine(testDirectory.FullName, "restoring.json");
            string backup = Path.Combine(testDirectory.FullName, "saved.json");
            var store = new ProfileStore(catalog);
            var profile = Entry("Desk", 1);
            ProfileStore.SaveBackup(backup, [profile]);
            Throws<IOException>(() => ProfileStore.SaveBackup(backup, [Entry("Other", 2)]));
            Equal(profile, ProfileStore.ReadBackup(backup).Single());
            File.WriteAllText(catalog, "{damaged");
            string? preserved = store.Restore(ProfileStore.ReadBackup(backup));
            True(preserved is not null, "Previous file was not retained.");
            Equal("{damaged", File.ReadAllText(preserved!));
            Equal(profile, store.Load().Single());
        }),
        ("Settings backup restores selected items and preserves replaced data", () =>
        {
            string source = Path.Combine(testDirectory.FullName, "backup-source");
            string target = Path.Combine(testDirectory.FullName, "backup-target");
            string archive = Path.Combine(testDirectory.FullName, "full-backup.json");
            var profile = Entry("Portable", 1);
            var preference = new GlobalPreferences(Clipboard: ClipboardMode.Manual);
            var history = new ConnectionHistoryEntry(profile.Id, DateTimeOffset.UtcNow, "接続失敗", "試験用");
            new ProfileStore(Path.Combine(source, "profiles.json")).Save([profile]);
            new GlobalPreferenceStore(Path.Combine(source, "application-settings.json")).Save(preference);
            new ConnectionHistoryStore(Path.Combine(source, "connection-history.json")).Add(history);
            SettingsBackup.Save(archive, source, SettingsBackup.Items.Keys);
            var backup = SettingsBackup.Read(archive, target)!;
            Equal(3, backup.Included.Count);
            var replaced = new GlobalPreferences(Clipboard: ClipboardMode.Off);
            var preferences = new GlobalPreferenceStore(Path.Combine(target, "application-settings.json"));
            preferences.Save(replaced);
            var destination = new ProfileStore(Path.Combine(target, "profiles.json"));
            File.WriteAllText(destination.FilePath, "invalid previous data");
            string saved = backup.Restore(target, ["profiles.json", "connection-history.json"]);
            Equal("invalid previous data", File.ReadAllText(Path.Combine(saved, "profiles.json")));
            Equal(profile, destination.Load().Single());
            Equal(replaced, preferences.Load());
            Equal(history, new ConnectionHistoryStore(Path.Combine(target, "connection-history.json")).LatestFailure(profile.Id));
            backup.Restore(target, ["application-settings.json"]);
            Equal(preference, preferences.Load());
            string invalid = Path.Combine(testDirectory.FullName, "bad-full-backup.json");
            File.WriteAllText(invalid, "{\"version\":1,\"files\":{\"../profiles.json\":[]}}");
            Throws<InvalidDataException>(() => SettingsBackup.Read(invalid, target));
            Equal(profile, destination.Load().Single());
        }),
        ("Diagnostics reports the selected TCP endpoint independently of Ping", () =>
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                int port = ((IPEndPoint)server.LocalEndpoint).Port;
                var result = ConnectionDiagnostics.CheckAsync(new Profile { Name = "loopback", Host = "127.0.0.1", Port = port },
                    CancellationToken.None).GetAwaiter().GetResult();
                True(result.NameResolution.Contains("127.0.0.1"), "The endpoint address was not reported.");
                Equal($"到達可能　TCP {port}", result.Tcp);
            }
            finally
            {
                server.Stop();
            }
        }),
        ("Resolution presets parse common input and validate both dimensions", () =>
        {
            foreach (string text in new[] { "1438×900", "1438 x 900", " １４３８　Ｘ　９００ " })
            {
                True(ResolutionPreset.TryParse(text, out var preset), $"Could not parse '{text}'.");
                Equal(new ResolutionPreset(1438, 900), preset);
                Equal("1438 × 900", preset.ToString());
            }
            True(ResolutionPreset.TryParse("200×8192", out _), "A supported boundary was rejected.");
            foreach (string? invalid in new[] { null, "", "1440", "199×900", "1920×8193", "0x0", "1440×900×32", "+1440x900", "999999999999×768" })
                True(!ResolutionPreset.TryParse(invalid, out _), $"Accepted invalid preset '{invalid}'.");
        }),
        ("Resolution presets are saved once and available in a new store", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "resolutions", "resolution-presets.json");
            var store = new ResolutionPresetStore(path);
            var builtIn = new ResolutionPreset(1440, 900);
            var custom = new ResolutionPreset(1438, 900);
            True(store.List().Contains(builtIn), "Missing a built-in resolution for a new store.");
            IReadOnlyDictionary<ResolutionPreset, string> labels = store.GetLabels();
            True(ResolutionPresetStore.DefaultSizes.All(size => labels.TryGetValue(size, out string? label) &&
                !string.IsNullOrWhiteSpace(label)), "A default size lacks its supplementary name.");
            store.Add(builtIn);
            True(!File.Exists(path), "Adding a built-in preset wrote a configuration file.");
            store.Add(custom);
            var restored = new ResolutionPresetStore(path);
            restored.Add(custom);
            Equal(1, restored.List().Count(preset => preset == custom));
            Equal(1, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
            Throws<InvalidDataException>(() => restored.Add(new ResolutionPreset(100, 900)));

            var memory = new ResolutionPresetStore();
            memory.Add(custom);
            memory.Add(custom);
            Equal(1, memory.List().Count(preset => preset == custom));
            True(!new ResolutionPresetStore().List().Contains(custom), "An in-memory preset leaked into a new store.");
        }),
        ("Resolution favorites use defaults and preserve explicit user selections", () =>
        {
            ResolutionPreset[] defaults = [new(800, 600), new(1280, 960), new(1366, 768), new(1920, 1080), new(2560, 1440)];
            string path = Path.Combine(testDirectory.FullName, "favorite-resolutions.json");
            var store = new ResolutionPresetStore(path);
            True(store.GetFavorites().Favorites.SequenceEqual(defaults), "The default favorites differ from the requested set.");
            True(!store.GetFavorites().FavoritesOnly, "Favorite-only filtering changed its default.");
            True(new ResolutionPresetStore().GetFavorites().Favorites.SequenceEqual(defaults), "In-memory settings lack the defaults.");

            File.WriteAllText(path, """{"custom":[],"removedDefaults":[{"width":800,"height":600}]}""");
            True(store.GetFavorites().Favorites.SequenceEqual(defaults.Skip(1)), "A deleted choice still appeared in favorites.");
            store.Add(defaults[0]);
            True(new ResolutionPresetStore(path).GetFavorites().Favorites.ToHashSet().SetEquals(defaults),
                "Restoring the default failed to restore its favorite.");

            var nonDefault = new ResolutionPreset(1440, 900);
            store.SaveChoices(store.List(), [nonDefault], favoritesOnly: true);
            store.Add(new ResolutionPreset(1438, 900));
            var reopened = new ResolutionPresetStore(path);
            Equal(nonDefault, reopened.ListForSelection().Single());
            reopened.SaveChoices(reopened.List(), [], favoritesOnly: true);
            True(new ResolutionPresetStore(path).ListForSelection().Count == 0, "Explicitly cleared favorites were repopulated.");
        }),
        ("Invalid resolution preset data is preserved", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "invalid-resolutions.json");
            var store = new ResolutionPresetStore(path);
            foreach (string content in new[] { "[", "null", "[null]", """[{"width":1440,"height":20}]""",
                """{"custom":[]}""", """{"custom":[],"removedDefaults":[{"width":1440,"height":20}]}""" })
            {
                File.WriteAllText(path, content);
                Throws<InvalidDataException>(() => store.List());
                Throws<InvalidDataException>(() => store.Add(new ResolutionPreset(1280, 800)));
                Throws<InvalidDataException>(() => store.SaveChoices(ResolutionPresetStore.DefaultSizes));
                Equal(content, File.ReadAllText(path));
            }
        }),
        ("Removing all resolution choices and adding one default survives reopening", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "empty-resolutions.json");
            var store = new ResolutionPresetStore(path);
            store.SaveChoices([]);
            var reopened = new ResolutionPresetStore(path);
            Equal(0, reopened.List().Count);
            var builtIn = new ResolutionPreset(1440, 900);
            reopened.Add(builtIn);
            Equal(builtIn, new ResolutionPresetStore(path).List().Single());
        }),
        ("Round trip preserves two accounts on the same host and distinct device settings", () =>
        {
            var entries = new[]
            {
                Entry("事務PC", 1) with
                {
                    UserName = @"LAB\operator",
                    Options = new SessionOptions(1280, 720, new AudioChoice("mic-1", "マイク"), AudioChoice.Default)
                },
                Entry("検証PC", 1) with
                {
                    UserName = "tester",
                    Favorite = true,
                    LastConnectedAt = DateTimeOffset.UtcNow,
                    Options = new SessionOptions(1920, 1080, AudioChoice.Disabled, new AudioChoice("out-2", "スピーカー"))
                }
            };
            var path = Path.Combine(testDirectory.FullName, "roundtrip", "profiles.json");
            new ProfileStore(path).Save(entries);
            var loaded = new ProfileStore(path).Load();
            Equal(2, loaded.Count);
            Equal(entries[0], loaded[0]);
            Equal(entries[1], loaded[1]);

            new ProfileStore(path).Save([entries[1]]);
            Equal(entries[1], new ProfileStore(path).Load().Single());
            Equal(1, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
        }),
        ("Catalog handles 1,000 registrations and multi-field search", () =>
        {
            var entries = Enumerable.Range(0, 1000)
                .Select(index => Entry($"PC-{index:D4}", index) with
                {
                    Group = index % 2 == 0 ? "事務" : "試験",
                    Tags = index == 500 ? "プリンター, 夜間" : "リモート"
                }).ToArray();
            var store = new ProfileStore(Path.Combine(testDirectory.FullName, "catalog", "profiles.json"));
            store.Save(entries);
            var catalog = store.Load();
            Equal(1000, ProfileSearch.Filter(catalog, "", null, false, false, null).Count);
            Equal(500, ProfileSearch.Filter(catalog, "", "事務", false, false, null).Count);
            Equal(entries[500], ProfileSearch.Filter(catalog, "pc-0500 夜間", "事務", false, false, null).Single());
            Equal(entries[500], ProfileSearch.Filter(catalog, "lab-500.example", null, false, false, null).Single());
            Equal(0, ProfileSearch.Filter(catalog, "夜間 リモート", null, false, false, null).Count);
        }),
        ("Favorites, recent and connected can be combined", () =>
        {
            var timestamp = DateTimeOffset.UtcNow;
            var older = Entry("A", 1) with { Favorite = true, LastConnectedAt = timestamp.AddDays(-3) };
            var newest = Entry("B", 2) with { Favorite = true, LastConnectedAt = timestamp };
            var unopened = Entry("C", 3) with { Favorite = true };
            var ordinary = Entry("D", 4) with { LastConnectedAt = timestamp.AddDays(-1) };
            Profile[] entries = [older, unopened, newest, ordinary];
            Equal(3, ProfileSearch.Filter(entries, "", null, true, false, null).Count);
            Equal(newest, ProfileSearch.Filter(entries, "", null, false, true, null).First());
            Equal(older, ProfileSearch.Filter(entries, "", null, true, true, new HashSet<Guid> { older.Id, unopened.Id, ordinary.Id }).Single());
            Equal(0, ProfileSearch.Filter(entries, "", null, false, false, new HashSet<Guid>()).Count);
        }),
        ("UTF-16 RDP import supports IPv6, preserves the file and drops password data", () =>
        {
            const string dummySecret = "NeverPersistThisDummy";
            string path = WriteInput("研究室.rdp", $"""
                full address:s:[2001:db8::a]:3395
                server port:i:3388
                username:s:利用者
                domain:s:LAB
                desktopwidth:i:1440
                desktopheight:i:900
                audiocapturemode:i:1
                audiomode:i:2
                redirectclipboard:i:0
                password 51:b:{dummySecret}
                """, Encoding.Unicode);
            byte[] originals = File.ReadAllBytes(path);
            var imported = RdpImport.Read(path);
            Equal("研究室", imported.Name);
            Equal("2001:db8::a", imported.Host);
            Equal(3395, imported.Port);
            Equal(@"LAB\利用者", imported.UserName);
            Equal(ClipboardMode.Off, imported.Clipboard);
            Equal(new SessionOptions(1440, 900, AudioChoice.Default, AudioChoice.Disabled), imported.Options);
            True(originals.SequenceEqual(File.ReadAllBytes(path)), "Import modified the source file");
            var savedPath = Path.Combine(testDirectory.FullName, "import.json");
            new ProfileStore(savedPath).Save([imported]);
            True(!File.ReadAllText(savedPath).Contains(dummySecret, StringComparison.Ordinal), "A password value was saved");
        }),
        ("Remote playback and recording off import and persist independently", () =>
        {
            string input = WriteInput("remote-playback.rdp", """
                full address:s:lab.example
                audiomode:i:1
                audiocapturemode:i:0
                """, Encoding.Unicode);
            var imported = RdpImport.Read(input);
            Equal(AudioChoice.RemotePlayback, imported.Options.Speaker);
            Equal(AudioChoice.Disabled, imported.Options.Microphone);
            True(imported.Clipboard is null, "Unspecified clipboard redirection should inherit the app setting.");
            File.AppendAllText(input, "\r\nredirectclipboard:i:1", Encoding.Unicode);
            True(RdpImport.Read(input).Clipboard is null, "Enabling RDP redirection should still respect the app clipboard setting.");
            var store = new ProfileStore(Path.Combine(testDirectory.FullName, "remote-playback.json"));
            store.Save([imported]);
            Equal(imported, store.Load().Single());
        }),
        ("Remote playback is invalid as a microphone", () =>
        {
            var invalid = Entry("Test PC", 1) with
            {
                Options = SessionOptions.Default with { Microphone = AudioChoice.RemotePlayback }
            };
            Throws<InvalidDataException>(invalid.Validate);
        }),
        ("Remote playback endpoints are saved independently for each host", () =>
        {
            var options = SessionOptions.Default with { Speaker = AudioChoice.RemotePlayback };
            Profile[] entries =
            [
                Entry("PC A", 1) with
                {
                    Options = options with { RemoteSpeaker = new AudioChoice("endpoint-a", "CABLE Input") }
                },
                Entry("PC B", 2) with
                {
                    Options = options with { RemoteSpeaker = new AudioChoice("endpoint-b", "CABLE In 16ch") }
                }
            ];
            var store = new ProfileStore(Path.Combine(testDirectory.FullName, "remote-endpoints.json"));
            store.Save(entries);
            var loaded = store.Load();
            Equal(entries[0], loaded[0]);
            Equal(entries[1], loaded[1]);
        }),
        ("Saved profiles from 0.2611.1 keep the current remote default", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "legacy-remote.json");
            File.WriteAllText(path, """
                [
                  {
                    "id": "388e29dc-a84b-4115-9a19-d10fbba82388",
                    "name": "Legacy",
                    "host": "legacy.example",
                    "options": {
                      "width": 1920,
                      "height": 1080,
                      "microphone": { "id": "none", "name": "使わない" },
                      "speaker": { "id": "remote", "name": "リモート コンピューターで再生する" }
                    }
                  }
                ]
                """);
            var store = new ProfileStore(path);
            var legacy = store.Load().Single();
            Equal(AudioChoice.RemotePlayback, legacy.Options.Speaker);
            Equal<AudioChoice?>(null, legacy.Options.RemoteSpeaker);
            True(legacy.Options.ShrinkToFit && !legacy.Options.EnlargeToFit && legacy.Options.ShortcutsToRemote &&
                legacy.Options.ReleaseFocusWithAltCtrl,
                "Profiles saved before the display options did not keep the established defaults.");
            legacy = legacy with { Options = legacy.Options with { ReleaseFocusWithAltCtrl = false } };
            store.Save([legacy]);
            Equal(legacy, store.Load().Single());
            True(!File.ReadAllText(path).Contains("remoteSpeaker", StringComparison.Ordinal), "Missing endpoint became a stored choice");
        }),
        ("A remote endpoint requires remote playback and a device ID", () =>
        {
            var entry = Entry("Test PC", 1);
            var endpoint = new AudioChoice("endpoint", "CABLE Input");
            Throws<InvalidDataException>(() =>
                (entry with { Options = SessionOptions.Default with { RemoteSpeaker = endpoint } }).Validate());

            AudioChoice[] invalid = [AudioChoice.Default, AudioChoice.Disabled, AudioChoice.RemotePlayback, new("", "CABLE Input"), new("endpoint", "")];
            foreach (var choice in invalid)
            {
                var options = SessionOptions.Default with { Speaker = AudioChoice.RemotePlayback, RemoteSpeaker = choice };
                Throws<InvalidDataException>(() => (entry with { Options = options }).Validate());
            }
        }),
        ("RDP import preserves unbracketed IPv6 and qualified usernames", () =>
        {
            var path = WriteInput("ipv6.rdp", """
                FULL ADDRESS:s:2001:db8::5
                username:s:operator@lab.example
                domain:s:OTHER
                desktopwidth:i:0
                desktopheight:i:768
                server port:i:3390
                """, new UnicodeEncoding(false, false));
            var item = RdpImport.Read(path);
            Equal("2001:db8::5", item.Host);
            Equal(3390, item.Port);
            Equal("operator@lab.example", item.UserName);
            Equal(SessionOptions.Default.Width, item.Options.Width);
            Equal(768, item.Options.Height);
        }),
        ("RDP import accepts a hostname with an inline port", () =>
        {
            var path = WriteInput("fqdn.rdp", "full address:s:LAB-PC.example:4365", new UTF8Encoding(true));
            var item = RdpImport.Read(path);
            Equal("LAB-PC.example", item.Host);
            Equal(4365, item.Port);
        }),
        ("Missing hosts and malformed addresses are rejected", () =>
        {
            var targets = new[] { "", "host:bad", "[2001:db8::z]:3389", "[2001:db8::a]wrong", "rdp://pc" };
            var number = 0;
            foreach (string target in targets)
            {
                string path = WriteInput($"broken-{number++}.rdp", $"full address:s:{target}", Encoding.UTF8);
                Throws<InvalidDataException>(() => RdpImport.Read(path));
            }
            var missing = WriteInput("missing.rdp", "desktopwidth:i:1920", Encoding.UTF8);
            Throws<InvalidDataException>(() => RdpImport.Read(missing));
        }),
        ("Corrupt, null and duplicate stored rows are rejected", () =>
        {
            string path = Path.Combine(testDirectory.FullName, "invalid.json");
            var store = new ProfileStore(path);
            foreach (string content in new[] { "[", "null", "[null]", """[{"name":"Test","host":"test"}]""" })
            {
                File.WriteAllText(path, content);
                Throws<InvalidDataException>(() => store.Load());
                Equal(content, File.ReadAllText(path));
            }

            var a = Entry("A", 1);
            store.Save([a]);
            Throws<InvalidDataException>(() => store.Save([a, a]));
            Throws<InvalidDataException>(() => store.Save([a with { Port = 70000 }]));
            Equal(a, store.Load().Single());
        }),
        ("Release updates follow the build channel and only this repository's complete releases", () =>
        {
            string json = "[" + string.Join(",",
                ReleaseJson("v0.1.6", prerelease: true),
                ReleaseJson("v0.1.5.3", prerelease: false),
                ReleaseJson("v0.2.0", prerelease: false, draft: true),
                ReleaseJson("v0.3.0", prerelease: true, host: "https://example.invalid/RdpManager/releases/download/"),
                ReleaseJson("v0.3.1", prerelease: true, withSums: false),
                ReleaseJson("v0.3.2-rc", prerelease: true),
                ReleaseJson("v0.1.4", prerelease: false)) + "]";
            var current = new Version(0, 1, 5, 2);
            var development = ReleaseUpdateClient.FindUpdate(json, current, ReleaseChannel.Development)!;
            Equal("0.1.6", development.VersionText);
            Equal(new Version(0, 1, 6, 0), development.Version);
            Equal("RdpManager-0.1.6-setup.exe", development.Setup.Name);
            Equal("https://github.com/KotorinChunChun/RdpManager/releases/tag/v0.1.6", development.Page.AbsoluteUri);
            Equal("0.1.5.3", ReleaseUpdateClient.FindUpdate(json, current, ReleaseChannel.Stable)!.VersionText);
            Equal(null, ReleaseUpdateClient.FindUpdate(json, new Version(0, 1, 5, 3), ReleaseChannel.Stable));
            Equal(null, ReleaseUpdateClient.FindUpdate(json, new Version(0, 1, 6), ReleaseChannel.Development));
            Throws<InvalidDataException>(() => ReleaseUpdateClient.FindUpdate("{\"message\":\"rate limited\"}", current, ReleaseChannel.Stable));
            Throws<InvalidDataException>(() => ReleaseUpdateClient.FindUpdate("[", current, ReleaseChannel.Stable));
        }),
        ("Release update downloads keep only setups whose checksums agree", () =>
        {
            var current = new Version(0, 1, 5, 2);
            byte[] setup = Encoding.ASCII.GetBytes("fictional setup payload for update tests");
            string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(setup));
            var update = ReleaseUpdateClient.FindUpdate("[" + ReleaseJson("v0.1.6", true, size: setup.Length) + "]",
                current, ReleaseChannel.Development)!;
            string Ledger(string version, string sha) =>
                $$"""{"schemaVersion":1,"packages":[{"id":"rdp-manager","version":"{{version}}","appId":"KotorinToys.RdpManager","file":"RdpManager-0.1.6-setup.exe","sha256":"{{sha}}"}]}""";
            string sums = $"{hash}  RdpManager-0.1.6-setup.exe\r\n";
            Equal(hash, ReleaseUpdateClient.ExpectedHash(sums, "﻿" == "" ? "" : Ledger("0.1.6", hash.ToUpperInvariant()), update));
            Throws<InvalidDataException>(() => ReleaseUpdateClient.ExpectedHash(sums, Ledger("0.1.5", hash), update));
            Throws<InvalidDataException>(() => ReleaseUpdateClient.ExpectedHash(sums, Ledger("0.1.6", new string('0', 64)), update));
            Throws<InvalidDataException>(() => ReleaseUpdateClient.ExpectedHash("", Ledger("0.1.6", hash), update));
            Throws<InvalidDataException>(() => ReleaseUpdateClient.ExpectedHash(sums + sums, Ledger("0.1.6", hash), update));

            string Download(byte[] served, string listedHash, out string? userAgent)
            {
                var handler = new FixedResponses();
                handler.Add(update.Checksums.Url, Encoding.ASCII.GetBytes($"{listedHash}  RdpManager-0.1.6-setup.exe\n"));
                handler.Add(update.Packages.Url, Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Ledger("0.1.6", listedHash))).ToArray());
                handler.Add(update.Setup.Url, served);
                var folder = Directory.CreateDirectory(Path.Combine(testDirectory.FullName, "update-" + Guid.NewGuid().ToString("N")));
                using var client = new ReleaseUpdateClient(current, handler);
                try
                {
                    return client.DownloadAsync(update, folder.FullName).GetAwaiter().GetResult();
                }
                finally
                {
                    userAgent = handler.UserAgent;
                    if (Directory.GetFiles(folder.FullName).Length == 0)
                        folder.Delete();
                }
            }
            string saved = Download(setup, hash, out string? agent);
            True(File.ReadAllBytes(saved).SequenceEqual(setup), "The verified setup was not saved as served.");
            Equal("RdpManager/0.1.5.2", agent);
            string? ignored = null;
            Throws<InvalidDataException>(() => Download(setup, new string('a', 64), out ignored));
            Throws<InvalidDataException>(() => Download([.. setup, 0x20], hash, out ignored));
            Throws<InvalidDataException>(() => Download(setup[..^1], hash, out ignored));
            True(Directory.GetDirectories(testDirectory.FullName, "update-*").Length == 1,
                "A rejected setup was left on disk.");
        }),
        ("Profile, recording, screenshot and clipboard boundaries reject control chars, device paths and untrusted AutoRecording", () =>
        {
            var valid = Entry("検証端末", 1);
            Throws<InvalidDataException>(() => (valid with { UserName = "user\nadmin" }).Validate());
            Throws<InvalidDataException>(() => (valid with { UserName = "user\0admin" }).Validate());
            Throws<InvalidDataException>(() => (valid with { Name = "端末\r名" }).Validate());
            Throws<InvalidDataException>(() => (valid with { Group = "開発\0班" }).Validate());
            Throws<InvalidDataException>(() => (valid with { Tags = "tag\n2" }).Validate());
            Throws<InvalidDataException>(() => (valid with
            {
                Options = SessionOptions.Default with { Speaker = new AudioChoice("dev\0id", "Speaker") }
            }).Validate());

            string localRec = Path.Combine(testDirectory.FullName, "rec");
            // Network shares remain valid save folders; only Win32 device paths are refused.
            new RecordingPreference(@"\\nas.invalid\share\rec", RecordingFormat.Mp4, 30, true).Validate();
            Throws<InvalidDataException>(() => new RecordingPreference(@"\\?\C:\rec", RecordingFormat.Mp4, 30, true).Validate());
            Throws<InvalidDataException>(() => new RecordingPreference(localRec, RecordingFormat.Mp4, 30, true, Title: "bad\ntitle").Validate());
            Throws<InvalidDataException>(() => new RecordingPreference(localRec, RecordingFormat.Mp4, 30, true, Microphone: "mic\0name").Validate());

            var screenshots = new ScreenshotPreferences(Path.Combine(testDirectory.FullName, "sec-screenshots.json"));
            Throws<InvalidDataException>(() => screenshots.Save(@"\\?\C:\shots"));
            Throws<InvalidDataException>(() => screenshots.Save(@"\\.\C:\shots"));

            var withAutoRec = valid with { AutoRecording = new RecordingPreference(localRec, RecordingFormat.Apng, 5, false) };
            string formatted = ProfileClipboard.Format([withAutoRec]);
            True(!formatted.Contains("autoRecording", StringComparison.OrdinalIgnoreCase), "Clipboard export leaked local AutoRecording.");
            Equal<RecordingPreference?>(null, ProfileClipboard.Parse(formatted).Single().AutoRecording);

            var webJson = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            string injected = "RdpManager Profiles v1\n" + System.Text.Json.JsonSerializer.Serialize(new[] { withAutoRec }, webJson);
            Equal<RecordingPreference?>(null, ProfileClipboard.Parse(injected).Single().AutoRecording);
        }),
        ("Capture and recording history stores reject device paths and non-capture extensions", () =>
        {
            string dir = Path.Combine(testDirectory.FullName, "history-sec");
            Directory.CreateDirectory(dir);
            string validPng = Path.Combine(dir, "shot.png");
            string validMp4 = Path.Combine(dir, "clip.mp4");
            string badExe = Path.Combine(dir, "evil.exe");
            File.WriteAllBytes(validPng, [1, 2, 3]);
            File.WriteAllBytes(validMp4, [1, 2, 3]);
            File.WriteAllBytes(badExe, [1, 2, 3]);

            Guid id = Guid.NewGuid();
            var captures = new CaptureHistoryStore(dir);
            captures.Add(id, [
                new(validPng, DateTimeOffset.UtcNow, "ok-png", "画面 1", false, null),
                new(validMp4, DateTimeOffset.UtcNow, "ok-mp4", "画面 1", true, null),
                new(badExe, DateTimeOffset.UtcNow, "bad-exe", "画面 1", false, null),
                new(@"\\?\" + validPng, DateTimeOffset.UtcNow, "bad-device", "画面 1", false, null),
                new(validPng, DateTimeOffset.UtcNow, "mismatch-rec", "画面 1", true, null)
            ]);
            var loaded = captures.Load(id);
            Equal(2, loaded.Length);
            True(loaded.All(e => e.Path == validPng || e.Path == validMp4), "Disallowed capture history path survived reload.");

            var lastRec = new LastRecordingStore(Path.Combine(dir, "last"));
            lastRec.Save(id, 1, [badExe]);
            Equal(0, lastRec.ExistingFiles(id).Length);
            True(CapturePathSafety.IsAllowedCaptureFile(@"\\nas.invalid\share\shot.png", false), "A network share capture was refused.");
            lastRec.Save(id, 2, [@"\\?\" + validMp4]);
            Equal(0, lastRec.ExistingFiles(id).Length);
            lastRec.Save(id, 3, [validMp4]);
            Equal(validMp4, lastRec.ExistingFiles(id).Single());
        }),
    ];

    int passed = 0;
    foreach (var (name, test) in tests)
    {
        try
        {
            test();
            Console.WriteLine($"PASS {name}");
            passed++;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"FAIL {name}: {exception}");
        }
    }

    Console.WriteLine($"{passed}/{tests.Length} passed.");
    return passed == tests.Length ? 0 : 1;
}
finally
{
    testDirectory.Delete(recursive: true);
}

string WriteInput(string name, string text, Encoding encoding)
{
    string path = Path.Combine(testDirectory.FullName, name);
    File.WriteAllText(path, text, encoding);
    return path;
}

static Profile Entry(string name, int index) => new() { Name = name, Host = $"lab-{index}.example" };

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}

static void True(bool condition, string detail)
{
    if (!condition)
        throw new InvalidOperationException(detail);
}

static void Throws<TException>(Action action) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

static string ReleaseJson(string tag, bool prerelease, bool draft = false, string? host = null, bool withSums = true, long size = 4096)
{
    string version = tag.TrimStart('v');
    string download = (host ?? "https://github.com/KotorinChunChun/RdpManager/releases/download/") + tag + "/";
    string Asset(string name, long length) =>
        $$"""{"name":"{{name}}","state":"uploaded","size":{{length}},"browser_download_url":"{{download}}{{name}}"}""";
    var assets = new List<string> { Asset($"RdpManager-{version}-setup.exe", size), Asset("RdpManager-packages.json", 300) };
    if (withSums)
        assets.Add(Asset("SHA256SUMS", 96));
    return $$"""
        {"tag_name":"{{tag}}","name":"RdpManager {{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},
         "html_url":"https://github.com/KotorinChunChun/RdpManager/releases/tag/{{tag}}","published_at":"2026-12-01T00:00:00Z",
         "assets":[{{string.Join(",", assets)}}]}
        """;
}

sealed class FixedResponses : HttpMessageHandler
{
    private readonly Dictionary<Uri, byte[]> _responses = [];
    internal string? UserAgent { get; private set; }

    internal void Add(Uri url, byte[] body) => _responses[url] = body;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        UserAgent = request.Headers.UserAgent.ToString();
        if (!_responses.TryGetValue(request.RequestUri!, out var body))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }
}
