using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using HD2ModelStudio.App.Rendering;
using HD2ModelStudio.Core;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2ModelStudio.App;

public partial class MainWindow
{
	private readonly ModelVisual3D regionMarksVisual = new();
	private IasPhysicsSelection? regionSelection;
	private readonly HashSet<int> selectedTriangles = [];
	private readonly List<IasPhysicsRegion> pendingRegions = [];
	private string? regionSourceModelPath;
	private string? regionCandidateZip;
	private string? regionCandidateStageDir;
	private string? regionOriginalZipPath;
	private IasPhysicsScene? regionBaselineClip;
	private IasPreviewMaterials.TextureSet? regionBaselineTextures;
	private IasPreviewPart? regionBaselinePart;
	private int regionBaselineMotionIndex = -1;
	private bool regionBoxDragging;

	private void ClearRegionBaseline()
	{
		regionBaselineClip = null;
		regionBaselineTextures = null;
		regionBaselinePart = null;
		regionBaselineMotionIndex = -1;
	}
	private Point regionBoxStart;
	private Rectangle? regionMarquee;

	private bool IsRegionPickingActive =>
		clip is not null && regionSelection is not null && (PickModeBtn.IsChecked == true || BoxModeBtn.IsChecked == true);

	private void EnsureRegionMarksAttached()
	{
		if (!Before.Children.Contains(regionMarksVisual))
			Before.Children.Add(regionMarksVisual);
	}

	private void InitRegionSelectionForCurrentClip(IasPhysicsScene? scene)
	{
		regionSelection = null;
		selectedTriangles.Clear();
		ClearRegionMarks();

		if (scene is null)
		{
			pendingRegions.Clear();
			regionSourceModelPath = null;
			ClearRegionBaseline();
			UpdateRegionControls();
			return;
		}

		EnsureRegionMarksAttached();

		// Switching to a non-candidate package clears any active baseline comparison;
		// regionSourceModelPath is now set only by export auto-load or explicit user selection.
		if (currentIasPackage is { } pkg && !string.Equals(pkg.SourcePath, regionCandidateZip, StringComparison.OrdinalIgnoreCase))
		{
			ClearRegionBaseline();
		}

		_ = BuildRegionSelectionAsync(scene);
	}

	private async Task BuildRegionSelectionAsync(IasPhysicsScene scene)
	{
		try
		{
			var built = await Task.Run(() => new IasPhysicsSelection(scene.Model, lifetime.Token), lifetime.Token);
			if (clip != scene) return;
			regionSelection = built;
			UpdateViewportLabelsForCurrentClip(scene);
			UpdateRegionControls();
		}
		catch (OperationCanceledException) { }
		catch (Exception ex)
		{
			vm.AppendLog($"[提示] 初始化圈选网格失败：{ex.Message}");
			regionSelection = null;
			UpdateRegionControls();
		}
	}

	private void UpdateRegionControls()
	{
		bool hasClip = clip is not null && regionSelection is not null;
		bool busy = physicsPending is not null || vm.IsBusy;
		bool editable = hasClip && !busy;

		PickModeBtn.IsEnabled = editable;
		BoxModeBtn.IsEnabled = editable;
		ClearPickBtn.IsEnabled = editable && selectedTriangles.Count > 0;
		RegionKindBox.IsEnabled = editable;
		RegionFirmnessBox.IsEnabled = editable;
		AddRegionBtn.IsEnabled = editable && selectedTriangles.Count > 0;
		ResetRegionsBtn.IsEnabled = editable && pendingRegions.Count > 0;
		RegenRegionsBtn.IsEnabled = editable && pendingRegions.Count > 0;

		bool hasCandidate = !string.IsNullOrWhiteSpace(regionCandidateZip) && File.Exists(regionCandidateZip);
		ExportRegionsBtn.Visibility = hasCandidate ? Visibility.Visible : Visibility.Collapsed;
		DiscardRegionsBtn.Visibility = hasCandidate ? Visibility.Visible : Visibility.Collapsed;

		if (!hasClip)
		{
			RegionStatusText.Text = "打开 IAS 包后可圈选布料调整物理（需原始模型重生成）";
		}
		else if (hasCandidate)
		{
			RegionStatusText.Text = $"预览候选包中（{pendingRegions.Count} 处修改）· 满意可点「导出成品」，或点「放弃预览」回到原包";
		}
		else if (selectedTriangles.Count > 0)
		{
			RegionStatusText.Text = $"已选 {selectedTriangles.Count} 个面 · 待生成 {pendingRegions.Count} 处修改 · 选类型后点「加入修改」";
		}
		else if (pendingRegions.Count > 0)
		{
			RegionStatusText.Text = $"已有 {pendingRegions.Count} 处物理修改 · 点击「生成预览」重算并对比播放";
		}
		else if (IsPmxSourceCandidate(regionSourceModelPath))
		{
			RegionStatusText.Text = $"请在左侧「绑定姿势」视口点选或框选布料 · 已关联源模型：{System.IO.Path.GetFileName(regionSourceModelPath)}";
		}
		else
		{
			RegionStatusText.Text = "请在左侧「绑定姿势」视口点选或框选布料 · 生成预览时将提示选择原始模型";
		}
	}

	private void OnViewportModeChanged(object sender, RoutedEventArgs e)
	{
		if (SelectionCanvas is null) return;
		if (TurnModeBtn?.IsChecked == true)
		{
			ClearMarquee();
			regionBoxDragging = false;
			Stage.Cursor = Cursors.Arrow;
		}
		else if (PickModeBtn?.IsChecked == true || BoxModeBtn?.IsChecked == true)
		{
			Stage.Cursor = Cursors.Cross;
		}
		if (clip is not null)
			UpdateViewportLabelsForCurrentClip(clip);
	}

	private void UpdateViewportLabelsForCurrentClip(IasPhysicsScene current)
	{
		bool hasRegionBaseline = regionBaselineClip is not null && !ReferenceEquals(regionBaselineClip, current);
		LeftLabel.Text = hasRegionBaseline
			? "原来"
			: current.HasComparison
				? "原版回放"
				: current.HasWalkReference
					? "步行参考"
					: "绑定姿势";
		if (regionSelection is not null && (PickModeBtn?.IsChecked == true || BoxModeBtn?.IsChecked == true))
			LeftLabel.Text += " · 在这里选区域";
		RightLabel.Text = hasRegionBaseline
			? "调整后"
			: current.PreviewOnlyReason != null
				? "补链试算 · 只读"
				: current.Improved
					? "候选回放"
					: "物理回放";
	}

	private void OnClearRegionPickClick(object sender, RoutedEventArgs e)
	{
		selectedTriangles.Clear();
		ClearRegionMarks();
		UpdateRegionControls();
	}

	private void OnAddRegionClick(object sender, RoutedEventArgs e)
	{
		if (regionSelection is null || selectedTriangles.Count == 0) return;

		var kindTag = (RegionKindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Skirt";
		var firmTag = (RegionFirmnessBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Standard";
		var kind = Enum.TryParse<IasPhysicsKind>(kindTag, out var k) ? k : IasPhysicsKind.Skirt;
		var firmness = Enum.TryParse<IasPhysicsFirmness>(firmTag, out var f) ? f : IasPhysicsFirmness.Standard;

		try
		{
			var region = regionSelection.ToRegion(selectedTriangles, kind, firmness);
			// Picking the same cloth again replaces the previous rule for it.
			pendingRegions.RemoveAll(existing => region.Covers(existing));
			pendingRegions.Add(region);
			selectedTriangles.Clear();
			ClearRegionMarks();
			vm.AppendLog($"已加入物理修改：{KindDisplayName(kind)} / {FirmnessDisplayName(firmness)}（当前共 {pendingRegions.Count} 处）");
			UpdateRegionControls();
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, ex.Message, "无法加入物理修改", MessageBoxButton.OK, MessageBoxImage.Warning);
		}
	}

	private void OnResetRegionsClick(object sender, RoutedEventArgs e)
	{
		pendingRegions.Clear();
		selectedTriangles.Clear();
		ClearRegionMarks();
		UpdateRegionControls();
	}

	private bool TryHandleRegionStageDown(MouseButtonEventArgs e)
	{
		if (!IsRegionPickingActive || e.ChangedButton != MouseButton.Left)
			return false;

		var point = e.GetPosition(Before);
		if (point.X < 0 || point.Y < 0 || point.X > Before.ActualWidth || point.Y > Before.ActualHeight)
			return false;

		if (PickModeBtn.IsChecked == true)
		{
			HandleSingleRegionPick(point);
			e.Handled = true;
			return true;
		}

		if (BoxModeBtn.IsChecked == true)
		{
			regionBoxDragging = true;
			regionBoxStart = e.GetPosition(SelectionCanvas);
			Stage.CaptureMouse();
			DrawMarquee(regionBoxStart, regionBoxStart);
			e.Handled = true;
			return true;
		}

		return false;
	}

	private bool TryHandleRegionStageMove(MouseEventArgs e)
	{
		if (!regionBoxDragging) return false;
		DrawMarquee(regionBoxStart, e.GetPosition(SelectionCanvas));
		return true;
	}

	private bool TryHandleRegionStageUp(MouseButtonEventArgs e)
	{
		if (!regionBoxDragging || e.ChangedButton != MouseButton.Left) return false;
		regionBoxDragging = false;
		Stage.ReleaseMouseCapture();

		var endOnCanvas = e.GetPosition(SelectionCanvas);
		ClearMarquee();

		var p0 = SelectionCanvas.TranslatePoint(regionBoxStart, Before);
		var p1 = SelectionCanvas.TranslatePoint(endOnCanvas, Before);
		var x0 = Math.Min(p0.X, p1.X);
		var y0 = Math.Min(p0.Y, p1.Y);
		var x1 = Math.Max(p0.X, p1.X);
		var y1 = Math.Max(p0.Y, p1.Y);

		if (x1 - x0 < 6 || y1 - y0 < 6)
			HandleSingleRegionPick(p1);
		else
			HandleBoxRegionPick(x0, y0, x1, y1);

		return true;
	}

	private void DrawMarquee(Point a, Point b)
	{
		if (regionMarquee is null)
		{
			regionMarquee = new Rectangle
			{
				Stroke = new SolidColorBrush(Color.FromRgb(116, 227, 208)),
				StrokeThickness = 1.5,
				StrokeDashArray = [4, 2],
				Fill = new SolidColorBrush(Color.FromArgb(42, 116, 227, 208))
			};
			SelectionCanvas.Children.Add(regionMarquee);
		}
		var x = Math.Min(a.X, b.X);
		var y = Math.Min(a.Y, b.Y);
		Canvas.SetLeft(regionMarquee, x);
		Canvas.SetTop(regionMarquee, y);
		regionMarquee.Width = Math.Max(1, Math.Abs(b.X - a.X));
		regionMarquee.Height = Math.Max(1, Math.Abs(b.Y - a.Y));
	}

	private void ClearMarquee()
	{
		if (regionMarquee is not null)
		{
			SelectionCanvas.Children.Remove(regionMarquee);
			regionMarquee = null;
		}
	}

	private Func<Vec3, (double X, double Y, double Depth)>? BuildOrthographicProjector()
	{
		var width = Before.ActualWidth;
		var height = Before.ActualHeight;
		if (width < 4 || height < 4) return null;

		var look = camera.LookDirection;
		look.Normalize();
		var right = Vector3D.CrossProduct(look, camera.UpDirection);
		if (right.Length < 1e-9) return null;
		right.Normalize();
		var up = Vector3D.CrossProduct(right, look);
		up.Normalize();

		var viewW = camera.Width;
		var viewH = viewW * (height / width);
		var origin = camera.Position;

		return v =>
		{
			var delta = new Vector3D(v.X - origin.X, v.Y - origin.Y, v.Z - origin.Z);
			var cx = Vector3D.DotProduct(delta, right);
			var cy = Vector3D.DotProduct(delta, up);
			var cz = Vector3D.DotProduct(delta, look);
			return ((cx / viewW + 0.5) * width, (0.5 - cy / viewH) * height, cz);
		};
	}

	private void HandleSingleRegionPick(Point point)
	{
		if (clip is null || regionSelection is null) return;
		var projector = BuildOrthographicProjector();
		if (projector is null) return;

		int w = Math.Max(16, (int)Math.Round(Before.ActualWidth));
		int h = Math.Max(16, (int)Math.Round(Before.ActualHeight));
		var view = regionSelection.Rasterize(clip.Model, w, h, projector, CancellationToken.None);
		int px = Math.Clamp((int)Math.Round(point.X), 0, w - 1);
		int py = Math.Clamp((int)Math.Round(point.Y), 0, h - 1);
		int tri = view[py * w + px];
		if (tri < 0) return;

		if (regionSelection.IsBody(tri))
		{
			RegionStatusText.Text = "点到了身体/脸部皮肤（已自动跳过），请点在裙子、头发、飘带或披风上。";
			return;
		}

		var piece = regionSelection.PieceOf(tri);
		var faces = regionSelection.Faces(piece);
		bool toggleOff = faces.All(selectedTriangles.Contains);
		foreach (var t in faces)
		{
			if (toggleOff) selectedTriangles.Remove(t);
			else selectedTriangles.Add(t);
		}
		RenderRegionMarks();
		UpdateRegionControls();
	}

	private void HandleBoxRegionPick(double x0, double y0, double x1, double y1)
	{
		if (clip is null || regionSelection is null) return;
		var projector = BuildOrthographicProjector();
		if (projector is null) return;

		int w = Math.Max(16, (int)Math.Round(Before.ActualWidth));
		int h = Math.Max(16, (int)Math.Round(Before.ActualHeight));
		var view = regionSelection.Rasterize(clip.Model, w, h, projector, CancellationToken.None);
		var picked = regionSelection.Box(clip.Model, view, w, h, projector, (x0, y0, x1, y1), out bool touchedBody);
		if (picked.Count == 0)
		{
			RegionStatusText.Text = touchedBody
				? "框选内只有身体皮肤（已自动跳过），请框选布料/头发/飘带区域。"
				: "框选范围内没有选中可调布料。";
			return;
		}
		selectedTriangles.UnionWith(picked);
		RenderRegionMarks();
		UpdateRegionControls();
	}

	private void RenderRegionMarks()
	{
		ClearRegionMarks();
		if (clip is null || regionSelection is null || selectedTriangles.Count == 0) return;
		EnsureRegionMarksAttached();

		var group = new Model3DGroup();
		var highlightMaterial = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(190, 255, 196, 61)));
		var backMaterial = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(150, 255, 150, 40)));

		foreach (var (meshIdx, indices) in regionSelection.Group(selectedTriangles))
		{
			var mesh = clip.Model.Meshes[meshIdx];
			var geo = new MeshGeometry3D();
			var remap = new Dictionary<int, int>();
			foreach (var vi in indices)
			{
				if (!remap.TryGetValue(vi, out var local))
				{
					local = geo.Positions.Count;
					remap[vi] = local;
					var p = mesh.Points[vi];
					geo.Positions.Add(new Point3D(p.X, p.Y, p.Z));
				}
				geo.TriangleIndices.Add(local);
			}
			geo.Freeze();
			group.Children.Add(new GeometryModel3D(geo, highlightMaterial) { BackMaterial = backMaterial });
		}
		group.Freeze();
		regionMarksVisual.Content = group;
	}

	private void ClearRegionMarks()
	{
		regionMarksVisual.Content = null;
	}

	private async void OnRegenerateRegionsClick(object sender, RoutedEventArgs e)
	{
		if (pendingRegions.Count == 0 || vm.IsBusy || physicsPending is not null) return;

		if (!GameDataWorkspace.IsValidGameDataDirectory(vm.GameDataDirectory))
		{
			MessageBox.Show(this, "请先选择有效的 Helldivers 2\\data 目录。", "缺少游戏目录", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		var sourcePath = regionSourceModelPath;
		if (string.IsNullOrWhiteSpace(sourcePath) || (!File.Exists(sourcePath) && !Directory.Exists(sourcePath)))
		{
			var dlg = new Microsoft.Win32.OpenFileDialog
			{
				Title = "选择该角色对应的原始模型（PMX / GLB / FBX / VRM / UnityPackage 或压缩包）",
				Filter = "支持的源模型 (*.pmx;*.blend;*.glb;*.fbx;*.vrm;*.unitypackage;*.zip;*.rar;*.7z)|*.pmx;*.blend;*.glb;*.fbx;*.vrm;*.unitypackage;*.zip;*.rar;*.7z|所有文件 (*.*)|*.*"
			};
			if (dlg.ShowDialog(this) != true)
				return;
			sourcePath = dlg.FileName;
			regionSourceModelPath = sourcePath;
		}

		var originalZip = currentIasPackage?.SourcePath;
		if (string.IsNullOrWhiteSpace(regionOriginalZipPath) && !string.Equals(originalZip, regionCandidateZip, StringComparison.OrdinalIgnoreCase))
			regionOriginalZipPath = originalZip;

		StopPlayback();
		var tempOut = System.IO.Path.Combine(PortablePaths.TempRoot, $"region_candidate_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
		Directory.CreateDirectory(tempOut);

		activeExportCts = new CancellationTokenSource();
		vm.IsBusy = true;
		vm.CanCancelExport = true;
		PhysicsLoadingBox.Visibility = Visibility.Visible;
		PhysicsActivity.Visibility = Visibility.Visible;
		PhysicsLoadingMessage.Text = $"正在按 {pendingRegions.Count} 处选区重新生成候选物理包...";
		UpdateRegionControls();

		try
		{
			var progress = new Progress<string>(msg =>
			{
				vm.AppendLog(msg);
				ScrollLogToEnd();
			});

			var baseName = !string.IsNullOrWhiteSpace(vm.ModName)
				? vm.ModName
				: ExportNameFormatter.GetOriginalSourceName(sourcePath);

			var options = BuildIasExportOptions(
				sourcePath,
				tempOut,
				baseName,
				vm.SelectedModelStem,
				vm.ExtraMaterialVpks.ToArray(),
				withIasPhysics: true,
				physicsRegions: pendingRegions.ToArray());

			var result = await iasExportService.ExportAsync(options, progress, activeExportCts.Token);
			foreach (var w in result.Warnings) vm.AppendLog($"[警告] {w}");
			foreach (var err in result.Errors) vm.AppendLog($"[错误] {err}");

			var candidateZip = result.SinglePatchZip ?? result.MainModZip;
			if (!result.IsSuccess || string.IsNullOrWhiteSpace(candidateZip) || !File.Exists(candidateZip))
			{
				MessageBox.Show(this, "选区物理候选包生成失败，请查看底部日志。", "生成失败", MessageBoxButton.OK, MessageBoxImage.Error);
				return;
			}

			if (regionBaselineClip is null && clip is not null && !string.Equals(currentIasPackage?.SourcePath, regionCandidateZip, StringComparison.OrdinalIgnoreCase))
			{
				regionBaselineClip = clip;
				regionBaselineTextures = textures;
				regionBaselinePart = clip.Subject;
				regionBaselineMotionIndex = Math.Max(0, Motion.SelectedIndex);
			}
			var oldStageDir = regionCandidateStageDir;
			regionCandidateZip = candidateZip;
			regionCandidateStageDir = tempOut;
			if (!string.IsNullOrWhiteSpace(oldStageDir)
				&& !string.Equals(oldStageDir, tempOut, StringComparison.OrdinalIgnoreCase)
				&& Directory.Exists(oldStageDir))
			{
				try { Directory.Delete(oldStageDir, recursive: true); } catch { }
			}
			vm.AppendLog($"选区物理候选包已生成：{candidateZip}");
			await LoadIasPhysicsPackageAsync(candidateZip, keepRegionSource: true);
		}
		catch (OperationCanceledException)
		{
			vm.AppendLog("已取消选区物理预览生成。");
		}
		catch (Exception ex)
		{
			vm.AppendLog($"选区物理预览生成失败：{ex.Message}");
			MessageBox.Show(this, ex.Message, "生成失败", MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			activeExportCts?.Dispose();
			activeExportCts = null;
			vm.IsBusy = false;
			vm.CanCancelExport = false;
			PhysicsLoadingBox.Visibility = Visibility.Collapsed;
			UpdateRegionControls();
			ScrollLogToEnd();
		}
	}

	private void OnExportRegionCandidateClick(object sender, RoutedEventArgs e)
	{
		if (string.IsNullOrWhiteSpace(regionCandidateZip) || !File.Exists(regionCandidateZip))
			return;

		var dlg = new Microsoft.Win32.SaveFileDialog
		{
			Title = "导出选区物理调整后的 IAS 2.0 包",
			Filter = "ZIP 压缩包 (*.zip)|*.zip",
			DefaultExt = ".zip",
			FileName = System.IO.Path.GetFileName(regionCandidateZip),
			InitialDirectory = Directory.Exists(vm.IasOutputDirectory) ? vm.IasOutputDirectory : null
		};
		if (dlg.ShowDialog(this) != true)
			return;

		try
		{
			File.Copy(regionCandidateZip, dlg.FileName, overwrite: true);
			vm.AppendLog($"已导出选区物理成品：{dlg.FileName}");
			SetBottomStatusText($"✓ 已导出选区物理成品：{System.IO.Path.GetFileName(dlg.FileName)}", dlg.FileName);
			var stageToClean = regionCandidateStageDir;
			regionOriginalZipPath = dlg.FileName;
			regionCandidateZip = null;
			regionCandidateStageDir = null;
			ClearRegionBaseline();
			if (clip is not null)
				UpdateViewportLabelsForCurrentClip(clip);
			UpdateRegionControls();
			if (!string.IsNullOrWhiteSpace(stageToClean) && Directory.Exists(stageToClean))
			{
				try { Directory.Delete(stageToClean, recursive: true); } catch { }
			}
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private async void OnDiscardRegionCandidateClick(object sender, RoutedEventArgs e)
	{
		var backTo = regionOriginalZipPath;
		var stageToClean = regionCandidateStageDir;
		regionCandidateZip = null;
		regionCandidateStageDir = null;
		ClearRegionBaseline();
		UpdateRegionControls();
		if (!string.IsNullOrWhiteSpace(backTo) && File.Exists(backTo))
		{
			await LoadIasPhysicsPackageAsync(backTo, keepRegionSource: true);
		}
		if (!string.IsNullOrWhiteSpace(stageToClean) && Directory.Exists(stageToClean))
		{
			try { Directory.Delete(stageToClean, recursive: true); } catch { }
		}
	}

	private static bool IsPmxSourceCandidate(string? path)
	{
		if (string.IsNullOrWhiteSpace(path)) return false;
		if (Directory.Exists(path))
			return PmxLooseSourceStaging.DirectoryContainsLoosePmx(path);
		if (!File.Exists(path)) return false;
		var ext = System.IO.Path.GetExtension(path);
		if (ext.Equals(".vpk", StringComparison.OrdinalIgnoreCase)
			|| ext.Equals(".gma", StringComparison.OrdinalIgnoreCase))
			return false;
		if (ext.Equals(".pmx", StringComparison.OrdinalIgnoreCase)
			|| ext.Equals(".glb", StringComparison.OrdinalIgnoreCase)
			|| ext.Equals(".fbx", StringComparison.OrdinalIgnoreCase)
			|| ext.Equals(".vrm", StringComparison.OrdinalIgnoreCase)
			|| ext.Equals(".unitypackage", StringComparison.OrdinalIgnoreCase)
			|| ext.Equals(".blend", StringComparison.OrdinalIgnoreCase))
			return true;
		if (ExternalArchiveStaging.IsExternalArchive(path))
		{
			try
			{
				var extracted = ExternalArchiveStaging.EnsureExtractedDirectory(path);
				return PmxLooseSourceStaging.DirectoryContainsLoosePmx(extracted)
					|| Directory.EnumerateFiles(extracted, "*.*", SearchOption.AllDirectories)
						.Any(f => System.IO.Path.GetExtension(f).ToLowerInvariant() is ".blend" or ".glb" or ".fbx" or ".vrm" or ".unitypackage");
			}
			catch
			{
				return false;
			}
		}
		try
		{
			var fmt = SourceAssetArchive.DescribeSourceFormat(path);
			return fmt.Contains("PMX", StringComparison.OrdinalIgnoreCase)
				|| fmt.Contains("GLB", StringComparison.OrdinalIgnoreCase)
				|| fmt.Contains("FBX", StringComparison.OrdinalIgnoreCase)
				|| fmt.Contains("VRM", StringComparison.OrdinalIgnoreCase)
				|| fmt.Contains("VRChat", StringComparison.OrdinalIgnoreCase)
				|| fmt.Contains("Unity", StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private static string KindDisplayName(IasPhysicsKind kind) => kind switch
	{
		IasPhysicsKind.Skirt => "裙子",
		IasPhysicsKind.Hair => "头发",
		IasPhysicsKind.Ribbon => "飘带",
		IasPhysicsKind.Sleeve => "袖子",
		IasPhysicsKind.Cape => "披风",
		IasPhysicsKind.Ornament => "挂件",
		_ => "去掉物理"
	};

	private static string FirmnessDisplayName(IasPhysicsFirmness firmness) => firmness switch
	{
		IasPhysicsFirmness.Softer => "更软",
		IasPhysicsFirmness.Stiffer => "更硬",
		_ => "标准"
	};
}
