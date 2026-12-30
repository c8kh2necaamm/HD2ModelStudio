using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;

namespace HD2ModelStudio.Core;

public sealed record IasBaseArchiveOption(string Archive, string DisplayLabel, string Name = "", uint SetId = 0, uint DlcId = 0);

public sealed record IasModExportOptions(
	string SourcePath,
	string OutputDirectory,
	string GameDataDirectory,
	string ModName,
	string? ModelStem = null,
	IasRigGender RigGender = IasRigGender.Female,
	bool WithIasPhysics = true,
	bool AutoIasPhysics = false,
	IReadOnlyList<string>? ExtraMaterialVpks = null,
	string? CustomGeneratorDirectory = null,
	string? CustomAqSdkDirectory = null,
	string? CustomTexconvPath = null,
	string? BodyArchive = null,
	string? HelmetArchive = null,
	bool DisableEyeDilation = false,
	bool ForceOpaqueEyeMaterials = false,
	double HeadScale = 8.0 / 7.0,
	double IrisScale = 1.0,
	string? TextureEncodingDevice = null,
	string? BodyName = null,
	string? HelmetName = null,
	bool FullPhysics = false,
	bool EnableLilToon = false,
	IReadOnlyList<IasPhysicsRegion>? PhysicsRegions = null);

public sealed record IasModExportOutcome(
	bool IsSuccess,
	string? SinglePatchZip,
	string? MainModZip,
	string? CompanionZip,
	string? PreviewStageDirectory,
	bool UsedSinglePatchMode,
	IReadOnlyList<string> Warnings,
	IReadOnlyList<string> Errors);

/// <summary>
/// 按需触发的 IAS Mod 打包服务封装：
/// 第 1 步在临时工作区生成标准双包（供原版 IAS 3D 浏览器实时预览），
/// 第 2 步自动调用官方 HD2综合护甲系统.dll 的 PatchConversion.Run 将其封装为最新 IAS 2.0 单包（*_Patch.zip）输出到目标目录。
/// </summary>
public sealed class IasModExportService
{
	private static readonly SemaphoreSlim PatchConverterLock = new(1, 1);

	public static async Task<(IReadOnlyList<IasBaseArchiveOption> Bodies, IReadOnlyList<IasBaseArchiveOption> Helmets)> LoadCompatibleTargetsAsync(
		GameDataWorkspace workspace,
		string? customAqSdkDirectory = null,
		CancellationToken ct = default)
	{
		var aqSdkDir = string.IsNullOrWhiteSpace(customAqSdkDirectory)
			? PortablePaths.AqSdkRoot
			: customAqSdkDirectory;

		if (!Directory.Exists(aqSdkDir) || !GameDataWorkspace.IsValidGameDataDirectory(workspace.GameDataDirectory))
			return ([], []);

		var targets = await IasPackagingService.GetVpkTargetsAsync(aqSdkDir, workspace.GameDataDirectory, ct).ConfigureAwait(false);

		var armorByArchive = workspace.ArmorTargets
			.GroupBy(a => a.RawRecord.ArchiveHash.ToString("x16"), StringComparer.OrdinalIgnoreCase)
			.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

		var helmetByArchive = workspace.HelmetTargets
			.GroupBy(h => h.RawRecord.ArchiveHash.ToString("x16"), StringComparer.OrdinalIgnoreCase)
			.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

		var bodies = targets.BodyArchives
			.Select(a => armorByArchive.TryGetValue(a, out var info)
				? new IasBaseArchiveOption(a, $"{info.Name} ({a})", info.Name, info.RawRecord.SetId, info.RawRecord.DlcId)
				: new IasBaseArchiveOption(a, $"底子护甲 ({a})", "", 0, 0))
			.OrderBy(o => GameDataWorkspace.IsUnnamedPlaceholder(o.Name) ? 1 : 0)
			.ThenBy(o => o.DisplayLabel, StringComparer.OrdinalIgnoreCase)
			.ToArray();

		var helmets = targets.HelmetArchives
			.Select(a => helmetByArchive.TryGetValue(a, out var info)
				? new IasBaseArchiveOption(a, $"{info.Name} ({a})", info.Name, info.RawRecord.SetId, info.RawRecord.DlcId)
				: new IasBaseArchiveOption(a, $"底子头盔 ({a})", "", 0, 0))
			.OrderBy(o => GameDataWorkspace.IsUnnamedPlaceholder(o.Name) ? 1 : 0)
			.ThenBy(o => o.DisplayLabel, StringComparer.OrdinalIgnoreCase)
			.ToArray();

		return (bodies, helmets);
	}

	private static readonly System.Text.RegularExpressions.Regex IasArmorCodeRegex =
		new(@"^[A-Za-z]{1,4}[-–—]?\d{1,4}[A-Za-z]?", System.Text.RegularExpressions.RegexOptions.Compiled);

	private static string NormalizeIasName(string? name) =>
		string.IsNullOrWhiteSpace(name)
			? ""
			: System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"\s+", " ").ToLowerInvariant();

	private static string? ExtractIasCode(string? name)
	{
		if (string.IsNullOrWhiteSpace(name)) return null;
		var m = IasArmorCodeRegex.Match(name.Trim());
		return m.Success ? m.Value.Replace('–', '-').Replace('—', '-').ToUpperInvariant() : null;
	}

	private static int CommonIasPrefixLen(string a, string b)
	{
		var n = Math.Min(a.Length, b.Length);
		int i = 0;
		while (i < n && char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[i])) i++;
		return i;
	}

	public static IasBaseArchiveOption? FindMatchingIasHelmet(
		IasBaseArchiveOption armor,
		IReadOnlyList<IasBaseArchiveOption> helmets)
	{
		if (helmets.Count == 0 || GameDataWorkspace.IsUnnamedPlaceholder(armor.Name))
			return null;

		var namedHelmets = helmets.Where(h => !GameDataWorkspace.IsUnnamedPlaceholder(h.Name)).ToList();
		if (namedHelmets.Count == 0)
			return null;

		var armorNorm = NormalizeIasName(armor.Name);
		var armorCode = ExtractIasCode(armor.Name);

		if (armor.SetId != 0 && !string.IsNullOrEmpty(armorNorm))
		{
			var exactSet = namedHelmets.FirstOrDefault(h =>
				h.SetId == armor.SetId && NormalizeIasName(h.Name) == armorNorm);
			if (exactSet is not null) return exactSet;
		}

		if (!string.IsNullOrEmpty(armorNorm))
		{
			var exactName = namedHelmets.FirstOrDefault(h => NormalizeIasName(h.Name) == armorNorm);
			if (exactName is not null) return exactName;
		}

		if (!string.IsNullOrEmpty(armorCode))
		{
			var byCode = namedHelmets
				.Where(h => string.Equals(ExtractIasCode(h.Name), armorCode, StringComparison.OrdinalIgnoreCase))
				.OrderByDescending(h => armor.SetId != 0 && h.SetId == armor.SetId ? 1 : 0)
				.ThenByDescending(h => h.DlcId == armor.DlcId ? 1 : 0)
				.ThenByDescending(h => CommonIasPrefixLen(h.Name, armor.Name))
				.FirstOrDefault();
			if (byCode is not null) return byCode;
		}

		if (armor.SetId != 0)
		{
			return namedHelmets
				.Where(h => h.SetId == armor.SetId)
				.OrderByDescending(h => h.DlcId == armor.DlcId ? 1 : 0)
				.ThenByDescending(h => CommonIasPrefixLen(h.Name, armor.Name))
				.FirstOrDefault();
		}

		return null;
	}

	public async Task<IasModExportOutcome> ExportAsync(
		IasModExportOptions options,
		IProgress<string>? progress = null,
		CancellationToken ct = default)
	{
		var generatorDir = string.IsNullOrWhiteSpace(options.CustomGeneratorDirectory)
			? PortablePaths.IasGeneratorRoot
			: options.CustomGeneratorDirectory;
		var aqSdkDir = string.IsNullOrWhiteSpace(options.CustomAqSdkDirectory)
			? PortablePaths.AqSdkRoot
			: options.CustomAqSdkDirectory;
		var texconv = PortablePaths.ResolveTexconvPath(options.CustomTexconvPath, aqSdkDir);

		var bodyArchive = options.BodyArchive;
		var helmetArchive = options.HelmetArchive;

		// 自动补全或校验 IAS 底子护甲与底子头盔（避免未选 --body-archive / --helmet-archive 导致打包失败）
		if (Directory.Exists(aqSdkDir) && GameDataWorkspace.IsValidGameDataDirectory(options.GameDataDirectory))
		{
			try
			{
				var targets = await IasPackagingService.GetVpkTargetsAsync(aqSdkDir, options.GameDataDirectory, ct).ConfigureAwait(false);
				if (string.IsNullOrWhiteSpace(bodyArchive) ||
					!targets.BodyArchives.Contains(bodyArchive, StringComparer.OrdinalIgnoreCase))
				{
					bodyArchive = targets.BodyArchives.FirstOrDefault();
					if (!string.IsNullOrWhiteSpace(bodyArchive))
						progress?.Report($"已自动匹配兼容 IAS 底子护甲：{bodyArchive}");
				}

				if (string.IsNullOrWhiteSpace(helmetArchive) ||
					!targets.HelmetArchives.Contains(helmetArchive, StringComparer.OrdinalIgnoreCase))
				{
					helmetArchive = targets.HelmetArchives.FirstOrDefault();
					if (!string.IsNullOrWhiteSpace(helmetArchive))
						progress?.Report($"已自动匹配兼容 IAS 底子头盔：{helmetArchive}");
				}
			}
			catch
			{
				// 交由下游 IasPackagingService 输出精确依赖诊断
			}
		}

		var effectiveSourcePath = PmxLooseSourceStaging.EnsureStagedZip(options.SourcePath);
		var safeName = ExportNameFormatter.BuildIasName(options.ModName);
		Directory.CreateDirectory(PortablePaths.TempRoot);
		var stageDir = Path.Combine(
			PortablePaths.TempRoot,
			$"ias_stage_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");

		var effectiveStem = ModelImportSession.ResolveEffectiveModelStem(effectiveSourcePath, options.ModelStem, out var autoPickNote);
		if (!string.IsNullOrWhiteSpace(autoPickNote))
			progress?.Report(autoPickNote);

		var pkgOptions = new IasPackagingOptions(stageDir, options.GameDataDirectory)
		{
			Name = safeName,
			ModelStem = effectiveStem,
			RigGender = options.RigGender,
			WithIasPhys = options.WithIasPhysics,
			FullPhysics = options.WithIasPhysics && options.FullPhysics,
			AutoIasPhysics = options.WithIasPhysics && options.AutoIasPhysics,
			PhysicsRegions = options.PhysicsRegions ?? [],
			GeneratorDirectory = generatorDir,
			AqSdkDirectory = aqSdkDir,
			TexconvPath = texconv,
			TextureEncodingDevice = string.IsNullOrWhiteSpace(options.TextureEncodingDevice) ? null : options.TextureEncodingDevice,
			BoneHashPath = File.Exists(PortablePaths.BoneHashPath) ? PortablePaths.BoneHashPath : null,
			MaterialVpkPaths = !Directory.Exists(effectiveSourcePath) && HD2SourceModel.SourceAssetArchive.IsEmbeddedCharacterPath(effectiveSourcePath) ? [] : (options.ExtraMaterialVpks ?? []),
			BodyArchive = bodyArchive,
			HelmetArchive = helmetArchive,
			DisableEyeDilation = options.DisableEyeDilation,
			ForceOpaqueEyeMaterials = options.ForceOpaqueEyeMaterials,
			HeadScale = options.HeadScale,
			IrisScale = options.IrisScale,
		};

		var service = new IasPackagingService();
		var step1 = await service.ConvertSourceAsync(effectiveSourcePath, pkgOptions, progress, ct).ConfigureAwait(false);

		var warnings = step1.Warnings.ToList();
		if (!string.IsNullOrWhiteSpace(autoPickNote))
			warnings.Insert(0, autoPickNote);
		var errors = step1.Errors.ToList();

		if (!step1.IsSuccess || string.IsNullOrWhiteSpace(step1.MainModZip) || string.IsNullOrWhiteSpace(step1.CompanionZip))
		{
			return new IasModExportOutcome(
				IsSuccess: false,
				SinglePatchZip: null,
				MainModZip: step1.MainModZip,
				CompanionZip: step1.CompanionZip,
				PreviewStageDirectory: null,
				UsedSinglePatchMode: false,
				Warnings: warnings,
				Errors: errors);
		}

		return await FinalizeIasOutputAsync(
			options.OutputDirectory,
			options.GameDataDirectory,
			generatorDir,
			safeName,
			step1.MainModZip,
			step1.CompanionZip,
			stageDir,
			warnings,
			errors,
			options.BodyName,
			bodyArchive,
			options.HelmetName,
			helmetArchive,
			options.HeadScale,
			options.IrisScale,
			options.DisableEyeDilation,
			options.ForceOpaqueEyeMaterials,
			options.EnableLilToon,
			options.SourcePath,
			options.PhysicsRegions,
			progress,
			ct).ConfigureAwait(false);
	}

	public static bool LooksLikeOrdinaryPatchMod(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return false;

		try
		{
			if (Directory.Exists(path))
			{
				var metaMode = TryReadEmbeddedModeFromDirectory(path);
				if (string.Equals(metaMode, "ias", StringComparison.OrdinalIgnoreCase))
					return false;
				if (string.Equals(metaMode, "ordinary", StringComparison.OrdinalIgnoreCase))
					return FindPatchDirectory(path) is not null;

				if (DirectoryContainsIasManifest(path))
					return false;

				return FindPatchDirectory(path) is not null;
			}

			if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			{
				using var archive = ZipFile.OpenRead(path);
				var metaEntry = archive.GetEntry(SessionExportRecord.EmbeddedMetadataFileName);
				if (metaEntry is not null)
				{
					using var stream = metaEntry.Open();
					using var doc = JsonDocument.Parse(stream);
					var mode = doc.RootElement.TryGetProperty("mode", out var modeProp) ? modeProp.GetString() : null;
					if (string.Equals(mode, "ias", StringComparison.OrdinalIgnoreCase))
						return false;
					if (string.Equals(mode, "ordinary", StringComparison.OrdinalIgnoreCase))
						return archive.Entries.Any(e => e.Name.Contains(".patch_", StringComparison.OrdinalIgnoreCase));
				}

				bool hasManifest = archive.Entries.Any(e =>
					string.Equals(e.Name, "manifest.json", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(e.Name, "authored_manifest.json", StringComparison.OrdinalIgnoreCase));
				if (hasManifest)
					return false;

				return archive.Entries.Any(e => e.Name.Contains(".patch_", StringComparison.OrdinalIgnoreCase));
			}
		}
		catch
		{
			return false;
		}

		return false;
	}

	private static string? TryReadEmbeddedModeFromDirectory(string dirPath)
	{
		try
		{
			var metaPath = Path.Combine(dirPath, SessionExportRecord.EmbeddedMetadataFileName);
			if (!File.Exists(metaPath))
				return null;
			using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
			return doc.RootElement.TryGetProperty("mode", out var modeProp) ? modeProp.GetString() : null;
		}
		catch
		{
			return null;
		}
	}

	private static bool DirectoryContainsIasManifest(string dirPath)
	{
		var candidateDirs = new List<string> { dirPath };
		candidateDirs.AddRange(Directory.EnumerateDirectories(dirPath, "*", SearchOption.TopDirectoryOnly));
		return candidateDirs.Any(dir =>
			File.Exists(Path.Combine(dir, "manifest.json"))
			|| File.Exists(Path.Combine(dir, "authored_manifest.json")));
	}

	private static string? FindPatchDirectory(string rootDir)
	{
		if (Directory.EnumerateFiles(rootDir, "*.patch_*", SearchOption.TopDirectoryOnly).Any())
			return rootDir;

		foreach (var dir in Directory.EnumerateDirectories(rootDir, "*", SearchOption.AllDirectories))
		{
			if (Directory.EnumerateFiles(dir, "*.patch_*", SearchOption.TopDirectoryOnly).Any())
				return dir;
		}

		return null;
	}

	private static string ResolvePatchModDirectory(string inputPath, IProgress<string>? progress, CancellationToken ct)
	{
		var fullPath = Path.GetFullPath(inputPath);
		if (Directory.Exists(fullPath))
		{
			return FindPatchDirectory(fullPath)
				?? throw new InvalidDataException($"在目录中未找到 *.patch_* 补丁文件：{fullPath}");
		}

		if (!File.Exists(fullPath))
			throw new FileNotFoundException($"找不到普通 Mod 文件：{fullPath}");

		if (ExternalArchiveStaging.IsExternalArchive(fullPath))
		{
			progress?.Report($"正在解压普通 Mod：{Path.GetFileName(fullPath)}...");
			var extracted = ExternalArchiveStaging.EnsureExtractedDirectory(fullPath);
			var extractDir = Directory.Exists(extracted) ? extracted : Path.GetDirectoryName(extracted) ?? extracted;
			return FindPatchDirectory(extractDir)
				?? throw new InvalidDataException($"在压缩包中未找到 *.patch_* 补丁文件：{Path.GetFileName(fullPath)}");
		}

		if (fullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
		{
			var info = new FileInfo(fullPath);
			var fingerprint = $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
			var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)))[..12].ToLowerInvariant();
			var baseName = ExportNameFormatter.SanitizeFileName(ExportNameFormatter.GetOriginalSourceName(fullPath), "patch_mod");
			var extractRoot = Path.Combine(PortablePaths.TempRoot, "patch_extract", $"{baseName}_{hash}");
			var doneMarker = extractRoot + ".done";

			if (!File.Exists(doneMarker) || !Directory.Exists(extractRoot))
			{
				if (Directory.Exists(extractRoot))
				{
					try { Directory.Delete(extractRoot, recursive: true); } catch { }
				}

				Directory.CreateDirectory(extractRoot);
				var rootFull = Path.GetFullPath(extractRoot);
				var rootPrefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
					+ Path.DirectorySeparatorChar;
				try
				{
					progress?.Report($"正在解压普通 Mod：{Path.GetFileName(fullPath)}...");
					using var archive = ZipFile.OpenRead(fullPath);
					foreach (var entry in archive.Entries)
					{
						ct.ThrowIfCancellationRequested();
						if (string.IsNullOrEmpty(entry.Name))
							continue;
						var normalizedKey = entry.FullName.Replace('\\', Path.DirectorySeparatorChar)
							.Replace('/', Path.DirectorySeparatorChar)
							.TrimStart(Path.DirectorySeparatorChar);
						var targetPath = Path.GetFullPath(Path.Combine(rootFull, normalizedKey));
						if (!targetPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
							throw new InvalidDataException($"压缩包内包含越界路径：{entry.FullName}");
						var targetDir = Path.GetDirectoryName(targetPath);
						if (!string.IsNullOrWhiteSpace(targetDir))
							Directory.CreateDirectory(targetDir);
						entry.ExtractToFile(targetPath, overwrite: true);
					}
					File.WriteAllText(doneMarker, "ok");
				}
				catch
				{
					try { if (File.Exists(doneMarker)) File.Delete(doneMarker); } catch { }
					try { Directory.Delete(extractRoot, recursive: true); } catch { }
					throw;
				}
			}

			return FindPatchDirectory(extractRoot)
				?? throw new InvalidDataException($"在压缩包中未找到 *.patch_* 补丁文件：{Path.GetFileName(fullPath)}");
		}

		throw new InvalidDataException($"不支持的普通 Mod 格式：{Path.GetFileName(fullPath)}（请选择 .zip / .rar / .7z 或含 *.patch_* 的目录）。");
	}

	public async Task<IasModExportOutcome> ConvertPatchModAsync(
		string inputPath,
		string outputDirectory,
		string gameDataDirectory,
		string? modName = null,
		IasRigGender rigGender = IasRigGender.Female,
		bool withIasPhysics = true,
		bool autoIasPhysics = false,
		string? customGeneratorDirectory = null,
		string? customAqSdkDirectory = null,
		bool enableLilToon = false,
		IProgress<string>? progress = null,
		CancellationToken ct = default)
	{
		var generatorDir = string.IsNullOrWhiteSpace(customGeneratorDirectory)
			? PortablePaths.IasGeneratorRoot
			: customGeneratorDirectory;
		var aqSdkDir = string.IsNullOrWhiteSpace(customAqSdkDirectory)
			? PortablePaths.AqSdkRoot
			: customAqSdkDirectory;

		string patchDir;
		try
		{
			patchDir = await Task.Run(() => ResolvePatchModDirectory(inputPath, progress, ct), ct).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			return new IasModExportOutcome(
				IsSuccess: false,
				SinglePatchZip: null,
				MainModZip: null,
				CompanionZip: null,
				PreviewStageDirectory: null,
				UsedSinglePatchMode: false,
				Warnings: [],
				Errors: [ex.Message]);
		}

		var patchFiles = Directory.EnumerateFiles(patchDir, "*.patch_*", SearchOption.TopDirectoryOnly).ToArray();
		if (Directory.Exists(aqSdkDir))
		{
			try
			{
				var targetArchives = await IasPackagingService.ReadPatchTargetArchivesAsync(patchFiles, aqSdkDir, ct).ConfigureAwait(false);
				if (targetArchives.Count > 0)
					progress?.Report($"识别到普通 Mod 替换目标：{string.Join(", ", targetArchives)}");
			}
			catch
			{
				// 目标读取仅作提示，实际校验交由 ConvertPatchModAsync 执行
			}
		}

		var rawName = string.IsNullOrWhiteSpace(modName)
			? ExportNameFormatter.GetOriginalSourceName(inputPath)
			: modName;
		var safeName = ExportNameFormatter.BuildPatchToIasName(rawName);
		Directory.CreateDirectory(PortablePaths.TempRoot);
		var stageDir = Path.Combine(
			PortablePaths.TempRoot,
			$"ias_patch_stage_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");

		var pkgOptions = new IasPackagingOptions(stageDir, gameDataDirectory)
		{
			Name = safeName,
			RigGender = rigGender,
			WithIasPhys = withIasPhysics,
			AutoIasPhysics = withIasPhysics && autoIasPhysics,
			GeneratorDirectory = generatorDir,
			AqSdkDirectory = aqSdkDir,
			BoneHashPath = File.Exists(PortablePaths.BoneHashPath) ? PortablePaths.BoneHashPath : null,
		};

		var service = new IasPackagingService();
		var step1 = await service.ConvertPatchModAsync(patchDir, pkgOptions, progress, ct).ConfigureAwait(false);
		var warnings = step1.Warnings.ToList();
		var errors = step1.Errors.ToList();

		if (!step1.IsSuccess || string.IsNullOrWhiteSpace(step1.MainModZip) || string.IsNullOrWhiteSpace(step1.CompanionZip))
		{
			return new IasModExportOutcome(
				IsSuccess: false,
				SinglePatchZip: null,
				MainModZip: step1.MainModZip,
				CompanionZip: step1.CompanionZip,
				PreviewStageDirectory: null,
				UsedSinglePatchMode: false,
				Warnings: warnings,
				Errors: errors);
		}

		return await FinalizeIasOutputAsync(
			outputDirectory,
			gameDataDirectory,
			generatorDir,
			safeName,
			step1.MainModZip,
			step1.CompanionZip,
			stageDir,
			warnings,
			errors,
			baseArmorName: null,
			bodyArchive: null,
			baseHelmetName: null,
			helmetArchive: null,
			headScale: 8.0 / 7.0,
			irisScale: 1.0,
			disableEyeDilation: false,
			forceOpaqueEyeMaterials: false,
			enableLilToon: enableLilToon,
			sourceModelPath: null,
			physicsRegions: null,
			progress,
			ct).ConfigureAwait(false);
	}

	private static async Task<IasModExportOutcome> FinalizeIasOutputAsync(
		string outputDirectory,
		string gameDataDirectory,
		string generatorDir,
		string safeName,
		string mainModZip,
		string companionZip,
		string stageDir,
		List<string> warnings,
		List<string> errors,
		string? baseArmorName,
		string? bodyArchive,
		string? baseHelmetName,
		string? helmetArchive,
		double headScale,
		double irisScale,
		bool disableEyeDilation,
		bool forceOpaqueEyeMaterials,
		bool enableLilToon,
		string? sourceModelPath,
		IReadOnlyList<IasPhysicsRegion>? physicsRegions,
		IProgress<string>? progress,
		CancellationToken ct)
	{
		var outputRoot = Path.GetFullPath(outputDirectory);
		Directory.CreateDirectory(outputRoot);

		var converterDll = PortableRuntimeManager.ResolvePatchConverterDll(generatorDir);
		if (converterDll is not null)
		{
			var outputPatchZip = Path.Combine(outputRoot, $"{safeName}.zip");
			var gameDataFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameDataDirectory));
			var gameRoot = Directory.GetParent(gameDataFull)?.FullName ?? gameDataFull;

			try
			{
				progress?.Report("第 2 步：正在调用官方 IAS 2.0 转换器封装单包 (.zip)...");
				await ConvertToOfficialSinglePatchAsync(
					converterDll,
					gameRoot,
					mainModZip,
					companionZip,
					outputPatchZip,
					progress,
					ct).ConfigureAwait(false);

				if (File.Exists(outputPatchZip))
				{
					if (enableLilToon)
					{
						await TryApplyLilToonToZipAsync(outputPatchZip, gameDataDirectory, stageDir, warnings, progress, ct).ConfigureAwait(false);
					}
					SessionExportRecord.WriteMetadataToZip(
						outputPatchZip,
						mode: "ias",
						baseArmor: baseArmorName,
						baseArmorArchive: bodyArchive,
						baseHelmet: baseHelmetName,
						baseHelmetArchive: helmetArchive,
						headScale: headScale,
						irisScale: irisScale,
						disableEyeDilation: disableEyeDilation,
						forceOpaqueEyeMaterials: forceOpaqueEyeMaterials,
						progress,
						sourceModelPath,
						physicsRegions);
					progress?.Report($"IAS 2.0 单包封装完成：{outputPatchZip}");
					return new IasModExportOutcome(
						IsSuccess: true,
						SinglePatchZip: outputPatchZip,
						MainModZip: mainModZip,
						CompanionZip: companionZip,
						PreviewStageDirectory: stageDir,
						UsedSinglePatchMode: true,
						Warnings: warnings,
						Errors: errors);
				}

				warnings.Add("官方 IAS 2.0 单包转换器运行结束但未生成目标 ZIP，已回退保存双包到输出目录。");
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				warnings.Add($"IAS 2.0 单包封装失败（{ex.Message}），已自动回退保存标准双包到输出目录。");
			}
		}
		else
		{
			warnings.Add("当前便携目录缺少官方 IAS 2.0 单包转换器（HD2综合护甲系统.dll），已回退导出双包。请在顶部「依赖管理」点击重新下载 IAS Generator，即可直接输出新版单包 (.zip)。");
		}

		var fallbackDir = Path.Combine(outputRoot, $"{safeName}_IAS_{DateTime.Now:yyyyMMdd_HHmmss}");
		Directory.CreateDirectory(fallbackDir);
		var copiedMain = Path.Combine(fallbackDir, Path.GetFileName(mainModZip));
		var copiedCompanion = Path.Combine(fallbackDir, Path.GetFileName(companionZip));
		File.Copy(mainModZip, copiedMain, overwrite: true);
		File.Copy(companionZip, copiedCompanion, overwrite: true);
		if (enableLilToon)
		{
			await TryApplyLilToonToZipAsync(copiedMain, gameDataDirectory, stageDir, warnings, progress, ct).ConfigureAwait(false);
		}

		return new IasModExportOutcome(
			IsSuccess: true,
			SinglePatchZip: null,
			MainModZip: copiedMain,
			CompanionZip: copiedCompanion,
			PreviewStageDirectory: fallbackDir,
			UsedSinglePatchMode: false,
			Warnings: warnings,
			Errors: errors);
	}

	private static async Task ConvertToOfficialSinglePatchAsync(
		string converterDllPath,
		string gameRoot,
		string mainModZip,
		string companionZip,
		string outputPatchZip,
		IProgress<string>? progress,
		CancellationToken ct)
	{
		var appDir = Path.GetDirectoryName(converterDllPath)
			?? throw new InvalidDataException($"无法解析转换器目录：{converterDllPath}");

		await PatchConverterLock.WaitAsync(ct).ConfigureAwait(false);
		var previousBase = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");
		Assembly? ResolveFromApp(AssemblyLoadContext _, AssemblyName name)
		{
			if (string.IsNullOrWhiteSpace(name.Name))
				return null;
			var candidate = Path.Combine(appDir, name.Name + ".dll");
			return File.Exists(candidate)
				? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate)
				: null;
		}

		try
		{
			AppContext.SetData(
				"APP_CONTEXT_BASE_DIRECTORY",
				Path.TrimEndingDirectorySeparator(appDir) + Path.DirectorySeparatorChar);
			AssemblyLoadContext.Default.Resolving += ResolveFromApp;

			var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(converterDllPath);
			var patchType = asm.GetType("HD2RuntimeManager.WinUI.PatchConversion")
				?? throw new InvalidDataException("在 HD2综合护甲系统.dll 中未找到 HD2RuntimeManager.WinUI.PatchConversion 类型。");
			var runMethod = patchType.GetMethod(
				"Run",
				[typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(Action<string>), typeof(CancellationToken)])
				?? throw new InvalidDataException("在 HD2综合护甲系统.dll 中未找到兼容的 PatchConversion.Run 方法签名。");

			Action<string> log = message =>
			{
				if (!string.IsNullOrWhiteSpace(message))
					progress?.Report($"[IAS 2.0] {message}");
			};

			if (File.Exists(outputPatchZip))
				File.Delete(outputPatchZip);

			var invocation = runMethod.Invoke(
				null,
				[gameRoot, mainModZip, companionZip, outputPatchZip, string.Empty, log, ct]);

			if (invocation is Task task)
				await task.ConfigureAwait(false);
		}
		catch (TargetInvocationException tie) when (tie.InnerException is not null)
		{
			throw tie.InnerException;
		}
		finally
		{
			AssemblyLoadContext.Default.Resolving -= ResolveFromApp;
			AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", previousBase);
			PatchConverterLock.Release();
		}
	}



	private static async Task TryApplyLilToonToZipAsync(
		string mainModZip,
		string gameDataDirectory,
		string stageDir,
		List<string> warnings,
		IProgress<string>? progress,
		CancellationToken ct)
	{
		var workDir = Path.Combine(stageDir, "liltoon_work");
		var extractDir = Path.Combine(workDir, "main");
		var outDir = Path.Combine(workDir, "out");
		try
		{
			Directory.CreateDirectory(extractDir);
			Directory.CreateDirectory(outDir);
			ZipFile.ExtractToDirectory(mainModZip, extractDir, overwriteFiles: true);
			var patchFiles = Directory.EnumerateFiles(extractDir, "*.patch_*", SearchOption.AllDirectories)
				.Where(p => !p.EndsWith(".gpu_resources", StringComparison.OrdinalIgnoreCase)
					&& !p.EndsWith(".stream", StringComparison.OrdinalIgnoreCase))
				.ToArray();
			if (patchFiles.Length == 0)
				return;

			progress?.Report("正在应用 lilToon 二次元渲染（自动区分脸/皮肤/头发/衣服）...");
			var replaced = await IasStandardConverter.ApplyAnimeRenderingAsync(patchFiles, gameDataDirectory, outDir, ct).ConfigureAwait(false);
			if (replaced.Count == 0)
				return;

			foreach (var (orig, staged) in replaced)
			{
				var destDir = Path.GetDirectoryName(orig);
				if (!string.IsNullOrWhiteSpace(destDir))
					Directory.CreateDirectory(destDir);
				File.Copy(staged, orig, overwrite: true);
			}

			var tempZip = mainModZip + ".liltoon.tmp";
			if (File.Exists(tempZip))
				File.Delete(tempZip);
			ZipFile.CreateFromDirectory(extractDir, tempZip, CompressionLevel.Optimal, includeBaseDirectory: false);
			File.Move(tempZip, mainModZip, overwrite: true);
			progress?.Report($"lilToon 二次元渲染已应用（更新 {replaced.Count} 个补丁文件）。");
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			warnings.Add($"lilToon 渲染未应用（{ex.Message}），已保留原渲染继续导出。");
		}
	}
}
