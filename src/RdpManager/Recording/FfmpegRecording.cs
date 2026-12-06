using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RdpManager.Recording;

internal static class FfmpegRecording
{
    internal static string Find()
    {
        foreach (string path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = path.Trim().Trim('"');
            if (Path.IsPathFullyQualified(directory) && File.Exists(Path.Combine(directory, "ffmpeg.exe")))
                return Path.Combine(directory, "ffmpeg.exe");
        }
        throw new InvalidOperationException("MP4録画にはFFmpegが必要です。ffmpeg.exeをPATHから実行できるようにしてください。");
    }

    internal static async Task<string[]> MicrophonesAsync(string ffmpeg)
    {
        using var process = Launch(ffmpeg, false, "-list_devices", "true", "-f", "dshow", "-i", "dummy");
        var error = process.StandardError.ReadToEndAsync();
        await WaitAsync(process, TimeSpan.FromSeconds(6));
        return Regex.Matches(await error, "\"(?<name>[^\"]+)\" \\(audio\\)")
            .Select(match => match.Groups["name"].Value).ToArray();
    }

    internal static Process Launch(string ffmpeg, bool input, params string[] arguments)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardInput = input, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        try { return Process.Start(start) ?? throw new IOException("FFmpegを開始できませんでした。"); }
        catch (Win32Exception ex) { throw new IOException("FFmpegを開始できませんでした。", ex); }
    }

    internal static async Task WaitAsync(Process process, TimeSpan timeout)
    {
        using var limit = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw new IOException("FFmpegの応答が時間内に完了しませんでした。");
        }
    }

    internal static void Verify(Process process, Task<string> error, TimeSpan timeout)
    {
        WaitAsync(process, timeout).GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new IOException($"FFmpegが終了コード{process.ExitCode}を返しました。{error.GetAwaiter().GetResult().Trim()}");
    }

    internal static async Task CheckCompositeEncoderAsync(string ffmpeg, Size frame)
    {
        try
        {
            using var process = Launch(ffmpeg, false, "-hide_banner", "-loglevel", "error", "-nostdin",
                "-f", "lavfi", "-i", $"nullsrc=size={frame.Width}x{frame.Height}:rate=30,format=bgr0", "-frames:v", "1",
                "-an", "-c:v", "libx264", "-threads", "2", "-preset", "ultrafast", "-pix_fmt", PixelFormat(frame), "-f", "null", "-");
            var error = process.StandardError.ReadToEndAsync();
            await WaitAsync(process, TimeSpan.FromSeconds(12)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException((await error).Trim());
        }
        catch (IOException ex)
        {
            throw new InvalidDataException($"全画面のMP4録画は {frame.Width} × {frame.Height} を要求しています。" +
                $"エンコーダーがこの寸法で開始できません。画面別録画を選べます。\n{ex.Message}", ex);
        }
    }

    internal static string PixelFormat(Size size) => (size.Width | size.Height) % 2 == 0 ? "yuv420p" : "yuv444p";

    internal static void Mux(string ffmpeg, string video, string? microphone, string? remotePcm, string output, double duration)
    {
        var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-i", video };
        if (microphone is not null)
            arguments.AddRange(["-i", microphone]);
        if (remotePcm is not null)
            arguments.AddRange(["-f", "s16le", "-ar", "48000", "-ac", "2", "-i", remotePcm]);
        int streams = (microphone is null ? 0 : 1) + (remotePcm is null ? 0 : 1);
        arguments.AddRange(["-map", "0:v", "-c:v", "copy", "-c:a", "aac"]);
        for (int index = 1; index <= streams; index++)
            arguments.AddRange(["-map", $"{index}:a:0", $"-filter:a:{index - 1}", "apad",
                $"-metadata:s:a:{index - 1}", "handler_name=" + (index == 1 && microphone is not null ? "Microphone" : "Remote Desktop")]);
        arguments.AddRange(["-t", duration.ToString("0.000000", CultureInfo.InvariantCulture), "-movflags", "+faststart", "-f", "mp4", output]);
        using var process = Launch(ffmpeg, false, arguments.ToArray());
        var error = process.StandardError.ReadToEndAsync();
        Verify(process, error, TimeSpan.FromSeconds(60));
        // FFmpeg can report an existing output with -n and still return zero.
        string diagnostics = error.GetAwaiter().GetResult().Trim();
        if (diagnostics.Length != 0)
            throw new IOException(diagnostics);
        if (new FileInfo(output) is not { Exists: true, Length: > 0 })
            throw new IOException("音声を結合したMP4を確認できませんでした。");
    }
}

internal sealed class Mp4Writer : IRecordingWriter
{
    private readonly Process _process;
    private readonly Task<string> _error;
    private bool _finished;

    internal Mp4Writer(string ffmpeg, string path, Size size)
    {
        string pixelFormat = FfmpegRecording.PixelFormat(size);
        _process = FfmpegRecording.Launch(ffmpeg, true, "-hide_banner", "-loglevel", "error", "-n",
            "-f", "rawvideo", "-pixel_format", "bgr0", "-video_size", $"{size.Width}x{size.Height}", "-framerate", "30",
            "-i", "pipe:0", "-an", "-c:v", "libx264", "-threads", "2", "-preset", "ultrafast", "-pix_fmt", pixelFormat,
            "-g", "30", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", path);
        _error = _process.StandardError.ReadToEndAsync();
    }

    public void Add(byte[] frame, int count)
    {
        var pipe = _process.StandardInput.BaseStream;
        for (int index = 0; index < count; index++)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { pipe.WriteAsync(frame.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { throw new IOException("MP4の書き込みが時間内に完了しませんでした。"); }
        }
    }

    public void Finish()
    {
        if (_finished) return;
        _process.StandardInput.Close();
        FfmpegRecording.Verify(_process, _error, TimeSpan.FromSeconds(30));
        _finished = true;
    }

    public void Dispose()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        _process.Dispose();
    }
}

internal sealed class MicrophoneRecording : IDisposable
{
    private readonly Process _process;
    private readonly Task<string> _error;
    internal string Path { get; }

    internal MicrophoneRecording(string ffmpeg, string path, string name)
    {
        Path = path;
        _process = FfmpegRecording.Launch(ffmpeg, true, "-hide_banner", "-loglevel", "error", "-n",
            "-f", "dshow", "-rtbufsize", "16M", "-i", $"audio={name}", "-vn", "-ac", "1", "-ar", "48000",
            "-c:a", "pcm_s16le", path);
        _error = _process.StandardError.ReadToEndAsync();
    }

    internal void Finish()
    {
        if (!_process.HasExited)
        {
            _process.StandardInput.WriteLine("q");
            _process.StandardInput.Flush();
        }
        FfmpegRecording.Verify(_process, _error, TimeSpan.FromSeconds(10));
    }

    public void Dispose()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        _process.Dispose();
    }
}
