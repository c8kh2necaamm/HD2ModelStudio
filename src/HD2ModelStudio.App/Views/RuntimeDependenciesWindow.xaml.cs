using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using HD2ModelStudio.Core;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;
using Microsoft.Win32;

namespace HD2ModelStudio.App.Views;

public partial class RuntimeDependenciesWindow : Window
{
	private readonly StudioSettings settings;
	private readonly PortableRuntimeManager manager;
	private CancellationTokenSource? activeCts;
	private bool suppressToggle;
	private bool suppressDeviceChange;
	private string? detectedBlenderPath;

	private sealed record TexconvDeviceItem(string Id, string Label);

	public RuntimeDependenciesWindow(StudioSettings settings, PortableRuntimeManager manager)
	{
		InitializeComponent();
		this.settings = settings;
		this.manager = manager;

		PythonPathText.Text = $"部署目录：{PortablePaths.PythonRoot}";
		AqSdkPathText.Text = $"部署目录：{PortablePaths.AqSdkRoot}";
		TexconvPathText.Text = $"部署路径：{PortablePaths.TexconvExePath}";
		UpdateGeneratorPathLabel();

		suppressToggle = true;
		AllowSystemFallbackCheck.IsChecked = settings.AllowSystemPythonFallback;
		suppressToggle = false;

		Loaded += async (_, _) => await RefreshAsync();
		Closed += (_, _) => activeCts?.Cancel();
	}

	private void UpdateGeneratorPathLabel()
	{
		var genDir = string.IsNullOrWhiteSpace(settings.CustomGeneratorDirectory)
			? PortablePaths.IasGeneratorRoot
			: settings.CustomGeneratorDirectory;
		GeneratorPathText.Text = $"当前目录：{genDir}";
	}

	private void RefreshBlenderStatus()
	{
		BlenderLocator.ConfiguredPath = settings.CustomBlenderPath;
		var (path, origin) = BlenderLocator.Inspect();
		detectedBlenderPath = path;
		ClearBlenderButton.IsEnabled = !string.IsNullOrWhiteSpace(settings.CustomBlenderPath);
		OpenBlenderFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(path) && File.Exists(path);

		if (path is not null && origin == BlenderLocator.Source.Saved)
		{
			BlenderStatusText.Text = "已就绪（手动指定 Blender 5.3）";
			BlenderPathText.Text = $"当前路径：{path}";
		}
		else if (path is not null && origin == BlenderLocator.Source.Detected)
		{
			BlenderStatusText.Text = "已就绪（自动检测到 Blender 5.3）";
			BlenderPathText.Text = $"当前路径：{path}";
		}
		else
		{
			BlenderStatusText.Text = "未配置（仅导入 .blend 时需要，其他格式不受影响 · 仅支持 5.3）";
			BlenderPathText.Text = "当前路径：未检测到 Blender 5.3";
		}
	}

	private async Task RefreshAsync()
	{
		ProgressText.Text = "正在检测便携目录运行环境...";
		try
		{
			UpdateGeneratorPathLabel();
			var status = await manager.ProbeAsync(settings, refresh: true);
			PythonStatusText.Text = status.PortablePython.Ready
				? $"已就绪：{status.PortablePython.Status}"
				: "未安装（点击右侧「自动下载」）";
			GeneratorStatusText.Text = status.GeneratorSummary;
			AqSdkStatusText.Text = status.AqSdkSummary;
			TexconvStatusText.Text = status.TexconvSummary;
			RefreshBlenderStatus();
			await RefreshTextureDevicesAsync();
			ProgressText.Text = status.ReadyForIasExport
				? "所有 IAS 与材质转换依赖均已就绪。"
				: "检测完成。缺少的组件可点击「自动下载」或顶部「一键安装全部缺失依赖」。";
		}
		catch (Exception ex)
		{
			ProgressText.Text = $"检测失败：{ex.Message}";
		}
	}

	private async Task RefreshTextureDevicesAsync()
	{
		var items = new List<TexconvDeviceItem>();
		var texconv = PortablePaths.ResolveTexconvPath(settings.CustomTexconvPath, settings.CustomAqSdkDirectory)
			?? Bc7Encoder.Locate(Environment.GetEnvironmentVariable("HD2_TEXCONV"));
		IReadOnlyList<TexconvAdapter> adapters = [];
		if (texconv is not null)
		{
			try { adapters = await TexconvAdapters.ReadAsync(texconv); }
			catch { adapters = []; }
		}

		var autoLabel = adapters.Count > 0 ? $"自动（{adapters[0].Name}）" : "自动（优先可用 GPU）";
		items.Add(new TexconvDeviceItem(TexconvAdapters.Automatic, autoLabel));
		foreach (var adapter in adapters)
			items.Add(new TexconvDeviceItem(adapter.Id, $"GPU {adapter.Index}：{adapter.Name}"));
		items.Add(new TexconvDeviceItem(TexconvAdapters.Cpu, "CPU（-nogpu）"));

		var saved = string.IsNullOrWhiteSpace(settings.TextureEncodingDevice)
			? TexconvAdapters.Automatic
			: settings.TextureEncodingDevice;
		if (!items.Any(i => i.Id.Equals(saved, StringComparison.OrdinalIgnoreCase)))
			items.Add(new TexconvDeviceItem(saved, $"已保存显卡（未检测到：{saved}）"));

		suppressDeviceChange = true;
		TextureDeviceCombo.ItemsSource = items;
		TextureDeviceCombo.SelectedItem = items.FirstOrDefault(i => i.Id.Equals(saved, StringComparison.OrdinalIgnoreCase)) ?? items[0];
		suppressDeviceChange = false;
	}

	private void OnTextureDeviceChanged(object sender, SelectionChangedEventArgs e)
	{
		if (suppressDeviceChange || TextureDeviceCombo.SelectedItem is not TexconvDeviceItem item)
			return;
		settings.TextureEncodingDevice = item.Id;
		settings.Save();
		ProgressText.Text = $"贴图编码设备已设置为：{item.Label}";
	}

	private async Task RunInstallActionAsync(Func<IProgress<string>, CancellationToken, Task> action)
	{
		SetBusy(true);
		activeCts = new CancellationTokenSource();
		try
		{
			var progress = new Progress<string>(msg => ProgressText.Text = msg);
			await action(progress, activeCts.Token);
			await RefreshAsync();
		}
		catch (OperationCanceledException)
		{
			ProgressText.Text = "已取消当前下载/安装任务。";
		}
		catch (Exception ex)
		{
			MessageBox.Show($"安装失败：\n{ex.Message}", "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
			ProgressText.Text = $"失败：{ex.Message}";
		}
		finally
		{
			activeCts?.Dispose();
			activeCts = null;
			SetBusy(false);
		}
	}

	private void SetBusy(bool busy)
	{
		InstallAllButton.IsEnabled = !busy;
		InstallPythonButton.IsEnabled = !busy;
		DownloadGeneratorButton.IsEnabled = !busy;
		SelectGeneratorDirButton.IsEnabled = !busy;
		DownloadAqSdkButton.IsEnabled = !busy;
		DownloadTexconvButton.IsEnabled = !busy;
		SelectBlenderDirButton.IsEnabled = !busy;
		CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
	}

	private async void OnInstallAllClick(object sender, RoutedEventArgs e) =>
		await RunInstallActionAsync((p, ct) => manager.InstallAllMissingAsync(settings, p, ct));

	private async void OnInstallPythonClick(object sender, RoutedEventArgs e) =>
		await RunInstallActionAsync((p, ct) => manager.InstallPortablePythonAsync(p, ct));

	private async void OnDownloadGeneratorClick(object sender, RoutedEventArgs e) =>
		await RunInstallActionAsync((p, ct) => manager.InstallIasGeneratorAsync(p, ct));

	private async void OnDownloadAqSdkClick(object sender, RoutedEventArgs e) =>
		await RunInstallActionAsync((p, ct) => manager.InstallAqSdkAsync(p, ct));

	private async void OnDownloadTexconvClick(object sender, RoutedEventArgs e) =>
		await RunInstallActionAsync((p, ct) => manager.InstallTexconvAsync(p, ct));

	private async void OnImportGeneratorZipClick(object sender, RoutedEventArgs e) =>
		await ImportZipAsync("选择 IAS Generator 压缩包 (.zip)", PortablePaths.IasGeneratorRoot);

	private async void OnImportAqSdkZipClick(object sender, RoutedEventArgs e) =>
		await ImportZipAsync("选择 HD2SDK-AQ-Edition 压缩包 (.zip)", PortablePaths.AqSdkRoot);

	private async Task ImportZipAsync(string title, string destination)
	{
		var dialog = new OpenFileDialog { Title = title, Filter = "ZIP 压缩包 (*.zip)|*.zip" };
		if (dialog.ShowDialog(this) != true) return;
		await RunInstallActionAsync((p, ct) => manager.ImportZipToDirectoryAsync(dialog.FileName, destination, p, ct));
	}

	private async void OnSelectGeneratorDirClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFolderDialog
		{
			Title = "选择 IAS Generator 目录（或其上层目录）",
			InitialDirectory = Directory.Exists(settings.CustomGeneratorDirectory)
				? settings.CustomGeneratorDirectory
				: (Directory.Exists(PortablePaths.IasGeneratorRoot) ? PortablePaths.IasGeneratorRoot : null),
		};
		if (dialog.ShowDialog(this) != true)
			return;

		var resolved = ResolveGeneratorDirectoryCandidate(dialog.FolderName);
		if (resolved is null)
		{
			MessageBox.Show(
				$"在所选目录及其一级子目录中未检测到有效的 IAS Generator：\n{dialog.FolderName}",
				"未识别到 IAS Generator",
				MessageBoxButton.OK,
				MessageBoxImage.Warning);
			return;
		}

		settings.CustomGeneratorDirectory = string.Equals(
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved)),
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(PortablePaths.IasGeneratorRoot)),
			StringComparison.OrdinalIgnoreCase)
			? null
			: resolved;
		settings.Save();
		ProgressText.Text = $"已指定 IAS Generator 目录：{resolved}";
		await RefreshAsync();
	}

	private static string? ResolveGeneratorDirectoryCandidate(string selectedDir)
	{
		var candidates = new List<string> { selectedDir };
		try
		{
			candidates.AddRange(Directory.EnumerateDirectories(selectedDir, "*", SearchOption.TopDirectoryOnly));
		}
		catch
		{
			return null;
		}

		foreach (var dir in candidates)
		{
			if (File.Exists(Path.Combine(dir, "generator.json"))
				|| PortableRuntimeManager.ResolvePatchConverterDll(dir) is not null
				|| File.Exists(Path.Combine(dir, "HD2-Integrated-Armor-System.exe")))
			{
				return dir;
			}
		}

		return null;
	}

	private async void OnSelectTexconvClick(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog { Title = "选择 texconv.exe", Filter = "texconv.exe|texconv.exe|可执行文件 (*.exe)|*.exe" };
		if (dialog.ShowDialog(this) != true) return;

		try
		{
			Directory.CreateDirectory(PortablePaths.ToolsRoot);
			File.Copy(dialog.FileName, PortablePaths.TexconvExePath, overwrite: true);
			settings.CustomTexconvPath = null;
			settings.Save();
			ProgressText.Text = $"已复制到便携目录：{PortablePaths.TexconvExePath}";
			await RefreshAsync();
		}
		catch (Exception ex)
		{
			MessageBox.Show($"复制 texconv.exe 失败：\n{ex.Message}", "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private void OnSelectBlenderDirClick(object sender, RoutedEventArgs e)
	{
		var initial = !string.IsNullOrWhiteSpace(settings.CustomBlenderPath)
			? Path.GetDirectoryName(settings.CustomBlenderPath)
			: (!string.IsNullOrWhiteSpace(detectedBlenderPath) ? Path.GetDirectoryName(detectedBlenderPath) : null);

		var dialog = new OpenFolderDialog
		{
			Title = "选择 Blender 5.3 安装目录（或其上层目录）",
			InitialDirectory = Directory.Exists(initial) ? initial : null,
		};
		if (dialog.ShowDialog(this) != true)
			return;

		var exe = ResolveBlenderCandidate(dialog.FolderName);
		if (exe is null)
		{
			MessageBox.Show(
				$"在所选目录及其一级子目录中未找到兼容的 Blender 5.3（blender.exe）：\n{dialog.FolderName}",
				"未识别到 Blender 5.3",
				MessageBoxButton.OK,
				MessageBoxImage.Warning);
			return;
		}

		settings.CustomBlenderPath = exe;
		settings.Save();
		BlenderLocator.ConfiguredPath = exe;
		RefreshBlenderStatus();
		ProgressText.Text = $"已指定 Blender 5.3：{exe}";
	}

	private static string? ResolveBlenderCandidate(string selectedDir)
	{
		var candidates = new List<string> { Path.Combine(selectedDir, "blender.exe") };
		try
		{
			foreach (var sub in Directory.EnumerateDirectories(selectedDir, "*", SearchOption.TopDirectoryOnly))
				candidates.Add(Path.Combine(sub, "blender.exe"));
		}
		catch
		{
			return null;
		}

		return candidates.FirstOrDefault(BlenderLocator.IsCompatible);
	}

	private void OnClearBlenderClick(object sender, RoutedEventArgs e)
	{
		settings.CustomBlenderPath = null;
		settings.Save();
		BlenderLocator.ConfiguredPath = null;
		RefreshBlenderStatus();
		ProgressText.Text = "已清除手动指定的 Blender 路径。";
	}

	private async void OnAllowSystemFallbackChanged(object sender, RoutedEventArgs e)
	{
		if (suppressToggle) return;
		settings.AllowSystemPythonFallback = AllowSystemFallbackCheck.IsChecked == true;
		settings.Save();
		await RefreshAsync();
	}

	private void OnCancelClick(object sender, RoutedEventArgs e) => activeCts?.Cancel();

	private static void OpenDirectory(string path)
	{
		Directory.CreateDirectory(path);
		Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
	}

	private void OnOpenPythonFolderClick(object sender, RoutedEventArgs e) => OpenDirectory(PortablePaths.PythonRoot);

	private void OnOpenGeneratorFolderClick(object sender, RoutedEventArgs e)
	{
		var genDir = string.IsNullOrWhiteSpace(settings.CustomGeneratorDirectory)
			? PortablePaths.IasGeneratorRoot
			: settings.CustomGeneratorDirectory;
		OpenDirectory(genDir);
	}

	private void OnOpenAqSdkFolderClick(object sender, RoutedEventArgs e) => OpenDirectory(PortablePaths.AqSdkRoot);

	private void OnOpenTexconvFolderClick(object sender, RoutedEventArgs e) => OpenDirectory(PortablePaths.ToolsRoot);

	private void OnOpenBlenderFolderClick(object sender, RoutedEventArgs e)
	{
		if (!string.IsNullOrWhiteSpace(detectedBlenderPath) && File.Exists(detectedBlenderPath))
		{
			var dir = Path.GetDirectoryName(detectedBlenderPath);
			if (!string.IsNullOrWhiteSpace(dir))
				OpenDirectory(dir);
		}
	}

	private void OnOpenRuntimeFolderClick(object sender, RoutedEventArgs e) => OpenDirectory(PortablePaths.RuntimeRoot);

	private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

	private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
