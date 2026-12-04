using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.Json;
using RdpManager;
using RdpManager.Recording;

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
