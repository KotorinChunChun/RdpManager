namespace RdpManager;

internal sealed class ListPicker<T> : Form
{
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    internal T Selected => ((Item)_list.SelectedItem!).Value;
    internal IReadOnlyList<T> Selection => _list.SelectedItems.Cast<Item>().Select(item => item.Value).ToArray();

    internal ListPicker(string title, IEnumerable<T> items, Func<T, string> label, Func<IEnumerable<T>>? reload = null,
        bool multiSelect = false, string? acceptText = null)
    {
        Text = WindowTitle.Create(title);
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ForeColor = Ui.Ink;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(660, 300);
        MinimumSize = new Size(420, 220);
        ShowInTaskbar = false;
        var layout = Ui.Vertical(SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(14);
        _list.AccessibleName = title;
        _list.SelectionMode = multiSelect || reload is not null ? SelectionMode.MultiExtended : SelectionMode.One;
        var select = Ui.Button(acceptText ?? (reload is null ? "選択" : "取り込む"), primary: true);
        _list.SelectedIndexChanged += (_, _) => select.Enabled = _list.SelectedIndex >= 0;
        LoadItems(items);
        select.Click += (_, _) => Choose();
        _list.DoubleClick += (_, _) => Choose();
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        layout.Controls.Add(_list, 0, 0);
        var buttons = Ui.Row(select, cancel);
        if (reload is not null)
            buttons.Controls.Add(Ui.Button("候補を更新", (_, _) => LoadItems(reload())));
        layout.Controls.Add(buttons, 0, 1);
        Controls.Add(layout);
        AcceptButton = select;
        CancelButton = cancel;

        void LoadItems(IEnumerable<T> candidates)
        {
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                _list.Items.AddRange(candidates.Select(item => new Item(item, label(item))).ToArray());
                _list.SelectedIndex = _list.Items.Count > 0 ? 0 : -1;
                select.Enabled = _list.SelectedIndex >= 0;
            }
            finally
            {
                _list.EndUpdate();
            }
        }
    }

    private void Choose()
    {
        if (_list.SelectedItem is Item)
            DialogResult = DialogResult.OK;
    }

    private sealed record Item(T Value, string Label)
    {
        public override string ToString() => Label;
    }
}

internal sealed class RdpFilePicker : Form
{
    private readonly TextBox _folder = new() { Dock = DockStyle.Fill, AccessibleName = "フォルダー" };
    private readonly ListBox _files = new()
    {
        SelectionMode = SelectionMode.MultiExtended, Dock = DockStyle.Fill, IntegralHeight = false,
        AccessibleName = "RDPファイル"
    };
    private readonly TextBox _paths = new()
    {
        Dock = DockStyle.Fill, Multiline = true, Height = 66, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "ファイルパス", PlaceholderText = "ファイルパスを改行で区切って入力"
    };
    private readonly Label _status = Ui.Label("");
    internal IReadOnlyList<string> Paths { get; private set; } = [];

    internal RdpFilePicker()
    {
        Text = WindowTitle.Create("RDPファイル登録");
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ForeColor = Ui.Ink;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(730, 430);
        MinimumSize = new Size(570, 335);
        ShowInTaskbar = false;
        _folder.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var browse = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3 };
        browse.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        browse.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        browse.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        browse.Controls.Add(_folder, 0, 0);
        browse.Controls.Add(Ui.Button("表示", (_, _) => RefreshFiles()), 1, 0);
        browse.Controls.Add(Ui.Button("上へ", (_, _) => GoUp()), 2, 0);
        var selectAll = Ui.Button("ファイルをすべて選択", (_, _) =>
        {
            for (int index = 0; index < _files.Items.Count; index++)
                _files.SetSelected(index, _files.Items[index] is Entry { Folder: false });
        });
        var accept = Ui.Button("登録", (_, _) => Choose(), true);
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize);
        layout.Padding = new Padding(14);
        layout.Controls.Add(browse, 0, 0);
        layout.Controls.Add(_files, 0, 1);
        layout.Controls.Add(_paths, 0, 2);
        layout.Controls.Add(_status, 0, 3);
        layout.Controls.Add(Ui.Row(accept, cancel, selectAll), 0, 4);
        Controls.Add(layout);
        CancelButton = cancel;
        _folder.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter)
                return;
            e.SuppressKeyPress = true;
            RefreshFiles();
        };
        _files.DoubleClick += (_, _) =>
        {
            if (_files.SelectedItem is Entry { Folder: true } entry)
            {
                _folder.Text = entry.Path;
                RefreshFiles();
            }
        };
        RefreshFiles();
    }

    private void RefreshFiles()
    {
        try
        {
            string folder = Path.GetFullPath(_folder.Text.Trim().Trim('"'));
            var folders = Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase);
            var files = Directory.EnumerateFiles(folder, "*.rdp").Order(StringComparer.OrdinalIgnoreCase);
            var entries = folders.Select(path => new Entry(path, true)).Concat(files.Select(path => new Entry(path, false))).ToArray();
            _files.BeginUpdate();
            try
            {
                _files.Items.Clear();
                _files.Items.AddRange(entries);
            }
            finally
            {
                _files.EndUpdate();
            }
            _folder.Text = folder;
            _status.Text = "複数選択は Ctrl または Shift";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _files.Items.Clear();
            _status.Text = "フォルダーを開けません。";
        }
    }

    private void GoUp()
    {
        try
        {
            var parent = Directory.GetParent(_folder.Text);
            if (parent is not null)
            {
                _folder.Text = parent.FullName;
                RefreshFiles();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status.Text = "親フォルダーを開けません。";
        }
    }

    private void Choose()
    {
        var files = _files.SelectedItems.OfType<Entry>().Where(entry => !entry.Folder).Select(entry => entry.Path);
        var paths = _paths.Lines.Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line.Trim().Trim('"'));
        Paths = files.Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (Paths.Count == 0)
            _status.Text = "RDPファイルを選んでください。";
        else
            DialogResult = DialogResult.OK;
    }

    private sealed record Entry(string Path, bool Folder)
    {
        public override string ToString() => Folder ? $"[フォルダー] {System.IO.Path.GetFileName(Path)}" : System.IO.Path.GetFileName(Path);
    }
}
