using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.IO;
using System.Windows.Input;
using HD2ModelStudio.App.Rendering;
using HD2ModelStudio.Core;
using Microsoft.Win32;
using HD2SourceMigration.IasConversion;

namespace HD2ModelStudio.App.Views;

internal sealed partial class IasEditorWindow : Window
{
    private readonly Viewport3D view = new();
    private readonly OrthographicCamera camera = new();
    private readonly StackPanel layers = new();
    private readonly TextBlock status = new() { Text = "正在读取 F4 外观和材质…", TextWrapping = TextWrapping.Wrap };
    private readonly Slider thigh = ControlSlider(), round = ControlSlider(), chest = ControlSlider();
    private readonly Slider[] tuning = Enumerable.Range(0,6).Select(_=>ControlSlider()).ToArray();
    private ChestTuning Tuning => new(tuning[0].Value,tuning[1].Value,tuning[2].Value,tuning[3].Value,tuning[4].Value,tuning[5].Value);
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<(GeometryModel3D Model, MeshGeometry3D Geometry, IasFitMesh Mesh, int Index)> rows = [];
    private readonly HashSet<int> hidden = [];
    private readonly ComboBox materials = new();
    private readonly ComboBox pieces = new();
    private readonly Button pieceAction = new() { Margin = new Thickness(0,5,0,5) };
    private readonly Model3DGroup scene = new();
    private int[][] groups = [];
    private int current = -1;
    private readonly Material normal = new DiffuseMaterial(Brushes.LightSteelBlue);
    private readonly Material focus = new DiffuseMaterial(Brushes.Orange);
    private IasFitModel? source;
    private double angle = Math.PI;
    private double elevation;
    private Vector3D panOffset;
    private Point? last;
    private bool panning;
    private bool leftDragging;
    private Point? leftDownPos;
    private bool pending;
    private IasModelEdit previewed = new(0,0,0,[]);
    private static IReadOnlyList<IasOwnerSwitchEntry> ExtractOwnerSwitchesFromAppearances(IReadOnlyList<IasAppearance> appearances)
    {
        var seen = new HashSet<(string Domain, string PartId)>();
        var list = new List<IasOwnerSwitchEntry>();
        foreach (var item in appearances)
        {
            if (string.IsNullOrWhiteSpace(item.Family) || string.Equals(item.Family, "base", StringComparison.Ordinal))
                continue;
            try
            {
                var cols = System.Text.Json.JsonSerializer.Deserialize<string[]>(item.Family);
                if (cols is not { Length: >= 2 })
                    continue;
                var domain = cols[0];
                var partId = cols[1];
                if (domain is not ("head" or "body") || string.IsNullOrWhiteSpace(partId))
                    continue;
                if (!seen.Add((domain, partId)))
                    continue;
                var sep = item.Label.IndexOf(" · ", StringComparison.Ordinal);
                var partLabel = sep > 0 ? item.Label[..sep].Trim() : item.Label.Trim();
                if (string.IsNullOrWhiteSpace(partLabel))
                    partLabel = partId;
                list.Add(new IasOwnerSwitchEntry(domain, partId, domain == "head", partLabel, partLabel, Keep: true));
            }
            catch
            {
                // Ignore malformed family entries
            }
        }
        return list;
    }

    public string? LastSavedPath { get; private set; }

    private static Slider ControlSlider() => new() { Minimum = -1, Maximum = 1, Value = 0, Margin = new Thickness(0,5,0,14) };

    internal IasEditorWindow(
        IasPreviewService previewService,
        LoadedIasPhysicsPackage package,
        string? gameDataDirectory,
        string defaultSaveDirectory)
    {
        SetResourceReference(BackgroundProperty, "BgPrimaryBrush");
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        var name = package.DisplayName;
        Title = $"模型编辑 · {name}";
        Width = 1080;
        Height = Math.Min(780, SystemParameters.WorkArea.Height);
        MinWidth = 620;
        MinHeight = 520;
        if (Application.Current?.MainWindow is { IsLoaded: true } owner && owner != this) Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel();
        Content = panel;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(12) };
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        Button ActionButton(string label)
        {
            var button = new Button { Content = label, Padding = new Thickness(14,7,14,7),
                Margin = new Thickness(6,0,0,0), IsEnabled = false };
            button.SetResourceReference(StyleProperty, "StudioButton");
            actions.Children.Add(button);
            return button;
        }
        var restore = ActionButton("恢复原版");
        var copy = ActionButton("另存为新 ZIP...");
        var apply = ActionButton("保存到当前包");
        apply.SetResourceReference(StyleProperty, "PrimaryButton");
        var side = new DockPanel { Width = 288, Margin = new Thickness(18) };
        DockPanel.SetDock(side, Dock.Right);
        panel.Children.Add(side);
        var top = new StackPanel { Margin = new Thickness(0,0,8,0) };
        side.Children.Add(new ScrollViewer { Content = top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        top.Children.Add(status);
        var appearance = new ComboBox { ToolTip = "切换预览不会更改游戏中的 F4 默认选择", Margin = new Thickness(0,6,0,6), DisplayMemberPath = "Label" };
        top.Children.Add(IasChoiceSearch.Wrap(appearance, "搜索外观"));
        var f4Panel = new StackPanel { Margin = new Thickness(0,4,0,2) };
        var f4Section = new Expander
        {
            Header = "F4 差分管理",
            Content = f4Panel,
            IsExpanded = false,
            Margin = new Thickness(0,2,0,8),
            ToolTip = "直接读取与修改 IAS 包体 .patch_* 内的 F4 开关定义（改动同时生效于健壮/纤细两个体型）。"
        };
        top.Children.Add(f4Section);
        var f4Entries = new List<(IasOwnerSwitchEntry Original, CheckBox KeepBox, TextBox NameBox)>();
        IReadOnlyList<IasOwnerSwitchEntry> BuildSwitchEdits() => f4Entries
            .Select(row => row.Original with
            {
                Keep = row.KeepBox.IsChecked == true,
                DisplayName = string.IsNullOrWhiteSpace(row.NameBox.Text) ? row.Original.OriginalName : row.NameBox.Text.Trim()
            })
            .ToArray();
        bool HasSwitchChanges() => f4Entries.Count > 0 && BuildSwitchEdits().Any(e => e.HasChanges);
        void PopulateF4Switches(IReadOnlyList<IasOwnerSwitchEntry> loadedSwitches)
        {
            f4Entries.Clear();
            f4Panel.Children.Clear();
            if (loadedSwitches.Count == 0)
            {
                f4Section.Header = "F4 差分管理（未检测到）";
                f4Section.IsEnabled = false;
                return;
            }
            f4Section.IsEnabled = true;
            f4Section.Header = $"F4 差分管理（{loadedSwitches.Count} 项）";
            f4Panel.Children.Add(new TextBlock
            {
                Text = "改动同时生效于两个体型；直接写回 .patch_*。",
                FontSize = 11,
                Foreground = Brushes.LightSlateGray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0,0,0,6)
            });
            foreach (var sw in loadedSwitches)
            {
                var row = new Grid { Margin = new Thickness(0,0,0,5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var keepBox = new CheckBox
                {
                    IsChecked = true,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0,0,5,0),
                    ToolTip = "取消勾选后保存时会剔除此 F4 开关"
                };
                Grid.SetColumn(keepBox, 0);
                row.Children.Add(keepBox);

                var badge = new Border
                {
                    Background = new SolidColorBrush(sw.IsHelmet ? Color.FromRgb(64, 54, 86) : Color.FromRgb(44, 62, 84)),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(5,1,5,1),
                    Margin = new Thickness(0,0,5,0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = sw.IsHelmet ? "头盔" : "护甲", FontSize = 10.5, Foreground = Brushes.WhiteSmoke }
                };
                Grid.SetColumn(badge, 1);
                row.Children.Add(badge);

                var nameBox = new TextBox
                {
                    Text = sw.DisplayName,
                    FontSize = 11.5,
                    Padding = new Thickness(4,2,4,2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0,0,4,0),
                    ToolTip = $"原名：{sw.OriginalName}"
                };
                keepBox.Checked += (_, _) => nameBox.IsEnabled = true;
                keepBox.Unchecked += (_, _) => nameBox.IsEnabled = false;
                Grid.SetColumn(nameBox, 2);
                row.Children.Add(nameBox);

                var previewBtn = new Button
                {
                    Content = "预览",
                    FontSize = 11,
                    Padding = new Thickness(6,2,6,2),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "在左侧 3D 视口切换预览该开关"
                };
                previewBtn.Click += (_, _) =>
                {
                    if (appearance.ItemsSource is not IEnumerable<IasAppearance> items) return;
                    var match = items.FirstOrDefault(a =>
                        a.Label.Contains(sw.OriginalName, StringComparison.OrdinalIgnoreCase)
                        || a.Label.Contains(nameBox.Text.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        appearance.SelectedItem = match;
                };
                Grid.SetColumn(previewBtn, 3);
                row.Children.Add(previewBtn);

                f4Panel.Children.Add(row);
                f4Entries.Add((sw, keepBox, nameBox));
            }
        }
        var sockets = new Button { Content="装备挂点…", IsEnabled=false, Margin=new Thickness(0,2,0,8), Padding=new Thickness(6) };
        top.Children.Add(sockets);
        var showColor = new CheckBox { Content="显示底色贴图", IsChecked=true, IsEnabled=false };
        var colorStatus = new TextBlock { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,4,0,6) };
        top.Children.Add(showColor);
        top.Children.Add(colorStatus);
        AnimeTone? initialTone = null;
        var scale = ToneScale.Raw;
        var tones = new StackPanel { Visibility = Visibility.Collapsed };
        top.Children.Add(tones);
        var toneTitle = new TextBlock { Text = "lilToon 渲染", Margin = new Thickness(0,8,0,6) };
        tones.Children.Add(toneTitle);
        Slider Parameter(string label, double min, double max, StackPanel? parent=null)
        {
            var caption = new TextBlock();
            var slider = new Slider { Minimum=min, Maximum=max, TickFrequency=.01,
                IsSnapToTickEnabled=true, Margin=new Thickness(0,3,0,6) };
            void Refresh() => caption.Text = $"{label}   {slider.Value:F2}";
            slider.ValueChanged += (_,_) => Refresh();
            Refresh();
            (parent ?? tones).Children.Add(caption);
            (parent ?? tones).Children.Add(slider);
            return slider;
        }
        var gain = Parameter("亮度",.05,1);
        var chroma = Parameter("饱和度",0,2);
        var hairPanel = new StackPanel { Margin=new Thickness(0,6,0,0) };
        var hairSection = new Expander { Header="头发亮度", Content=hairPanel, IsEnabled=false };
        tones.Children.Add(hairSection);
        var assign = new ComboBox { ItemsSource=new[]{"普通选区","点选刘海","点选后发","点选移出分组"},SelectedIndex=0 };
        hairPanel.Children.Add(assign);
        hairPanel.Children.Add(new TextBlock { Text="选择分组后左键点发束，共用底图的部件一起调整。右键旋转查看背面。",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,6) });
        var front=Parameter("刘海亮度",.05,1,hairPanel);
        var back=Parameter("后发亮度",.05,1,hairPanel);
        var frontIds=new HashSet<ulong>();
        var backIds=new HashSet<ulong>();
        var clearHair=new Button { Content="清空分组，跟随整体亮度" };
        hairPanel.Children.Add(clearHair);
        var palette = new MaterialPalette(Parameter);
        tones.Children.Add(palette.Section);
        HairTone Hair() => new(scale.ReadBrightness(front.Value),scale.ReadBrightness(back.Value),frontIds.ToHashSet(),backIds.ToHashSet())
            { Colors=palette.Snapshot() };
        void UpdateHair()
        {
            hairSection.Header=$"头发亮度 · 刘海 {frontIds.Count} / 后发 {backIds.Count}";
            front.IsEnabled=frontIds.Count!=0;
            back.IsEnabled=backIds.Count!=0;
            Recolor();
        }
        void ClearHair()
        {
            frontIds.Clear();
            backIds.Clear();
            assign.SelectedIndex=0;
            UpdateHair();
        }
        clearHair.Click+=(_,_)=>ClearHair();
        hairSection.Collapsed+=(_,_)=>assign.SelectedIndex=0;
        assign.SelectionChanged+=(_,_)=> { if (assign.SelectedIndex>0) SelectPart(null); };
        var exposure = new CheckBox { Content="自动曝光补偿" };
        tones.Children.Add(exposure);
        void SetTone(AnimeTone tone)
        {
            gain.Value = scale.ShowBrightness(tone.Brightness);
            chroma.Value = scale.ShowSaturation(tone.Saturation);
            exposure.IsChecked = tone.AutoExposure;
        }
        var defaults = new Button { Content="恢复 lilToon 默认值", Margin=new Thickness(0,6,0,0) };
        defaults.Click += (_,_) => { palette.ResetAll(); SetTone(new AnimeTone()); ClearHair(); };
        tones.Children.Add(defaults);
        void Recolor() => RefreshTexturesAsync(showColor.IsChecked == true,
            initialTone == null ? null : new AnimeTone(scale.ReadBrightness(gain.Value),scale.ReadSaturation(chroma.Value)), colorStatus, Hair());
        front.ValueChanged += (_,_) => Recolor();
        back.ValueChanged += (_,_) => Recolor();
        gain.ValueChanged += (_,_) => Recolor();
        chroma.ValueChanged += (_,_) => Recolor();
        showColor.Checked += (_,_) => Recolor();
        showColor.Unchecked += (_,_) => Recolor();
        palette.Changed += Recolor;
        palette.Section.Expanded += (_,_) =>
        {
            hairSection.IsExpanded=false;
            SelectPart(null);
            showColor.IsChecked=true;
        };
        hairSection.Expanded += (_,_) => palette.Section.IsExpanded=false;
        void UpdateChoices() => palette.Load(groups.Select((group,i) =>
            (i+1,rows[group[0]].Mesh.MaterialId,rows[group[0]].Mesh.MaterialSlot)),maps);
        top.Children.Add(new TextBlock { Text = "左键拖动旋转 / 点击选区 · 中键平移 · 滚轮缩放\n同款体型匹配成功时联动隐藏", Margin = new Thickness(0,12,0,10) });
        top.Children.Add(new TextBlock { Text = "自动身材调整 · 应用到所有差分", Margin = new Thickness(0,0,0,8) });
        foreach (var (label, slider) in new[] { ("大腿丰满度", thigh), ("大腿圆润度", round), ("胸部大小", chest) })
        {
            var valueLabel = new TextBlock { Text = $"{label}   0%" };
            top.Children.Add(valueLabel);
            slider.ValueChanged += (_, _) => valueLabel.Text = $"{label}   {slider.Value:+0.0%;-0.0%;0%}";
            top.Children.Add(slider);
            slider.ValueChanged += (_, _) => Schedule();
            slider.MouseDoubleClick += (_, _) => slider.Value = 0;
        }
        chest.TickFrequency = .25;
        chest.TickPlacement = System.Windows.Controls.Primitives.TickPlacement.BottomRight;
        chest.SmallChange = .05;
        chest.LargeChange = .25;
        chest.ToolTip = "从中点向右依次为 25%、50%、75%、100%。双击恢复原始大小。";
        var fine = new StackPanel { Margin = new Thickness(6) };
        var details = new Expander { Header = "胸部微调", Content = fine, Margin = new Thickness(0,0,0,10) };
        top.Children.Add(details);
        foreach (var (slider,label) in tuning.Zip(new[]{"圆润度","上缘丰满度","自然下垂","左右间距","高度","前凸程度"}))
        {
            fine.Children.Add(new TextBlock { Text = label });
            fine.Children.Add(slider);
            slider.ValueChanged += (_, _) => Schedule();
            slider.MouseDoubleClick += (_, _) => slider.Value = 0;
        }
        top.Children.Add(SculptControls());

        var reset = new Button { Content = "重置本次调整", Margin = new Thickness(0,0,0,12) };
        top.Children.Add(reset);
        top.Children.Add(layers);
        layers.Children.Add(new TextBlock { Text = "材质槽与独立小件" });
        materials.ToolTip = "材质槽按分件分组，可在下方选择独立小件";
        layers.Children.Add(IasChoiceSearch.Wrap(materials, "搜索材质编号或槽位"));
        layers.Children.Add(IasChoiceSearch.Wrap(pieces, "搜索小件编号或面数"));
        layers.Children.Add(pieceAction);
        var batch = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        layers.Children.Add(batch);
        foreach (var hide in new[] { true, false })
        {
            var action = new Button { Content = hide ? "隐藏该材质" : "显示该材质" };
            action.Click += (_, _) =>
            {
                if (materials.SelectedIndex < 0) return;
                foreach (var i in groups[materials.SelectedIndex]) SetHidden(i, hide);
                UpdateAction();
            };
            batch.Children.Add(action);
        }
        int marked = -1;
        materials.SelectionChanged += (_, _) =>
        {
            if (marked >= 0) foreach (int i in groups[marked]) Paint(i,normal);
            marked = materials.SelectedIndex;
            pieces.ItemsSource = materials.SelectedIndex < 0 ? null :
                groups[materials.SelectedIndex].Select((i,n) => $"小件 {n+1}  ·  {rows[i].Mesh.Indices.Length/3:N0} 面").ToArray();
            pieces.SelectedIndex = -1;
            if (marked >= 0) foreach (int i in groups[marked]) Paint(i,focus);
        };
        pieces.SelectionChanged += (_, _) =>
        {
            if (current >= 0) Paint(current, normal);
            else if (marked >= 0) foreach (int i in groups[marked]) Paint(i,normal);
            current = pieces.SelectedIndex < 0 || materials.SelectedIndex < 0 ? -1 :
                groups[materials.SelectedIndex][pieces.SelectedIndex];
            if (current >= 0) Paint(current, focus);
            UpdateAction();
        };
        pieceAction.Click += (_, _) =>
        {
            if (current < 0) return;
            SetHidden(current, !hidden.Contains(rows[current].Index));
            UpdateAction();
        };
        UpdateAction();
        view.Children.Add(new ModelVisual3D { Content = scene });
        reset.Click += (_, _) =>
        {
            thigh.Value = round.Value = chest.Value = 0;
            foreach (var slider in tuning) slider.Value = 0;
            ClearSculpt();
            hidden.Clear();
            scene.Children = new Model3DCollection(rows.Select(r=>r.Model));
            QueueDrawOrder();
            SelectPart(null);
        };
        var stageGrid = new Grid { Background = new SolidColorBrush(Color.FromRgb(20, 33, 50)), ClipToBounds = true };
        stageGrid.Children.Add(view);
        var stageHint = new TextBlock
        {
            Text = "左键旋转 / 点击选区 · 中键平移 · 滚轮缩放 · 中键双击复位",
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(160, 185, 212)),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 8),
            IsHitTestVisible = false,
        };
        stageGrid.Children.Add(stageHint);
        var background = new Border { Background = Brushes.Transparent, Child = stageGrid };
        panel.Children.Add(background);
        view.Camera = camera;
        foreach (var light in new Light[] { ambient,keyLight,fillLight })
            view.Children.Add(new ModelVisual3D { Content = light });
        void ResetEditorCamera()
        {
            if (source is null) return;
            angle = Math.PI;
            elevation = 0;
            panOffset = default;
            camera.Width = source.Height * 1.25;
            Aim();
        }
        background.MouseRightButtonDown += (_, e) => { panning = false; leftDragging = false; last = e.GetPosition(background); background.CaptureMouse(); };
        background.MouseRightButtonUp += (_, _) => { if (!panning && !leftDragging) background.ReleaseMouseCapture(); };
        background.MouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            if (e.ClickCount == 2) { ResetEditorCamera(); e.Handled = true; return; }
            panning = true;
            leftDragging = false;
            last = e.GetPosition(background);
            background.CaptureMouse();
            e.Handled = true;
        };
        background.MouseUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle && panning)
            {
                panning = false;
                last = null;
                background.ReleaseMouseCapture();
                e.Handled = true;
            }
        };
        background.LostMouseCapture += (_, _) => { last = null; panning = false; leftDragging = false; leftDownPos = null; };
        background.MouseMove += (_, e) =>
        {
            var point = e.GetPosition(background);
            if (leftDownPos is Point down && !leftDragging && e.LeftButton == MouseButtonState.Pressed)
            {
                if ((point - down).Length > 4)
                {
                    leftDragging = true;
                    last = down;
                }
            }
            if (last is not Point start) return;
            if (panning)
            {
                var factor = camera.Width / Math.Max(1, background.ActualWidth);
                var look = camera.LookDirection;
                look.Normalize();
                var right = Vector3D.CrossProduct(look, camera.UpDirection);
                right.Normalize();
                var up = Vector3D.CrossProduct(right, look);
                up.Normalize();
                panOffset += right * ((start.X - point.X) * factor) + up * ((point.Y - start.Y) * factor);
            }
            else
            {
                angle -= (point.X - start.X) * .01;
                elevation = Math.Clamp(elevation - (point.Y - start.Y) * .01, -1.4, 1.4);
            }
            last = point;
            Aim();
        };
        background.MouseWheel += (_, e) => camera.Width = Math.Clamp(camera.Width * Math.Pow(.85,e.Delta / 120d), .25, 8);
        background.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { ResetEditorCamera(); return; }
            leftDownPos = e.GetPosition(background);
            leftDragging = false;
            background.CaptureMouse();
        };
        background.MouseLeftButtonUp += (_, e) =>
        {
            var wasDrag = leftDragging;
            leftDragging = false;
            leftDownPos = null;
            last = null;
            if (background.IsMouseCaptured) background.ReleaseMouseCapture();
            if (wasDrag) return;
            var hit=VisualTreeHelper.HitTest(view,e.GetPosition(view)) as RayMeshGeometry3DHitTestResult;
            if (palette.Section.IsExpanded && pick.IsChecked!=true)
            {
                var target=rows.FindIndex(r=>r.Model==hit?.ModelHit);
                if (target>=0) palette.Pick(Array.FindIndex(groups,g=>Array.IndexOf(g,target)>=0)+1);
                return;
            }
            if (assign.SelectedIndex<=0 || pick.IsChecked==true) { PickSurface(hit); return; }
            int index=rows.FindIndex(r=>r.Model==hit?.ModelHit);
            if (index<0 || !maps.TryGetValue(rows[index].Mesh.MaterialId,out var map)) return;
            if (assign.SelectedIndex==1 && frontIds.Count==0) front.Value=gain.Value;
            if (assign.SelectedIndex==2 && backIds.Count==0) back.Value=gain.Value;
            frontIds.Remove(map.ColorId);
            backIds.Remove(map.ColorId);
            if (assign.SelectedIndex==1) frontIds.Add(map.ColorId);
            if (assign.SelectedIndex==2) backIds.Add(map.ColorId);
            UpdateHair();
        };
        IasPreviewPart? selected = null;
        IasEquipmentSession? equipment = null;
        Task? loadingMaps = null;
        sockets.Click += async (_,_) =>
        {
            if (source == null || selected == null || string.IsNullOrWhiteSpace(gameDataDirectory)) return;
            panel.IsEnabled=false;
            var token=lifetime.Token;
            try
            {
                status.Text="正在读取装备挂点…";
                equipment ??= await Task.Run(()=>IasStandardConverter.OpenEquipmentAsync(selected,source,gameDataDirectory,token),token);
                token.ThrowIfCancellationRequested();
                if (pending) RenderPreview();
                equipment.PreviewEdits(previewed with { Hidden=hidden.ToArray() });
                var tone = initialTone == null ? null : new AnimeTone(scale.ReadBrightness(gain.Value),scale.ReadSaturation(chroma.Value));
                var hair = Hair();
                if (loadingMaps != null) await loadingMaps;
                var textures = painted.Count > 0 && repaint == null
                    ? IasPreviewMaterials.FromMaterials(maps,painted)
                    : await Task.Run(()=>IasPreviewMaterials.Prepare(maps,tone,hair,token),token);
                token.ThrowIfCancellationRequested();
                new IasEquipmentWindow(equipment, appearance.SelectedIndex, textures) { Owner = this }.ShowDialog();
                sockets.Content=equipment.Changes.Count==0 ? "装备挂点…" : $"装备挂点 · {equipment.Changes.Count} 处待保存";
                status.Text=equipment.Changes.Count==0 ? "装备挂点未修改。" : "挂点已暂存，点击下方「保存到当前包」或「另存为新 ZIP」即可一起写入。";
            }
            catch (Exception ex) { status.Text=ex.Message; }
            finally { panel.IsEnabled=true; }
        };
        bool saving = false;
        bool savedAndClosing = false;
        IasModelEdit BuildCurrentEdit()
        {
            if (pending) RenderPreview();
            var edit = previewed with { Hidden = hidden.Order().ToArray(), Sockets = equipment?.Changes };
            var tone = new AnimeTone(scale.ReadBrightness(gain.Value), scale.ReadSaturation(chroma.Value), exposure.IsChecked == true);
            var hair = Hair();
            bool changed = selected?.Hair is { } old
                ? !frontIds.SetEquals(old.FrontTextures) || !backIds.SetEquals(old.BackTextures) ||
                  (frontIds.Count > 0 && hair.Front != old.Front) || (backIds.Count > 0 && hair.Back != old.Back)
                : frontIds.Count + backIds.Count > 0;
            if (initialTone != null && (changed || palette.IsChanged || tone != initialTone || (!edit.HasChanges && tone != new AnimeTone())))
                edit = edit with { Tone = tone, Hair = hair };
            return edit;
        }
        Closing += (_, e) =>
        {
            if (saving) { e.Cancel = true; return; }
            if (!savedAndClosing && selected != null && (BuildCurrentEdit().HasChanges || HasSwitchChanges()))
            {
                if (MessageBox.Show(this, "有尚未保存的模型/挂点修改，确定放弃修改并关闭吗？", "未保存的修改",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                }
            }
        };
        Closed += (_, _) => lifetime.Cancel();
        restore.Click += async (_, _) => await SaveAsync(true, null);
        apply.Click += async (_, _) => await SaveAsync(false, null);
        copy.Click += async (_, _) =>
        {
            var dlg = new SaveFileDialog
            {
                Title = "另存为新 IAS 2.0 压缩包",
                Filter = "IAS ZIP 压缩包 (*.zip)|*.zip",
                DefaultExt = ".zip",
                FileName = $"{name}_edited.zip",
                InitialDirectory = Directory.Exists(defaultSaveDirectory) ? defaultSaveDirectory : PortablePaths.IasExportsRoot,
            };
            if (dlg.ShowDialog(this) == true)
                await SaveAsync(false, dlg.FileName);
        };
        async Task SaveAsync(bool revert, string? saveAsZipPath)
        {
            if (selected is null || saving) return;
            var edit = revert ? new IasModelEdit(0, 0, 0, []) : BuildCurrentEdit();
            var switchEdits = revert ? [] : BuildSwitchEdits();
            var hasSwitchChanges = !revert && switchEdits.Any(e => e.HasChanges);
            if (!revert && !edit.HasChanges && !hasSwitchChanges) { status.Text = "请先调整滑块、挂点、隐藏分区或 F4 差分。"; return; }
            if (revert && MessageBox.Show(this, "恢复首次编辑前的原版 ZIP？本次调整将丢弃。", "恢复原版",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            saving = true;
            panel.IsEnabled = false;
            bool done = false;
            try
            {
                status.Text = revert
                    ? "正在恢复编辑前的原版包…"
                    : (edit.Tone != null ? "正在重新调色、写回并打包 Mod，请稍候…" : "正在写回修改并重新打包 Mod，请稍候…");
                string savedPath;
                if (revert)
                {
                    savedPath = await previewService.RestoreOriginalAsync(package, lifetime.Token);
                }
                else
                {
                    var combinedEdit = hasSwitchChanges ? edit with { OwnerSwitches = switchEdits } : edit;
                    savedPath = await previewService.SaveModelEditsAsync(package, selected, combinedEdit, saveAsZipPath, lifetime.Token);
                }
                LastSavedPath = savedPath;
                done = true;
                var summary = revert
                    ? $"已恢复原版：{savedPath}"
                    : $"已保存并重新输出：{savedPath}";
                if (!revert)
                {
                    if (edit.Chest != 0 || edit.Thigh != 0 || edit.Round != 0)
                        summary += $"\n体型调整：胸部 {edit.Chest:P1} · 大腿丰满 {edit.Thigh:P1} · 圆润 {edit.Round:P1}";
                    if (edit.Hidden.Length > 0)
                        summary += $"\n隐藏 {edit.Hidden.Length} 个小件";
                    if (edit.Sockets is { Count: > 0 })
                        summary += $"\n更新 {edit.Sockets.Count} 处装备挂点";
                    if (edit.Sculpt is { Strength: not 0 } field)
                        summary += $"\n局部塑形 {field.Strength:P0} · 半径 {field.Radius * 100:F1} cm";
                    if (hasSwitchChanges)
                    {
                        var renamed = switchEdits.Count(e => e.Keep && !string.Equals(e.OriginalName, e.DisplayName, StringComparison.Ordinal));
                        var removed = switchEdits.Count(e => !e.Keep);
                        summary += $"\nF4 差分：重命名 {renamed} 项 · 剔除 {removed} 项";
                    }
                }
                MessageBox.Show(this, summary, "模型编辑", MessageBoxButton.OK, MessageBoxImage.Information);
                status.Text = summary;
            }
            catch (Exception error)
            {
                status.Text = error.Message;
                MessageBox.Show(this, error.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { saving = false; panel.IsEnabled = true; }
            if (done) { savedAndClosing = true; Close(); }
        }
        Loaded += async (_, _) =>
        {
            var token = lifetime.Token;
            try
            {
                var parts = await previewService.ReadEditorPartsAsync(package, gameDataDirectory, token);
                var outfit = parts.FirstOrDefault(p => p.IsOutfit) ?? throw new InvalidOperationException(parts.FirstOrDefault()?.LayoutIssue ?? "无法确认默认外观");
                selected = outfit;
                initialTone = await Task.Run(() => AnimeTone.Read(outfit, token), token);
                if (initialTone != null)
                {
                    if (!AnimeTone.HasExposure(outfit))
                    {
                        scale = ToneScale.Relative;
                        foreach (var slider in new[]{gain,front,back}) (slider.Minimum,slider.Maximum) = scale.BrightnessRange;
                        chroma.Maximum = scale.SaturationMax;
                    }
                    SetTone(initialTone);
                    if (!AnimeTone.HasExposure(outfit)) exposure.Visibility = Visibility.Collapsed;
                    else
                    {
                        // 换成 lilToon 之前转换、还没重构的角色。
                        toneTitle.Text = "旧版动漫材质";
                        defaults.Content = "恢复旧版动漫材质默认值";
                    }
                    front.Value=scale.ShowBrightness(outfit.Hair?.Front ?? initialTone.Brightness);
                    back.Value=scale.ShowBrightness(outfit.Hair?.Back ?? initialTone.Brightness);
                    if (outfit.Hair is { } hair)
                    {
                        palette.Restore(hair.Colors);
                        frontIds.UnionWith(hair.FrontTextures);
                        backIds.UnionWith(hair.BackTextures);
                    }
                    UpdateHair();
                    tones.Visibility = Visibility.Visible;
                }
                restore.IsEnabled = previewService.CanRestoreOriginal(package);
                if (outfit.MaterialOnly)
                {
                    status.Text = "无法读取完整外观，仅可调整动漫材质。";
                    apply.IsEnabled = true;
                    foreach (UIElement element in top.Children)
                        if (element != tones && element != status) element.Visibility = Visibility.Collapsed;
                    return;
                }
                source = await Task.Run(() => IasStandardConverter.ReadEditorModelAsync(outfit, token), token);
                token.ThrowIfCancellationRequested();
                details.IsEnabled = chest.IsEnabled = source.Meshes.Any(m=>m.Region.Depth > 0);
                if (!chest.IsEnabled) chest.ToolTip = "未识别到左右胸部蒙皮，可使用局部塑形手动选点";
                camera.Width = source.Height * 1.25;
                Aim();
                appearance.SelectionChanged += (_, _) =>
                {
                    if (appearance.SelectedItem is not IasAppearance option) return;
                    ShowAppearance(option);
                    UpdateChoices();
                    status.Text = $"F4 外观切换 · {groups.Length} 个材质槽 · {rows.Count} 个小件";
                };
                appearance.ItemsSource = outfit.Appearances;
                appearance.SelectedIndex = 0;
                PopulateF4Switches(ExtractOwnerSwitchesFromAppearances(outfit.Appearances));
                apply.IsEnabled = copy.IsEnabled = true;
                sockets.IsEnabled = !string.IsNullOrWhiteSpace(gameDataDirectory);
                Schedule();
                var game = gameDataDirectory;
                colorStatus.Text = "正在读取底色贴图…";
                loadingMaps = LoadMapsAsync();
                await loadingMaps;

                async Task LoadMapsAsync()
                {
                    try
                    {
                        var loaded = source;
                        maps = await Task.Run(() => IasStandardConverter.ReadEditorTexturesAsync(outfit,loaded,game,token),token);
                        token.ThrowIfCancellationRequested();
                        showColor.IsEnabled = maps.Count > 0;
                        UpdateChoices();
                        hairSection.IsEnabled = maps.Count > 0;
                        if (maps.Count > 0) Recolor();
                        else colorStatus.Text = "未找到支持的底色贴图，显示素模。";
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        colorStatus.Text = $"底色读取失败，保留素模。{ex.Message}";
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { status.Text = ex.Message; }
            catch (OperationCanceledException) { }
        };
    }

    private void Aim()
    {
        if (source is null) return;
        var direction = new Vector3D(-Math.Sin(angle), Math.Cos(angle), Math.Tan(elevation));
        camera.Position = new Point3D(panOffset.X, panOffset.Y, (source.Min.Z + source.Max.Z) / 2 + panOffset.Z) - direction * 4;
        camera.LookDirection = direction;
        camera.UpDirection = new Vector3D(0,0,1);
        QueueDrawOrder();
    }

    private void ShowAppearance(IasAppearance option)
    {
        if (source is null) return;
        SelectPart(null);
        var visible = new Model3DCollection();
        rows.Clear();
        var active = option.Units.ToHashSet();
        for (int index=0; index<source.Meshes.Count; index++)
        {
            var mesh = source.Meshes[index];
            if (!active.Contains(mesh.UnitId)) continue;
            var geometry = new MeshGeometry3D { TriangleIndices = new Int32Collection(mesh.Indices) };
            var model = new GeometryModel3D(geometry, normal) { BackMaterial = normal };
            rows.Add((model, geometry, mesh, index));
            RestoreTexture(rows.Count-1);
            if (!hidden.Contains(index)) visible.Add(model);
        }
        scene.Children = visible;
        var slots = Enumerable.Range(0, rows.Count)
            .GroupBy(i => (rows[i].Mesh.UnitId, rows[i].Mesh.MaterialSlot)).ToArray();
        groups = slots.Select(g => g.ToArray()).ToArray();
        materials.ItemsSource = slots.Select((g,i) => $"材质 {i+1} · {g.Key.MaterialSlot:x8} · {g.Count()} 件").ToArray();
        Schedule();
    }

    private void Paint(int i, Material material)
    {
        if (material == normal) RestoreTexture(i);
        else rows[i].Model.Material = rows[i].Model.BackMaterial = material;
    }

    private void UpdateAction()
    {
        pieceAction.IsEnabled = current >= 0;
        if (current < 0) { pieceAction.Content = "点击模型选择小件"; return; }
        var index = rows[current].Index;
        var count = source!.LinkedPieces(index).Count();
        pieceAction.Content = (hidden.Contains(index) ? "显示选中小件" : "隐藏选中小件")
            + (count > 1 ? $"（联动 {count} 套体型）" : "");
    }

    private void SetHidden(int i, bool hide)
    {
        var row = rows[i];
        if (source is null) return;
        foreach (var linked in source.LinkedPieces(row.Index))
        {
            if (hide) hidden.Add(linked);
            else hidden.Remove(linked);
        }
        if (hide) scene.Children.Remove(row.Model);
        else if (!scene.Children.Contains(row.Model)) scene.Children.Add(row.Model);
        QueueDrawOrder();
        if (anchor != null) Schedule();
    }

    private void SelectPart(Model3D? selected)
    {
        int i = rows.FindIndex(r => r.Model == selected);
        int group = i < 0 ? -1 : Array.FindIndex(groups, g => Array.IndexOf(g,i) >= 0);
        materials.SelectedIndex = group;
        pieces.SelectedIndex = group < 0 ? -1 : Array.IndexOf(groups[group],i);
        if (group >= 0) layers.BringIntoView();
    }

    private void Schedule()
    {
        if (pending || source is null) return;
        pending = true;
        Dispatcher.InvokeAsync(RenderPreview, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void RenderPreview()
    {
        if (!pending || lifetime.IsCancellationRequested) return;
        pending = false;
        var edit = new IasModelEdit(thigh.Value, round.Value, chest.Value, [], Tuning, CurrentSculpt());
        int affected = 0;
        bool tint = edit.Sculpt != null && heat.IsChecked == true;
        for (int rowIndex=0;rowIndex<rows.Count;rowIndex++)
        {
            var row = rows[rowIndex];
            var points = new Point3DCollection(row.Mesh.Points.Length);
            var colors = tint ? new PointCollection(row.Mesh.Points.Length) : null;
            for (int i=0;i<row.Mesh.Points.Length;i++)
            {
                var v = edit.Transform(row.Mesh.Points[i], row.Mesh.ChestInfluence(i), row.Mesh, out var weight);
                if (weight > 0 && !hidden.Contains(row.Index)) affected++;
                colors?.Add(new Point(weight,.5));
                points.Add(new Point3D(v.X,v.Y,v.Z));
            }
            points.Freeze();
            row.Geometry.Positions = points;
            if (colors != null)
            {
                colors.Freeze();
                row.Geometry.TextureCoordinates = colors;
                row.Model.Material = row.Model.BackMaterial = heatMaterial;
            }
            else if (row.Model.Material == heatMaterial)
            {
                RestoreTexture(rowIndex);
            }
        }
        coverageText.Text = edit.Sculpt == null ? "尚未选点" : $"当前外观范围内有 {affected:N0} 个可见顶点";
        previewed = edit;
        QueueDrawOrder();
    }
}
