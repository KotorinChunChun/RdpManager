using System.ComponentModel;
using RdpManager.Core;
using RdpManager.Recording;

namespace RdpManager;

internal sealed class CaptureHistoryDialog : EditorForm
{
    private readonly ImageList _previews = new() { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new(100, 64) };
    private readonly ListView _entries = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false
    };

    internal CaptureHistoryDialog(string profileName, CaptureHistoryEntry[] entries)
        : base($"{profileName} の撮影履歴", "開く")
    {
        _ = _previews.Handle;
        _entries.SmallImageList = _previews;
        _entries.Columns.Add("サムネイル", 108);
        _entries.Columns.Add("日時", 152);
        _entries.Columns.Add("タイトル", 340);
        _entries.Columns.Add("画面", 100);
        _entries.Columns.Add("種類", 130);
        _entries.Columns.Add("状態", 90);
        foreach (CaptureHistoryEntry entry in entries)
        {
            var item = new ListViewItem("") { Tag = entry };
            if (entry.PreviewPng is { Length: > 0 } png)
            {
                try
                {
                    using var stream = new MemoryStream(png);
                    using var image = Image.FromStream(stream);
                    using var preview = new Bitmap(_previews.ImageSize.Width, _previews.ImageSize.Height);
                    using (Graphics graphics = Graphics.FromImage(preview))
                    {
                        float scale = Math.Min((float)preview.Width / image.Width, (float)preview.Height / image.Height);
                        int width = Math.Max(1, (int)(image.Width * scale));
                        int height = Math.Max(1, (int)(image.Height * scale));
                        graphics.DrawImage(image, (preview.Width - width) / 2, (preview.Height - height) / 2, width, height);
                    }
                    _previews.Images.Add(preview);
                    item.ImageIndex = _previews.Images.Count - 1;
                }
                catch (ArgumentException) { }
            }
            item.SubItems.Add(entry.Captured.LocalDateTime.ToString("yyyy/MM/dd HH:mm:ss"));
            item.SubItems.Add(entry.Title);
            item.SubItems.Add(entry.Screens);
            item.SubItems.Add(entry.IsRecording ? "録画" : "スクリーンショット");
            item.SubItems.Add(File.Exists(entry.Path) ? "" : "移動・削除済み");
            _entries.Items.Add(item);
        }
        _entries.ItemActivate += (_, _) =>
        {
            try { ReadValues(); }
            catch (Exception ex) when (RecordingSegment.Expected(ex)) { ShowError(ex.Message); }
        };
        _entries.ItemDrag += (_, eventArgs) =>
        {
            if ((eventArgs.Item as ListViewItem)?.Tag is CaptureHistoryEntry entry &&
                CapturePathSafety.IsAllowedCaptureFile(entry.Path, entry.IsRecording) && File.Exists(entry.Path))
            {
                try
                {
                    CapturePathSafety.EnsureNoReparsePoint(entry.Path);
                    _entries.DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { entry.Path }), DragDropEffects.Copy);
                }
                catch (IOException) { }
            }
        };
        UseResizableContent(_entries, new Size(950, 550), new Size(640, 380));
    }

    protected override void ReadValues()
    {
        if (_entries.SelectedItems.Count == 0 || _entries.SelectedItems[0].Tag is not CaptureHistoryEntry entry)
            throw new IOException("開くファイルを選んでください。");
        if (!CapturePathSafety.IsAllowedCaptureFile(entry.Path, entry.IsRecording))
            throw new InvalidDataException("撮影ファイル以外の形式は開けません。");
        if (!File.Exists(entry.Path))
            throw new FileNotFoundException("撮影ファイルが移動または削除されています。", entry.Path);
        CapturePathSafety.EnsureNoReparsePoint(entry.Path);
        try { Windows.ExplorerSelection.OpenPath(entry.Path); }
        catch (Win32Exception ex) { throw new IOException($"撮影ファイルを開けません。{ex.Message}", ex); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _previews.Dispose();
        base.Dispose(disposing);
    }
}
