using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

namespace RdpManager.Recording;

internal sealed record RecordingOptions(string Directory, RecordingFormat Format, int Fps, bool Pointer,
    string? Microphone = null, bool RemoteAudio = false, string? Ffmpeg = null)
{
    internal RecordingPreference ToPreference() => new(Directory, Format, Fps, Pointer, Microphone, RemoteAudio);
}

internal sealed record RecordingFile(int Screen, string Path, byte[]? PreviewPng);
internal sealed record SavedRecording(int Part, TimeSpan Duration, RecordingFile[] Files);

internal sealed class RecordingSession
{
    private readonly RecordingOptions _options;
    private readonly List<Task<string[]>> _saved = [];
    private readonly Action<SavedRecording, Rectangle>? _completed;
    private DualMonitorView? _source;
    private RecordingSegment? _segment;
    private long _recordedTicks;
    private int _part;
    private readonly List<string> _failures = [];
    internal bool IsPaused => _segment is null;
    internal TimeSpan Elapsed => TimeSpan.FromTicks(_recordedTicks + (_segment?.Elapsed.Ticks ?? 0));
    internal string Directory { get; }

    internal RecordingSession(RecordingOptions options, Action<SavedRecording, Rectangle>? completed = null)
    {
        _options = options;
        _completed = completed;
        string id = Guid.NewGuid().ToString("N");
        Directory = Path.Combine(options.Directory, $"RDP-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{id[..12]}");
        System.IO.Directory.CreateDirectory(Directory);
    }

    internal void Sample(DualMonitorView view, Func<Rectangle>? captureArea = null)
    {
        if (!view.HasRecordingFrame) return;
        try
        {
            if (!ReferenceEquals(view, _source))
            {
                Pause();
                Rectangle area = captureArea?.Invoke() ?? Rectangle.Empty;
                _segment = new RecordingSegment(Directory, ++_part, _options,
                    view.MonitorLayout.Monitors.Select(monitor => monitor.Size).ToArray(),
                    _completed is null ? null : result => _completed(result, area));
                _source = view;
                if (_options.RemoteAudio)
                {
                    view.RecordingAudio += AppendRemoteAudio;
                    view.EnableRecordingAudio(true);
                }
            }
            _segment!.Sample(screen => view.CopyRecordingFrame(screen, _options.Pointer));
        }
        catch (Exception ex) when (RecordingSegment.Expected(ex))
        {
            _failures.Add($"区間 {_part}: {ex.Message}");
            Pause();
            throw new IOException(ex.Message, ex);
        }
    }

    private void AppendRemoteAudio(byte[] data)
    {
        try { _segment?.AppendRemoteAudio(data); }
        catch (IOException ex)
        {
            _failures.Add($"接続先の再生音: {ex.Message}");
            if (_source is { } view)
            {
                view.RecordingAudio -= AppendRemoteAudio;
                view.EnableRecordingAudio(false);
            }
        }
    }

    internal void Pause()
    {
        if (_source is { } view)
        {
            view.RecordingAudio -= AppendRemoteAudio;
            view.EnableRecordingAudio(false);
            _source = null;
        }
        if (_segment is not { } segment) return;
        _segment = null;
        _recordedTicks += segment.Elapsed.Ticks;
        _saved.Add(segment.Seal());
    }

    internal async Task<string[]> FinishAsync()
    {
        Pause();
        string[][] results = await Task.WhenAll(_saved).ConfigureAwait(false);
        return [.. _failures, .. results.SelectMany(errors => errors)];
    }
}

internal sealed class RecordingSegment
{
    private sealed record FrameBatch(long Index, Bitmap[] Frames);
    private readonly BlockingCollection<FrameBatch> _queue = new(2);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly RecordingOptions _options;
    private readonly Size[] _sizes;
    private readonly string _directory;
    private readonly int _part;
    private readonly Action<SavedRecording>? _completed;
    private readonly Task<string[]> _completion;
    private readonly MicrophoneRecording? _microphone;
    private FileStream? _remoteAudio;
    private string? _remoteAudioPath;
    private long _lastSample = -1;
    private long _minimumFrames;
    private long _remoteBytes;
    private readonly byte[] _silence = new byte[48_000];
    internal TimeSpan Elapsed => _clock.Elapsed;

    internal RecordingSegment(string directory, int part, RecordingOptions options, Size[] sizes,
        Action<SavedRecording>? completed = null)
    {
        _directory = directory;
        _part = part;
        _options = options;
        _sizes = sizes;
        _completed = completed;
        if (options.RemoteAudio)
        {
            _remoteAudioPath = Path.Combine(directory, $".audio-{part:000}.pcm");
            _remoteAudio = new FileStream(_remoteAudioPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 65536);
        }
        try
        {
            if (options.Microphone is { } microphone)
                _microphone = new MicrophoneRecording(options.Ffmpeg!, Path.Combine(directory, $".mic-{part:000}.wav"), microphone);
            _completion = Task.Run(WriteFiles);
        }
        catch
        {
            _remoteAudio?.Dispose();
            _queue.Dispose();
            throw;
        }
    }

    internal void Sample(Func<int, Bitmap> copy)
    {
        long frame = Math.Max(0, (long)(_clock.Elapsed.TotalSeconds * _options.Fps));
        if (frame <= _lastSample || _queue.Count >= _queue.BoundedCapacity || _completion.IsCompleted)
            return;
        var images = new Bitmap[_sizes.Length];
        try
        {
            for (int index = 0; index < images.Length; index++) images[index] = copy(index);
            if (_queue.TryAdd(new FrameBatch(frame, images))) _lastSample = frame;
            else DisposeImages();
        }
        catch
        {
            DisposeImages();
            throw;
        }

        void DisposeImages()
        {
            foreach (var image in images) image?.Dispose();
        }
    }

    internal void AppendRemoteAudio(byte[] pcm)
    {
        if (_remoteAudio is not { } stream) return;
        long expected = (long)(_clock.Elapsed.TotalSeconds * 48_000) * 4 - pcm.Length;
        long gap = expected - stream.Position;
        if (gap >= 14_400)
            while (gap > 0)
            {
                int size = (int)Math.Min(gap, _silence.Length);
                stream.Write(_silence.AsSpan(0, size));
                gap -= size;
            }
        stream.Write(pcm);
        _remoteBytes += pcm.Length;
    }

    internal Task<string[]> Seal()
    {
        _clock.Stop();
        _minimumFrames = Math.Max(_lastSample + 1, (long)Math.Ceiling(_clock.Elapsed.TotalSeconds * _options.Fps));
        _queue.CompleteAdding();
        return _completion;
    }

    private string[] WriteFiles()
    {
        var errors = new List<string>();
        var writers = new IRecordingWriter?[_sizes.Length];
        var files = _sizes.Select((_, index) => Path.Combine(_directory, $"画面{index + 1:00}-区間{_part:000}.{Extension()}")).ToArray();
        byte[][]? previous = null;
        byte[]?[] previews = new byte[]?[_sizes.Length];
        long previousIndex = 0;
        try
        {
            foreach (FrameBatch batch in _queue.GetConsumingEnumerable())
            {
                try
                {
                    if (previous is null)
                    {
                        previous = batch.Frames.Select(ReadPixels).ToArray();
                        previousIndex = 0;
                        for (int index = 0; index < writers.Length; index++)
                        {
                            try { writers[index] = CreateWriter(Partial(files[index]), _sizes[index]); }
                            catch (Exception ex) when (Expected(ex)) { errors.Add($"{files[index]}: {ex.Message}"); }
                            if (_completed is not null)
                                try { previews[index] = CreatePreview(batch.Frames[index]); }
                                catch (Exception ex) when (Expected(ex)) { errors.Add($"画面 {index + 1} のサムネイル: {ex.Message}"); }
                        }
                    }
                    else
                    {
                        AddFrames(Math.Max(1, batch.Index - previousIndex));
                        previous = batch.Frames.Select(ReadPixels).ToArray();
                        previousIndex = batch.Index;
                    }
                }
                finally { foreach (Bitmap bitmap in batch.Frames) bitmap.Dispose(); }
            }
            if (previous is not null) AddFrames(Math.Max(1, _minimumFrames - previousIndex));
        }
        catch (Exception ex) when (Expected(ex)) { errors.Add($"区間 {_part}: {ex.Message}"); }
        finally
        {
            // The capture side may be finishing this connection while the writer drains its last image.
            foreach (FrameBatch unconsumed in _queue.ToArray())
                foreach (Bitmap bitmap in unconsumed.Frames) bitmap.Dispose();
        }

        string? microphone = null;
        try
        {
            _microphone?.Finish();
            if (_microphone is { } input && new FileInfo(input.Path).Length > 80) microphone = input.Path;
        }
        catch (Exception ex) when (Expected(ex)) { errors.Add($"マイク: {ex.Message}"); }
        finally
        {
            _microphone?.Dispose();
            _remoteAudio?.Dispose();
        }

        string? remote = _remoteBytes > 0 ? _remoteAudioPath : null;
        if (_options.RemoteAudio && remote is null)
            errors.Add($"区間 {_part}: 接続先の再生音データはありませんでした。");
        for (int index = 0; index < writers.Length; index++)
        {
            if (writers[index] is not { } writer) continue;
            try
            {
                writer.Finish();
                writer.Dispose();
                if (_options.Format == RecordingFormat.Mp4 && (microphone is not null || remote is not null))
                {
                    string muxed = files[index] + ".audio-in-progress";
                    try
                    {
                        FfmpegRecording.Mux(_options.Ffmpeg!, Partial(files[index]), microphone, remote, muxed,
                            (double)_minimumFrames / _options.Fps);
                        File.Move(muxed, files[index]);
                        File.Delete(Partial(files[index]));
                    }
                    catch (Exception ex) when (Expected(ex))
                    {
                        File.Move(Partial(files[index]), files[index]);
                        errors.Add($"{files[index]}: 音声を追加できませんでした。{ex.Message}");
                    }
                }
                else File.Move(Partial(files[index]), files[index]);
            }
            catch (Exception ex) when (Expected(ex))
            {
                writer.Dispose();
                errors.Add($"{files[index]}: {ex.Message}");
            }
        }
        DeleteTemporary(_microphone?.Path);
        DeleteTemporary(_remoteAudioPath);
        if (_completed is not null)
        {
            RecordingFile[] saved = files.Select((file, index) => new RecordingFile(index + 1, file, previews[index]))
                .Where(file => File.Exists(file.Path)).ToArray();
            if (saved.Length > 0)
                try { _completed(new SavedRecording(_part, Elapsed, saved)); }
                catch (Exception ex) when (Expected(ex)) { errors.Add($"録画履歴: {ex.Message}"); }
        }
        return errors.ToArray();

        void AddFrames(long duration)
        {
            for (int index = 0; index < writers.Length; index++)
            {
                if (writers[index] is not { } writer) continue;
                try { writer.Add(previous![index], checked((int)duration)); }
                catch (Exception ex) when (Expected(ex))
                {
                    writers[index] = null;
                    writer.Dispose();
                    errors.Add($"{files[index]}: {ex.Message}");
                }
            }
        }

        void DeleteTemporary(string? path)
        {
            if (path is null) return;
            try { File.Delete(path); }
            catch (IOException ex) { errors.Add($"{path}: {ex.Message}"); }
        }
    }

    private static byte[] CreatePreview(Bitmap frame)
    {
        float scale = Math.Min(176f / frame.Width, 112f / frame.Height);
        using var preview = new Bitmap(frame, new Size(Math.Max(1, (int)(frame.Width * scale)),
            Math.Max(1, (int)(frame.Height * scale))));
        using var stream = new MemoryStream();
        preview.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private IRecordingWriter CreateWriter(string path, Size size) => _options.Format switch
    {
        RecordingFormat.Gif => new GifWriter(path, size, _options.Fps),
        RecordingFormat.Apng => new ApngWriter(path, size, _options.Fps),
        _ => new Mp4Writer(_options.Ffmpeg!, path, size)
    };

    private string Extension() => _options.Format.ToString().ToLowerInvariant();
    private static string Partial(string file) => file + ".in-progress";

    internal static byte[] ReadPixels(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var bytes = new byte[bitmap.Width * bitmap.Height * 4];
            int stride = bitmap.Width * 4;
            for (int row = 0; row < bitmap.Height; row++)
                Marshal.Copy(data.Scan0 + row * data.Stride, bytes, row * stride, stride);
            for (int index = 3; index < bytes.Length; index += 4) bytes[index] = 255;
            return bytes;
        }
        finally { bitmap.UnlockBits(data); }
    }

    internal static bool Expected(Exception ex) => ex is IOException or
        InvalidOperationException or ArgumentException or UnauthorizedAccessException or ExternalException;
}
