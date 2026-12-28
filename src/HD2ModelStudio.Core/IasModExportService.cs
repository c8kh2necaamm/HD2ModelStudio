using System.Reflection;
using System.Runtime.Loader;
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
	string? HelmetName = null);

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

		var safeName = SanitizeName(options.ModName);
		Directory.CreateDirectory(PortablePaths.TempRoot);
		var stageDir = Path.Combine(
			PortablePaths.TempRoot,
			$"ias_stage_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");

		var effectiveStem = ModelImportSession.ResolveEffectiveModelStem(options.SourcePath, options.ModelStem, out var autoPickNote);
		if (!string.IsNullOrWhiteSpace(autoPickNote))
			progress?.Report(autoPickNote);

		var pkgOptions = new IasPackagingOptions(stageDir, options.GameDataDirectory)
		{
			Name = safeName,
			ModelStem = effectiveStem,
			RigGender = options.RigGender,
			WithIasPhys = options.WithIasPhysics,
			AutoIasPhysics = options.WithIasPhysics && options.AutoIasPhysics,
			GeneratorDirectory = generatorDir,
			AqSdkDirectory = aqSdkDir,
			TexconvPath = texconv,
			TextureEncodingDevice = string.IsNullOrWhiteSpace(options.TextureEncodingDevice) ? null : options.TextureEncodingDevice,
			BoneHashPath = File.Exists(PortablePaths.BoneHashPath) ? PortablePaths.BoneHashPath : null,
			MaterialVpkPaths = options.ExtraMaterialVpks ?? [],
			BodyArchive = bodyArchive,
			HelmetArchive = helmetArchive,
			DisableEyeDilation = options.DisableEyeDilation,
			ForceOpaqueEyeMaterials = options.ForceOpaqueEyeMaterials,
			HeadScale = options.HeadScale,
			IrisScale = options.IrisScale,
		};

		var service = new IasPackagingService();
		var step1 = await service.ConvertSourceAsync(options.SourcePath, pkgOptions, progress, ct).ConfigureAwait(false);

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

		var outputRoot = Path.GetFullPath(options.OutputDirectory);
		Directory.CreateDirectory(outputRoot);

		var converterDll = PortableRuntimeManager.ResolvePatchConverterDll(generatorDir);
		if (converterDll is not null)
		{
			var outputPatchZip = Path.Combine(outputRoot, $"{safeName}.zip");
			var gameDataFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.GameDataDirectory));
			var gameRoot = Directory.GetParent(gameDataFull)?.FullName ?? gameDataFull;

			try
			{
				progress?.Report("第 2 步：正在调用官方 IAS 2.0 转换器封装单包 (.zip)...");
				await ConvertToOfficialSinglePatchAsync(
					converterDll,
					gameRoot,
					step1.MainModZip,
					step1.CompanionZip,
					outputPatchZip,
					progress,
					ct).ConfigureAwait(false);

				if (File.Exists(outputPatchZip))
				{
					SessionExportRecord.WriteMetadataToZip(
						outputPatchZip,
						mode: "ias",
						baseArmor: options.BodyName,
						baseArmorArchive: bodyArchive,
						baseHelmet: options.HelmetName,
						baseHelmetArchive: helmetArchive,
						headScale: options.HeadScale,
						irisScale: options.IrisScale,
						disableEyeDilation: options.DisableEyeDilation,
						forceOpaqueEyeMaterials: options.ForceOpaqueEyeMaterials,
						progress);
					progress?.Report($"IAS 2.0 单包封装完成：{outputPatchZip}");
					return new IasModExportOutcome(
						IsSuccess: true,
						SinglePatchZip: outputPatchZip,
						MainModZip: step1.MainModZip,
						CompanionZip: step1.CompanionZip,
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

		// 回退：把临时目录里的双包复制到用户输出目录，避免白跑一次转换
		var fallbackDir = Path.Combine(outputRoot, $"{safeName}_IAS_{DateTime.Now:yyyyMMdd_HHmmss}");
		Directory.CreateDirectory(fallbackDir);
		var copiedMain = Path.Combine(fallbackDir, Path.GetFileName(step1.MainModZip));
		var copiedCompanion = Path.Combine(fallbackDir, Path.GetFileName(step1.CompanionZip));
		File.Copy(step1.MainModZip, copiedMain, overwrite: true);
		File.Copy(step1.CompanionZip, copiedCompanion, overwrite: true);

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

	private static string SanitizeName(string raw)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var cleaned = new string(raw.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
		return string.IsNullOrWhiteSpace(cleaned) ? "HD2_IAS_Model" : cleaned;
	}
}
