using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HD2ModelStudio.App.Rendering;
using HD2ModelStudio.App.ViewModels;
using HD2ModelStudio.App.Views;
using HD2ModelStudio.Core;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;
using Microsoft.Win32;
using TextureSet = HD2ModelStudio.App.Rendering.IasPreviewMaterials.TextureSet;

namespace HD2ModelStudio.App;

public partial class MainWindow : Window
{
	private readonly StudioSettings settings;
	private readonly MainViewModel vm = new();
	private readonly OrdinaryModExportService ordinaryExportService = new();
	private readonly IasModExportService iasExportService = new();
	private readonly BatchExportService batchExportService = new();
	private readonly IasPreviewService iasPreviewService = new();
	private readonly PortableRuntimeManager runtimeManager = new();

	// ===== 1:1 原版 IasPhysicsPreviewDialog 3D 视口状态 =====
	private readonly ModelVisual3D leftVisual = new();
	private readonly ModelVisual3D rightVisual = new();
	private readonly OrthographicCamera camera = new();
	private readonly DispatcherTimer playTimer = new();
	private readonly Stopwatch clock = new();
	private readonly CancellationTokenSource lifetime = new();
	private static readonly ConditionalWeakTable<float[], PointCollection> Heat = new();

	private CancellationTokenSource? physicsPending;
	private CancellationTokenSource? textureJob;
	private CancellationTokenSource? activeExportCts;

	private LoadedIasPhysicsPackage? currentIasPackage;
	private IasPhysicsScene? clip;
	private IasPhysicsScene? lastBind;
	private TextureSet? textures;
	private IasPreviewPart? textureSubject;
	private int displayRevision;
	private int lastDisplay = -1;
	private Point drag;
	private bool stagePanning;
	private Vector pan;
	private Vec3? detailCenter;
	private int? focusEdge;
	private IasSkinStep? stepMarker;
	private bool centerOnStep;
	private double yaw = Math.PI - 0.32;
	private double pitch = 0.08;
	private double scale = 0.78;
	private bool drawing;
	private double startFrame;
	private double playbackRate = 1.0;
	private bool suppressSelectionEvent;

	private sealed record Rendered(
		Model3D Model,
		IReadOnlyList<IasPhysicsLine> Lines,
		IasContactFrame? Frame,
		IasFitModel Pose,
		IasPhysicsLine? Step = null);

	private string? lastBatchOutputDir;

	public MainWindow(StudioSettings settings)
	{
		InitializeComponent();
		this.settings = settings;
		DataContext = vm;

		Before.Camera = After.Camera = camera;
		Before.Children.Add(leftVisual);
		After.Children.Add(rightVisual);
		Before.SizeChanged += (_, _) => UpdateCamera();

		vm.PackageAsZip = settings.ExportAsZipByDefault;
		vm.HeadScale = settings.HeadScale;
		vm.IrisScale = settings.IrisScale;
		HD2SourceModel.BlenderLocator.ConfiguredPath = settings.CustomBlenderPath;
		var ver = typeof(MainWindow).Assembly.GetName().Version;
		if (ver is not null)
			HeaderVersionText.Text = $"v{ver.Major}.{ver.Minor}.{ver.Build}";

		var legacyBase = string.IsNullOrWhiteSpace(settings.LastOutputDirectory) ? null : settings.LastOutputDirectory;
		var rawOrd = !string.IsNullOrWhiteSpace(settings.LastOrdinaryOutputDirectory)
			? settings.LastOrdinaryOutputDirectory
			: (legacyBase is not null ? Path.Combine(legacyBase, "ordinary") : null);
		var rawIas = !string.IsNullOrWhiteSpace(settings.LastIasOutputDirectory)
			? settings.LastIasOutputDirectory
			: (legacyBase is not null ? Path.Combine(legacyBase, "ias") : null);
		vm.OrdinaryOutputDirectory = StudioSettings.ResolvePortableExportDirectory(rawOrd, PortablePaths.OrdinaryExportsRoot);
		vm.IasOutputDirectory = StudioSettings.ResolvePortableExportDirectory(rawIas, PortablePaths.IasExportsRoot);

		playTimer.Tick += OnPlayTimerTick;
		Loaded += OnWindowLoaded;
		Closed += (_, _) =>
		{
			playTimer.Stop();
			playTimer.Tick -= OnPlayTimerTick;
			physicsPending?.Cancel();
			textureJob?.Cancel();
			activeExportCts?.Cancel();
			lifetime.Cancel();
			lifetime.Dispose();
			SessionExportRecord.CleanupAllSessionBackups();
		};
	}

	private async void OnWindowLoaded(object sender, RoutedEventArgs e)
	{
		_ = Task.Run(PortablePaths.CleanupTempDirectory);

		var gameData = settings.GameDataDirectory;
		if (!GameDataWorkspace.IsValidGameDataDirectory(gameData))
			gameData = GameDataWorkspace.TryAutoDetectGameDataDirectory();

		var runtimeTask = RefreshRuntimeSummaryAsync(refresh: false, refreshIasTargets: false);
		Task catalogTask;
		if (!string.IsNullOrWhiteSpace(gameData))
		{
			vm.GameDataDirectory = gameData;
			catalogTask = LoadGameDataCatalogAsync(gameData, refreshIasTargets: false);
		}
		else
		{
			vm.AppendLog("未检测到 Helldivers 2\\data 目录，请在顶部选择。");
			catalogTask = Task.CompletedTask;
		}

		await Task.WhenAll(catalogTask, runtimeTask);
		await RefreshIasBaseTargetsAsync();
	}

	private async Task LoadGameDataCatalogAsync(string gameDataDirectory, bool refreshIasTargets = true)
	{
		if (!GameDataWorkspace.IsValidGameDataDirectory(gameDataDirectory))
		{
			vm.GameDataStatus = "无效的 data 目录";
			vm.AppendLog($"目录无效：{gameDataDirectory}");
			return;
		}

		vm.IsBusy = true;
		try
		{
			var workspace = new GameDataWorkspace(gameDataDirectory);
			await workspace.LoadCatalogAsync(settings.PreferChineseLocalization);

			vm.Workspace = workspace;
			vm.SetCatalog(workspace.ArmorTargets, workspace.HelmetTargets);
			vm.GameDataStatus = $"{workspace.ArmorTargets.Count} 护甲 · {workspace.HelmetTargets.Count} 头盔";
			vm.AppendLog($"已加载护甲表：{workspace.ArmorTargets.Count} 护甲，{workspace.HelmetTargets.Count} 头盔。");

			if (refreshIasTargets)
				await RefreshIasBaseTargetsAsync();

			settings.GameDataDirectory = gameDataDirectory;
			settings.Save();
		}
		catch (Exception ex)
		{
			vm.GameDataStatus = "护甲表加载失败";
			vm.AppendLog($"护甲表加载失败：{ex.Message}");
		}
		finally
		{
			vm.IsBusy = false;
			ScrollLogToEnd();
		}
	}

	// ===== 源模型选择 =====

	private async Task SelectSourceModelAsync(string sourcePath, IReadOnlyList<string>? explicitMaterialVpks = null)
	{
		if (!ModelImportSession.IsSupportedInput(sourcePath))
		{
			MessageBox.Show("不支持的源模型格式。", "无法打开", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		vm.IsBusy = true;
		try
		{
			var fullPath = Path.GetFullPath(sourcePath);
			var (format, stems, displayName, autoMaterials, isEmbedded) = await Task.Run(() =>
			{
				var inspectedPath = ExternalArchiveStaging.IsExternalArchive(fullPath)
					? ExternalArchiveStaging.EnsureExtractedDirectory(fullPath)
					: fullPath;
				var embedded = !Directory.Exists(inspectedPath) && SourceAssetArchive.IsEmbeddedCharacterPath(inspectedPath);
				var fmt = Directory.Exists(inspectedPath)
					? (PmxLooseSourceStaging.DirectoryContainsLoosePmx(inspectedPath) ? "PMX" : "GMod")
					: SourceAssetArchive.DescribeSourceFormat(inspectedPath);
				var list = ModelImportSession.EnumerateAvailableModels(fullPath);
				var name = OrdinaryModExportService.GetOriginalSourceName(fullPath);
				var mats = embedded || ExternalArchiveStaging.IsExternalArchive(fullPath)
					? Array.Empty<string>()
					: (explicitMaterialVpks is { Count: > 0 } ? explicitMaterialVpks.ToArray() : SourceMaterialAutoDetector.DetectCompanionMaterialVpks(fullPath).ToArray());
				return (fmt, list, name, mats, embedded);
			});

			vm.CurrentSourcePath = fullPath;
			vm.CurrentSourceFormat = format;
			vm.ModName = displayName;
			vm.ModelHeader = $"{displayName} ({format})";
			vm.ModelStats = $"{stems.Count} 个角色入口";

			vm.AvailableModelStems.Clear();
			foreach (var stem in stems)
				vm.AvailableModelStems.Add(stem);
			vm.SelectedModelStem = stems.FirstOrDefault();

			if (isEmbedded)
			{
				if (vm.ExtraMaterialVpks.Count > 0)
				{
					vm.ExtraMaterialVpks.Clear();
					vm.AppendLog("当前模型自带贴图，已自动清空残留的附属材质 VPK。");
				}
			}
			else
			{
				vm.ExtraMaterialVpks.Clear();
				foreach (var mat in autoMaterials)
					vm.ExtraMaterialVpks.Add(mat);
				if (autoMaterials.Length > 0)
					vm.AppendLog($"已自动识别并关联 {autoMaterials.Length} 个附属材质包。");
			}

			vm.AppendLog($"已加载源模型：{displayName} [{format}]");

			settings.LastModelDirectory = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
			settings.Save();
		}
		catch (Exception ex)
		{
			vm.AppendLog($"读取失败：{ex.Message}");
			MessageBox.Show(ex.Message, "读取失败", MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			vm.IsBusy = false;
			ScrollLogToEnd();
		}
	}

	// ===== 1:1 原版 IasPhysicsPreviewDialog 逻辑 =====

	private async Task LoadIasPhysicsPackageAsync(
		string iasInputPath,
		bool keepRegionSource = false,
		string? bindRegionSourcePath = null)
	{
		if (!string.IsNullOrWhiteSpace(bindRegionSourcePath))
		{
			ClearRegionBaseline();
			regionCandidateZip = null;
			regionSourceModelPath = IsPmxSourceCandidate(bindRegionSourcePath)
				? bindRegionSourcePath
				: null;
		}
		else if (!keepRegionSource)
		{
			ClearRegionBaseline();
			regionCandidateZip = null;
			regionSourceModelPath = null;
		}
		StopPlayback();
		physicsPending?.Cancel();
		ClearTextures();
		clip = null;
		lastBind = null;
		leftVisual.Content = rightVisual.Content = null;
		LeftOverlay.Clear();
		RightOverlay.Clear();
		SetPhysicsControlsEnabled(false);

		IasEmptyOverlay.Visibility = Visibility.Collapsed;
		PhysicsLoadingBox.Visibility = Visibility.Visible;
		PhysicsActivity.Visibility = Visibility.Visible;
		PhysicsLoadingMessage.Text = "正在读取 IAS 分件...";

		var token = lifetime.Token;
		try
		{
			var gameData = GameDataWorkspace.IsValidGameDataDirectory(vm.GameDataDirectory)
				? vm.GameDataDirectory
				: null;

			var pkg = await iasPreviewService.ReadPhysicsPartsAsync(iasInputPath, gameData, token);
			if (token.IsCancellationRequested) return;

			currentIasPackage = pkg;
			suppressSelectionEvent = true;
			try
			{
				Parts.ItemsSource = pkg.Parts;
				Parts.SelectedIndex = 0;
				Parts.IsEnabled = true;
				Motion.IsEnabled = true;
				RetestBtn.IsEnabled = true;
				ResetViewBtn.IsEnabled = true;
				ModelEditorBtn.IsEnabled = true;
			}
			finally
			{
				suppressSelectionEvent = false;
			}

			vm.AppendLog($"已加载 IAS 包：{pkg.DisplayName}（{pkg.Parts.Count} 个分件）");
			await RunPhysicsTestAsync();
		}
		catch (Exception ex) when (!token.IsCancellationRequested)
		{
			PhysicsActivity.Visibility = Visibility.Collapsed;
			PhysicsLoadingMessage.Text = ex.Message;
			vm.AppendLog($"IAS 预览加载失败：{ex.Message}");
		}
		catch (OperationCanceledException)
		{
		}
		finally
		{
			ScrollLogToEnd();
		}
	}

	private async Task RunPhysicsTestAsync(bool optimize = false)
	{
		if (Parts.SelectedItem is not IasPreviewPart part || lifetime.IsCancellationRequested)
			return;

		StopPlayback();
		physicsPending?.Cancel();
		using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
		physicsPending = work;
		var ct = work.Token;

		var sameSubject = clip?.Subject == part;
		if (textureSubject != part) ClearTextures();

		focusEdge = null;
		stepMarker = null;
		clip = null;
		lastBind = null;
		leftVisual.Content = rightVisual.Content = null;
		LeftOverlay.Clear();
		RightOverlay.Clear();
		SetPhysicsControlsEnabled(false);

		PhysicsLoadingBox.Visibility = Visibility.Visible;
		PhysicsActivity.Visibility = Visibility.Visible;
		PhysicsLoadingMessage.Text = optimize ? "正在自动优化物理参数..." : "正在计算物理动作...";
		CancelPhysicsBtn.Visibility = Visibility.Visible;
		Metrics.Text = TimeLabel.Text = LeftContact.Text = RightContact.Text = "";
		Timeline.Value = 0;

		try
		{
			IasPreviewPython.CustomRoot = PortablePaths.PythonRoot;
			var gameZip = PortableRuntimeManager.ResolveGamePackageZip(settings.CustomGeneratorDirectory);
			if (string.IsNullOrWhiteSpace(gameZip) || !File.Exists(gameZip))
				throw new FileNotFoundException("缺少 IAS 官方引导包 Assets/Patch/Game.zip，请在右上角「依赖管理」下载 IAS Generator。");

			var motionIndex = Math.Max(0, Motion.SelectedIndex);
			var gameData = GameDataWorkspace.IsValidGameDataDirectory(vm.GameDataDirectory)
				? vm.GameDataDirectory
				: null;

			var progress = new Progress<string>(text =>
			{
				if (physicsPending == work && !ct.IsCancellationRequested)
					PhysicsLoadingMessage.Text = text;
			});

			var fill = optimize && FillMissingChains.IsChecked == true;
			var result = await Task.Run(
				() => IasStandardConverter.TestPhysicsAsync(
					part,
					motionIndex,
					gameZip,
					ct,
					optimize: optimize,
					fill: fill,
					gameData: gameData,
					progress: progress),
				ct);

			ct.ThrowIfCancellationRequested();
			if (physicsPending != work) return;

			// Keep the left-side baseline comparison on the exact same motion as the candidate preview.
			if (regionCandidateZip is not null && regionBaselinePart is not null
				&& (regionBaselineClip is null || regionBaselineMotionIndex != motionIndex))
			{
				var baselinePart = regionBaselinePart;
				PhysicsLoadingMessage.Text = "正在同步计算左侧原包动作...";
				var baselineResult = await Task.Run(
					() => IasStandardConverter.TestPhysicsAsync(
						baselinePart,
						motionIndex,
						gameZip,
						ct,
						optimize: false,
						fill: false,
						gameData: gameData,
						progress: progress),
					ct);
				ct.ThrowIfCancellationRequested();
				if (physicsPending != work) return;
				regionBaselineClip = baselineResult;
				regionBaselineMotionIndex = motionIndex;
			}

			clip = result;
			InitRegionSelectionForCurrentClip(result);
			if (sameSubject) UpdateCamera();
			else ResetCamera();

			Timeline.Maximum = Math.Max(0, result.Count - 1);
			playTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.015, result.Interval));

			UpdateViewportLabelsForCurrentClip(result);
			Metrics.Text = $"{currentIasPackage?.DisplayName}  ·  {result.Chains} 条链  ·  {result.Bones} 个骨槽  ·  {result.Colliders} 个碰撞体";
			if (result.Actions > 1)
				Metrics.Text += $"  ·  {result.Rounds} 轮 / {result.Trials} 组试算";
			if (optimize)
			{
				var summary = result.Improved
					? "已找到更优物理候选配置，可点击「另存候选包」导出。"
					: result.PreviewOnlyReason ?? "未找到比原版更优的参数，已保留原版回放。";
				vm.AppendLog($"物理自动优化完成：{summary}");
			}

			PhysicsLoadingBox.Visibility = Visibility.Collapsed;
			SetPhysicsControlsEnabled(true);

			if (textureSubject != part)
				LoadTextures(part, result.Model, gameData);

			DrawFrame();
			StartPlayback();
		}
		catch (Exception ex)
		{
			if (physicsPending == work)
			{
				PhysicsActivity.Visibility = Visibility.Collapsed;
				PhysicsLoadingMessage.Text = ct.IsCancellationRequested ? "已取消" : ex.Message;
				if (!ct.IsCancellationRequested)
					vm.AppendLog($"物理测试失败：{ex.Message}");
			}
		}
		finally
		{
			if (physicsPending == work)
			{
				physicsPending = null;
				CancelPhysicsBtn.Visibility = Visibility.Collapsed;
				Parts.IsEnabled = currentIasPackage is not null;
				Motion.IsEnabled = currentIasPackage is not null;
				RetestBtn.IsEnabled = currentIasPackage is not null;
				ResetViewBtn.IsEnabled = clip is not null;
				FillMissingChains.IsEnabled = currentIasPackage is not null;
				OptimizePhysicsBtn.IsEnabled = currentIasPackage is not null;
				SaveCandidateBtn.IsEnabled = clip?.Improved == true;
				ApplyCandidateBtn.IsEnabled = clip?.Improved == true && currentIasPackage?.IsZipSource == true;
				var hist = currentIasPackage is not null ? iasPreviewService.GetPhysicsHistory(currentIasPackage) : default;
				UndoPhysicsBtn.IsEnabled = hist.CanUndo;
				RestorePhysicsBtn.IsEnabled = hist.CanRestore;
			}
			ScrollLogToEnd();
		}
	}

	private void SetPhysicsControlsEnabled(bool ready)
	{
		Transport.IsEnabled = ready && clip != null;
		DisplayOptions.IsEnabled = ready && clip != null;
		ResetViewBtn.IsEnabled = ready && clip != null;
		ModelEditorBtn.IsEnabled = ready && currentIasPackage != null;
		FillMissingChains.IsEnabled = ready && currentIasPackage != null;
		OptimizePhysicsBtn.IsEnabled = ready && currentIasPackage != null;
		SaveCandidateBtn.IsEnabled = ready && clip?.Improved == true;
		ApplyCandidateBtn.IsEnabled = ready && clip?.Improved == true && currentIasPackage?.IsZipSource == true;
		var hist = ready && currentIasPackage is not null ? iasPreviewService.GetPhysicsHistory(currentIasPackage) : default;
		UndoPhysicsBtn.IsEnabled = ready && hist.CanUndo;
		RestorePhysicsBtn.IsEnabled = ready && hist.CanRestore;
		CrossingPeakBtn.IsEnabled = ready && clip?.CrossingFrame != null;
		StretchPeakBtn.IsEnabled = ready && clip?.StretchFrame != null;
		JumpPeakBtn.IsEnabled = ready && clip?.JumpFrame != null;
		SkinPeakBtn.IsEnabled = ready && clip?.SkinStep is { Mm: >= 0.05 };
	}

	private async void OnOptimizePhysicsClick(object sender, RoutedEventArgs e) =>
		await RunPhysicsTestAsync(optimize: true);

	private void OnCancelPhysicsJobClick(object sender, RoutedEventArgs e) =>
		physicsPending?.Cancel();

	private async void OnApplyPhysicsCandidateClick(object sender, RoutedEventArgs e)
	{
		if (currentIasPackage is not { IsZipSource: true } pkg || clip is not { Improved: true } current || physicsPending != null)
			return;

		if (MessageBox.Show(this,
			$"将这组候选物理参数写回『{Path.GetFileName(pkg.SourcePath)}』？\n写回前会自动在 data\\backups\\ 保留上一步与最原始备份，可随时撤销或恢复。",
			"确认应用候选物理", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
			return;

		await RunPhysicsPackageMutationAsync(
			"正在校验并写回候选物理配置...",
			ct => iasPreviewService.ApplyPhysicsCandidateAsync(pkg, current, ct),
			"已应用候选物理并刷新预览",
			pkg.SourcePath);
	}

	private async void OnUndoPhysicsApplyClick(object sender, RoutedEventArgs e)
	{
		if (currentIasPackage is not { IsZipSource: true } pkg || physicsPending != null)
			return;

		if (MessageBox.Show(this,
			$"撤销上一次应用，恢复『{Path.GetFileName(pkg.SourcePath)}』的上一步物理配置？",
			"确认撤销应用", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
			return;

		await RunPhysicsPackageMutationAsync(
			"正在撤销上一次物理应用...",
			ct => iasPreviewService.UndoPhysicsApplyAsync(pkg, ct),
			"已撤销上一次应用并刷新预览",
			pkg.SourcePath);
	}

	private async void OnRestoreOriginalPhysicsClick(object sender, RoutedEventArgs e)
	{
		if (currentIasPackage is not { IsZipSource: true } pkg || physicsPending != null)
			return;

		if (MessageBox.Show(this,
			$"恢复『{Path.GetFileName(pkg.SourcePath)}』至首次优化前的最原始物理配置？",
			"确认恢复原始物理", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
			return;

		await RunPhysicsPackageMutationAsync(
			"正在恢复最原始物理配置...",
			ct => iasPreviewService.RestoreOriginalPhysicsAsync(pkg, ct),
			"已恢复原始物理并刷新预览",
			pkg.SourcePath);
	}

	private async Task RunPhysicsPackageMutationAsync(
		string loadingText,
		Func<CancellationToken, Task<string>> action,
		string doneLabel,
		string reloadPath)
	{
		StopPlayback();
		using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
		physicsPending = work;
		Parts.IsEnabled = false;
		Motion.IsEnabled = false;
		RetestBtn.IsEnabled = false;
		SetPhysicsControlsEnabled(false);
		CancelPhysicsBtn.Visibility = Visibility.Visible;
		PhysicsLoadingBox.Visibility = Visibility.Visible;
		PhysicsActivity.Visibility = Visibility.Visible;
		PhysicsLoadingMessage.Text = loadingText;

		bool shouldReload = false;
		try
		{
			var updated = await action(work.Token);
			vm.AppendLog($"{doneLabel}：{updated}");
			SetBottomStatusText($"✓ {doneLabel}：{Path.GetFileName(updated)}", updated);
			shouldReload = true;
		}
		catch (OperationCanceledException)
		{
			PhysicsLoadingBox.Visibility = Visibility.Collapsed;
			vm.AppendLog("已取消物理变更操作。");
		}
		catch (Exception ex)
		{
			PhysicsActivity.Visibility = Visibility.Collapsed;
			PhysicsLoadingMessage.Text = ex.Message;
			vm.AppendLog($"物理变更失败：{ex.Message}");
		}
		finally
		{
			if (physicsPending == work)
			{
				physicsPending = null;
				CancelPhysicsBtn.Visibility = Visibility.Collapsed;
				if (!shouldReload)
				{
					Parts.IsEnabled = currentIasPackage is not null;
					Motion.IsEnabled = currentIasPackage is not null;
					RetestBtn.IsEnabled = currentIasPackage is not null;
					SetPhysicsControlsEnabled(true);
				}
			}
			ScrollLogToEnd();
		}

		if (shouldReload)
			await LoadIasPhysicsPackageAsync(reloadPath, keepRegionSource: true);
	}

	private async void OnSavePhysicsCandidateClick(object sender, RoutedEventArgs e)
	{
		if (currentIasPackage is not { } pkg || clip is not { Improved: true } current || physicsPending != null)
			return;

		var baseName = string.IsNullOrWhiteSpace(pkg.DisplayName) ? "IAS" : pkg.DisplayName.Trim();
		var dialog = new Microsoft.Win32.SaveFileDialog
		{
			Title = "另存候选物理包",
			Filter = "ZIP 压缩包 (*.zip)|*.zip",
			DefaultExt = ".zip",
			FileName = $"{baseName}_物理候选_Patch.zip",
			InitialDirectory = Directory.Exists(vm.IasOutputDirectory) ? vm.IasOutputDirectory : null
		};
		if (dialog.ShowDialog(this) != true)
			return;

		StopPlayback();
		using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
		physicsPending = work;
		Parts.IsEnabled = false;
		Motion.IsEnabled = false;
		RetestBtn.IsEnabled = false;
		SetPhysicsControlsEnabled(false);
		CancelPhysicsBtn.Visibility = Visibility.Visible;
		PhysicsLoadingBox.Visibility = Visibility.Visible;
		PhysicsActivity.Visibility = Visibility.Visible;
		PhysicsLoadingMessage.Text = "正在写入候选物理副本并校验压缩包...";

		try
		{
			var saved = await iasPreviewService.SavePhysicsCandidateAsync(pkg, current, dialog.FileName, work.Token);
			PhysicsLoadingBox.Visibility = Visibility.Collapsed;
			vm.AppendLog($"已另存候选物理包：{saved}");
			SetBottomStatusText($"✓ 已另存候选物理包：{Path.GetFileName(saved)}", saved);
		}
		catch (OperationCanceledException)
		{
			PhysicsLoadingBox.Visibility = Visibility.Collapsed;
			vm.AppendLog("已取消另存候选物理包。");
		}
		catch (Exception ex)
		{
			PhysicsActivity.Visibility = Visibility.Collapsed;
			PhysicsLoadingMessage.Text = ex.Message;
			vm.AppendLog($"另存候选物理包失败：{ex.Message}");
		}
		finally
		{
			if (physicsPending == work)
			{
				physicsPending = null;
				CancelPhysicsBtn.Visibility = Visibility.Collapsed;
				Parts.IsEnabled = currentIasPackage is not null;
				Motion.IsEnabled = currentIasPackage is not null;
				RetestBtn.IsEnabled = currentIasPackage is not null;
				SetPhysicsControlsEnabled(true);
			}
			ScrollLogToEnd();
		}
	}

	private void ClearTextures()
	{
		textureJob?.Cancel();
		textureSubject = null;
		textures = null;
		ShowTextures.Content = "底色贴图";
	}

	private async void LoadTextures(IasPreviewPart part, IasFitModel model, string? gameData)
	{
		using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
		textureJob = job;
		textureSubject = part;
		ShowTextures.Content = "底色贴图(读取中)";
		var ct = job.Token;
		try
		{
			var loaded = await Task.Run(async () =>
			{
				var maps = await IasStandardConverter.ReadPreviewTexturesAsync(part, model, gameData, ct);
				AnimeTone? tone = null;
				try { tone = AnimeTone.Read(part, ct); }
				catch { }
				return IasPreviewMaterials.Prepare(maps, tone, part.Hair, ct);
			}, ct);

			if (ct.IsCancellationRequested || textureJob != job) return;
			textures = loaded.Materials.Count == 0 ? null : loaded;
			ShowTextures.Content = textures == null ? "底色贴图(无)" : $"底色贴图({loaded.Materials.Count})";
			displayRevision++;
			DrawFrame();
		}
		catch
		{
			if (ct.IsCancellationRequested || textureJob != job) return;
			ShowTextures.Content = "底色贴图(失败)";
			textureSubject = null;
		}
		finally
		{
			if (textureJob == job) textureJob = null;
		}
	}

	private static Model3DGroup BuildPhysicsModelGroup(
		IasFitModel model,
		bool dynamicView,
		CancellationToken ct,
		IReadOnlyList<float[]>? weights,
		TextureSet? texSet,
		Vector3D direction)
	{
		var group = new Model3DGroup();
		if (weights != null) texSet = null;
		if (texSet != null)
		{
			group.Children.Add(new AmbientLight(Colors.White));
		}
		else
		{
			group.Children.Add(new AmbientLight(Color.FromRgb(94, 105, 122)));
			group.Children.Add(new DirectionalLight(Colors.White, new(0.5, -0.7, -0.8)));
			group.Children.Add(new DirectionalLight(Color.FromRgb(136, 162, 193), new(-0.5, 0.8, -0.25)));
		}

		var material = new DiffuseMaterial(new SolidColorBrush(
			dynamicView ? Color.FromRgb(106, 222, 205) : Color.FromRgb(180, 199, 222)));
		var gradient = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 0), MappingMode = BrushMappingMode.Absolute };
		gradient.GradientStops.Add(new(Color.FromRgb(45, 67, 110), 0));
		gradient.GradientStops.Add(new(Color.FromRgb(54, 214, 200), 0.5));
		gradient.GradientStops.Add(new(Color.FromRgb(255, 211, 88), 1));
		var heatMaterial = new DiffuseMaterial(gradient);

		IasPreviewMaterials.Draw(
			group,
			model,
			weights == null ? material : heatMaterial,
			texSet,
			direction,
			ct,
			weights == null
				? null
				: i => Heat.GetValue(weights[i], channels =>
				{
					var coordinates = new PointCollection(channels.Select(w => new Point(w, 0.5)));
					coordinates.Freeze();
					return coordinates;
				}));
		group.Freeze();
		return group;
	}

	private async void DrawFrame()
	{
		if (drawing || clip is null || lifetime.IsCancellationRequested) return;
		drawing = true;

		var current = clip;
		var index = (int)Timeline.Value;
		var token = lifetime.Token;
		var revision = displayRevision;
		bool contacts = ShowContacts.IsChecked == true;
		bool seams = ShowSeams.IsChecked == true;
		bool stretch = ShowStretch.IsChecked == true;
		bool bones = ShowBones.IsChecked == true;
		bool capsules = ShowColliders.IsChecked == true;
		bool levers = ShowLevers.IsChecked == true;
		var weights = ShowWeights.IsChecked == true ? current.Weights : null;
		var originalWeights = weights == null ? null : current.OriginalWeights;
		var paint = ShowTextures.IsChecked == true ? textures : null;
		var direction = camera.LookDirection;
		var marker = stepMarker?.Frame == index ? stepMarker : null;

		Rendered RenderSide(bool candidate, bool walkOnly = false, IasPhysicsScene? sceneOverride = null, IasPreviewMaterials.TextureSet? texturesOverride = null)
		{
			var target = sceneOverride ?? current;
			var sideIndex = Math.Clamp(index, 0, Math.Max(0, target.Count - 1));
			IasFitModel Pose(int t) => walkOnly ? target.WalkFrame(t, token) : target.Frame(t, token, candidate);
			var pose = Pose(sideIndex);
			var intersections = contacts || stretch ? target.Contacts(pose, token) : null;
			var guides = !walkOnly && (bones || capsules || levers)
				? target.Lines(sideIndex, candidate).Where(l => l.Radius > 0 ? capsules : l.Lever ? levers : bones).ToArray()
				: [];

			IasPhysicsLine? step = null;
			if (marker != null && sideIndex >= 2)
			{
				var prior = Pose(sideIndex - 2);
				step = new(prior.Meshes[marker.Mesh].Points[marker.Vertex],
					pose.Meshes[marker.Mesh].Points[marker.Vertex], 0);
			}

			var sideWeights = sceneOverride is null
				? (candidate ? weights : originalWeights)
				: (weights is not null ? target.Weights : null);
			var sidePaint = sceneOverride is null
				? paint
				: (paint is not null ? (texturesOverride ?? paint) : null);

			return new(
				BuildPhysicsModelGroup(pose, sceneOverride is null && candidate, token, sideWeights, sidePaint, direction),
				guides,
				intersections,
				pose,
				step);
		}

		string ContactLabel(IasContactFrame? frame, IasMeshEdge? edge)
		{
			if (frame == null) return "";
			string label = !contacts ? "" : frame.Complete ? $"交线 {frame.NewMm:0.0} mm" : "交线未完成";
			if (edge != null)
				label += (label == "" ? "" : " · ") + $"边长 {edge.ChangeMm:+0.0;-0.0;0.0} mm";
			return label;
		}

		try
		{
			var baselineClip = regionBaselineClip is not null && !ReferenceEquals(regionBaselineClip, current)
				? regionBaselineClip
				: null;
			var baselineTextures = regionBaselineTextures;
			bool renderBind = lastBind != current || lastDisplay != revision;
			var (scene, baseline) = await Task.Run(() =>
			{
				var reference = baselineClip is not null
					? RenderSide(true, walkOnly: false, sceneOverride: baselineClip, texturesOverride: baselineTextures)
					: current.HasWalkReference
						? RenderSide(false, walkOnly: true)
						: renderBind
							? new Rendered(
								BuildPhysicsModelGroup(current.Model, false, token, originalWeights, paint, direction),
								[],
								null,
								current.Model)
							: null;
				return (RenderSide(true), reference);
			}, token);

			if (!token.IsCancellationRequested && clip == current && revision == displayRevision)
			{
				var edge = !stretch
					? null
					: (baseline?.Frame?.StretchMm ?? 0) > (scene.Frame?.StretchMm ?? 0)
						? baseline?.Frame?.WorstEdge
						: scene.Frame?.WorstEdge;
				var leftEdge = edge?.At((baseline?.Pose ?? current.Model).Meshes);
				var rightEdge = edge?.At(scene.Pose.Meshes);

				if (focusEdge == index && leftEdge != null && rightEdge != null)
				{
					detailCenter = (leftEdge.A + leftEdge.B + rightEdge.A + rightEdge.B) * 0.25;
					var diagonal = Math.Max(0.01, (current.Model.Max - current.Model.Min).Length);
					var radius = new[] { leftEdge.A, leftEdge.B, rightEdge.A, rightEdge.B }
						.Max(p => (p - detailCenter.Value).Length);
					scale = Math.Clamp((radius * 3 + 0.18) / diagonal, 0.12, 1.2);
					pan = default;
					UpdateCamera();
				}

				if (centerOnStep && scene.Step is { } movement)
				{
					var other = baseline?.Step ?? movement;
					detailCenter = (movement.A + movement.B + other.A + other.B) * 0.25;
					var diagonal = Math.Max(0.01, (current.Model.Max - current.Model.Min).Length);
					var radius = new[] { movement.A, movement.B, other.A, other.B }
						.Max(p => (p - detailCenter.Value).Length);
					scale = Math.Clamp((radius * 3 + 0.25) / diagonal, 0.15, 1.2);
					pan = default;
					UpdateCamera();
					centerOnStep = false;
				}

				focusEdge = null;
				if (baseline != null)
				{
					leftVisual.Content = baseline.Model;
					LeftOverlay.Show(camera, baseline.Lines, contacts ? baseline.Frame : null, seams, leftEdge, baseline.Step);
					LeftContact.Text = ContactLabel(baseline.Frame, leftEdge);
					lastBind = current;
					lastDisplay = revision;
				}
				if (baseline == null && stretch)
					LeftOverlay.Show(camera, [], null, false, leftEdge);

				rightVisual.Content = scene.Model;
				RightOverlay.Show(camera, scene.Lines, contacts ? scene.Frame : null, seams, rightEdge, scene.Step);
				RightContact.Text = ContactLabel(scene.Frame, rightEdge);
				TimeLabel.Text = $"{index} / {current.Count - 1}   {index * current.Interval:0.00}s";
			}
		}
		catch (Exception ex)
		{
			if (!token.IsCancellationRequested && clip == current)
			{
				StopPlayback();
				PhysicsLoadingBox.Visibility = Visibility.Visible;
				PhysicsActivity.Visibility = Visibility.Collapsed;
				PhysicsLoadingMessage.Text = ex.Message;
				clip = null;
				SetPhysicsControlsEnabled(false);
			}
		}
		finally
		{
			drawing = false;
			if (clip != current || (int)Timeline.Value != index || displayRevision != revision)
				DrawFrame();
		}
	}

	private void UpdateOverlay(object sender, int? frame = null)
	{
		if (frame.HasValue && sender != SkinPeakBtn) stepMarker = null;
		if (sender == ShowSeams && ShowSeams.IsChecked == true) ShowContacts.IsChecked = true;
		if (ShowContacts.IsChecked != true) ShowSeams.IsChecked = false;
		Legend.Text = ShowWeights.IsChecked == true
			? "深蓝 0% · 青 50% · 黄 100%"
			: ShowContacts.IsChecked == true
				? "红:新增交线 · 橙:接缝"
				: "";
		displayRevision++;
		if (frame.HasValue && (int)Timeline.Value != frame) Timeline.Value = frame.Value;
		else DrawFrame();
	}

	private void OnPlayTimerTick(object? sender, EventArgs e)
	{
		if (drawing || clip is null) return;
		if (Timeline.Value >= Timeline.Maximum)
		{
			if (LoopBtn.IsChecked == true)
			{
				startFrame = 0;
				clock.Restart();
				Timeline.Value = 0;
			}
			else StopPlayback();
		}
		else Timeline.Value = Math.Min(Timeline.Maximum, Math.Round(startFrame + clock.Elapsed.TotalSeconds * playbackRate / clip.Interval));
	}

	private void StartPlayback()
	{
		if (clip is null) return;
		if (Timeline.Value >= Timeline.Maximum) Timeline.Value = 0;
		startFrame = Timeline.Value;
		clock.Restart();
		PlayBtn.Content = "暂停";
		playTimer.Start();
	}

	private void StopPlayback()
	{
		playTimer.Stop();
		PlayBtn.Content = "播放";
	}

	private void ResetCamera()
	{
		detailCenter = null;
		centerOnStep = false;
		focusEdge = null;
		yaw = Math.PI - 0.32;
		pitch = 0.08;
		scale = 0.78;
		pan = default;
		UpdateCamera();
	}

	private void UpdateCamera()
	{
		if (clip is null || Before.ActualHeight < 1) return;
		var model = clip.Model;
		var center = detailCenter ?? (model.Min + model.Max) * 0.5;
		var radius = Math.Max(0.01, (model.Max - model.Min).Length);
		var direction = new Vector3D(Math.Cos(pitch) * Math.Sin(yaw), Math.Cos(pitch) * Math.Cos(yaw), -Math.Sin(pitch));
		camera.Position = new Point3D(center.X, center.Y, center.Z) - direction * (radius * 3 + 1);
		camera.Position += new Vector3D(Math.Cos(yaw) * pan.X, -Math.Sin(yaw) * pan.X, pan.Y);
		bool rotated = camera.LookDirection != direction;
		camera.LookDirection = direction;
		camera.UpDirection = new(0, 0, 1);
		camera.Width = radius * 1.1 * scale * Math.Max(1, Before.ActualWidth / Before.ActualHeight);
		LeftOverlay.InvalidateVisual();
		RightOverlay.InvalidateVisual();
		if (rotated && textures?.Masked.Count > 0 && ShowTextures.IsChecked == true && ShowWeights.IsChecked != true)
		{
			displayRevision++;
			DrawFrame();
		}
	}

	// ===== 物理预览交互事件 =====

	private async void OnOpenIasPreviewFolderClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog
		{
			Title = "选择 IAS 目录",
			InitialDirectory = Directory.Exists(vm.IasOutputDirectory) ? vm.IasOutputDirectory : null,
		};
		if (dialog.ShowDialog(this) == true)
			await LoadIasPhysicsPackageAsync(dialog.FolderName);
	}

	private async void OnOpenIasPreviewZipClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog
		{
			Title = "选择 IAS 包 (*.zip)",
			Filter = "IAS 压缩包 (*.zip)|*.zip|所有文件|*.*",
			InitialDirectory = Directory.Exists(vm.IasOutputDirectory) ? vm.IasOutputDirectory : null,
		};
		if (dialog.ShowDialog(this) == true)
			await LoadIasPhysicsPackageAsync(dialog.FileName);
	}

	private async void OnPhysicsPartOrMotionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (suppressSelectionEvent || currentIasPackage is null) return;
		await RunPhysicsTestAsync();
	}

	private async void OnPhysicsRetestClick(object sender, RoutedEventArgs e) => await RunPhysicsTestAsync();
	private void OnResetIasCamera(object sender, RoutedEventArgs e) => ResetCamera();
	private void OnTogglePlay(object sender, RoutedEventArgs e) { if (playTimer.IsEnabled) StopPlayback(); else StartPlayback(); }
	private void OnPreviousFrame(object sender, RoutedEventArgs e) { StopPlayback(); Timeline.Value = Math.Max(0, Timeline.Value - 1); }
	private void OnNextFrame(object sender, RoutedEventArgs e) { StopPlayback(); Timeline.Value = Math.Min(Timeline.Maximum, Timeline.Value + 1); }

	private void OnCycleRate(object sender, RoutedEventArgs e)
	{
		playbackRate = playbackRate switch { 1.0 => 0.5, 0.5 => 0.25, _ => 1.0 };
		RateBtn.Content = $"{playbackRate:0.##}×";
		startFrame = Timeline.Value;
		clock.Restart();
	}

	private void OnTimelineMouseDown(object sender, MouseButtonEventArgs e) => StopPlayback();

	private void OnTimelineSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (stepMarker?.Frame != (int)e.NewValue) stepMarker = null;
		DrawFrame();
	}

	private void OnToggleOverlayOption(object sender, RoutedEventArgs e) => UpdateOverlay(sender);

	private void OnFocusCrossing(object sender, RoutedEventArgs e)
	{
		if (clip?.CrossingFrame is not { } frame) return;
		StopPlayback();
		ShowContacts.IsChecked = true;
		UpdateOverlay(ShowContacts, frame);
	}

	private void OnFocusStretch(object sender, RoutedEventArgs e)
	{
		if (clip?.StretchFrame is not { } frame) return;
		StopPlayback();
		focusEdge = frame;
		ShowStretch.IsChecked = true;
		UpdateOverlay(ShowStretch, frame);
	}

	private void OnFocusJump(object sender, RoutedEventArgs e)
	{
		if (clip?.JumpFrame is not { } frame) return;
		StopPlayback();
		ShowBones.IsChecked = true;
		ShowLevers.IsChecked = !clip.HasWeightedMotion;
		UpdateOverlay(ShowBones, frame);
	}

	private void OnFocusSkin(object sender, RoutedEventArgs e)
	{
		if (clip?.SkinStep is not { } step) return;
		StopPlayback();
		focusEdge = null;
		stepMarker = step;
		centerOnStep = true;
		UpdateOverlay(SkinPeakBtn, step.Frame);
	}

	private void OnStageDown(object sender, MouseButtonEventArgs e)
	{
		if (clip is null) return;
		if (TryHandleRegionStageDown(e))
			return;
		if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
		{
			ResetCamera();
			e.Handled = true;
			return;
		}
		if (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Middle)
			return;
		stagePanning = e.ChangedButton == MouseButton.Middle;
		drag = e.GetPosition(Stage);
		Stage.CaptureMouse();
		e.Handled = true;
	}

	private void OnStageMove(object sender, MouseEventArgs e)
	{
		if (TryHandleRegionStageMove(e)) return;
		if (!Stage.IsMouseCaptured || clip is null) return;
		var p = e.GetPosition(Stage);
		if (stagePanning)
		{
			var factor = camera.Width / Math.Max(1, Before.ActualWidth);
			pan += new Vector((drag.X - p.X) * factor, (p.Y - drag.Y) * factor);
		}
		else
		{
			yaw += (p.X - drag.X) * 0.012;
			pitch = Math.Clamp(pitch + (p.Y - drag.Y) * 0.012, -1.5, 1.5);
		}
		drag = p;
		UpdateCamera();
	}

	private void OnStageUp(object sender, MouseButtonEventArgs e)
	{
		if (TryHandleRegionStageUp(e)) return;
		if (Stage.IsMouseCaptured && (e.ChangedButton == MouseButton.Left || e.ChangedButton == MouseButton.Middle))
		{
			stagePanning = false;
			Stage.ReleaseMouseCapture();
		}
	}

	private void OnStageLostCapture(object sender, MouseEventArgs e)
	{
		stagePanning = false;
		regionBoxDragging = false;
		ClearMarquee();
	}

	private void OnStageWheel(object sender, MouseWheelEventArgs e)
	{
		if (clip is null) return;
		scale = Math.Clamp(scale * Math.Pow(0.88, e.Delta / 120.0), 0.1, 5.0);
		UpdateCamera();
	}

	// ===== 源模型、批量队列与附属材质 VPK =====

	private int AddPathsToBatchQueue(IEnumerable<string> paths)
	{
		var expanded = new List<string>();
		foreach (var raw in paths)
		{
			if (string.IsNullOrWhiteSpace(raw))
				continue;
			if (Directory.Exists(raw) && !ModelImportSession.IsSupportedInput(raw))
				expanded.AddRange(BatchExportService.ScanDirectoryForModels(raw));
			else
				expanded.Add(raw);
		}

		var added = 0;
		foreach (var path in expanded)
		{
			if (!ModelImportSession.IsSupportedInput(path))
				continue;
			var full = Path.GetFullPath(path);
			IReadOnlyList<string> stems;
			try
			{
				stems = ModelImportSession.EnumerateAvailableModels(full);
			}
			catch
			{
				stems = [];
			}

			if (stems.Count > 1)
			{
				foreach (var stem in stems)
				{
					if (vm.BatchJobs.Any(j =>
						string.Equals(j.SourcePath, full, StringComparison.OrdinalIgnoreCase)
						&& string.Equals(j.ModelStem, stem, StringComparison.OrdinalIgnoreCase)))
					{
						continue;
					}
					vm.BatchJobs.Add(new BatchJobItem(full, stem));
					added++;
				}
			}
			else
			{
				if (vm.BatchJobs.Any(j => string.Equals(j.SourcePath, full, StringComparison.OrdinalIgnoreCase) && j.ModelStem is null))
					continue;
				vm.BatchJobs.Add(new BatchJobItem(full));
				added++;
			}
		}
		return added;
	}

	private async Task RefreshRuntimeSummaryAsync(bool refresh, bool refreshIasTargets = true)
	{
		try
		{
			var status = await runtimeManager.ProbeAsync(settings, refresh);
			vm.RuntimeStatus = status;
			vm.RuntimeSummary = status.ReadyForIasExport
				? $"环境就绪 · Python {status.PortablePython.Version}"
				: $"Python:{(status.PortablePython.Ready ? "OK" : "缺")} · IAS:{(status.GeneratorReady ? "OK" : "缺")} · AQSDK:{(status.AqSdkReady ? "OK" : "缺")} · texconv:{(status.TexconvReady ? "OK" : "缺")}";
			if (refreshIasTargets)
				await RefreshIasBaseTargetsAsync();
		}
		catch (Exception ex)
		{
			vm.RuntimeSummary = $"环境检测失败：{ex.Message}";
		}
	}

	private async Task RefreshIasBaseTargetsAsync()
	{
		if (vm.Workspace is null)
			return;
		try
		{
			var (bodies, helmets) = await IasModExportService.LoadCompatibleTargetsAsync(
				vm.Workspace,
				settings.CustomAqSdkDirectory);
			if (bodies.Count > 0 || helmets.Count > 0)
				vm.SetIasBaseTargets(bodies, helmets);
		}
		catch
		{
		}
	}

	private async void OnOpenModelFileClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog
		{
			Title = "选择源模型",
			Filter = SourceModelFileFilter,
			Multiselect = true,
			InitialDirectory = Directory.Exists(settings.LastModelDirectory) ? settings.LastModelDirectory : null,
		};
		if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
			return;

		if (dialog.FileNames.Length == 1)
		{
			await SelectSourceModelAsync(dialog.FileNames[0]);
		}
		else
		{
			var added = AddPathsToBatchQueue(dialog.FileNames);
			LeftPanelTabs.SelectedIndex = 1;
			vm.AppendLog($"已添加 {added} 个模型到队列。");
			await SelectSourceModelAsync(dialog.FileNames[0]);
		}
	}

	private async void OnOpenModelFolderClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog
		{
			Title = "选择 GMod 目录",
			InitialDirectory = Directory.Exists(settings.LastModelDirectory) ? settings.LastModelDirectory : null,
		};
		if (dialog.ShowDialog(this) == true)
			await SelectSourceModelAsync(dialog.FolderName);
	}

	private async void OnScanFolderBatchClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog
		{
			Title = "扫描批量目录（可多选文件夹）",
			Multiselect = true,
			InitialDirectory = Directory.Exists(settings.LastModelDirectory) ? settings.LastModelDirectory : null,
		};
		if (dialog.ShowDialog(this) != true)
			return;

		var folders = dialog.FolderNames is { Length: > 0 }
			? dialog.FolderNames
			: [dialog.FolderName];

		var found = folders
			.Where(Directory.Exists)
			.SelectMany(BatchExportService.ScanDirectoryForModels)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		if (found.Length == 0)
		{
			MessageBox.Show("所选目录中未发现受支持的源模型。", "扫描结果", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}

		var added = AddPathsToBatchQueue(found);
		LeftPanelTabs.SelectedIndex = 1;
		vm.AppendLog($"已扫描 {folders.Length} 个目录：发现 {found.Length} 个，新增 {added} 项。");
		if (!vm.HasCurrentSource && found.Length > 0)
			await SelectSourceModelAsync(found[0]);
	}

	private async void OnAddBatchFilesClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog
		{
			Title = "添加到批量队列",
			Filter = SourceModelFileFilter,
			Multiselect = true,
			InitialDirectory = Directory.Exists(settings.LastModelDirectory) ? settings.LastModelDirectory : null,
		};
		if (dialog.ShowDialog(this) != true || dialog.FileNames.Length == 0)
			return;

		var added = AddPathsToBatchQueue(dialog.FileNames);
		vm.AppendLog($"已添加 {added} 项到队列。");
		if (!vm.HasCurrentSource)
			await SelectSourceModelAsync(dialog.FileNames[0]);
	}

	private void OnRemoveBatchJobClick(object sender, RoutedEventArgs e)
	{
		if (vm.SelectedBatchJob is not null)
			vm.BatchJobs.Remove(vm.SelectedBatchJob);
	}

	private void OnClearBatchJobsClick(object sender, RoutedEventArgs e) => vm.BatchJobs.Clear();

	private async void OnBatchJobSelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (vm.IsBusy || vm.SelectedBatchJob is null)
			return;
		if (!string.Equals(vm.CurrentSourcePath, vm.SelectedBatchJob.SourcePath, StringComparison.OrdinalIgnoreCase))
			await SelectSourceModelAsync(vm.SelectedBatchJob.SourcePath);
		if (!string.IsNullOrWhiteSpace(vm.SelectedBatchJob.ModelStem))
			vm.SelectedModelStem = vm.SelectedBatchJob.ModelStem;
	}

	private async void OnBrowseGameDataClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog
		{
			Title = "选择 Helldivers 2\\data 目录",
			InitialDirectory = Directory.Exists(vm.GameDataDirectory) ? vm.GameDataDirectory : null,
		};
		if (dialog.ShowDialog(this) == true)
		{
			vm.GameDataDirectory = dialog.FolderName;
			await LoadGameDataCatalogAsync(dialog.FolderName);
		}
	}

	private async void OnReloadGameDataClick(object sender, RoutedEventArgs e) =>
		await LoadGameDataCatalogAsync(vm.GameDataDirectory);

	private void OnAddMaterialVpkClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog
		{
			Title = "添加附属材质 VPK",
			Filter = "Valve Pak (*.vpk)|*.vpk",
			Multiselect = true,
		};
		if (dialog.ShowDialog(this) == true)
		{
			foreach (var file in dialog.FileNames)
			{
				if (!vm.ExtraMaterialVpks.Contains(file, StringComparer.OrdinalIgnoreCase))
					vm.ExtraMaterialVpks.Add(file);
			}
		}
	}

	private void OnClearMaterialVpksClick(object sender, RoutedEventArgs e) => vm.ExtraMaterialVpks.Clear();

	// ===== 导出与运行环境 =====

	private async void OnOpenModelEditorClick(object sender, RoutedEventArgs e)
	{
		if (currentIasPackage is null)
		{
			MessageBox.Show("请先在中间预览区加载一个 IAS 成品包。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}

		StopPlayback();
		ModelEditorBtn.IsEnabled = false;
		try
		{
			vm.AppendLog($"正在打开模型编辑器：{currentIasPackage.DisplayName}...");
			var win = new IasEditorWindow(
				iasPreviewService,
				currentIasPackage,
				vm.GameDataDirectory,
				vm.IasOutputDirectory)
			{
				Owner = this,
			};
			win.ShowDialog();

			if (!string.IsNullOrWhiteSpace(win.LastSavedPath))
			{
				vm.AppendLog($"模型编辑已保存，正在刷新预览：{win.LastSavedPath}");
				await LoadIasPhysicsPackageAsync(win.LastSavedPath, keepRegionSource: true);
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			vm.AppendLog($"打开模型编辑器失败：{ex.Message}");
			MessageBox.Show(ex.Message, "模型编辑不可用", MessageBoxButton.OK, MessageBoxImage.Warning);
		}
		finally
		{
			ModelEditorBtn.IsEnabled = currentIasPackage != null;
		}
	}

	private void OnBrowseOrdinaryOutputDirectoryClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog
		{
			Title = "选择普通 Mod 输出目录",
			InitialDirectory = Directory.Exists(vm.OrdinaryOutputDirectory) ? vm.OrdinaryOutputDirectory : null,
		};
		if (dialog.ShowDialog(this) == true)
		{
			vm.OrdinaryOutputDirectory = dialog.FolderName;
			settings.LastOrdinaryOutputDirectory = StudioSettings.NormalizeExportDirectoryForSave(dialog.FolderName, PortablePaths.OrdinaryExportsRoot);
			settings.Save();
		}
	}

	private void OnBrowseIasOutputDirectoryClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog
		{
			Title = "选择 IAS 输出目录",
			InitialDirectory = Directory.Exists(vm.IasOutputDirectory) ? vm.IasOutputDirectory : null,
		};
		if (dialog.ShowDialog(this) == true)
		{
			vm.IasOutputDirectory = dialog.FolderName;
			settings.LastIasOutputDirectory = StudioSettings.NormalizeExportDirectoryForSave(dialog.FolderName, PortablePaths.IasExportsRoot);
			settings.Save();
		}
	}

	private async void OnOpenRuntimeManagerClick(object sender, RoutedEventArgs e)
	{
		var win = new RuntimeDependenciesWindow(settings, runtimeManager) { Owner = this };
		win.ShowDialog();
		await RefreshRuntimeSummaryAsync(refresh: true);
	}

	private void OnCancelExportClick(object sender, RoutedEventArgs e)
	{
		activeExportCts?.Cancel();
		vm.AppendLog("已请求取消...");
	}

	private async void OnExportOrdinaryModClick(object sender, RoutedEventArgs e)
	{
		if (string.IsNullOrWhiteSpace(vm.CurrentSourcePath))
		{
			MessageBox.Show("请先打开源模型。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		if (vm.Workspace is null)
		{
			MessageBox.Show("请先选择有效的 Helldivers 2\\data 目录。", "缺少游戏目录", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}
		if (string.IsNullOrWhiteSpace(vm.OrdinaryOutputDirectory))
		{
			MessageBox.Show("请先选择普通 Mod 输出目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}

		activeExportCts = new CancellationTokenSource();
		vm.IsBusy = true;
		vm.CanCancelExport = true;
		try
		{
			Directory.CreateDirectory(vm.OrdinaryOutputDirectory);
			SaveExportDefaults();

			var options = new OrdinaryModExportOptions(
				vm.CurrentSourcePath,
				vm.OrdinaryOutputDirectory,
				vm.ModName,
				vm.SelectedModelStem,
				vm.SelectedArmor,
				vm.SelectedHelmet,
				vm.ExtraMaterialVpks.ToArray(),
				vm.PackageAsZip,
				settings.CustomTexconvPath,
				settings.CustomAqSdkDirectory,
				vm.DisableEyeDilation,
				vm.ForceOpaqueEyeMaterials,
				vm.MergeHeadIntoBody,
				vm.HeadScale,
				vm.IrisScale,
				settings.TextureEncodingDevice);

			var progress = new Progress<string>(msg =>
			{
				vm.AppendLog(msg);
				ScrollLogToEnd();
			});

			var result = await ordinaryExportService.ExportAsync(vm.Workspace, options, progress, activeExportCts.Token);
			foreach (var warning in result.Warnings)
				vm.AppendLog($"[警告] {warning}");
			foreach (var error in result.Errors)
				vm.AppendLog($"[错误] {error}");

			if (result.Success)
			{
				var artifact = result.ZipPath ?? result.OutputPath;
				vm.AppendLog($"导出成功：{artifact}");
				vm.AddOrUpdateSessionExport(new SessionExportRecord(
					BatchExportMode.OrdinaryMod,
					vm.CurrentSourcePath,
					vm.SelectedModelStem,
					vm.ExtraMaterialVpks.ToArray(),
					vm.OrdinaryOutputDirectory,
					artifact,
					vm.ModName,
					vm.PackageAsZip,
					vm.SelectedArmor?.DisplayLabel ?? "默认",
					vm.SelectedArmor,
					vm.SelectedHelmet,
					vm.SyncMatchingHelmet,
					vm.MergeHeadIntoBody,
					null,
					null,
					vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
					false,
					false,
					vm.DisableEyeDilation,
					vm.ForceOpaqueEyeMaterials,
					vm.HeadScale,
					vm.IrisScale));
				SetBottomStatusText($"✓ 普通 Mod 导出完成：{Path.GetFileName(artifact)}", artifact);
			}
			else
			{
				MessageBox.Show(
					string.Join("\n", result.Errors.Take(3)),
					"导出失败",
					MessageBoxButton.OK,
					MessageBoxImage.Error);
			}
		}
		catch (OperationCanceledException)
		{
			vm.AppendLog("导出已取消。");
		}
		finally
		{
			activeExportCts.Dispose();
			activeExportCts = null;
			vm.CanCancelExport = false;
			vm.IsBusy = false;
			ScrollLogToEnd();
		}
	}

	private async void OnExportIasModClick(object sender, RoutedEventArgs e)
	{
		if (string.IsNullOrWhiteSpace(vm.CurrentSourcePath))
		{
			MessageBox.Show("请先打开源模型。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		if (!GameDataWorkspace.IsValidGameDataDirectory(vm.GameDataDirectory))
		{
			MessageBox.Show("请先选择有效的 Helldivers 2\\data 目录。", "缺少游戏目录", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		string? previewTarget = null;
		activeExportCts = new CancellationTokenSource();
		vm.IsBusy = true;
		vm.CanCancelExport = true;
		if (string.IsNullOrWhiteSpace(vm.IasOutputDirectory))
		{
			MessageBox.Show("请先选择 IAS 输出目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}

		try
		{
			Directory.CreateDirectory(vm.IasOutputDirectory);
			SaveExportDefaults();
			var options = BuildIasExportOptions(
				vm.CurrentSourcePath,
				vm.IasOutputDirectory,
				vm.ModName,
				vm.SelectedModelStem,
				vm.ExtraMaterialVpks.ToArray());

			var progress = new Progress<string>(msg =>
			{
				vm.AppendLog(msg);
				ScrollLogToEnd();
			});

			var result = await iasExportService.ExportAsync(options, progress, activeExportCts.Token);
			foreach (var w in result.Warnings)
				vm.AppendLog($"[警告] {w}");
			foreach (var err in result.Errors)
				vm.AppendLog($"[错误] {err}");

			if (result.IsSuccess && result.UsedSinglePatchMode && !string.IsNullOrWhiteSpace(result.SinglePatchZip))
			{
				vm.AppendLog($"IAS 2.0 单包导出成功：{result.SinglePatchZip}");
				previewTarget = result.SinglePatchZip;
				vm.AddOrUpdateSessionExport(new SessionExportRecord(
					BatchExportMode.IasMod,
					vm.CurrentSourcePath,
					vm.SelectedModelStem,
					vm.ExtraMaterialVpks.ToArray(),
					vm.IasOutputDirectory,
					result.SinglePatchZip,
					vm.ModName,
					true,
					vm.SelectedIasBaseArmor?.DisplayLabel ?? "默认",
					null,
					null,
					vm.IasSyncMatchingHelmet,
					false,
					vm.SelectedIasBaseArmor?.Archive,
					vm.SelectedIasBaseHelmet?.Archive,
					vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
					vm.IasWithPhysics,
					vm.IasAutoPhysics,
					vm.DisableEyeDilation,
					vm.ForceOpaqueEyeMaterials,
					vm.HeadScale,
					vm.IrisScale));
				SetBottomStatusText($"✓ IAS 导出完成，已自动加载预览：{Path.GetFileName(result.SinglePatchZip)}", result.SinglePatchZip);
			}
			else if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.MainModZip))
			{
				var iasOutDir = Path.GetDirectoryName(result.MainModZip) ?? vm.IasOutputDirectory;
				vm.AppendLog($"IAS 双包导出成功：{iasOutDir}");
				previewTarget = result.PreviewStageDirectory ?? iasOutDir;
				vm.AddOrUpdateSessionExport(new SessionExportRecord(
					BatchExportMode.IasMod,
					vm.CurrentSourcePath,
					vm.SelectedModelStem,
					vm.ExtraMaterialVpks.ToArray(),
					vm.IasOutputDirectory,
					iasOutDir,
					vm.ModName,
					false,
					vm.SelectedIasBaseArmor?.DisplayLabel ?? "默认",
					null,
					null,
					vm.IasSyncMatchingHelmet,
					false,
					vm.SelectedIasBaseArmor?.Archive,
					vm.SelectedIasBaseHelmet?.Archive,
					vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
					vm.IasWithPhysics,
					vm.IasAutoPhysics,
					vm.DisableEyeDilation,
					vm.ForceOpaqueEyeMaterials,
					vm.HeadScale,
					vm.IrisScale));
				SetBottomStatusText($"✓ IAS 导出完成（双包），已自动加载预览：{Path.GetFileName(result.MainModZip)}", result.MainModZip);
			}
			else
			{
				MessageBox.Show(
					string.Join("\n", result.Errors.Take(4)),
					"打包失败",
					MessageBoxButton.OK,
					MessageBoxImage.Warning);
			}
		}
		catch (OperationCanceledException)
		{
			vm.AppendLog("打包已取消。");
		}
		finally
		{
			activeExportCts.Dispose();
			activeExportCts = null;
			vm.CanCancelExport = false;
			vm.IsBusy = false;
			ScrollLogToEnd();
		}

		if (!string.IsNullOrWhiteSpace(previewTarget))
			await LoadIasPhysicsPackageAsync(previewTarget, bindRegionSourcePath: vm.CurrentSourcePath);
	}

	private async void OnConvertPatchToIasClick(object sender, RoutedEventArgs e)
	{
		var dlg = new Microsoft.Win32.OpenFileDialog
		{
			Title = "选择要转换为 IAS 2.0 的普通 HD2 Mod",
			Filter = "普通 HD2 Mod 压缩包 (*.zip;*.rar;*.7z)|*.zip;*.rar;*.7z|所有文件 (*.*)|*.*"
		};
		if (dlg.ShowDialog(this) != true)
			return;

		await ConvertPatchModToIasAsync(dlg.FileName);
	}

	private async Task ConvertPatchModToIasAsync(string inputPath)
	{
		if (!GameDataWorkspace.IsValidGameDataDirectory(vm.GameDataDirectory))
		{
			MessageBox.Show("请先选择有效的 Helldivers 2\\data 目录。", "缺少游戏目录", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}
		if (string.IsNullOrWhiteSpace(vm.IasOutputDirectory))
		{
			MessageBox.Show("请先选择 IAS 输出目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}

		string? previewTarget = null;
		activeExportCts = new CancellationTokenSource();
		vm.IsBusy = true;
		vm.CanCancelExport = true;

		try
		{
			Directory.CreateDirectory(vm.IasOutputDirectory);
			SaveExportDefaults();
			var modName = ExportNameFormatter.GetOriginalSourceName(inputPath);
			vm.AppendLog($"开始将普通 Mod 转换为 IAS 2.0：{Path.GetFileName(inputPath)}");

			var progress = new Progress<string>(msg =>
			{
				vm.AppendLog(msg);
				ScrollLogToEnd();
			});

			var result = await iasExportService.ConvertPatchModAsync(
				inputPath,
				vm.IasOutputDirectory,
				vm.GameDataDirectory,
				modName,
				vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
				vm.IasWithPhysics,
				vm.IasAutoPhysics,
				settings.CustomGeneratorDirectory,
				settings.CustomAqSdkDirectory,
				vm.IasEnableLilToon,
				progress,
				activeExportCts.Token);

			foreach (var w in result.Warnings)
				vm.AppendLog($"[警告] {w}");
			foreach (var err in result.Errors)
				vm.AppendLog($"[错误] {err}");

			if (result.IsSuccess && result.UsedSinglePatchMode && !string.IsNullOrWhiteSpace(result.SinglePatchZip))
			{
				vm.AppendLog($"普通 Mod 转 IAS 2.0 单包成功：{result.SinglePatchZip}");
				previewTarget = result.SinglePatchZip;
				vm.AddOrUpdateSessionExport(new SessionExportRecord(
					BatchExportMode.IasMod,
					inputPath,
					null,
					[],
					vm.IasOutputDirectory,
					result.SinglePatchZip,
					modName,
					true,
					"来自普通 Mod",
					null,
					null,
					false,
					false,
					null,
					null,
					vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
					vm.IasWithPhysics,
					vm.IasAutoPhysics,
					false,
					false,
					8.0 / 7.0,
					1.0));
				SetBottomStatusText($"✓ 普通 Mod 转 IAS 完成，已自动加载预览：{Path.GetFileName(result.SinglePatchZip)}", result.SinglePatchZip);
			}
			else if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.MainModZip))
			{
				var iasOutDir = Path.GetDirectoryName(result.MainModZip) ?? vm.IasOutputDirectory;
				vm.AppendLog($"普通 Mod 转 IAS 双包成功：{iasOutDir}");
				previewTarget = result.PreviewStageDirectory ?? iasOutDir;
				vm.AddOrUpdateSessionExport(new SessionExportRecord(
					BatchExportMode.IasMod,
					inputPath,
					null,
					[],
					vm.IasOutputDirectory,
					iasOutDir,
					modName,
					false,
					"来自普通 Mod",
					null,
					null,
					false,
					false,
					null,
					null,
					vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
					vm.IasWithPhysics,
					vm.IasAutoPhysics,
					false,
					false,
					8.0 / 7.0,
					1.0));
				SetBottomStatusText($"✓ 普通 Mod 转 IAS 完成（双包），已自动加载预览：{Path.GetFileName(result.MainModZip)}", result.MainModZip);
			}
			else
			{
				MessageBox.Show(
					string.Join("\n", result.Errors.Take(4)),
					"转换失败",
					MessageBoxButton.OK,
					MessageBoxImage.Warning);
			}
		}
		catch (OperationCanceledException)
		{
			vm.AppendLog("普通 Mod 转 IAS 已取消。");
		}
		finally
		{
			activeExportCts.Dispose();
			activeExportCts = null;
			vm.CanCancelExport = false;
			vm.IsBusy = false;
			ScrollLogToEnd();
		}

		if (!string.IsNullOrWhiteSpace(previewTarget))
			await LoadIasPhysicsPackageAsync(previewTarget, bindRegionSourcePath: vm.CurrentSourcePath);
	}

	private async void OnBatchExportOrdinaryClick(object sender, RoutedEventArgs e) =>
		await RunBatchExportAsync(BatchExportMode.OrdinaryMod, failedOnly: false);

	private async void OnBatchRetryOrdinaryClick(object sender, RoutedEventArgs e) =>
		await RunBatchExportAsync(BatchExportMode.OrdinaryMod, failedOnly: true);

	private async void OnBatchExportIasClick(object sender, RoutedEventArgs e) =>
		await RunBatchExportAsync(BatchExportMode.IasMod, failedOnly: false);

	private async void OnBatchRetryIasClick(object sender, RoutedEventArgs e) =>
		await RunBatchExportAsync(BatchExportMode.IasMod, failedOnly: true);

	private async Task RunBatchExportAsync(BatchExportMode mode, bool failedOnly)
	{
		if (vm.BatchJobs.Count == 0)
		{
			LeftPanelTabs.SelectedIndex = 1;
			MessageBox.Show("批量队列为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		if (vm.Workspace is null)
		{
			MessageBox.Show("请先选择有效的 Helldivers 2\\data 目录。", "缺少游戏目录", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}
		var targetOutputDir = mode == BatchExportMode.OrdinaryMod
			? vm.OrdinaryOutputDirectory
			: vm.IasOutputDirectory;
		if (string.IsNullOrWhiteSpace(targetOutputDir))
		{
			MessageBox.Show("请先选择输出目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}

		LeftPanelTabs.SelectedIndex = 1;
		activeExportCts = new CancellationTokenSource();
		vm.IsBusy = true;
		vm.CanCancelExport = true;
		try
		{
			SaveExportDefaults();
			var request = new BatchExportRequest(
				mode,
				targetOutputDir,
				vm.SelectedArmor,
				vm.SelectedHelmet,
				vm.PackageAsZip,
				vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
				vm.IasWithPhysics,
				vm.IasAutoPhysics,
				vm.ExtraMaterialVpks.ToArray(),
				settings,
				vm.SelectedIasBaseArmor?.Archive,
				vm.SelectedIasBaseHelmet?.Archive,
				vm.DisableEyeDilation,
				vm.ForceOpaqueEyeMaterials,
				vm.MergeHeadIntoBody,
				vm.IasBatchRotateBases,
				vm.IasSyncMatchingHelmet,
				vm.IasBaseArmors.ToArray(),
				vm.IasBaseHelmets.ToArray(),
				vm.HeadScale,
				vm.IrisScale,
				rec => Dispatcher.BeginInvoke(() => vm.AddOrUpdateSessionExport(rec)));

			var progress = new Progress<string>(msg =>
			{
				vm.AppendLog(msg);
				ScrollLogToEnd();
			});

			var summary = await batchExportService.RunAsync(
				vm.Workspace,
				vm.BatchJobs.ToArray(),
				request,
				failedOnly,
				progress,
				activeExportCts.Token);

			lastBatchOutputDir = targetOutputDir;
			PopulateBatchResults(mode, summary, targetOutputDir);
		}
		catch (OperationCanceledException)
		{
			vm.AppendLog("批量导出已取消。");
		}
		finally
		{
			activeExportCts.Dispose();
			activeExportCts = null;
			vm.CanCancelExport = false;
			vm.IsBusy = false;
			vm.NotifyBatchCountsChanged();
			ScrollLogToEnd();
		}

		var firstPreviewable = vm.SessionExports.FirstOrDefault(r =>
			r.Mode == BatchExportMode.IasMod && !string.IsNullOrWhiteSpace(r.OutputPath));
		if (firstPreviewable is not null)
		{
			BatchResultsList.SelectedItem = firstPreviewable;
		}
	}

	private void PopulateBatchResults(BatchExportMode mode, BatchExportSummary summary, string targetOutputDir)
	{
		lastBatchOutputDir = targetOutputDir;
		BatchResultsSummaryText.Text = $"✓ 批量导出完成：成功 {summary.Succeeded} · 失败 {summary.Failed} · 跳过 {summary.Skipped}（共 {vm.SessionExports.Count} 条）";
		BatchResultsList.Visibility = Visibility.Visible;
		BatchResultsToggleBtn.Content = "▾";
	}

	private void SetBottomStatusText(string message, string? artifactOrDirPath)
	{
		if (!string.IsNullOrWhiteSpace(artifactOrDirPath))
			lastBatchOutputDir = Directory.Exists(artifactOrDirPath) ? artifactOrDirPath : (Path.GetDirectoryName(artifactOrDirPath) ?? lastBatchOutputDir);
		BatchResultsSummaryText.Text = message;
	}

	private void OnToggleBatchResultsCollapseClick(object sender, RoutedEventArgs e)
	{
		var isCollapsed = BatchResultsList.Visibility == Visibility.Collapsed;
		BatchResultsList.Visibility = isCollapsed ? Visibility.Visible : Visibility.Collapsed;
		BatchResultsToggleBtn.Content = isCollapsed ? "▾" : "▸";
	}

	private void OnToggleSelectAllSessionExportsClick(object sender, RoutedEventArgs e)
	{
		var target = !vm.AllSessionExportsSelected;
		foreach (var rec in vm.SessionExports)
			rec.IsSelected = target;
		vm.NotifyRebuildSelectionChanged();
	}

	private void OnSessionExportCheckClick(object sender, RoutedEventArgs e)
	{
		e.Handled = true;
		vm.NotifyRebuildSelectionChanged();
	}

	private void OnOpenBatchResultsDirClick(object sender, RoutedEventArgs e) =>
		OpenPathInExplorer(string.IsNullOrWhiteSpace(lastBatchOutputDir) ? vm.IasOutputDirectory : lastBatchOutputDir);

	private void OnLocateBatchResultItemClick(object sender, RoutedEventArgs e)
	{
		e.Handled = true;
		if (sender is FrameworkElement fe && fe.Tag is string path && !string.IsNullOrWhiteSpace(path))
			OpenPathInExplorer(path);
	}

	private async void OnBatchResultSelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (BatchResultsList.SelectedItem is not SessionExportRecord rec)
			return;

		if (rec.Mode == BatchExportMode.OrdinaryMod)
		{
			ShowPreviewUnsupported("普通 Mod 暂不支持 3D 物理预览（仅支持 IAS Mod）");
			return;
		}

		if (!string.IsNullOrWhiteSpace(rec.OutputPath) && IasPreviewService.LooksLikeIasPackage(rec.OutputPath))
		{
			await LoadIasPhysicsPackageAsync(rec.OutputPath);
		}
		else
		{
			ShowPreviewUnsupported("该导出包不包含 IAS 清单，暂不支持 3D 物理预览");
		}
	}

	private void OnOpenOrdinaryOutputDirectoryClick(object sender, RoutedEventArgs e)
	{
		if (string.IsNullOrWhiteSpace(vm.OrdinaryOutputDirectory)) return;
		Directory.CreateDirectory(vm.OrdinaryOutputDirectory);
		OpenPathInExplorer(vm.OrdinaryOutputDirectory);
	}

	private void OnOpenIasOutputDirectoryClick(object sender, RoutedEventArgs e)
	{
		if (string.IsNullOrWhiteSpace(vm.IasOutputDirectory)) return;
		Directory.CreateDirectory(vm.IasOutputDirectory);
		OpenPathInExplorer(vm.IasOutputDirectory);
	}

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(IntPtr hWnd);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern bool IsIconic(IntPtr hWnd);

	private static void OpenPathInExplorer(string? path)
	{
		if (string.IsNullOrWhiteSpace(path)) return;
		try
		{
			var fullPath = Path.GetFullPath(path);
			var isFile = File.Exists(fullPath);
			var isDir = !isFile && Directory.Exists(fullPath);
			if (!isFile && !isDir) return;

			if (TryActivateExistingExplorerWindow(fullPath, isFile))
				return;

			if (isFile)
				Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true });
			else
				Process.Start(new ProcessStartInfo("explorer.exe", $"\"{fullPath}\"") { UseShellExecute = true });
		}
		catch
		{
		}
	}

	private static bool TryActivateExistingExplorerWindow(string fullPath, bool isFile)
	{
		try
		{
			var targetDir = isFile ? Path.GetDirectoryName(fullPath) : fullPath;
			if (string.IsNullOrWhiteSpace(targetDir)) return false;
			var normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir));

			var shellType = Type.GetTypeFromProgID("Shell.Application");
			if (shellType is null) return false;
			dynamic? shell = Activator.CreateInstance(shellType);
			if (shell is null) return false;
			dynamic windows = shell.Windows();
			int count = windows.Count;
			for (var i = 0; i < count; i++)
			{
				dynamic? win = windows.Item(i);
				if (win is null) continue;
				string? url = null;
				try { url = win.LocationURL; } catch { continue; }
				if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
					continue;

				var localPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(new Uri(url).LocalPath));
				if (!string.Equals(localPath, normalizedTarget, StringComparison.OrdinalIgnoreCase))
					continue;

				if (isFile)
				{
					try
					{
						dynamic doc = win.Document;
						dynamic folder = doc.Folder;
						dynamic? item = folder.ParseName(Path.GetFileName(fullPath));
						if (item is not null)
							doc.SelectItem(item, 0x1D); // SVSI_SELECT | SVSI_DESELECTOTHERS | SVSI_ENSUREVISIBLE | SVSI_FOCUSED
					}
					catch
					{
					}
				}

				var hwnd = new IntPtr(Convert.ToInt64(win.HWND));
				if (hwnd != IntPtr.Zero)
				{
					if (IsIconic(hwnd))
						ShowWindow(hwnd, 9); // SW_RESTORE
					SetForegroundWindow(hwnd);
				}
				return true;
			}
		}
		catch
		{
		}
		return false;
	}

	private const string SourceModelFileFilter = "源模型|*.vpk;*.gma;*.blend;*.glb;*.fbx;*.vrm;*.unitypackage;*.pmx;*.zip;*.rar;*.7z|所有文件|*.*";
	private const string DefaultPreviewHint = "IAS 物理预览 · 请点击左上角「打开 IAS 包...」或导出后点击下方记录";

	private void ShowPreviewUnsupported(string message)
	{
		playTimer.Stop();
		physicsPending?.Cancel();
		physicsPending = null;
		textureJob?.Cancel();
		textureJob = null;
		ClearTextures();
		currentIasPackage = null;
		clip = null;
		lastBind = null;
		stepMarker = null;
		focusEdge = null;
		detailCenter = null;
		leftVisual.Content = rightVisual.Content = null;
		LeftOverlay.Clear();
		RightOverlay.Clear();
		Metrics.Text = TimeLabel.Text = LeftContact.Text = RightContact.Text = "";
		Timeline.Value = 0;
		SetPhysicsControlsEnabled(false);
		PhysicsLoadingBox.Visibility = Visibility.Collapsed;
		IasEmptyOverlayText.Text = message;
		IasEmptyOverlay.Visibility = Visibility.Visible;
		vm.StatusMessage = message;
	}

	private void OnResetHeadScaleClick(object sender, RoutedEventArgs e)
	{
		vm.HeadScale = 8.0 / 7.0;
		vm.HeadScaleText = "1.1429";
		SaveExportDefaults();
	}

	private void OnResetIrisScaleClick(object sender, RoutedEventArgs e)
	{
		vm.IrisScale = 1.0;
		vm.IrisScaleText = "1.00";
		SaveExportDefaults();
	}

	private void OnClearSessionExportsClick(object sender, RoutedEventArgs e)
	{
		vm.SessionExports.Clear();
		if (currentIasPackage is null)
		{
			IasEmptyOverlayText.Text = DefaultPreviewHint;
			IasEmptyOverlay.Visibility = Visibility.Visible;
		}
	}

	private async void OnRefillSessionExportClick(object sender, RoutedEventArgs e)
	{
		if (vm.IsBusy || sender is not FrameworkElement { Tag: SessionExportRecord rec })
			return;

		if (!File.Exists(rec.SourcePath) && !Directory.Exists(rec.SourcePath))
		{
			MessageBox.Show($"未找到原始源模型路径：\n{rec.SourcePath}", "无法回填", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		await SelectSourceModelAsync(rec.SourcePath);
		if (!string.IsNullOrWhiteSpace(rec.ModelStem))
			vm.SelectedModelStem = rec.ModelStem;

		vm.ExtraMaterialVpks.Clear();
		foreach (var vpk in rec.ExtraMaterialVpks)
			vm.ExtraMaterialVpks.Add(vpk);

		vm.ModName = rec.ModName;
		vm.DisableEyeDilation = rec.DisableEyeDilation;
		vm.ForceOpaqueEyeMaterials = rec.ForceOpaqueEyeMaterials;
		vm.HeadScale = rec.HeadScale;
		vm.IrisScale = rec.IrisScale;

		if (rec.Mode == BatchExportMode.OrdinaryMod)
		{
			vm.OrdinaryOutputDirectory = rec.OutputDirectory;
			vm.PackageAsZip = rec.PackageAsZip;
			vm.MergeHeadIntoBody = rec.MergeHeadIntoBody;
			vm.SyncMatchingHelmet = rec.SyncMatchingHelmet;
			if (rec.TargetArmor is not null)
				vm.SelectedArmor = vm.FilteredArmors.FirstOrDefault(a => a.RawRecord.ArchiveHash == rec.TargetArmor.RawRecord.ArchiveHash) ?? rec.TargetArmor;
			if (rec.TargetHelmet is not null)
				vm.SelectedHelmet = vm.FilteredHelmets.FirstOrDefault(h => h.RawRecord.ArchiveHash == rec.TargetHelmet.RawRecord.ArchiveHash) ?? rec.TargetHelmet;
		}
		else
		{
			vm.IasOutputDirectory = rec.OutputDirectory;
			vm.IasRigFemale = rec.IasRigGender == IasRigGender.Female;
			vm.IasWithPhysics = rec.WithIasPhysics;
			vm.IasAutoPhysics = rec.AutoIasPhysics;
			vm.IasSyncMatchingHelmet = rec.SyncMatchingHelmet;
			if (!string.IsNullOrWhiteSpace(rec.IasBodyArchive))
				vm.SelectedIasBaseArmor = vm.IasBaseArmors.FirstOrDefault(b => string.Equals(b.Archive, rec.IasBodyArchive, StringComparison.OrdinalIgnoreCase)) ?? vm.SelectedIasBaseArmor;
			if (!string.IsNullOrWhiteSpace(rec.IasHelmetArchive))
				vm.SelectedIasBaseHelmet = vm.IasBaseHelmets.FirstOrDefault(h => string.Equals(h.Archive, rec.IasHelmetArchive, StringComparison.OrdinalIgnoreCase)) ?? vm.SelectedIasBaseHelmet;
		}

		vm.AppendLog($"已回填再编辑参数：{rec.OutputFileName}（{rec.ModeLabel} · {rec.ParamsSummary}）。调整后点击导出即可更新。");
	}

	private async void OnRebuildAllSessionExportsClick(object sender, RoutedEventArgs e)
	{
		if (vm.IsBusy || vm.SessionExports.Count == 0 || vm.Workspace is null)
			return;

		var records = vm.SessionExports.Where(r => r.IsSelected).ToArray();
		if (records.Length == 0)
		{
			SetBottomStatusText("请先勾选至少一条要重建的 Mod 记录", null);
			return;
		}
		activeExportCts = new CancellationTokenSource();
		vm.IsBusy = true;
		vm.CanCancelExport = true;
		var ok = 0;
		var fail = 0;
		try
		{
			SaveExportDefaults();
			var progress = new Progress<string>(msg =>
			{
				vm.AppendLog(msg);
				ScrollLogToEnd();
			});

			for (var i = 0; i < records.Length; i++)
			{
				activeExportCts.Token.ThrowIfCancellationRequested();
				var rec = records[i];
				if (!File.Exists(rec.SourcePath) && !Directory.Exists(rec.SourcePath))
				{
					rec.StatusText = "源文件缺失";
					fail++;
					vm.AppendLog($"[跳过重建] 未找到源文件：{rec.SourcePath}");
					continue;
				}

				rec.StatusText = $"重建中 ({i + 1}/{records.Length})...";
				var backup = SessionExportRecord.BackupExistingZip(rec.OutputPath);
				if (backup is not null)
					vm.AppendLog($"[备份] 已保存旧包至：{backup}");

				if (rec.Mode == BatchExportMode.OrdinaryMod)
				{
					var targetArmor = vm.RebuildKeepOriginalBases ? rec.TargetArmor : vm.SelectedArmor;
					var targetHelmet = vm.RebuildKeepOriginalBases ? rec.TargetHelmet : vm.SelectedHelmet;
					var opts = new OrdinaryModExportOptions(
						rec.SourcePath,
						rec.OutputDirectory,
						rec.ModName,
						rec.ModelStem,
						targetArmor,
						targetHelmet,
						rec.ExtraMaterialVpks,
						rec.PackageAsZip,
						settings.CustomTexconvPath,
						settings.CustomAqSdkDirectory,
						vm.DisableEyeDilation,
						vm.ForceOpaqueEyeMaterials,
						vm.MergeHeadIntoBody,
						vm.HeadScale,
						vm.IrisScale,
						settings.TextureEncodingDevice);
					var res = await ordinaryExportService.ExportAsync(vm.Workspace, opts, progress, activeExportCts.Token);
					if (res.Success)
					{
						rec.OutputPath = res.ZipPath ?? res.OutputPath;
						rec.TargetArmor = targetArmor;
						rec.TargetHelmet = targetHelmet;
						rec.BaseSummary = targetArmor?.DisplayLabel ?? "默认";
						rec.DisableEyeDilation = vm.DisableEyeDilation;
						rec.ForceOpaqueEyeMaterials = vm.ForceOpaqueEyeMaterials;
						rec.MergeHeadIntoBody = vm.MergeHeadIntoBody;
						rec.HeadScale = vm.HeadScale;
						rec.IrisScale = vm.IrisScale;
						rec.ExportedAt = DateTime.Now;
						rec.StatusText = "已重建";
						ok++;
					}
					else
					{
						rec.StatusText = "重建失败";
						fail++;
					}
				}
				else
				{
					var bodyArchive = vm.RebuildKeepOriginalBases ? rec.IasBodyArchive : vm.SelectedIasBaseArmor?.Archive;
					var helmetArchive = vm.RebuildKeepOriginalBases ? rec.IasHelmetArchive : vm.SelectedIasBaseHelmet?.Archive;
					var bodyName = vm.IasBaseArmors.FirstOrDefault(b => string.Equals(b.Archive, bodyArchive, StringComparison.OrdinalIgnoreCase))?.Name;
					var helmetName = vm.IasBaseHelmets.FirstOrDefault(h => string.Equals(h.Archive, helmetArchive, StringComparison.OrdinalIgnoreCase))?.Name;
					var opts = BuildIasExportOptions(
						rec.SourcePath,
						rec.OutputDirectory,
						rec.ModName,
						rec.ModelStem,
						rec.ExtraMaterialVpks,
						bodyArchive: bodyArchive,
						helmetArchive: helmetArchive,
						bodyName: bodyName,
						helmetName: helmetName);
					var res = await iasExportService.ExportAsync(opts, progress, activeExportCts.Token);
					if (res.IsSuccess)
					{
						rec.OutputPath = res.SinglePatchZip ?? Path.GetDirectoryName(res.MainModZip) ?? rec.OutputPath;
						rec.IasBodyArchive = bodyArchive;
						rec.IasHelmetArchive = helmetArchive;
						rec.DisableEyeDilation = vm.DisableEyeDilation;
						rec.ForceOpaqueEyeMaterials = vm.ForceOpaqueEyeMaterials;
						rec.HeadScale = vm.HeadScale;
						rec.IrisScale = vm.IrisScale;
						rec.ExportedAt = DateTime.Now;
						rec.StatusText = "已重建";
						ok++;
					}
					else
					{
						rec.StatusText = "重建失败";
						fail++;
					}
				}
			}

			vm.AppendLog($"会话批量重建完成：成功 {ok}，失败 {fail}。");
			SetBottomStatusText($"✓ 批量重建完成：成功 {ok}，失败 {fail}", null);
		}
		catch (OperationCanceledException)
		{
			vm.AppendLog("批量重建已取消。");
		}
		catch (Exception ex)
		{
			vm.AppendLog($"[错误] 批量重建异常：{ex.Message}");
		}
		finally
		{
			activeExportCts?.Dispose();
			activeExportCts = null;
			vm.IsBusy = false;
			vm.CanCancelExport = false;
		}
	}

	private void SaveExportDefaults()
	{
		settings.LastOrdinaryOutputDirectory = StudioSettings.NormalizeExportDirectoryForSave(vm.OrdinaryOutputDirectory, PortablePaths.OrdinaryExportsRoot);
		settings.LastIasOutputDirectory = StudioSettings.NormalizeExportDirectoryForSave(vm.IasOutputDirectory, PortablePaths.IasExportsRoot);
		settings.ExportAsZipByDefault = vm.PackageAsZip;
		settings.HeadScale = vm.HeadScale;
		settings.IrisScale = vm.IrisScale;
		settings.Save();
	}

	private void OnWindowDragOver(object sender, DragEventArgs e)
	{
		e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
	}

	private async void OnWindowDrop(object sender, DragEventArgs e)
	{
		if (vm.IsBusy || !e.Data.GetDataPresent(DataFormats.FileDrop))
			return;
		if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
			return;

		if (paths.Length == 1)
		{
			var target = paths[0];
			var classification = await Task.Run(() => InputClassifier.ClassifyInput(target));
			switch (classification.Kind)
			{
				case StudioInputKind.IasPackage:
					await LoadIasPhysicsPackageAsync(target);
					break;
				case StudioInputKind.IasMissingMain:
				case StudioInputKind.IasMissingCompanion:
					MessageBox.Show(classification.Hint ?? "IAS 压缩包不完整。", "IAS 包提示", MessageBoxButton.OK, MessageBoxImage.Information);
					break;
				case StudioInputKind.PatchMod:
				{
					var answer = MessageBox.Show(
						$"检测到普通 HD2 补丁 Mod：{Path.GetFileName(target)}\n\n是否立即转换为 IAS 2.0 Mod？",
						"普通 Mod 转 IAS",
						MessageBoxButton.YesNo,
						MessageBoxImage.Question);
					if (answer == MessageBoxResult.Yes)
						await ConvertPatchModToIasAsync(target);
					break;
				}
				case StudioInputKind.BatchFolder:
				{
					var added = AddPathsToBatchQueue(paths);
					LeftPanelTabs.SelectedIndex = 1;
					vm.AppendLog($"已扫描拖入目录并新增 {added} 项到批量队列。");
					if (!vm.HasCurrentSource && vm.BatchJobs.Count > 0)
						await SelectSourceModelAsync(vm.BatchJobs[0].SourcePath);
					break;
				}
				default:
					await SelectSourceModelAsync(target);
					break;
			}
		}
		else
		{
			if (paths.All(SourceMaterialAutoDetector.IsVpkOrGma))
			{
				var classified = await Task.Run(() =>
					paths.Select(p => (Path: Path.GetFullPath(p), Kind: SourceMaterialAutoDetector.ClassifyVpkOrGma(p))).ToArray());
				var models = classified.Where(x => x.Kind == SourceArchiveKind.Model).Select(x => x.Path).ToArray();
				var materials = classified.Where(x => x.Kind == SourceArchiveKind.MaterialOnly).Select(x => x.Path).ToArray();
				if (models.Length == 1 && materials.Length >= 1 && models.Length + materials.Length == classified.Length)
				{
					LeftPanelTabs.SelectedIndex = 0;
					vm.AppendLog($"已按包内内容配对：模型 {Path.GetFileName(models[0])} + {materials.Length} 个附属材质包。");
					await SelectSourceModelAsync(models[0], materials);
					return;
				}
			}

			var added = AddPathsToBatchQueue(paths);
			LeftPanelTabs.SelectedIndex = 1;
			vm.AppendLog($"已扫描并添加 {added} 项到批量队列。");
			var firstSupported = paths.FirstOrDefault(ModelImportSession.IsSupportedInput)
				?? vm.BatchJobs.FirstOrDefault()?.SourcePath;
			if (firstSupported is not null)
				await SelectSourceModelAsync(firstSupported);
		}
	}

	private void ScrollLogToEnd() => LogTextBox.ScrollToEnd();

	private IasModExportOptions BuildIasExportOptions(
		string sourcePath,
		string outputDirectory,
		string modName,
		string? modelStem,
		IReadOnlyList<string> extraMaterialVpks,
		bool? withIasPhysics = null,
		string? bodyArchive = null,
		string? helmetArchive = null,
		string? bodyName = null,
		string? helmetName = null,
		IReadOnlyList<IasPhysicsRegion>? physicsRegions = null) =>
		new(
			SourcePath: sourcePath,
			OutputDirectory: outputDirectory,
			GameDataDirectory: vm.GameDataDirectory,
			ModName: modName,
			ModelStem: modelStem,
			RigGender: vm.IasRigFemale ? IasRigGender.Female : IasRigGender.Male,
			WithIasPhysics: withIasPhysics ?? vm.IasWithPhysics,
			AutoIasPhysics: vm.IasAutoPhysics,
			ExtraMaterialVpks: extraMaterialVpks,
			CustomGeneratorDirectory: settings.CustomGeneratorDirectory,
			CustomAqSdkDirectory: settings.CustomAqSdkDirectory,
			CustomTexconvPath: settings.CustomTexconvPath,
			BodyArchive: bodyArchive ?? vm.SelectedIasBaseArmor?.Archive,
			HelmetArchive: helmetArchive ?? vm.SelectedIasBaseHelmet?.Archive,
			DisableEyeDilation: vm.DisableEyeDilation,
			ForceOpaqueEyeMaterials: vm.ForceOpaqueEyeMaterials,
			HeadScale: vm.HeadScale,
			IrisScale: vm.IrisScale,
			TextureEncodingDevice: settings.TextureEncodingDevice,
			BodyName: bodyName ?? vm.SelectedIasBaseArmor?.Name,
			HelmetName: helmetName ?? vm.SelectedIasBaseHelmet?.Name,
			FullPhysics: vm.IasFullPhysics,
			EnableLilToon: vm.IasEnableLilToon,
			PhysicsRegions: physicsRegions);
}
