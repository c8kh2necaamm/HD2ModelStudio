using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;

namespace HD2ModelStudio.Core;

public sealed record PortableRuntimeStatus(
	IasPythonProbe PortablePython,
	IasPythonProbe SystemPython,
	bool GeneratorReady,
	string GeneratorSummary,
	bool AqSdkReady,
	string AqSdkSummary,
	bool TexconvReady,
	string TexconvSummary,
	bool SinglePatchConverterReady = false)
{
	public bool ReadyForOrdinaryMod => true;
	public bool ReadyForOrdinaryTextures => TexconvReady;
	public bool ReadyForIasExport => PortablePython.Ready && GeneratorReady && AqSdkReady && TexconvReady;
}

/// <summary>
/// 便携运行环境管理器：支持全部 4 项依赖（Python、IAS Generator、AQSDK、texconv.exe）的
/// 自动下载部署与本地 ZIP 离线导入，全部安装在程序目录 runtime\ 下，不污染宿主环境。
/// </summary>
public sealed class PortableRuntimeManager
{
	public const string PythonEmbedVersion = "3.12.10";
	public const string PythonEmbedUrl = "https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip";
	public const string GetPipUrl = "https://bootstrap.pypa.io/get-pip.py";

	public const string AqSdkRevision = "f999f33";
	public const string AqSdkPrimaryUrl = $"https://codeload.github.com/Estecsky/HD2SDK-AQ-Edition/zip/{AqSdkRevision}";
	public const string AqSdkMirrorUrl = $"https://github.com/Estecsky/HD2SDK-AQ-Edition/archive/{AqSdkRevision}.zip";

	public const string IasGeneratorLatestApiUrl = "https://api.github.com/repos/Estecsky/HD2-Integrated-Armor-System/releases/latest";
	public const string DirectXTexLatestApiUrl = "https://api.github.com/repos/microsoft/DirectXTex/releases/latest";

	public const string OfficialPatchConverterDllName = "HD2综合护甲系统.dll";

	public static string? ResolveGamePackageZip(string? generatorDirectory)
	{
		var dir = string.IsNullOrWhiteSpace(generatorDirectory) ? PortablePaths.IasGeneratorRoot : generatorDirectory;
		if (!Directory.Exists(dir))
			return null;

		var nested = Path.Combine(dir, "app", "Assets", "Patch", "Game.zip");
		if (File.Exists(nested))
			return nested;

		var direct = Path.Combine(dir, "Assets", "Patch", "Game.zip");
		return File.Exists(direct) ? direct : null;
	}

	public static string? ResolvePatchConverterDll(string? generatorDirectory)
	{
		if (string.IsNullOrWhiteSpace(generatorDirectory) || !Directory.Exists(generatorDirectory))
			return null;

		var inApp = Path.Combine(generatorDirectory, "app", OfficialPatchConverterDllName);
		if (File.Exists(inApp))
			return inApp;

		var inRoot = Path.Combine(generatorDirectory, OfficialPatchConverterDllName);
		if (File.Exists(inRoot))
			return inRoot;

		return null;
	}

	private sealed record CachedPythonProbe(
		string ExePath,
		long FileSize,
		long LastWriteUtcTicks,
		bool AllowSystemFallback,
		IasPythonProbe Managed,
		IasPythonProbe SystemPython);

	private static string PythonProbeCachePath => Path.Combine(PortablePaths.CacheRoot, "python_probe_cache.json");

	private static async Task<IasPythonStatus> DetectPythonWithCacheAsync(bool refresh, bool allowSystemFallback, CancellationToken ct)
	{
		var exePath = IasPreviewPython.PrivateExe;
		if (!refresh && !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
		{
			try
			{
				if (File.Exists(PythonProbeCachePath))
				{
					var info = new FileInfo(exePath);
					var cached = System.Text.Json.JsonSerializer.Deserialize<CachedPythonProbe>(
						await File.ReadAllTextAsync(PythonProbeCachePath, ct).ConfigureAwait(false));
					if (cached is not null
						&& string.Equals(cached.ExePath, info.FullName, StringComparison.OrdinalIgnoreCase)
						&& cached.FileSize == info.Length
						&& cached.LastWriteUtcTicks == info.LastWriteTimeUtc.Ticks
						&& cached.AllowSystemFallback == allowSystemFallback
						&& cached.Managed.Ready)
					{
						return new IasPythonStatus(cached.Managed, cached.SystemPython);
					}
				}
			}
			catch
			{
				// Fall back to live probe
			}
		}

		var live = await IasPreviewPython.DetectAsync(refresh, ct).ConfigureAwait(false);
		try
		{
			if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath) && live.Managed.Ready)
			{
				var info = new FileInfo(exePath);
				var record = new CachedPythonProbe(
					info.FullName, info.Length, info.LastWriteTimeUtc.Ticks,
					allowSystemFallback, live.Managed, live.SystemPython);
				Directory.CreateDirectory(PortablePaths.CacheRoot);
				await File.WriteAllTextAsync(
					PythonProbeCachePath,
					System.Text.Json.JsonSerializer.Serialize(record),
					ct).ConfigureAwait(false);
			}
		}
		catch
		{
			// Ignore cache write errors
		}
		return live;
	}

	public async Task<PortableRuntimeStatus> ProbeAsync(StudioSettings settings, bool refresh = true, CancellationToken ct = default)
	{
		IasPreviewPython.CustomRoot = PortablePaths.PythonRoot;
		IasPreviewPython.AllowSystemFallback = settings.AllowSystemPythonFallback;

		var pyStatus = await DetectPythonWithCacheAsync(refresh, settings.AllowSystemPythonFallback, ct).ConfigureAwait(false);

		var genDir = string.IsNullOrWhiteSpace(settings.CustomGeneratorDirectory)
			? PortablePaths.IasGeneratorRoot
			: settings.CustomGeneratorDirectory;
		var sdkDir = string.IsNullOrWhiteSpace(settings.CustomAqSdkDirectory)
			? PortablePaths.AqSdkRoot
			: settings.CustomAqSdkDirectory;
		var texconv = PortablePaths.ResolveTexconvPath(settings.CustomTexconvPath, sdkDir);

		var probeOptions = new IasPackagingOptions(PortablePaths.TempRoot, settings.GameDataDirectory ?? PortablePaths.TempRoot)
		{
			GeneratorDirectory = genDir,
			AqSdkDirectory = sdkDir,
			TexconvPath = texconv,
		};

		var locator = new IasDirectoryDependencyLocator();
		var resolution = locator.Locate(probeOptions, requiresTexconv: true);

		var genReady = !resolution.Errors.Any(e => e.Contains("IAS Generator", StringComparison.OrdinalIgnoreCase));
		var sdkReady = !resolution.Errors.Any(e => e.Contains("HD2SDK-AQ-Edition", StringComparison.OrdinalIgnoreCase));
		var texReady = texconv is not null && File.Exists(texconv);
		var singlePatchReady = ResolvePatchConverterDll(genDir) is not null;

		var genSummary = !genReady
			? "未安装（仅导出 IAS Mod 时需要）"
			: singlePatchReady
				? $"已就绪 ({resolution.Dependencies?.GeneratorVersion ?? "已安装"} · 支持 IAS 2.0 单包)"
				: $"已就绪 ({resolution.Dependencies?.GeneratorVersion ?? "已安装"} · 建议重新下载以启用 IAS 2.0 单包)";

		return new PortableRuntimeStatus(
			pyStatus.Managed,
			pyStatus.SystemPython,
			genReady,
			genSummary,
			sdkReady,
			sdkReady ? "已就绪" : "未安装（仅导出 IAS Mod 时需要）",
			texReady,
			texReady ? "已就绪" : "未安装（材质 BC7 编码需要 texconv.exe）",
			singlePatchReady);
	}

	/// <summary>一键自动安装所有缺失的便携依赖（Python + AQSDK + texconv.exe + IAS Generator）。</summary>
	public async Task InstallAllMissingAsync(StudioSettings settings, IProgress<string>? progress = null, CancellationToken ct = default)
	{
		var status = await ProbeAsync(settings, refresh: true, ct).ConfigureAwait(false);
		if (!status.PortablePython.Ready)
			await InstallPortablePythonAsync(progress, ct).ConfigureAwait(false);
		if (!status.AqSdkReady)
			await InstallAqSdkAsync(progress, ct).ConfigureAwait(false);

		// AQSDK 附带 deps\texconv.exe，先复查一次避免重复下载
		status = await ProbeAsync(settings, refresh: true, ct).ConfigureAwait(false);
		if (!status.TexconvReady)
			await InstallTexconvAsync(progress, ct).ConfigureAwait(false);
		if (!status.GeneratorReady || !status.SinglePatchConverterReady)
			await InstallIasGeneratorAsync(progress, ct).ConfigureAwait(false);

		progress?.Report("全部缺失的便携运行环境已安装完成。");
	}

	/// <summary>自动下载并解压兼容快照的 HD2SDK-AQ-Edition 到 runtime\ias\aqsdk\。</summary>
	public async Task InstallAqSdkAsync(IProgress<string>? progress = null, CancellationToken ct = default)
	{
		Directory.CreateDirectory(PortablePaths.TempRoot);
		var zipPath = Path.Combine(PortablePaths.TempRoot, $"aqsdk-{AqSdkRevision}.zip");

		using var http = CreateHttpClient();
		progress?.Report($"正在下载 HD2SDK-AQ-Edition ({AqSdkRevision})...");
		try
		{
			await DownloadFileWithProgressAsync(http, AqSdkPrimaryUrl, zipPath, "AQSDK", progress, ct).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			progress?.Report($"主地址失败，尝试备用地址下载 AQSDK...");
			await DownloadFileWithProgressAsync(http, AqSdkMirrorUrl, zipPath, "AQSDK", progress, ct).ConfigureAwait(false);
		}

		try { await ImportZipToDirectoryAsync(zipPath, PortablePaths.AqSdkRoot, progress, ct).ConfigureAwait(false); }
		finally { try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { } }

		// 若 AQSDK 内含 deps\texconv.exe，顺带复制到 runtime\tools\texconv.exe
		var bundledTexconv = Path.Combine(PortablePaths.AqSdkRoot, "deps", "texconv.exe");
		if (File.Exists(bundledTexconv) && !File.Exists(PortablePaths.TexconvExePath))
		{
			Directory.CreateDirectory(PortablePaths.ToolsRoot);
			File.Copy(bundledTexconv, PortablePaths.TexconvExePath, overwrite: true);
		}

		progress?.Report("HD2SDK-AQ-Edition 安装完成。");
	}

	/// <summary>自动从 Microsoft DirectXTex 最新 Release 下载 texconv.exe 到 runtime\tools\texconv.exe。</summary>
	public async Task InstallTexconvAsync(IProgress<string>? progress = null, CancellationToken ct = default)
	{
		Directory.CreateDirectory(PortablePaths.ToolsRoot);
		using var http = CreateHttpClient();

		progress?.Report("正在查询 DirectXTex 最新版本...");
		using var json = await FetchJsonAsync(http, DirectXTexLatestApiUrl, ct).ConfigureAwait(false);
		string? downloadUrl = null;
		foreach (var asset in json.RootElement.GetProperty("assets").EnumerateArray())
		{
			var name = asset.GetProperty("name").GetString() ?? "";
			if (name.Equals("texconv.exe", StringComparison.OrdinalIgnoreCase))
			{
				downloadUrl = asset.GetProperty("browser_download_url").GetString();
				break;
			}
		}

		if (string.IsNullOrWhiteSpace(downloadUrl))
			throw new InvalidDataException("在 DirectXTex 最新 Release 中未找到 texconv.exe。");

		var tempPath = Path.Combine(PortablePaths.TempRoot, "texconv.exe.tmp");
		await DownloadFileWithProgressAsync(http, downloadUrl, tempPath, "texconv.exe", progress, ct).ConfigureAwait(false);
		File.Move(tempPath, PortablePaths.TexconvExePath, overwrite: true);
		progress?.Report($"texconv.exe 已安装到 {PortablePaths.TexconvExePath}");
	}

	/// <summary>自动从 Estecsky/HD2-Integrated-Armor-System 最新 Release 下载并部署 IAS Generator 到 runtime\ias\generator\。</summary>
	public async Task InstallIasGeneratorAsync(IProgress<string>? progress = null, CancellationToken ct = default)
	{
		Directory.CreateDirectory(PortablePaths.TempRoot);
		using var http = CreateHttpClient();

		progress?.Report("正在查询 IAS Generator 最新 Release...");
		using var json = await FetchJsonAsync(http, IasGeneratorLatestApiUrl, ct).ConfigureAwait(false);
		var tag = json.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "latest" : "latest";

		string? zipAssetUrl = null;
		string? zipAssetName = null;
		foreach (var asset in json.RootElement.GetProperty("assets").EnumerateArray())
		{
			var name = asset.GetProperty("name").GetString() ?? "";
			var url = asset.GetProperty("browser_download_url").GetString();
			if (string.IsNullOrWhiteSpace(url)) continue;

			// 优先选择便携 ZIP 压缩包（含 Generator 或 Portable 字样）
			if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			{
				zipAssetName = name;
				zipAssetUrl = url;
				if (name.Contains("Generator", StringComparison.OrdinalIgnoreCase) || name.Contains("Portable", StringComparison.OrdinalIgnoreCase))
					break;
			}
		}

		if (string.IsNullOrWhiteSpace(zipAssetUrl))
		{
			// 若 Release 只有源码包或 .exe 安装器，则回退尝试 zipball_url（含 runtime/companion）
			if (json.RootElement.TryGetProperty("zipball_url", out var zipball) && !string.IsNullOrWhiteSpace(zipball.GetString()))
			{
				zipAssetUrl = zipball.GetString();
				zipAssetName = $"IAS-Generator-{tag}.zip";
			}
			else
			{
				throw new InvalidDataException($"IAS Release {tag} 未提供可直接解压的 ZIP 资产，请手动下载后使用「导入本地 ZIP」。");
			}
		}

		var zipPath = Path.Combine(PortablePaths.TempRoot, zipAssetName ?? "ias-generator.zip");
		await DownloadFileWithProgressAsync(http, zipAssetUrl!, zipPath, $"IAS Generator ({tag})", progress, ct).ConfigureAwait(false);
		try { await ImportZipToDirectoryAsync(zipPath, PortablePaths.IasGeneratorRoot, progress, ct).ConfigureAwait(false); }
		finally { try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { } }
		progress?.Report($"IAS Generator ({tag}) 安装完成。");
	}

	public Task ImportZipToDirectoryAsync(string zipPath, string destinationDirectory, IProgress<string>? progress = null, CancellationToken ct = default) =>
		Task.Run(() =>
		{
			ct.ThrowIfCancellationRequested();
			if (!File.Exists(zipPath))
				throw new FileNotFoundException($"找不到压缩包：{zipPath}", zipPath);

			progress?.Report($"正在解压 {Path.GetFileName(zipPath)} 到便携目录...");
			if (Directory.Exists(destinationDirectory))
				Directory.Delete(destinationDirectory, recursive: true);
			Directory.CreateDirectory(destinationDirectory);

			ZipFile.ExtractToDirectory(zipPath, destinationDirectory, overwriteFiles: true);

			var entries = Directory.GetFileSystemEntries(destinationDirectory);
			if (entries.Length == 1 && Directory.Exists(entries[0]))
			{
				var nested = entries[0];
				var tempFlatten = destinationDirectory + "_flatten_" + Guid.NewGuid().ToString("N")[..6];
				Directory.Move(nested, tempFlatten);
				Directory.Delete(destinationDirectory, recursive: true);
				Directory.Move(tempFlatten, destinationDirectory);
			}

			// 兼容官方 HD2-IAS_*_Offline_Update.zip（外层包含 feed.signed.json + 内层 release.zip）：
			// 纯 ZIP 二层解包，提取 app/ 下的核心程序集（含 HD2综合护甲系统.dll 单包转换器与 Assets/Patch/Worker.zip），
			// 跳过任何 .exe/.msi 安装器，不执行外部安装程序、不写注册表。
			var nestedReleaseZip = Path.Combine(destinationDirectory, "release.zip");
			if (File.Exists(nestedReleaseZip))
			{
				progress?.Report("检测到 IAS 离线更新套娃包（release.zip），正在便携提取核心组件与 IAS 2.0 单包转换器...");
				using (var inner = ZipFile.OpenRead(nestedReleaseZip))
				{
					var extracted = 0;
					foreach (var entry in inner.Entries)
					{
						ct.ThrowIfCancellationRequested();
						if (string.IsNullOrEmpty(entry.Name))
							continue;
						var norm = entry.FullName.Replace('\\', '/');
						var isInstallerOrDebug =
							norm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
							norm.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
							norm.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase);

						var needed =
							(!isInstallerOrDebug && norm.StartsWith("app/", StringComparison.OrdinalIgnoreCase)) ||
							norm.StartsWith("app/Assets/Patch/", StringComparison.OrdinalIgnoreCase) ||
							norm.StartsWith("Assets/Patch/", StringComparison.OrdinalIgnoreCase) ||
							norm.StartsWith("runtime/", StringComparison.OrdinalIgnoreCase) ||
							norm.StartsWith("Generator/", StringComparison.OrdinalIgnoreCase) ||
							norm.EndsWith("generator.json", StringComparison.OrdinalIgnoreCase) ||
							norm.EndsWith("bundle.json", StringComparison.OrdinalIgnoreCase) ||
							norm.EndsWith("update_notes.json", StringComparison.OrdinalIgnoreCase);
						if (!needed)
							continue;

						var targetPath = Path.GetFullPath(Path.Combine(destinationDirectory, norm));
						if (!targetPath.StartsWith(Path.GetFullPath(destinationDirectory), StringComparison.OrdinalIgnoreCase))
							continue;
						Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
						entry.ExtractToFile(targetPath, overwrite: true);
						extracted++;
					}
					progress?.Report($"已从 release.zip 便携提取 {extracted} 个核心文件（含 IAS 2.0 单包转换器，未执行任何安装程序）。");
				}
				File.Delete(nestedReleaseZip);
			}

			progress?.Report($"已导入到 {destinationDirectory}");
		}, ct);

	public async Task InstallPortablePythonAsync(IProgress<string>? progress = null, CancellationToken ct = default)
	{
		Directory.CreateDirectory(PortablePaths.TempRoot);
		var zipPath = Path.Combine(PortablePaths.TempRoot, $"python-{PythonEmbedVersion}-embed-amd64.zip");
		var getPipPath = Path.Combine(PortablePaths.TempRoot, "get-pip.py");

		using var http = CreateHttpClient();
		await DownloadFileWithProgressAsync(http, PythonEmbedUrl, zipPath, $"Python {PythonEmbedVersion}", progress, ct).ConfigureAwait(false);

		progress?.Report("正在解压到 runtime\\python...");
		if (Directory.Exists(PortablePaths.PythonRoot))
			Directory.Delete(PortablePaths.PythonRoot, recursive: true);
		Directory.CreateDirectory(PortablePaths.PythonRoot);
		ZipFile.ExtractToDirectory(zipPath, PortablePaths.PythonRoot, overwriteFiles: true);

		var pthFile = Directory.EnumerateFiles(PortablePaths.PythonRoot, "python*._pth").FirstOrDefault();
		if (pthFile is not null)
		{
			var lines = (await File.ReadAllLinesAsync(pthFile, ct).ConfigureAwait(false)).ToList();
			var patched = lines.Select(line => line.Trim() == "#import site" ? "import site" : line).ToList();
			if (!patched.Any(l => l.Trim().Equals("Lib\\site-packages", StringComparison.OrdinalIgnoreCase)))
				patched.Add("Lib\\site-packages");
			await File.WriteAllLinesAsync(pthFile, patched, ct).ConfigureAwait(false);
		}

		Directory.CreateDirectory(Path.Combine(PortablePaths.PythonRoot, "Lib", "site-packages"));

		progress?.Report("正在引导便携版 pip...");
		await DownloadFileWithProgressAsync(http, GetPipUrl, getPipPath, "get-pip.py", progress, ct).ConfigureAwait(false);
		await RunIsolatedPythonAsync(PortablePaths.PythonExePath, [getPipPath, "--no-warn-script-location"], progress, ct).ConfigureAwait(false);

		progress?.Report("正在便携环境内安装 numpy 与 lupa...");
		await RunIsolatedPythonAsync(
			PortablePaths.PythonExePath,
			["-m", "pip", "install", "--no-cache-dir", "--no-warn-script-location", "numpy", "lupa"],
			progress,
			ct).ConfigureAwait(false);

		progress?.Report("便携 Python 环境安装完成。");
	}

	private static HttpClient CreateHttpClient()
	{
		var client = new HttpClient { Timeout = TimeSpan.FromMinutes(6) };
		var ver = typeof(PortableRuntimeManager).Assembly.GetName().Version;
		var verText = ver is null ? "0.0.0" : $"{ver.Major}.{ver.Minor}.{ver.Build}";
		client.DefaultRequestHeaders.UserAgent.ParseAdd($"HD2ModelStudio/{verText}");
		return client;
	}

	private static async Task<JsonDocument> FetchJsonAsync(HttpClient http, string url, CancellationToken ct)
	{
		using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
		response.EnsureSuccessStatusCode();
		await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
		return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
	}

	private static async Task DownloadFileWithProgressAsync(
		HttpClient http,
		string url,
		string destination,
		string label,
		IProgress<string>? progress,
		CancellationToken ct)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
		using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
		response.EnsureSuccessStatusCode();

		var totalBytes = response.Content.Headers.ContentLength;
		await using var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
		await using var dst = File.Create(destination);

		var buffer = new byte[81920];
		long received = 0;
		var lastReport = 0L;

		while (true)
		{
			var read = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
			if (read == 0) break;
			await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
			received += read;

			var now = Environment.TickCount64;
			if (now - lastReport >= 250)
			{
				lastReport = now;
				var msg = totalBytes is > 0
					? $"正在下载 {label}：{received / 1048576.0:F1} / {totalBytes.Value / 1048576.0:F1} MB ({received * 100.0 / totalBytes.Value:F0}%)"
					: $"正在下载 {label}：{received / 1048576.0:F1} MB";
				progress?.Report(msg);
			}
		}
	}

	private static async Task RunIsolatedPythonAsync(
		string pythonExe,
		string[] args,
		IProgress<string>? progress,
		CancellationToken ct)
	{
		var psi = PortablePaths.CreateIsolatedPythonStartInfo(pythonExe, args);
		using var proc = new Process { StartInfo = psi };
		proc.Start();
		var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
		var stderrTask = proc.StandardError.ReadToEndAsync(ct);
		await proc.WaitForExitAsync(ct).ConfigureAwait(false);
		var stdout = await stdoutTask.ConfigureAwait(false);
		var stderr = await stderrTask.ConfigureAwait(false);

		if (proc.ExitCode != 0)
			throw new InvalidOperationException($"便携 Python 命令失败 (退出码 {proc.ExitCode})：\n{stderr}\n{stdout}");

		if (!string.IsNullOrWhiteSpace(stdout))
			progress?.Report(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last().Trim());
	}
}
