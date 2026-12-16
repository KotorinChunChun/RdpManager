using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

namespace RdpManager.Recording;

internal sealed record RecordingOptions(string Directory, RecordingFormat Format, int Fps, bool Pointer,
    string? Microphone = null, bool RemoteAudio = false, string? Ffmpeg = null, int ScreenMask = 0,
    bool CombineScreens = false, string? Title = null, Guid[]? ScreenIds = null)
{
    internal RecordingPreference ToPreference() => new(Directory, Format, Fps, Pointer, Microphone, RemoteAudio, ScreenMask, CombineScreens, Title, ScreenIds);

    internal int[] ResolveScreens(EmbeddedMonitorLayout layout) => CombineScreens
        ? Enumerable.Range(0, layout.Monitors.Length).ToArray()
        : ScreenIds is { } ids ? ids.Select(id => Array.IndexOf(layout.ScreenIds, id)).ToArray()
        : RecordingPreference.SelectedScreens(ScreenMask, layout.Monitors.Length);
}

internal sealed record RecordingFile(int Screen, string Path, byte[]? PreviewPng);
internal sealed record SavedRecording(int Part, TimeSpan Duration, RecordingFile[] Files, Rectangle WorkingArea,
    long? Started = null, string? RecordingId = null, string? Title = null);

internal sealed class RecordingSession
{
    private readonly RecordingOptions _options;
    private readonly List<Task<string[]>> _saved = [];
    private readonly Action<SavedRecording> _completed;
    private readonly Func<Rectangle> _visibleArea;
    private Rectangle _lastVisibleArea;
    private DualMonitorView? _source;
    private RecordingSegment? _segment;
    private long _recordedTicks;
    private int _part;
    private readonly List<string> _failures = [];
    private readonly int[]? _screens;
    private int[] _activeScreens = [];
    private readonly string? _filePrefix;
    private readonly FileStream? _reservation;
    private readonly long _started = DateTime.UtcNow.Ticks;
    internal bool IsPaused => _segment is null;
    internal bool IsComposite => _options.CombineScreens;
    internal TimeSpan Elapsed => TimeSpan.FromTicks(_recordedTicks + (_segment?.Elapsed.Ticks ?? 0));
    internal string Directory { get; }

    internal RecordingSession(RecordingOptions options, Action<SavedRecording> completed, Func<Rectangle> visibleArea,
        Rectangle initialArea, Profile? profile = null, int[]? screens = null)
    {
        _options = options;
        _completed = completed;
        _visibleArea = visibleArea;
        _lastVisibleArea = initialArea;
        _screens = screens;
        var started = new DateTime(_started, DateTimeKind.Utc).ToLocalTime();
        CapturePathSafety.EnsureNoReparsePoint(options.Directory);
        if (profile is null)
        {
            string id = Guid.NewGuid().ToString("N");
            Directory = Path.Combine(options.Directory, $"RDP-{started:yyyyMMdd-HHmmss-fff}-{id[..12]}");
            System.IO.Directory.CreateDirectory(Directory);
            CapturePathSafety.EnsureNoReparsePoint(Directory);
        }
        else
        {
            string name = SafeName(profile.Name);
            string id = profile.Id.ToString("N");
            System.IO.Directory.CreateDirectory(options.Directory);
            CapturePathSafety.EnsureNoReparsePoint(options.Directory);
            Directory = System.IO.Directory.EnumerateDirectories(options.Directory, $"*_{id}").FirstOrDefault()
                ?? Path.Combine(options.Directory, $"{name}_{id}");
            System.IO.Directory.CreateDirectory(Directory);
            CapturePathSafety.EnsureNoReparsePoint(Directory);
            (_filePrefix, _reservation) = ReservePrefix(Directory, $"{started:yyyyMMdd_HHmmss}_{name}");
        }
    }

    private static (string Prefix, FileStream Reservation) ReservePrefix(string directory, string stem)
    {
        for (int index = 1; ; index++)
        {
            string prefix = index == 1 ? stem : $"{stem}_{index:00}";
            string marker = Path.Combine(directory, $".{prefix}.recording");
            FileStream reservation;
            try { reservation = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (File.Exists(marker)) { continue; }
            try
            {
                if (!System.IO.Directory.EnumerateFiles(directory, $"{prefix}_*").Any() &&
                    !System.IO.Directory.EnumerateFiles(directory, $".{prefix}-*").Any())
                    return (prefix, reservation);
            }
            catch
            {
                reservation.Dispose();
                throw;
            }
            reservation.Dispose();
        }
    }

    private static string SafeName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new string(name.EnumerateRunes().Take(48).SelectMany(rune => rune.ToString())
            .Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim().TrimEnd('.');
        return safe.Length == 0 ? "接続先" : safe;
    }

    internal void Sample(DualMonitorView view)
    {
        if (!view.HasRecordingFrame) return;
        try
        {
            if (!ReferenceEquals(view, _source))
            {
                Pause();
                _activeScreens = _options.ScreenIds is not null || _options.CombineScreens
                    ? _options.ResolveScreens(view.MonitorLayout)
                    : _screens ?? _options.ResolveScreens(view.MonitorLayout);
                if (_activeScreens.Length == 0 || _activeScreens.Any(index => (uint)index >= view.MonitorLayout.Monitors.Length))
                    return;
                Size[] sizes = _options.CombineScreens ? [CompositeCapture.Validate(view.MonitorLayout.Monitors, _options.Format)] :
                    _activeScreens.Select(index => view.MonitorLayout.Monitors[index].Size).ToArray();
                _segment = new RecordingSegment(Directory, ++_part, _options, sizes, _completed,
                    _filePrefix, _activeScreens, _filePrefix is null ? null : _started);
                _source = view;
                if (_options.RemoteAudio)
                {
                    view.RecordingAudio += AppendRemoteAudio;
                    view.EnableRecordingAudio(true);
                }
            }
            ReadVisibleArea();
            _segment!.Sample(screen => _options.CombineScreens ? CompositeCapture.Snapshot(view, _options.Pointer) :
                view.CopyRecordingFrame(_activeScreens[screen], _options.Pointer));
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
        ReadVisibleArea();
        _saved.Add(segment.Seal(_lastVisibleArea));
    }

    private void ReadVisibleArea()
    {
        Rectangle area = _visibleArea();
        if (!area.IsEmpty)
            _lastVisibleArea = area;
    }

    internal async Task<string[]> FinishAsync()
    {
        try
        {
            Pause();
            string[][] results = await Task.WhenAll(_saved).ConfigureAwait(false);
            return [.. _failures, .. results.SelectMany(errors => errors)];
        }
        finally { _reservation?.Dispose(); }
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
    private readonly string? _filePrefix;
    private readonly int[]? _screens;
    private readonly long? _started;
    private readonly Action<SavedRecording>? _completed;
    private readonly Task<string[]> _completion;
    private readonly MicrophoneRecording? _microphone;
    private FileStream? _remoteAudio;
    private string? _remoteAudioPath;
    private long _lastSample = -1;
    private long _minimumFrames;
    private Rectangle _workingArea;
    private long _remoteBytes;
    private readonly byte[] _silence = new byte[48_000];
    internal TimeSpan Elapsed => _clock.Elapsed;

    internal RecordingSegment(string directory, int part, RecordingOptions options, Size[] sizes,
        Action<SavedRecording>? completed = null, string? filePrefix = null, int[]? screens = null, long? started = null)
    {
        _directory = directory;
        _part = part;
        _options = options;
        _sizes = sizes;
        _completed = completed;
        _filePrefix = filePrefix;
        _screens = screens;
        _started = started;
        string tempPrefix = filePrefix is null ? "" : filePrefix + "-";
        if (options.RemoteAudio)
        {
            _remoteAudioPath = Path.Combine(directory, $".{tempPrefix}audio-{part:000}.pcm");
            _remoteAudio = new FileStream(_remoteAudioPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 65536);
        }
        try
        {
            if (options.Microphone is { } microphone)
                _microphone = new MicrophoneRecording(options.Ffmpeg!, Path.Combine(directory, $".{tempPrefix}mic-{part:000}.wav"), microphone);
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

    internal Task<string[]> Seal(Rectangle workingArea = default)
    {
        _clock.Stop();
        _workingArea = workingArea;
        _minimumFrames = Math.Max(_lastSample + 1, (long)Math.Ceiling(_clock.Elapsed.TotalSeconds * _options.Fps));
        _queue.CompleteAdding();
        return _completion;
    }

    private int ScreenNumber(int index) => _options.CombineScreens ? 0 : (_screens?[index] ?? index) + 1;

    private string ScreenLabel(int index, bool padded = false) => _options.CombineScreens ? "全画面" :
        "画面" + (padded ? ScreenNumber(index).ToString("00") : ScreenNumber(index).ToString());

    private string TitleSuffix()
    {
        if (string.IsNullOrWhiteSpace(_options.Title)) return "";
        char[] invalid = Path.GetInvalidFileNameChars();
        string title = new string(_options.Title.Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.', ' ');
        return title.Length == 0 ? "" : $"_{title}";
    }

    private string[] WriteFiles()
    {
        var errors = new List<string>();
        var writers = new IRecordingWriter?[_sizes.Length];
        string segment = _part > 1 ? $"_区間{_part:00}" : "";
        string title = TitleSuffix();
        var files = _sizes.Select((_, index) => Path.Combine(_directory, _filePrefix is null
            ? $"{ScreenLabel(index, padded: true)}-区間{_part:000}{title}.{Extension()}"
            : $"{_filePrefix}_{ScreenLabel(index)}{segment}{title}.{Extension()}")).ToArray();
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
                                catch (Exception ex) when (Expected(ex)) { errors.Add($"画面 {ScreenNumber(index)} のサムネイル: {ex.Message}"); }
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

        bool keepAudio = false;
        bool microphoneFinished = false;
        try
        {
            _microphone?.Finish();
            microphoneFinished = true;
        }
        catch (Exception ex) when (Expected(ex))
        {
            errors.Add($"マイク: {ex.Message}");
            keepAudio = true;
        }
        finally
        {
            _microphone?.Dispose();
            _remoteAudio?.Dispose();
        }

        string? microphoneMaterial = null;
        try
        {
            if (_microphone is { } input && new FileInfo(input.Path) is { Exists: true, Length: > 80 })
                microphoneMaterial = input.Path;
        }
        catch (Exception ex) when (Expected(ex))
        {
            errors.Add($"マイク音声の確認　{_microphone!.Path}: {ex.Message}");
            microphoneMaterial = _microphone.Path;
            microphoneFinished = false;
            keepAudio = true;
        }
        string? microphone = microphoneFinished ? microphoneMaterial : null;
        string? remote = _remoteBytes > 0 ? _remoteAudioPath : null;
        if (_options.RemoteAudio && remote is null)
            errors.Add($"区間 {_part}: 接続先の再生音データはありませんでした。");
        var saved = new List<RecordingFile>();
        for (int index = 0; index < writers.Length; index++)
        {
            if (!ReleaseWriter(index, finish: true))
            {
                keepAudio = true;
                continue;
            }
            string file = files[index];
            string partial = Partial(file);
            string ready = partial;
            if (_options.Format == RecordingFormat.Mp4 && (microphone is not null || remote is not null))
            {
                string muxed = file + ".audio-in-progress";
                try
                {
                    FfmpegRecording.Mux(_options.Ffmpeg!, partial, microphone, remote, muxed,
                        (double)_minimumFrames / _options.Fps);
                    ready = muxed;
                }
                catch (Exception ex) when (Expected(ex))
                {
                    keepAudio = true;
                    errors.Add($"{file}: 音声を追加できませんでした。{ex.Message}");
                    if (_options.CombineScreens)
                    {
                        errors.Add($"復旧用の映像　{partial}");
                        continue;
                    }
                }
            }
            try
            {
                File.Move(ready, file);
                saved.Add(new RecordingFile(ScreenNumber(index), file, previews[index]));
                if (ready != partial)
                    DeleteTemporary(partial);
            }
            catch (Exception ex) when (Expected(ex))
            {
                keepAudio = true;
                errors.Add($"{file}: {ex.Message}\n確定前の映像　{ready}");
            }
        }
        keepAudio |= _options.CombineScreens && errors.Count != 0;
        if (keepAudio && microphoneMaterial is not null)
            errors.Add($"復旧用のマイク音声（WAV）　{microphoneMaterial}");
        else
            DeleteTemporary(_microphone?.Path);
        if (keepAudio && remote is not null)
            errors.Add($"復旧用の接続先音声（PCM 16bit LE、48,000 Hz、ステレオ）　{remote}");
        else
            DeleteTemporary(_remoteAudioPath);
        if (_completed is not null && saved.Count > 0)
        {
            try { _completed(new SavedRecording(_part, Elapsed, [.. saved], _workingArea, _started, _filePrefix, _options.Title)); }
            catch (Exception ex) when (Expected(ex)) { errors.Add($"録画履歴: {ex.Message}"); }
        }
        return errors.ToArray();

        bool ReleaseWriter(int index, bool finish)
        {
            if (writers[index] is not { } writer)
                return false;
            writers[index] = null;
            bool finished = false;
            try
            {
                if (finish) writer.Finish();
                finished = finish;
            }
            catch (Exception ex) when (Expected(ex)) { errors.Add($"{files[index]}: {ex.Message}"); }
            try { writer.Dispose(); }
            catch (Exception ex) when (Expected(ex))
            {
                errors.Add($"{files[index]}: 録画処理を終了できませんでした。{ex.Message}");
                return false;
            }
            return finished;
        }

        void AddFrames(long duration)
        {
            for (int index = 0; index < writers.Length; index++)
            {
                if (writers[index] is not { } writer) continue;
                try { writer.Add(previous![index], checked((int)duration)); }
                catch (Exception ex) when (Expected(ex))
                {
                    errors.Add($"{files[index]}: {ex.Message}");
                    ReleaseWriter(index, finish: false);
                }
            }
        }

        void DeleteTemporary(string? path)
        {
            if (path is null) return;
            try { File.Delete(path); }
            catch (Exception ex) when (Expected(ex)) { errors.Add($"{path}: {ex.Message}"); }
        }
    }

    internal static byte[] CreatePreview(Bitmap frame)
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
        InvalidDataException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or ExternalException;
}
