using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.Json;
using RdpManager;
using RdpManager.Recording;
using RdpManager.Core;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyRecording(MainForm owner, string root)
    {
        string directory = Path.Combine(root, "recording");
        Directory.CreateDirectory(directory);
        string ffmpeg = FfmpegRecording.Find();
        string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");

        using (var editor = new RecordingEditor("Fixture", false, ffmpeg, null, ["Fixture Microphone"], null))
        {
            UseModal<RecordingEditor>(() => editor.ShowDialog(owner), form =>
            {
                var format = ControlOf<ComboBox>(form, box => box.AccessibleName == "形式");
                var microphone = ControlOf<ComboBox>(form, box => box.AccessibleName == "入力機器");
                var target = ControlOf<CheckBox>(form, box => box.Text.Contains("「Fixture」"));
                RequireInsideEditor(form, microphone);
                RequireInsideEditor(form, target);
                RequireInsideEditor(form, ButtonNamed(form, "映像のみで開始"));
                target.Checked = true;
                Require(ButtonNamed(form, "映像のみで開始").Enabled && Children(form).OfType<Label>()
                    .Any(label => label.Text.Contains("再生音チャンネル", StringComparison.Ordinal)),
                    "Missing remote audio is not reported before starting.");
                format.SelectedIndex = (int)RecordingFormat.Apng;
                Require(ControlOf<ComboBox>(form, box => box.AccessibleName == "フレームレート").SelectedItem is 5 &&
                    !target.Enabled, "The animated-format defaults are incorrect.");
                ((Button)form.CancelButton!).PerformClick();
            });
        }

        var dimensions = new Size(73, 65);
        using var first = FixtureFrame(dimensions, variant: false);
        using var second = FixtureFrame(dimensions, variant: true);
        byte[] firstPixels = RecordingSegment.ReadPixels(first), secondPixels = RecordingSegment.ReadPixels(second);
        string apng = Path.Combine(directory, "pixels.apng");
        string gif = Path.Combine(directory, "pixels.gif");
        foreach (var (format, file) in new[] { (RecordingFormat.Apng, apng), (RecordingFormat.Gif, gif) })
        {
            using IRecordingWriter writer = format == RecordingFormat.Apng
                ? new ApngWriter(file, dimensions, 5) : new GifWriter(file, dimensions, 5);
            writer.Add(firstPixels, 3);
            writer.Add(firstPixels, 2);
            writer.Add(secondPixels, 2);
            writer.Finish();
        }

        byte[] raw = RunEncoder(ffmpeg, "-i", apng, "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1");
        Require(raw.AsSpan().SequenceEqual(firstPixels.Concat(secondPixels).ToArray()), "APNG pixels changed during encoding or decoding.");
        var pngControls = PngFrameControls(apng);
        Require(pngControls is [(73, 65, 5), (8, 7, 2)], "APNG failed to use the change rectangle or merge static delays.");
        byte[] gifRaw = RunEncoder(ffmpeg, "-i", gif, "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1");
        Require(gifRaw.AsSpan().SequenceEqual(Quantize(firstPixels).Concat(Quantize(secondPixels)).ToArray()),
            "GIF frames or LZW codes could not be decoded into the planned palette.");
        using (var timings = Probe(ffprobe, gif, "-show_packets", "-show_entries", "packet=duration_time"))
        {
            var packets = timings.RootElement.GetProperty("packets").EnumerateArray().ToArray();
            Require(packets.Length == 2 && packets[0].GetProperty("duration_time").GetString() == "1.000000" &&
                packets[1].GetProperty("duration_time").GetString() == "0.400000", "GIF duration changed after merging static frames.");
        }

        string video = Path.Combine(directory, "movie.mp4");
        using (var writer = new Mp4Writer(ffmpeg, video, dimensions))
        {
            writer.Add(firstPixels, 15);
            writer.Add(secondPixels, 15);
            writer.Finish();
        }
        string microphoneTone = Path.Combine(directory, "test-microphone.wav");
        string remoteTone = Path.Combine(directory, "test-rdp.pcm");
        _ = RunEncoder(ffmpeg, "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=1",
            "-ac", "1", microphoneTone);
        _ = RunEncoder(ffmpeg, "-f", "lavfi", "-i", "sine=frequency=770:sample_rate=48000:duration=1",
            "-ac", "2", "-f", "s16le", remoteTone);
        string combined = Path.Combine(directory, "with-audio.mp4");
        FfmpegRecording.Mux(ffmpeg, video, microphoneTone, remoteTone, combined, 1);
        using (var streamData = Probe(ffprobe, combined, "-show_streams"))
        {
            var streams = streamData.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            Require(streams.Length == 3 && streams[0].GetProperty("r_frame_rate").GetString() == "30/1" &&
                streams[0].GetProperty("width").GetInt32() == 73 && streams[0].GetProperty("height").GetInt32() == 65 &&
                streams[1].GetProperty("tags").GetProperty("handler_name").GetString() == "Microphone" &&
                streams[2].GetProperty("tags").GetProperty("handler_name").GetString() == "Remote Desktop",
                "MP4 lost its native size, frame rate or separate audio sources.");
        }

        var options = new RecordingOptions(directory, RecordingFormat.Apng, 5, false);
        var segment = new RecordingSegment(directory, 1, options, [dimensions, new Size(61, 51)]);
        segment.Sample(screen => screen == 0 ? (Bitmap)first.Clone() : FixtureFrame(new Size(61, 51), false));
        Require(segment.Seal().GetAwaiter().GetResult().Length == 0, "Closing the first recording interval failed.");
        var resumed = new RecordingSegment(directory, 2, options, [dimensions]);
        resumed.Sample(_ => (Bitmap)second.Clone());
        Require(resumed.Seal().GetAwaiter().GetResult().Length == 0 &&
            File.Exists(Path.Combine(directory, "画面02-区間001.apng")) &&
            PngFrameControls(Path.Combine(directory, "画面01-区間002.apng")).Count == 1,
            "Recording did not finalize separate screens and resume with a new interval.");
        Console.WriteLine("PASS APNG pixel equality, GIF delta/timing, 30 fps MP4, two synthetic audio tracks, screen and segment files");
    }

    private static void VerifyCaptureDelivery(MainForm owner, string root)
    {
        string recordDir = Path.Combine(root, "delivery-fixture");
        var settingsStore = new ProfileStore(Path.Combine(recordDir, "profiles.json"));
        var globalStore = new GlobalPreferenceStore(Path.Combine(recordDir, "settings.json"));
        var first = new Profile
        {
            Name = "Recorded fixture", Host = "127.0.0.1", FullScreenPinRgb = 0xF5C35A,
            AutoRecording = new RecordingPreference(recordDir, RecordingFormat.Apng, 5, false)
        };
        var second = new Profile { Name = "Unrecorded fixture", Host = "127.0.0.2" };
        settingsStore.Save([first, second]);
        var saved = settingsStore.Load();
        Require(saved[0].AutoRecording == first.AutoRecording && saved[0].FullScreenPinRgb == first.FullScreenPinRgb &&
            saved[1].AutoRecording is null && saved[1].FullScreenPinRgb is null, "Independent recording or pin preferences were changed by persistence.");
        foreach (string? sourceName in new string?[] { "Fixture PC", "", null })
        {
            globalStore.Save(new GlobalPreferences { FullScreenSourceName = sourceName });
            Require(globalStore.Load().FullScreenSourceName == sourceName, "Unset, hidden and custom source names were not distinguished.");
        }

        string clipFolder = Path.Combine(recordDir, "clip");
        Directory.CreateDirectory(clipFolder);
        var history = new LastRecordingStore(Path.Combine(recordDir, "index"));
        var options = new RecordingOptions(clipFolder, RecordingFormat.Apng, 5, false);
        var dimensions = new Size(32, 24);
        var segments = new List<SavedRecording>();
        foreach (int part in new[] { 2, 1 })
        {
            var segment = new RecordingSegment(clipFolder, part, options, [dimensions, dimensions], result =>
            {
                segments.Add(result);
                history.Save(first.Id, result.Part, result.Files.Select(file => file.Path).ToArray());
            });
            segment.Sample(index => FixtureFrame(dimensions, index > 0));
            Require(segment.Seal().GetAwaiter().GetResult().Length == 0, "Recording delivery fixture could not finish.");
        }
        string[] files = new LastRecordingStore(Path.Combine(recordDir, "index")).ExistingFiles(first.Id);
        Require(files.SequenceEqual(segments[0].Files.Select(file => file.Path)) &&
            segments[0].Files.Select(file => file.Screen).SequenceEqual([1, 2]) &&
            segments[0].Files.All(file => file.PreviewPng is { Length: > 8 }) &&
            history.ExistingFiles(second.Id).Length == 0,
            "The completed recording index lost a screen, changed profiles or rolled back to an earlier segment.");
        var videoItem = new CaptureToastItem("画面 2", null, files[1]);
        Require(videoItem.CreateDragData(out string? videoTemp).GetDataPresent(DataFormats.FileDrop) && videoTemp is null,
            "A recording drag did not use the matching saved file.");

        var screenshot = FixtureFrame(dimensions, false);
        var imageItem = new CaptureToastItem("スクリーンショット", screenshot, Screenshot: screenshot);
        Rectangle workArea = Screen.FromControl(owner).WorkingArea;
        using var toast = new CaptureToast(workArea, "撮影結果", imageItem);
        string[] prior = Directory.Exists(ScreenshotDragFiles.Root) ? Directory.GetFiles(ScreenshotDragFiles.Root) : [];
        owner.Activate();
        Application.DoEvents();
        nint foreground = NativeInput.GetForegroundWindow();
        toast.Show();
        Application.DoEvents();
        Require(toast.Visible && workArea.Contains(toast.Bounds) && NativeInput.GetForegroundWindow() == foreground,
            $"Toast {toast.Handle:X} {toast.Bounds} in {workArea}, visible {toast.Visible}; owner {owner.Handle:X}; foreground {foreground:X} -> {NativeInput.GetForegroundWindow():X}.");
        Require(CaptureToast.WithoutToasts(() => !toast.Visible) && toast.Visible,
            "A previous capture toast could obstruct the next screenshot.");
        long now = Environment.TickCount64;
        toast.Advance(now + 3400, false);
        toast.Advance(now + 9000, true);
        Require(toast.Visible && (Directory.Exists(ScreenshotDragFiles.Root) ? Directory.GetFiles(ScreenshotDragFiles.Root) : [])
            .Except(prior).Count() == 0, "A hovered toast expired or created a PNG before starting a drag.");
        var picture = ControlOf<PictureBox>(toast);
        Require(!Children(toast).Any(control => control.AccessibleName == "保存フォルダを開く"),
            "A clipboard-only capture offered a save folder.");
        typeof(Control).GetMethod("OnMouseDoubleClick", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.Invoke(picture, [new MouseEventArgs(MouseButtons.Left, 2, 5, 5, 0)]);
        Form preview = Application.OpenForms.Cast<Form>().Single(form => form.Text == WindowTitle.Create("スクリーンショット"));
        Require(ControlOf<PictureBox>(preview).Image is Bitmap previewImage && previewImage.Size == dimensions &&
            previewImage.GetPixel(4, 4) == screenshot.GetPixel(4, 4) &&
            (Directory.Exists(ScreenshotDragFiles.Root) ? Directory.GetFiles(ScreenshotDragFiles.Root) : []).Except(prior).Count() == 0,
            "Opening the memory preview changed the pixels or generated a temporary PNG.");
        preview.Close();
        var dragData = imageItem.CreateDragData(out string? temporary);
        Require(dragData.GetDataPresent(DataFormats.Bitmap) && dragData.GetDataPresent(DataFormats.FileDrop) &&
            temporary is not null && File.Exists(temporary), "Screenshot drag is missing either image data or a readable PNG.");
        toast.Advance(now + 11000, false);
        Require(toast.IsDisposed && File.Exists(temporary!), "Closing the notification deleted a file before the drop target could read it.");
        using (var read = new Bitmap(temporary!))
            Require(read.Size == dimensions, "The dropped image did not preserve the original dimensions.");
        ScreenshotDragFiles.Release(temporary!, TimeSpan.FromMilliseconds(150));
        Require(SpinWait.SpinUntil(() => !File.Exists(temporary!), TimeSpan.FromSeconds(3)),
            "The temporary PNG was not cleaned after its retention period.");
        var firstDrag = new CaptureToastItem("画面 1", null, files[0]);
        var secondDrag = new CaptureToastItem("画面 2", null, files[1]);
        using (var deliveryToast = new CaptureToast(workArea, "連続コピー", firstDrag, secondDrag))
        {
            Require(Children(deliveryToast).Any(control => control.AccessibleName == "保存フォルダを開く"),
                "The saved capture does not include a folder button.");
            var copies = new List<string>();
            DragDropEffects Deliver(DataObject payload)
            {
                copies.Add(((string[])((IDataObject)payload).GetData(DataFormats.FileDrop)!).Single());
                return DragDropEffects.Copy;
            }
            Require(deliveryToast.Transfer(firstDrag, data =>
                {
                    Require(deliveryToast.Transfer(secondDrag, Deliver) == DragDropEffects.None,
                        "A new drag entered while the previous one was active.");
                    return Deliver(data);
                }) == DragDropEffects.Copy && deliveryToast.Transfer(secondDrag, Deliver) == DragDropEffects.Copy &&
                copies.SequenceEqual(files), "A pair of consecutive drags did not preserve the individual screen paths.");
            Require(CaptureToast.DragDecision(false, false, 1) == DragAction.Continue &&
                CaptureToast.DragDecision(false, false, 0) == DragAction.Drop &&
                CaptureToast.DragDecision(true, false, 1) == DragAction.Cancel,
                "Mouse release and cancellation did not finish the drag.");
        }
        VerifyExplorerRecordingSelection(files);
        File.Delete(files[0]);
        Require(history.ExistingFiles(first.Id).SequenceEqual([files[1]]), "The recording command still includes deleted files.");
        Console.WriteLine("PASS Per-profile recording history, previews, inactive toast timeout and retained screenshot drag payload");
    }

    private static void VerifyExplorerRecordingSelection(string[] files)
    {
        string parent = Path.GetDirectoryName(files[0])!;
        string[] expected = files.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        var priorWindows = new HashSet<int>();
        foreach (dynamic window in shell.Windows())
            priorWindows.Add((int)window.HWND);
        ExplorerSelection.Open(files);

        var started = Stopwatch.StartNew();
        bool selected = false;
        dynamic? fixtureWindow = null;
        try
        {
            do
            {
                Application.DoEvents();
                foreach (dynamic window in shell.Windows())
                {
                    try
                    {
                        if (!string.Equals((string)window.Document.Folder.Self.Path, parent, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!priorWindows.Contains((int)window.HWND)) fixtureWindow = window;
                        var actual = new List<string>();
                        foreach (dynamic item in window.Document.SelectedItems())
                            actual.Add((string)item.Path);
                        selected |= actual.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(expected);
                    }
                    catch (System.Runtime.InteropServices.COMException) { }
                    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                }
                if (!selected) Thread.Sleep(50);
            } while (!selected && started.Elapsed < TimeSpan.FromSeconds(5));
            Require(selected, "Windows Explorer did not select both finalized recordings from the latest interval.");
        }
        finally
        {
            fixtureWindow?.Quit();
        }
    }

    private static byte[] Quantize(byte[] source)
    {
        byte[] pixels = (byte[])source.Clone();
        for (int index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = (byte)((pixels[index] >> 6) * 255 / 3);
            pixels[index + 1] = (byte)((pixels[index + 1] >> 5) * 255 / 7);
            pixels[index + 2] = (byte)((pixels[index + 2] >> 5) * 255 / 7);
        }
        return pixels;
    }

    private static Bitmap FixtureFrame(Size size, bool variant)
    {
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
        var random = new Random(15);
        for (int y = 0; y < size.Height; y++)
            for (int x = 0; x < size.Width; x++)
                bitmap.SetPixel(x, y, Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)));
        if (variant)
            using (Graphics graphics = Graphics.FromImage(bitmap))
                graphics.FillRectangle(Brushes.Blue, 10, 8, 8, 7);
        return bitmap;
    }

    private static List<(int Width, int Height, int Delay)> PngFrameControls(string path)
    {
        var controls = new List<(int, int, int)>();
        byte[] data = File.ReadAllBytes(path);
        for (int index = 8; index + 12 <= data.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(index));
            if (data.AsSpan(index + 4, 4).SequenceEqual("fcTL"u8))
                controls.Add((BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(index + 12)),
                    BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(index + 16)),
                    BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index + 28))));
            index += length + 12;
        }
        return controls;
    }

    private static JsonDocument Probe(string ffprobe, string path, params string[] options) =>
        JsonDocument.Parse(RunEncoder(ffprobe, [.. options, "-of", "json", path]));

    private static byte[] RunEncoder(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string argument in new[] { "-v", "error" }.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var data = new MemoryStream();
        var error = process.StandardError.ReadToEndAsync();
        Task output = process.StandardOutput.BaseStream.CopyToAsync(data);
        FfmpegRecording.Verify(process, error, TimeSpan.FromSeconds(20));
        output.GetAwaiter().GetResult();
        return data.ToArray();
    }
}
