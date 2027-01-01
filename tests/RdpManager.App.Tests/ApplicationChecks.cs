using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private sealed record ApplicationCheck(string Name, Action Run, string? Success = null, bool Interactive = false);

    private static int RunApplicationChecks(string[] args)
    {
        if (args is ["--reboot-credential-check", var fixture])
            return DualMonitorTest.RunCredentialRecovery(fixture);
        if (args is ["--toolbar-key-check", var keyFixture])
            return DualMonitorTest.RunSingleScreenKeys(keyFixture);
        if (args is ["--dual-clipboard-check", var clipboardFixture])
            return DualClipboardTests.Run(clipboardFixture);
        if (args is ["--dual-large-clipboard-check", var largeClipboardFixture])
            return DualClipboardTests.Run(largeClipboardFixture, large: true);

        if (args is ["--dual-clipboard-boundary-check", var boundaryFixture])
            return DualClipboardTests.Run(boundaryFixture, large: true, boundary: true);

        if (args is ["--dual-clipboard-very-large-check", var veryLargeFixture])
            return DualClipboardTests.Run(veryLargeFixture, large: true, fileBytes: (1L << 32) + 4096);
        if (args is ["--clipboard-handoff-check"])
            return ClipboardHandoffTests.Run();
        if (args is ["--clipboard-handoff-check", var handoffFixture])
            return ClipboardHandoffTests.Run(handoffFixture);
        if (args is ["--clipboard-timeout-check"])
            return DualClipboardTests.VerifyTimeout();
        if (args is ["--clipboard-outgoing-check"])
            return DualClipboardTests.VerifyOutgoing();

        bool observeGateway = args is ["--gateway-transport-loopback"];
        if (observeGateway)
            args = ["--check", "gateway-credential-actions"];

        string directory = Path.Combine(Path.GetTempPath(), $"RdpManager.App.Tests.{Guid.NewGuid():N}");
        var store = new ProfileStore(Path.Combine(directory, "profiles.json"));
        MainForm? manager = null;
        bool catalogShown = false;

        MainForm Catalog(bool show = true)
        {
            if (manager is null)
            {
                store.Save(CreateProfiles());
                manager = new MainForm(store) { Size = new Size(1180, 700) };
                manager.CreateControl();
                manager.PerformLayout();
            }
            if (show && !catalogShown)
            {
                catalogShown = true;
                manager.Show();
                Application.DoEvents();
            }
            return manager;
        }

        ApplicationCheck[] checks =
        [
            new("tray", () => VerifyTray(directory), "Main window tray hide, restore and confirmed exit"),
            new("lan-modes", () => CheckLanModes(directory), "Connection choices and LAN windows"),
            new("lan-geometry", CheckLanGeometry, "LAN desktop picture and control geometry"),
            new("lan-support", () => CheckLanSupport(directory), "LAN original pixels, remote controls, session hint and UAC policy"),
            new("lan-rtc-code", CheckLanCodes, "WebRTC LAN request, invitation and response"),
            new("lan-reconnect", () => CheckLanReconnect(false), "Approved peer reconnect on TLS loopback"),
            new("lan-rtc-reconnect", () => CheckLanReconnect(true), "WebRTC reconnect without new signaling", Interactive: true),
            new("lan-transport", CheckLanTransport, "LAN share authentication, consent, transfer and cancellation"),
            new("local-target", () => VerifyLocalTarget(directory), "Local names, IP, list, trees and preflight"),
            new("compression-layout", VerifyCompressionSettingsLayout),
            new("catalog-layout", () => VerifyLayout(Catalog()), "Main catalog docking"),
            new("sidebar-width", () => VerifySidebarWidth(directory), "Sidebar drag survives view switches and reopening with local DPI-aware storage"),
            new("session-layout", VerifySessionLayout, "Session desktop layout, proportional fit and original-size mode without connecting"),
            new("session-toolbar", VerifySessionToolbarOverflow, "Single-row toolbar overflows into a menu and keeps resolution changes in its viewport"),
            new("rdp-reachability", VerifyRdpReachability, "RDP reachability tracks each TCP port and connected borders take priority"),
            new("automatic-resolution", () =>
            {
                VerifyQuickResolution();
                VerifyAutomaticSessionResolution();
            }, "Selection-only resolution control preserves automatic, fixed and current custom sizes"),
            new("resolution-groups", VerifyGroupedResolutionPopup, "Resolution groups have nonselectable headings and preserve keyboard navigation"),
            new("file-drop", VerifyFileDropControls, "File drop controls are visible and only accept file-copy drags"),
            new("reconnect", () =>
            {
                VerifyDisplayTogglesAndReconnect();
                VerifyUserDisconnectIsNotFailure(Catalog());
                VerifyServerRestartTab(Catalog());
                VerifyStopReconnectFromManager(Catalog());
            }, "Adjacent display toggles and reconnect after a transient disconnect"),
            new("new-defaults", () => VerifyGlobalNewDefaultsAndWindowClose(directory), "New defaults, guarded reconnect and detached-window close choices"),
            new("active-clipboard-0156", () =>
            {
                var sync = new RdpManager.RemoteDesktop.RdpView.ActiveClipboardState();
                const string metadata = "Terminal Services Private Data";
                Require(RdpManager.RemoteDesktop.RdpView.IsMetadataOnly([metadata]) &&
                    !RdpManager.RemoteDesktop.RdpView.IsMetadataOnly([metadata, DataFormats.Bitmap]) &&
                    !RdpManager.RemoteDesktop.RdpView.IsMetadataOnly(null) &&
                    !RdpManager.RemoteDesktop.RdpView.IsMetadataOnly([DataFormats.UnicodeText]), "RDP metadata isolation");
                sync.Received(8);
                sync.Activate(8, true);
                Require(sync.Tick(8, send => !send), "Same source blocked its own receive");
                sync.Activate(10, false);
                sync.Tick(11, send => false);
                Require(sync.Sequence == 10 && sync.Warning != null, "Failed send acknowledged");
                sync.Tick(12, send => send);
                Require(sync.Sequence == 12 && sync.Warning == null, "Latest clipboard not retried");
                sync.Activate(12, true);
                sync.Tick(12, send => false);
                bool retried = false;
                sync.Tick(12, send => retried = send);
                Require(retried && sync.Tick(12, send => !send), "Handoff retry or receive failed");
                sync.Tick(13, _ => false);
                Require(sync.Sequence == 12, "New local copy lost during remote receive");
                sync.Tick(13, send => send);
                sync.Tick(13, send => !send);
                sync.Tick(14, _ => throw new Exception("Echo"), fromClient: true);
                Require(sync.Sequence == 14, "Deferred receive not acknowledged");
                Require(sync.Tick(15, send => !send, empty: seq => seq == 15), "Empty invalidation blocked remote update");
                sync.Tick(16, _ => throw new Exception("Receive echoed"), fromClient: true);
                Require(!sync.Tick(17, send => !send, empty: _ => false) && sync.Sequence == 16,
                    "Pending local copy overwritten by older remote data");
            }, "ActiveX retry and switch"),
            new("session-clipboard", VerifyPerProfileClipboard),
            new("application-exit", () => VerifyApplicationExit(directory), "Main window lists connections before exiting and preserves them on cancellation"),
            new("external-exit", () => VerifyExternalExit(directory)),
            new("workspace", () => VerifyWorkspaceAndBatch(directory), "Workspace restores split, order and detached bounds, and bulk disconnect stays within its selection"),
            new("auto-tab", () => VerifyAutomaticTabIntegration(directory, requireForeground: args is ["--auto-tab-activation"])),
            new("detached-windows", VerifyDetachedWindows, "Detached hosts retain independent placement across display and session transitions"),
            new("rdg-import", () => VerifyRdgImportDialog(directory), "RDCMan import previews duplicates and adds only the selected new entries"),
            new("catalog-search", () => VerifySearchAndBoard(Catalog()), "1000-profile catalog, search, filters and dashboard layout"),
            new("thumbnail-layout", () => VerifyLiveThumbnailLayout(Catalog()), "Nine independent windows fit the dashboard and survive removal"),
            new("thumbnail-selection", () => VerifyTileSelectionAndDetach(Catalog()), "Tile click selects the intended window and detaching preserves it"),
            new("external-picker", VerifyExternalPicker, "External window picker reloads candidates and returns multiple selections"),
            new("add-menu", () => VerifyAddMenu(Catalog()), "Both views offer RDP attachment and import in the same toolbar menu"),
            new("profile-editor", () => VerifyProfileEditor(Catalog(), store), "Add and persist a profile through the editor"),
            new("profile-fit", () => VerifyProfileEditorFit(Catalog(), directory)),
            new("remember-connection", () => VerifyRememberConnection(directory),
                "Applied profile settings survive reopening and can be opted out"),
            new("storage-settings", () => VerifyStorageInformationAndFailedSave(directory), "Storage info identifies the edition and a failed save preserves input for retry"),
            new("failure-notice", () => VerifyFailureNoticeTimeout(directory), "Failure notice expires, renews for new errors and can be dismissed manually"),
            new("global-settings-error", () => VerifyGlobalSettingsLoadFailure(directory), "Global settings reports its file and error"),
            new("resolution-presets", () => VerifyResolutionPresetEditing(directory)),
            new("resolution-aspect-fit", VerifyResolutionAspectAndFit),
            new("bulk-profile", () => VerifyBulkProfileEditor(directory)),
            new("duplicate-profile", () => VerifyDuplicateProfile(Catalog(), store), "Duplicate preserves settings and assigns a new identity without connection history"),
            new("profile-clipboard", () => VerifyProfileClipboard(directory), "Catalog clipboard shortcuts and menus preserve settings, identity and history"),
            new("gateway", VerifyGatewayDiagnosis, "Gateway diagnostics separates the remote PC and latest failure from the gateway probe"),
            new("group-drag", () => VerifyTreeGroupDrop(directory), "Tree drops move profiles into groups and keep the catalog and thumbnails in sync"),
            new("group-move", () => VerifyGroupMove(directory)),
            new("isolated-settings", () => VerifyIsolatedSettings(directory)),
            new("fullscreen-0156", CheckScreenModes, "Single, joint, split and maximize"),
            new("fullscreen-recovery", VerifyFullScreenRecovery, "Full-screen hosts follow local display changes"),
            new("fullscreen-bar", () => { VerifyFullScreenBar(); VerifySessionFullScreenToolbar(); },
                "Full-screen bar fits on either side of the pin and keeps its hover and pinned modes"),
            new("tab-integration", () => VerifyTabIntegration(Catalog()), "Session drop handlers integrate, reorder and detach the same presentation"),
            new("global-settings", () =>
            {
                VerifySplitAndGlobalSettings(Catalog(), directory);
                VerifyDesktopBackgroundSettings();
            }, "Split panes, added resolutions and independent maximize and full screen"),
            new("window-merging", () => VerifyWindowMerging(Catalog()), "The destination menu merges sessions into existing and new windows without replacing pages"),
            new("native-window-merging", () => VerifyNativeWindowMerging(Catalog()), "A docked native window keeps its handle when moved and restores its original parent"),
            new("desktop-focus", VerifyDesktopFocusGate, "Only Enter and a left click request remote focus from the local surface"),
            new("capture-shortcut-menu", () => VerifyCaptureShortcutMenu(Catalog()),
                "All twelve session presentations expose both capture shortcut commands"),
            new("notices-0157", VerifySessionNotices, "Notices keep their time, hover, close, repeat and capture rules"),
            new("notice-layout-0157", VerifyNoticesKeepDesktop, "Notices, progress and states leave the remote view, window and focus alone in a tab, a window and full screen"),
            new("notice-states-0157", VerifyNoticeStates, "Reconnect and credential states keep their commands under notices"),
            new("clipboard-off-0157", () =>
            {
                var target = new Profile { Host = "off.example.test", Name = "Off", Clipboard = ClipboardMode.Off };
                using var session = new SessionWindow(target, target.Options, false, _ => { }, (_, _) => false, () => { });
                typeof(SessionWindow).GetProperty("HasConnection", Hidden)!.SetValue(session, true);
                Call(session, "UpdateClipboardTools", false);
                var icon = Peek<ToolbarButton>(session, "_clipboardToggle");
                Require(!icon.Enabled && icon.BackColor != Color.DarkRed && session.ClipboardUnavailableReason != null, "OFF is not an error");
                typeof(SessionWindow).GetProperty("HasConnection", Hidden)!.SetValue(session, false);
            }),
            new("clipboard-progress-0157", VerifyClipboardProgress, "Transfer direction, details, cancel target and one warning for each copy"),
            new("packages-0157", VerifyTransferPackages, "Folder descriptors, safe staging, resume and integrity"),
            new("recovery-0158", () => { VerifyRecoveryActions(); VerifyEditedEndpoint(directory); }, "Context-sensitive recovery, registration refresh and session replacement"),
            new("transfer-guard-0158", VerifyTransferGuard, "Safe disconnect and reconnect during transfers"),
            new("tab-menu-0158", () => VerifyTabMenu(Catalog()), "The tab menu order, unique access keys, local focus and the disconnect key"),
            new("grid-keys-0157", VerifyGridPickerKeys, "Grid picker arrow keys and Enter through the message loop"),
            new("grid-close-0157", VerifyGridPickerClose, "Grid picker closes after a click and Esc without blocking"),
            new("shift-0156", () =>
            {
                foreach (bool up in new[] { false, true })
                foreach (bool ext in new[] { false, true })
                foreach (var (key, scan) in new[] { (Keys.RShiftKey, 0x36), (Keys.ShiftKey, 0x36), (Keys.LShiftKey, 0x2a),
                    (Keys.RControlKey, 0x1d), (Keys.RMenu, 0x38), (Keys.NumLock, 0x45) })
                {
                    bool extended = ext && scan != 0x2a;
                    int expected = extended && scan is 0x1d or 0x38 ? 0xe000 | scan : scan;
                    int flags = (extended ? 1 : 0) | (up ? 128 : 0);
                    Require(RdpManager.Windows.NativeInput.KeyboardHookScan(key, scan, flags) ==
                        (key == Keys.NumLock ? 0 : expected), $"hook {key} {flags}");
                    Require(RdpManager.Windows.NativeInput.KeyMessageScan(key, scan << 16 | flags << 24) == expected,
                        $"message {key} {flags}");
                }
            }, "Shift and extended keys, make and break"),
            new("focus-release", () => VerifyFocusRelease(Catalog()), "Alt+Ctrl gesture preserves other combinations and honors the saved checkbox"),
            new("rdp-file-import", () => VerifyImport(Catalog(), store, directory), "Import two RDP files through the picker"),
            new("running-rdp-import", () => VerifyRunningRdpImport(directory), "Running RDP settings, durable registration, cancellation, connection information and deletion"),
            new("templates", () => VerifyTemplateCommands(Catalog(), store), "Settings templates can be saved, applied to the selected profile and deleted"),
            new("official-rdp", () => VerifyOfficialRdpConfiguration(directory), "Official RDP configuration carries the target and ordinary session options without a password"),
            new("monitor-layout", () =>
            {
                VerifyMonitorSelection(Catalog(), directory);
                VerifyMonitorResolutionTools();
                VerifyDisplayConfigurationEditor(Catalog());
                VerifyMonitorRecovery(directory);
            }),
            new("credential-settings", () => VerifyPasswordSettings(Catalog())),
            new("manual-credentials", () => VerifyManualCredentials(directory)),
            new("manual-rdp-account", () => VerifyManualRdpAccount(directory)),
            new("gateway-credential-actions", () => VerifyGatewayCredentialActions(directory, observeGateway)),
            new("connection-options", () => VerifyConnectionOptionsEditor(Catalog()), "Session options editor records apply scope and device modes"),
            new("remote-audio-settings", () => VerifyRemoteEndpointEditor(Catalog()), "Remote output list and stored device are separate from client playback settings"),
            new("audio-toolbar", VerifyQuickAudioControls, "Toolbar audio icons show full choices and apply the selected device"),
            new("virtual-monitors-0152", VerifyVirtualMonitors0152, "Fifteen embedded screens, sixteen standard monitors, layout and preset limits"),
            new("display-policy-0152", VerifyDisplayPolicy0152, "Dialog bounds, reconnect classification, recording text and full-screen tab bounds"),
            new("disconnect", VerifyDisconnectConfirmation, "Disconnect in a tab asks for confirmation and cancellation keeps the session"),
            new("screenshot", () => VerifyScreenshotPreferences(Catalog(), directory), "Screenshot folder settings and optional PNG use the specified path"),
            new("recording", () => VerifyRecording(Catalog(), directory)),
            new("recording-selection", () => VerifyRecordingSelectionAndHistory(Catalog(), directory)),
            new("recording-independent-save", () => VerifyRecordingIndependentMp4(directory)),
            new("recording-audio-recovery", () => VerifyRecordingAudioRecovery(directory)),
            new("capture-0152", () => VerifyCapture0152(directory), "Composite recording in all formats, layout limits and capture history"),
            new("key-favorites-0152", () => VerifyKeyFavorites0152(directory), "Named key combinations persist and use the existing session menu"),
            new("recording-notification-placement", () => VerifyRecordingNotificationPlacement(Catalog(), directory)),
            new("capture-delivery", () => VerifyCaptureDelivery(Catalog(), directory)),
            new("capture-drag-explorer", () => VerifyNativeConsecutiveCaptureDrag(directory), Interactive: true),
            new("capture-open-app", () => VerifySavedCaptureOpen(directory), Interactive: true),
            new("account-choice", () => VerifyAccountChoice(Catalog()), "An unspecified connection asks for its account and can be cancelled"),
            new("account-persistence", () => VerifyAccountPersistence(directory)),
            new("self-update", () => VerifySelfUpdate(directory),
                "Self-update follows the build channel, stays local in tests and can be turned off at startup"),
            new("security-boundaries", () => VerifySecurityBoundaries(directory), "Capture path validation, user-only ACLs, clipboard temp wipe and paste boundaries"),
            new("compact-tree", () => VerifyCompactTree(Catalog()), "Group and device names align and groups can be opened at minimum sidebar width")
        ];

        if (args is ["--list-checks"])
        {
            foreach (ApplicationCheck check in checks)
                Console.WriteLine(check.Name);
            return 0;
        }

        string[]? names = args switch
        {
            [] => checks.Where(check => !check.Interactive).Select(check => check.Name).ToArray(),
            ["--check", _, ..] => args[1..],
            ["--layout"] => ["compression-layout", "catalog-layout", "session-layout", "session-toolbar", "compact-tree",
                "resolution-presets", "monitor-layout", "credential-settings"],
            ["--feature-013"] => ["profile-clipboard", "gateway"],
            ["--auto-tab-activation"] => ["auto-tab"],
            _ => null
        };
        if (names is null)
        {
            Console.Error.WriteLine("項目を指定するには --check <名前> [<名前> ...]、一覧を出すには --list-checks を使います。");
            return 2;
        }

        var byName = checks.ToDictionary(check => check.Name, StringComparer.Ordinal);
        var unknown = names.Where(name => !byName.ContainsKey(name)).Distinct(StringComparer.Ordinal).ToArray();
        if (unknown.Length != 0)
        {
            Console.Error.WriteLine($"不明なテスト項目: {string.Join(", ", unknown)}。--list-checks で確認できます。");
            return 2;
        }

        Directory.CreateDirectory(directory);
        try
        {
            if (args.Length == 0 || args is ["--layout"])
                Catalog(show: false);
            foreach (string name in names.Distinct(StringComparer.Ordinal))
            {
                var check = byName[name];
                Console.WriteLine($"RUN {name}");
                check.Run();
                if (check.Success is not null)
                    Console.WriteLine($"PASS {check.Success}");
            }
            manager?.Close();
            Console.WriteLine(args.Length == 0 ? "All application checks passed." : "Selected application checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            manager?.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
