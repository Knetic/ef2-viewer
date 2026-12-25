using System.Drawing.Drawing2D;

namespace Ef2Viewer;

sealed class TextureLibrary : UserControl
{
    private const int PageSize = 60;
    private readonly TextBox search = new() { PlaceholderText = "Filter by texture name or path", Width = 270 };
    private readonly ComboBox folders = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 145 };
    private readonly ComboBox channel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
    private readonly Button previous = new() { Text = "‹ Previous", AutoSize = true };
    private readonly Button next = new() { Text = "Next ›", AutoSize = true };
    private readonly Label pageInfo = new() { AutoSize = true, Margin = new Padding(7, 8, 7, 0) };
    private readonly Label previewInfo = new() { AutoSize = false, Dock = DockStyle.Bottom, Height = 66, Padding = new Padding(8) };
    private readonly ListView grid = new() { Dock = DockStyle.Fill, View = View.LargeIcon, MultiSelect = false, HideSelection = false, ShowItemToolTips = true };
    private readonly TexturePreview preview = new() { Dock = DockStyle.Fill };
    private readonly SplitContainer split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };
    private Paks? paks;
    private string[] paths = Array.Empty<string>();
    private string[] filtered = Array.Empty<string>();
    private int page;
    private Texture? active;
    private CancellationTokenSource? thumbnails, selection;
    private ImageList? images;
    private bool updating;
    private readonly System.Windows.Forms.Timer filterDelay = new() { Interval = 160 };

    public TextureLibrary()
    {
        Dock = DockStyle.Fill;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(5), WrapContents = false };
        bar.Controls.AddRange(new Control[] { search, folders, previous, next, pageInfo });
        var previewBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 37, Padding = new Padding(5) };
        previewBar.Controls.Add(new Label { Text = "Channels", AutoSize = true, Margin = new Padding(4, 6, 6, 0) });
        channel.Items.AddRange(new object[] { "RGBA", "RGB", "Alpha" });
        channel.SelectedIndex = 0;
        previewBar.Controls.Add(channel);
        split.Panel1.Controls.Add(grid);
        split.Panel2.Controls.Add(preview);
        split.Panel2.Controls.Add(previewBar);
        split.Panel2.Controls.Add(previewInfo);
        Controls.Add(split);
        Controls.Add(bar);
        search.TextChanged += (_, _) => { filterDelay.Stop(); filterDelay.Start(); };
        filterDelay.Tick += (_, _) => { filterDelay.Stop(); Filter(); };
        folders.SelectedIndexChanged += (_, _) => { if (!updating) Filter(); };
        previous.Click += (_, _) => { page--; ShowPage(); };
        next.Click += (_, _) => { page++; ShowPage(); };
        grid.SelectedIndexChanged += (_, _) => SelectTexture();
        channel.SelectedIndexChanged += (_, _) => ShowPreview();
        preview.DoubleClick += (_, _) => preview.Fit();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (split.Width > 400) split.SplitterDistance = split.Width * 2 / 3;
    }

    public void SetCatalog(Catalog? catalog)
    {
        paks = catalog?.Paks;
        paths = catalog?.Textures ?? Array.Empty<string>();
        updating = true;
        folders.Items.Clear();
        folders.Items.Add("All folders");
        folders.Items.AddRange(paths.Select(p => p.Split('/')[0]).Distinct().OrderBy(s => s).Cast<object>().ToArray());
        folders.SelectedIndex = 0;
        updating = false;
        Filter();
    }

    private void Filter()
    {
        var terms = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? folder = folders.SelectedIndex > 0 ? folders.SelectedItem + "/" : null;
        filtered = paths.Where(p => (folder == null || p.StartsWith(folder)) &&
            terms.All(term => p.Contains(term.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))).ToArray();
        page = 0;
        ShowPage();
    }

    private async void ShowPage()
    {
        thumbnails?.Cancel();
        thumbnails?.Dispose();
        thumbnails = new CancellationTokenSource();
        var token = thumbnails.Token;
        var pak = paks;
        int pages = Math.Max(1, (filtered.Length + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        pageInfo.Text = $"{filtered.Length:N0} textures  ·  {page + 1}/{pages}";
        previous.Enabled = page > 0;
        next.Enabled = page + 1 < pages;
        var visible = filtered.Skip(page * PageSize).Take(PageSize).ToArray();
        grid.BeginUpdate();
        grid.Items.Clear();
        var old = images;
        images = new ImageList { ImageSize = new Size(86, 73), ColorDepth = ColorDepth.Depth32Bit };
        using (var placeholder = new Bitmap(86, 73))
        {
            using var g = Graphics.FromImage(placeholder);
            g.Clear(Color.FromArgb(43, 49, 61));
            _ = images.Handle;
            images.Images.Add(placeholder);
        }
        grid.LargeImageList = images;
        old?.Dispose();
        grid.Items.AddRange(visible.Select(p => new ListViewItem(Path.GetFileName(p), 0) { Tag = p, ToolTipText = p }).ToArray());
        grid.EndUpdate();
        ClearPreview();
        if (pak == null) return;
        for (int start = 0; start < visible.Length; start += 8)
        {
            int first = start;
            var batch = await Task.Run(() => visible.Skip(first).Take(8).Select(p =>
            {
                if (token.IsCancellationRequested) return null;
                try { return Thumbnail(Texture.Read(pak, p)); }
                catch (Exception ex) when (IsReadError(ex)) { return null; }
            }).ToArray());
            if (token.IsCancellationRequested || IsDisposed)
            {
                foreach (var bitmap in batch) bitmap?.Dispose();
                return;
            }
            grid.BeginUpdate();
            for (int i = 0; i < batch.Length; i++)
            {
                using var bitmap = batch[i];
                if (bitmap == null) continue;
                int index = images.Images.Count;
                images.Images.Add(bitmap);
                grid.Items[first + i].ImageIndex = index;
            }
            grid.EndUpdate();
        }
    }

    private static Bitmap Thumbnail(Texture texture)
    {
        using var source = texture.ToBitmap("RGB");
        var bitmap = new Bitmap(86, 73);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.FromArgb(36, 42, 53));
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(source, TexturePreview.FitRect(new Size(86, 73), source.Size));
        return bitmap;
    }

    private void ClearPreview()
    {
        selection?.Cancel();
        active = null;
        preview.SetImage(null);
        previewInfo.Text = "Select a thumbnail to inspect it.\nWheel to zoom · double-click to fit";
    }

    private async void SelectTexture()
    {
        ClearPreview();
        if (paks is not Paks pak || grid.SelectedItems.Count == 0 || grid.SelectedItems[0].Tag is not string path) return;
        selection?.Dispose();
        selection = new CancellationTokenSource();
        var token = selection.Token;
        previewInfo.Text = path;
        try
        {
            var texture = await Task.Run(() => Texture.Read(pak, path));
            if (token.IsCancellationRequested || IsDisposed) return;
            active = texture;
            previewInfo.Text = $"{path}\n{texture.Width} × {texture.Height}  ·  {pak.ArchiveName(path)}";
            ShowPreview();
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            if (!token.IsCancellationRequested && !IsDisposed) previewInfo.Text = $"{path}\n{ex.Message}";
        }
    }

    private static bool IsReadError(Exception ex) => ex is IOException or ArgumentException or InvalidDataException or InvalidOperationException
        or System.Runtime.InteropServices.ExternalException;
    private void ShowPreview() => preview.SetImage(active?.ToBitmap(channel.Text), preserveZoom: true);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            thumbnails?.Cancel(); thumbnails?.Dispose();
            selection?.Cancel(); selection?.Dispose();
            filterDelay.Dispose();
            grid.LargeImageList = null;
            images?.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class TexturePreview : Control
{
    private Bitmap? image;
    private float zoom = 1;
    private Point pan, last;

    public TexturePreview()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = true;
        BackColor = Color.FromArgb(24, 29, 39);
    }

    public void SetImage(Bitmap? bitmap, bool preserveZoom = false)
    {
        bool fit = !preserveZoom || image == null || bitmap == null || image.Size != bitmap.Size;
        image?.Dispose();
        image = bitmap;
        if (fit) Fit(); else Invalidate();
    }

    public void Fit() { zoom = 1; pan = Point.Empty; Invalidate(); }

    public static Rectangle FitRect(Size target, Size source)
    {
        float factor = Math.Min(target.Width / (float)source.Width, target.Height / (float)source.Height);
        int w = Math.Max(1, (int)(source.Width * factor)), h = Math.Max(1, (int)(source.Height * factor));
        return new Rectangle((target.Width - w) / 2, (target.Height - h) / 2, w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (image == null) return;
        var fit = FitRect(new Size(Math.Max(1, Width - 24), Math.Max(1, Height - 24)), image.Size);
        int w = Math.Max(1, (int)(fit.Width * zoom)), h = Math.Max(1, (int)(fit.Height * zoom));
        var dest = new Rectangle((Width - w) / 2 + pan.X, (Height - h) / 2 + pan.Y, w, h);
        using var checker = new HatchBrush(HatchStyle.LargeCheckerBoard, Color.FromArgb(128, 132, 143), Color.FromArgb(180, 184, 192));
        e.Graphics.FillRectangle(checker, dest);
        e.Graphics.InterpolationMode = w >= image.Width ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.DrawImage(image, dest);
    }

    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Focus(); last = e.Location; Capture = true; }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture = false; }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!Capture || e.Button == MouseButtons.None) return;
        pan.Offset(e.X - last.X, e.Y - last.Y);
        last = e.Location;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        zoom = Math.Clamp(zoom * MathF.Pow(1.22f, e.Delta / 120f), 0.1f, 24);
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) image?.Dispose();
        base.Dispose(disposing);
    }
}
