using System.Diagnostics;

namespace Ef2Viewer;

sealed class MainWindow : Form
{
    private sealed record ModelNode(string Path, ModelDef? Definition = null, ClipRef? Clip = null);
    private sealed record ClipOption(string Label, ClipRef? Clip) { public override string ToString() => Label; }
    private readonly Button open = new() { Text = "Open game folder…", AutoSize = true };
    private readonly Label install = new() { Text = "Locate your Elite Force II installation", AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage models = new("Models");
    private readonly TreeView tree = new() { Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true };
    private readonly TextBox search = new() { Dock = DockStyle.Top, PlaceholderText = "Filter models or archive paths" };
    private readonly Viewport viewport = new() { Dock = DockStyle.Fill };
    private readonly TextureLibrary textures = new();
    private readonly Label details = new() { Dock = DockStyle.Bottom, Height = 45, AutoEllipsis = true, Padding = new Padding(6, 2, 6, 0) };
    private readonly Label caption = new() { Dock = DockStyle.Top, Height = 30, AutoEllipsis = true, Padding = new Padding(6), BackColor = Color.FromArgb(35, 46, 65), ForeColor = Color.White };
    private readonly ComboBox clips = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox morphs = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 167 };
    private readonly ComboBox speed = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 65 };
    private readonly Button play = new() { Text = "Play", Width = 66 };
    private readonly Button fit = new() { Text = "Fit view", AutoSize = true };
    private readonly TrackBar timeline = new() { Dock = DockStyle.Fill, TickStyle = TickStyle.None, Maximum = 1000, AutoSize = false, Height = 26 };
    private readonly TrackBar morphLevel = new() { TickStyle = TickStyle.None, Minimum = 0, Maximum = 100, Width = 95, AutoSize = false, Height = 26 };
    private readonly Label clock = new() { Text = "0.00 s", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight };
    private readonly System.Windows.Forms.Timer player = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer filter = new() { Interval = 170 };
    private readonly Stopwatch interval = new();
    private Paks? paks;
    private Catalog? catalog;
    private Scene? scene;
    private ClipRef? activeClip;
    private float seconds;
    private bool playing, updating, updatingTree, loading;

    public MainWindow(string? startup)
    {
        Text = "Elite Force II Asset Viewer";
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1230, 790);
        MinimumSize = new Size(800, 540);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 43, ColumnCount = 2, RowCount = 1, Padding = new Padding(7, 5, 7, 3) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.Controls.Add(open, 0, 0);
        top.Controls.Add(install, 1, 0);
        Controls.Add(tabs);
        Controls.Add(top);
        tabs.TabPages.Add(models);
        var library = new TabPage("Textures");
        library.Controls.Add(textures);
        tabs.TabPages.Add(library);

        var layout = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterWidth = 6 };
        layout.Panel1.Padding = new Padding(5);
        layout.Panel1.Controls.Add(tree);
        layout.Panel1.Controls.Add(search);
        layout.Panel2.Controls.Add(viewport);
        layout.Panel2.Controls.Add(caption);
        layout.Panel2.Controls.Add(BuildModelControls());
        layout.Panel2.Controls.Add(details);
        models.Controls.Add(layout);

        var tooltip = new ToolTip();
        tooltip.SetToolTip(viewport, "Left drag: orbit · Right drag: pan · Wheel: zoom");
        tooltip.SetToolTip(morphLevel, "Preview the selected facial or body morph target");
        open.Click += (_, _) => ChooseFolder();
        Shown += async (_, _) =>
        {
            layout.SplitterDistance = Math.Min(354, layout.Width / 2);
            if (startup != null) await LoadGame(startup);
        };
        filter.Tick += (_, _) => { filter.Stop(); BuildTree(); };
        search.TextChanged += (_, _) => { filter.Stop(); filter.Start(); };
        tree.BeforeExpand += (_, e) => PopulateClips(e.Node);
        tree.AfterSelect += (_, e) => { if (!updatingTree && e.Node?.Tag is ModelNode node) SelectNode(node); };
        clips.SelectedIndexChanged += (_, _) => { if (!updating && clips.SelectedItem is ClipOption option) SwitchClip(option.Clip); };
        play.Click += (_, _) => SetPlaying(!playing);
        fit.Click += (_, _) => viewport.Fit();
        timeline.ValueChanged += (_, _) =>
        {
            if (updating || scene == null) return;
            SetPlaying(false);
            SetTime(timeline.Value / (float)timeline.Maximum * scene.Duration);
        };
        morphs.SelectedIndexChanged += (_, _) =>
        {
            if (scene == null || morphs.SelectedItem is not string name || updating) return;
            updating = true;
            morphLevel.Value = (int)Math.Clamp(scene.MorphWeight(name) * 100, 0, 100);
            updating = false;
        };
        morphLevel.ValueChanged += (_, _) =>
        {
            if (updating || scene == null || morphs.SelectedItem is not string name) return;
            scene.SetMorph(name, morphLevel.Value / 100f);
            viewport.Invalidate();
        };
        player.Tick += (_, _) => Advance();
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (tabs.SelectedTab == models && playing) { interval.Restart(); player.Start(); }
            else player.Stop();
        };
        FormClosed += (_, _) => { SetPlaying(false); filter.Dispose(); player.Dispose(); paks?.Dispose(); tooltip.Dispose(); };
        UpdateControls();
        caption.Text = "3D preview";
        details.Text = "Select a model to preview it.  ·  Left drag: orbit  ·  Right drag: pan  ·  Wheel: zoom";
    }

    private Control BuildModelControls()
    {
        var box = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 101, ColumnCount = 3, RowCount = 3, Padding = new Padding(5, 3, 5, 1) };
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        for (int i = 0; i < 3; i++) box.RowStyles.Add(new RowStyle(SizeType.Percent, 100 / 3f));
        var label = new Label { Text = "Animation", TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill };
        box.Controls.Add(label, 0, 0);
        box.Controls.Add(clips, 1, 0);
        var rate = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        rate.Controls.Add(new Label { Text = "Speed", AutoSize = true, Margin = new Padding(7, 7, 2, 0) });
        speed.Items.AddRange(new object[] { "0.25×", "0.5×", "1×", "1.5×", "2×" });
        speed.SelectedIndex = 2;
        rate.Controls.Add(speed);
        box.Controls.Add(rate, 2, 0);
        box.Controls.Add(play, 0, 1);
        box.Controls.Add(timeline, 1, 1);
        box.Controls.Add(clock, 2, 1);

        var toggles = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        var textured = new CheckBox { Text = "Textures", AutoSize = true, Checked = true, Margin = new Padding(6, 6, 6, 0) };
        var wire = new CheckBox { Text = "Wireframe", AutoSize = true, Margin = new Padding(6, 6, 10, 0) };
        textured.CheckedChanged += (_, _) => viewport.Textured = textured.Checked;
        wire.CheckedChanged += (_, _) => viewport.Wireframe = wire.Checked;
        toggles.Controls.AddRange(new Control[] { textured, wire, morphs, morphLevel });
        box.Controls.Add(fit, 0, 2);
        box.Controls.Add(toggles, 1, 2);
        box.SetColumnSpan(toggles, 2);
        return box;
    }

    private async void ChooseFolder()
    {
        using var picker = new FolderBrowserDialog { Description = "Choose the Elite Force II installation or its base folder",
            UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (paks != null) picker.InitialDirectory = paks.DirectoryPath;
        if (picker.ShowDialog(this) == DialogResult.OK) await LoadGame(picker.SelectedPath);
    }

    private async Task LoadGame(string folder)
    {
        if (loading) return;
        loading = true;
        open.Enabled = false;
        install.Text = "Indexing archives…";
        Paks? candidate = null;
        try
        {
            var loaded = await Task.Run(() =>
            {
                candidate = new Paks(folder);
                return new Catalog(candidate);
            });
            if (IsDisposed) return;
            SetPlaying(false);
            viewport.SetScene(null, null);
            scene = null;
            var old = paks;
            paks = loaded.Paks;
            catalog = loaded;
            candidate = null;
            textures.SetCatalog(loaded);
            old?.Dispose();
            install.Text = $"{paks.DirectoryPath}  ·  {paks.ArchiveCount} paks  ·  {loaded.Models.Count:N0} model definitions";
            var defaultNode = BuildTree();
            if (defaultNode != null) { tree.SelectedNode = defaultNode; defaultNode.EnsureVisible(); }
            else
            {
                activeClip = null;
                caption.Text = "3D preview";
                details.Text = "Select a model to preview it.";
                UpdateControls();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (!IsDisposed)
            {
                install.Text = paks == null ? "No installation loaded" : paks.DirectoryPath;
                MessageBox.Show(this, ex.Message, "Could not open game archives", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            candidate?.Dispose();
            loading = false;
            if (!IsDisposed) open.Enabled = true;
        }
    }

    private TreeNode? BuildTree()
    {
        if (catalog == null) return null;
        var terms = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Matches(string path) => terms.All(t => path.Contains(t.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        updatingTree = true;
        tree.BeginUpdate();
        tree.Nodes.Clear();
        var groups = new[] { "Characters", "Weapons", "Props & vehicles", "Effects & other", "Raw meshes", "Animation files" };
        var roots = groups.Select(s => new TreeNode(s)).ToArray();
        TreeNode? first = null, preferred = null;
        foreach (var (path, definition) in catalog.Models)
        {
            if (!Matches(path)) continue;
            var folders = path.Split('/');
            string category = folders.Length > 2 ? folders[1] : "";
            int group = category switch
            {
                "char" => 0, "weapons" or "actorweapons" or "projectile" => 1,
                "enviro" or "vehicle" or "plant" or "item" or "obj" => 2, _ => 3
            };
            var nodes = group == 0 ? roots[group].Nodes : Folder(roots[group].Nodes, FolderLabel(category)).Nodes;
            for (int i = 2; i < folders.Length - 1; i++) nodes = Folder(nodes, folders[i]).Nodes;
            var item = nodes.Add(Path.GetFileNameWithoutExtension(path));
            item.Tag = new ModelNode(path, definition);
            item.ToolTipText = path;
            if (definition.Clips.Count > 0 || definition.Meshes.Any(p => p.EndsWith(".skb"))) item.Nodes.Add("Loading…");
            first ??= item;
            if (path == "models/char/hazardteam_munro.tik") preferred = item;
        }
        foreach (var path in catalog.Meshes.Where(Matches)) AddRawNode(roots[4], path);
        foreach (var path in catalog.Animations.Where(Matches)) AddRawNode(roots[5], path);
        foreach (var path in catalog.VertexSources.Where(Matches)) AddRawNode(roots[5], path);
        foreach (var root in roots.Where(r => r.Nodes.Count > 0))
        {
            tree.Nodes.Add(root);
            if (terms.Length > 0) ExpandFolders(root);
        }
        if (tree.Nodes.Count == 0) tree.Nodes.Add("No matching assets");
        tree.EndUpdate();
        updatingTree = false;
        return preferred ?? first;
    }

    private static string FolderLabel(string value) => value switch
    {
        "enviro" => "Environment", "vehicle" => "Vehicles", "item" => "Items", "obj" => "Objects", "plant" => "Plants",
        "actorweapons" => "NPC weapons", "weapons" => "Player weapons", "projectile" => "Projectiles", "" => "Miscellaneous", _ => value
    };

    private static void ExpandFolders(TreeNode node)
    {
        if (node.Tag != null) return;
        node.Expand();
        foreach (TreeNode child in node.Nodes) ExpandFolders(child);
    }

    private static TreeNode Folder(TreeNodeCollection nodes, string name) => nodes[name] ?? nodes.Add(name, name);

    private static void AddRawNode(TreeNode root, string path)
    {
        var nodes = root.Nodes;
        var folders = path.Split('/');
        for (int i = 1; i < folders.Length - 1; i++) nodes = Folder(nodes, folders[i]).Nodes;
        var node = nodes.Add(folders[^1]);
        node.Tag = new ModelNode(path);
        node.ToolTipText = path;
    }

    private void PopulateClips(TreeNode? node)
    {
        if (node?.Tag is not ModelNode { Definition: ModelDef def, Clip: null } || node.Nodes.Count != 1 || node.Nodes[0].Tag != null) return;
        node.Nodes.Clear();
        foreach (var c in catalog!.ClipsFor(def).OrderBy(c => c.Alias).ThenBy(c => c.Path))
        {
            var child = node.Nodes.Add(c.Alias);
            child.Tag = new ModelNode(def.Path, def, c);
            child.ToolTipText = c.Path;
        }
    }

    private void SelectNode(ModelNode node)
    {
        if (catalog == null || paks == null) return;
        try
        {
            if (node.Clip != null && scene?.Definition.Path == node.Path)
            {
                int index = clips.Items.Cast<ClipOption>().ToList().FindIndex(c => c.Clip == node.Clip);
                if (index >= 0) clips.SelectedIndex = index;
                return;
            }
            SetPlaying(false);
            ModelDef definition;
            ClipRef? selected = node.Clip;
            if (node.Definition != null) definition = node.Definition;
            else if (node.Path.EndsWith(".ska")) (definition, selected) = catalog.FindAnimationModel(node.Path);
            else if (node.Path.EndsWith(".anm"))
            {
                definition = catalog.RawModel(Path.ChangeExtension(node.Path, ".tan"));
                selected = new ClipRef("Compiled vertex animation", node.Path);
            }
            else definition = catalog.RawModel(node.Path);
            var nextScene = new Scene(catalog, definition, selected);
            scene = nextScene;
            activeClip = selected ?? scene.CurrentClip;
            viewport.SetScene(paks, scene);
            caption.Text = definition.Path + (node.Path.EndsWith(".ska") ? "  ·  matched skeleton" : "");
            UpdateControls();
            SetTime(0);
            SetPlaying(scene.FrameCount > 1);
            ShowDetails();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or OverflowException or KeyNotFoundException)
        {
            viewport.SetScene(null, null);
            scene = null;
            caption.Text = node.Path;
            details.Text = ex.Message;
            UpdateControls();
        }
    }

    private void SwitchClip(ClipRef? clip)
    {
        if (scene == null) return;
        try
        {
            scene.SetClip(clip);
            activeClip = clip;
            SetTime(0);
            viewport.Fit(resetOrbit: false);
            UpdateControls();
            ShowDetails();
            SetPlaying(scene.FrameCount > 1);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or OverflowException or KeyNotFoundException)
        {
            SetPlaying(false);
            UpdateControls();
            details.Text = ex.Message;
        }
    }

    private void UpdateControls()
    {
        updating = true;
        clips.BeginUpdate();
        clips.Items.Clear();
        clips.Items.Add(new ClipOption("Base pose", null));
        if (scene != null)
        {
            var seen = scene.Clips.GroupBy(c => c.Alias).ToDictionary(g => g.Key, g => g.Count());
            if (activeClip != null && !scene.Clips.Contains(activeClip)) clips.Items.Add(new ClipOption(activeClip.Alias, activeClip));
            foreach (var c in scene.Clips)
                clips.Items.Add(new ClipOption(seen[c.Alias] > 1 ? $"{c.Alias}  ·  {Path.GetFileName(c.Path)}" : c.Alias, c));
        }
        clips.SelectedIndex = Math.Max(0, clips.Items.Cast<ClipOption>().ToList().FindIndex(c => c.Clip == activeClip));
        clips.EndUpdate();
        string? oldMorph = morphs.SelectedItem as string;
        morphs.Items.Clear();
        if (scene != null) morphs.Items.AddRange(scene.MorphNames.Cast<object>().ToArray());
        if (morphs.Items.Count > 0)
        {
            morphs.SelectedIndex = oldMorph != null && morphs.Items.Contains(oldMorph) ? morphs.Items.IndexOf(oldMorph) : 0;
            morphLevel.Value = (int)Math.Clamp(scene!.MorphWeight((string)morphs.SelectedItem!) * 100, 0, 100);
        }
        morphs.Visible = morphLevel.Visible = morphs.Items.Count > 0;
        clips.Enabled = clips.Items.Count > 1;
        timeline.Enabled = play.Enabled = scene?.FrameCount > 1 && activeClip != null;
        speed.Enabled = play.Enabled;
        fit.Enabled = scene != null;
        updating = false;
    }

    private void ShowDetails()
    {
        if (scene == null) return;
        details.Text = $"{scene.TriangleCount:N0} triangles  ·  {scene.TexturedParts}/{scene.PartCount} textured surfaces  ·  {scene.FrameCount:N0} frames"
            + (scene.TriangleCount == 0 ? "  ·  This asset has no visible geometry." : "")
            + (scene.TruncatedClip ? "  ·  Showing complete frames only" : "")
            + (scene.IncompatibleMorphFiles > 0 ? "  ·  Incompatible facial morph data skipped" : "")
            + "\nLeft drag: orbit  ·  Right drag: pan  ·  Wheel: zoom";
    }

    private void SetPlaying(bool enabled)
    {
        playing = enabled && scene?.FrameCount > 1 && activeClip != null;
        play.Text = playing ? "Pause" : "Play";
        if (playing && tabs.SelectedTab == models) { interval.Restart(); player.Start(); }
        else { player.Stop(); interval.Stop(); }
    }

    private void Advance()
    {
        if (!playing || scene == null || scene.Duration <= 0) return;
        float rate = speed.SelectedIndex switch { 0 => 0.25f, 1 => 0.5f, 3 => 1.5f, 4 => 2f, _ => 1f };
        float next = seconds + (float)interval.Elapsed.TotalSeconds * rate;
        interval.Restart();
        SetTime(next % scene.Duration);
    }

    private void SetTime(float value)
    {
        seconds = value;
        float duration = scene?.Duration ?? 0;
        clock.Text = $"{value:0.00} / {duration:0.00} s";
        updating = true;
        timeline.Value = duration > 0 ? (int)Math.Clamp(value / duration * timeline.Maximum, 0, timeline.Maximum) : 0;
        updating = false;
        viewport.SetTime(value);
    }
}
