using System.IO.Compression;
using System.Text.RegularExpressions;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.Segmentation;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2ModelStudio.Core;

public sealed record OrdinaryModExportOptions(
	string SourcePath,
	string OutputDirectory,
	string ModName,
	string? ModelStem = null,
	ArmorTargetSummary? TargetArmor = null,
	ArmorTargetSummary? TargetHelmet = null,
	IReadOnlyList<string>? ExtraMaterialVpks = null,
	bool PackageAsZip = true,
	string? CustomTexconvPath = null,
	string? CustomAqSdkDirectory = null,
	bool DisableEyeDilation = false,
	bool ForceOpaqueEyeMaterials = false,
	bool MergeHeadIntoBody = false,
	double HeadScale = 8.0 / 7.0,
	double IrisScale = 1.0,
	string? TextureEncodingDevice = null);

public sealed record OrdinaryModExportResult(
	bool Success,
	string OutputPath,
	string? ZipPath,
	int UnitCount,
	int MaterialCount,
	IReadOnlyList<string> Warnings,
	IReadOnlyList<string> Errors,
	int HiddenUnitCount = 0);

/// <summary>
/// 纯 C# 普通 HD2 Mod 转换与导出服务（零 Python / IAS 依赖），完全对齐原版 HD2ModManager 1.1.17 链路：
/// 1) 将源模型 7 部位组装为标准全局载体 patch（9ba626afa44a3aa3.patch_0 + 材质包 patch_1）；
/// 2) 按目标护甲与头盔的完整 Pieces 清单执行「最外层优先（Accessory → Armor → Undergarment）」映射，覆盖健壮/瘦弱/通用体型；
/// 3) 将目标护甲与头盔中所有未承载模型的剩余 Unit（同部位内层、无槽位记录件、双肩等额外槽位，排除披风）写入
///    CanonicalHiddenUnitBuilder(..., minifyCullingMeshes: true) 极小隐藏空壳，彻底消除残留护甲；
/// 4) 支持「头身合并」：将头放进护甲胸部最外层、身体放次外层，并将目标头盔全隐藏（单层胸部自动回退并提示）。
/// </summary>
public sealed partial class OrdinaryModExportService
{
	private static readonly IReadOnlyDictionary<uint, BodyRegion> KitSlotToRegion = new Dictionary<uint, BodyRegion>
	{
		[CustomizationKitSlot.Helmet] = BodyRegion.Head,
		[CustomizationKitSlot.Torso] = BodyRegion.Chest,
		[CustomizationKitSlot.Hips] = BodyRegion.Hips,
		[CustomizationKitSlot.LeftLeg] = BodyRegion.LeftLeg,
		[CustomizationKitSlot.RightLeg] = BodyRegion.RightLeg,
		[CustomizationKitSlot.LeftArm] = BodyRegion.LeftArm,
		[CustomizationKitSlot.RightArm] = BodyRegion.RightArm,
	};

	[GeneratedRegex(@"^([A-Za-z]{1,6})[\-\u2010\u2011\u2012\u2013\u2014](\d+[A-Za-z0-9]*)", RegexOptions.CultureInvariant)]
	private static partial Regex ArmorCodePrefixRegex();

	public async Task<OrdinaryModExportResult> ExportAsync(
		GameDataWorkspace workspace,
		OrdinaryModExportOptions options,
		IProgress<string>? progress = null,
		CancellationToken ct = default)
	{
		var warnings = new List<string>();
		var errors = new List<string>();
		string? sourceStageDir = null;
		string? outputDir = null;
		var isTempStage = options.PackageAsZip;

		try
		{
			ct.ThrowIfCancellationRequested();
			var fullSource = Path.GetFullPath(options.SourcePath);
			var defaultName = GetOriginalSourceName(fullSource);
			var rawModName = string.IsNullOrWhiteSpace(options.ModName) ? defaultName : options.ModName;
			var effectiveName = BuildOutputModName(rawModName, options.TargetArmor, options.MergeHeadIntoBody);
			var safeName = SanitizeFileName(effectiveName);

			var outputRoot = Path.GetFullPath(options.OutputDirectory);
			Directory.CreateDirectory(outputRoot);
			Directory.CreateDirectory(PortablePaths.TempRoot);

			var stamp = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
			sourceStageDir = Path.Combine(PortablePaths.TempRoot, $"ordinary_src_{stamp}");
			Directory.CreateDirectory(sourceStageDir);

			outputDir = isTempStage
				? Path.Combine(PortablePaths.TempRoot, $"ordinary_stage_{stamp}")
				: Path.Combine(outputRoot, safeName);
			Directory.CreateDirectory(outputDir);

			var effectiveStem = ModelImportSession.ResolveEffectiveModelStem(fullSource, options.ModelStem, out var autoPickNote);
			if (!string.IsNullOrWhiteSpace(autoPickNote))
			{
				warnings.Add(autoPickNote);
				progress?.Report(autoPickNote);
			}

			progress?.Report("1/7 正在加载源模型与材质来源...");
			var isEmbedded = !Directory.Exists(fullSource) && SourceAssetArchive.IsEmbeddedCharacterPath(fullSource);
			var inputs = SourceRetargetPipeline.LoadSource(fullSource, effectiveStem);

			var materialPaths = new List<string> { fullSource };
			if (!isEmbedded && options.ExtraMaterialVpks is not null)
				materialPaths.AddRange(options.ExtraMaterialVpks.Where(File.Exists));

			var materialSource = isEmbedded
				? SourceMaterialSource.Open([fullSource]).ScopedTo(fullSource)
				: SourceMaterialSource.Open(materialPaths);

			SourceMaterialConverter? materialConverter = null;
			if (materialSource.VmtCount > 0 || isEmbedded)
			{
				var texconv = PortablePaths.ResolveTexconvPath(options.CustomTexconvPath, options.CustomAqSdkDirectory)
					?? Bc7Encoder.Locate(Environment.GetEnvironmentVariable("HD2_TEXCONV"));

				if (texconv is null)
				{
					warnings.Add("未找到 texconv.exe，本次将仅导出网格几何（不转换自定义 BC7 贴图）。可在「可选运行环境」中点击自动下载 texconv.exe。");
				}
				else
				{
					progress?.Report("2/7 正在初始化 BC7 材质编码器...");
					var templates = Hd2MaterialTemplateLibrary.Locate();
					var encoder = await Bc7Encoder.CreateAsync(
						texconv,
						string.IsNullOrWhiteSpace(options.TextureEncodingDevice) ? TexconvAdapters.Automatic : options.TextureEncodingDevice,
						ct,
						onWarning: w => warnings.Add(w),
						temporaryRoot: PortablePaths.TempRoot).ConfigureAwait(false);

					materialConverter = new SourceMaterialConverter(materialSource, encoder, templates)
					{
						ModelMaterialNames = inputs.Model.MaterialPaths,
						DisableEyeDilation = options.DisableEyeDilation,
						ForceOpaqueEyeMaterials = options.ForceOpaqueEyeMaterials,
					};
					if (!isEmbedded)
						materialConverter.SetModelAlphaGeometry(inputs.Geometry, inputs.Model.MaterialPaths);
				}
			}

			progress?.Report("3/7 正在读取 HD2 标准骨架并执行骨骼重定向...");
			var (avatar, rig) = await workspace.LoadAvatarAndRigAsync(ct).ConfigureAwait(false);
			var safeHeadScale = double.IsFinite(options.HeadScale) ? Math.Clamp(options.HeadScale, 0.5, 2.0) : (8.0 / 7.0);
			var retarget = SourceRetargetPipeline.Run(inputs, rig, null, new RetargetOptions { HeadScale = safeHeadScale });

			progress?.Report("4/7 正在按身体部位切分网格与配件...");
			var split = SourceSegmentation.Split(inputs.Model, inputs.Geometry, new BodyRegionResolver(rig), retarget.Resolved);
			var merged = SourceSegmentation.MergeComponentsIntoBodyParts(inputs.Geometry, split.Groups, split.VertexRegions);
			warnings.AddRange(merged.Notes);

			progress?.Report("5/7 正在组装源模型 7 部位基底 patch (9ba626afa44a3aa3.patch_0)...");
			var genericDonors = await workspace.LoadGenericDonorsAsync(progress, ct).ConfigureAwait(false);
			if (genericDonors.MissingRegions.Count > 0)
				warnings.Add($"以下部位未找到通用结构外壳：{string.Join("、", genericDonors.MissingRegions)}。");

			var plans = new List<VpkUnitPlan>();
			foreach (var group in merged.Groups)
			{
				if (!genericDonors.Donors.TryGetValue(group.Region, out var donor))
					continue;
				var slotName = GameDataWorkspace.RegionToSlotName[group.Region];
				var pieceType = group.Kind == MeshGroupKind.BodyPart ? "Undergarment" : "Armor";
				plans.Add(new VpkUnitPlan(group, donor, slotName, pieceType));
			}

			if (plans.Count == 0)
			{
				errors.Add("未能生成任何有效的部位组装计划，请确认源模型与游戏数据有效。");
				return new(false, outputDir, null, 0, 0, warnings, errors);
			}

			var modelKey = "studio-" + Guid.NewGuid().ToString("N")[..12];
			var assembler = new VpkPatchAssembler(new GameDataPackageResolver(workspace.GameDataDirectory));
			var patchFileName = $"{GameDataWorkspace.GlobalCarrierArchiveHex}.patch_0";
			var package = await assembler.AssembleAsync(
				plans,
				retarget,
				inputs.Geometry,
				avatar,
				genericDonors.HeaderTemplate,
				sourceStageDir,
				patchFileName,
				modelKey,
				cancellationToken: ct,
				sourceMaterialNames: inputs.Model.MaterialPaths,
				materialConverter: materialConverter,
				materialScope: isEmbedded ? materialSource : null,
				eyeFrame: EyeFrame.FromBones(inputs.Model.Bones),
				variantByTriangle: merged.VariantByTriangle,
				defaultOffVariants: merged.DefaultOffVariants,
				onProgress: (stage, done, total) => progress?.Report($"{stage} ({done}/{total})"),
				flipVForUnit: isEmbedded,
				irisScale: options.IrisScale).ConfigureAwait(false);

			warnings.AddRange(package.Warnings);
			if (!package.IsValid || string.IsNullOrWhiteSpace(package.TocPath))
			{
				errors.AddRange(package.Diagnostics.Count > 0 ? package.Diagnostics : ["基底 patch 组装失败。"]);
				return new(false, outputDir, null, 0, 0, warnings, errors);
			}

			progress?.Report("6/7 正在执行目标护甲/头盔外层映射并生成隐藏空壳...");
			var targetArmor = options.TargetArmor ?? workspace.ArmorTargets.FirstOrDefault();
			var targetHelmet = options.TargetHelmet;

			int finalUnitCount;
			int hiddenUnitCount = 0;

			if (targetArmor is null && targetHelmet is null)
			{
				CopyDirectoryFiles(sourceStageDir, outputDir);
				finalUnitCount = package.Units.Count;
			}
			else
			{
				var (rewrittenUnits, hiddenUnits) = await RewriteForTargetsAsync(
					package,
					sourceStageDir,
					outputDir,
					targetArmor,
					targetHelmet,
					avatar,
					options.MergeHeadIntoBody,
					warnings,
					progress,
					ct).ConfigureAwait(false);

				finalUnitCount = rewrittenUnits;
				hiddenUnitCount = hiddenUnits;
			}

			var metaJson = SessionExportRecord.SerializeModMetadata(
				mode: "ordinary",
				baseArmor: targetArmor?.Name,
				baseArmorArchive: targetArmor?.RawRecord.ArchiveHash.ToString("x16"),
				baseHelmet: targetHelmet?.Name,
				baseHelmetArchive: targetHelmet?.RawRecord.ArchiveHash.ToString("x16"),
				headScale: options.HeadScale,
				irisScale: options.IrisScale,
				disableEyeDilation: options.DisableEyeDilation,
				forceOpaqueEyeMaterials: options.ForceOpaqueEyeMaterials);
			await File.WriteAllTextAsync(
				Path.Combine(outputDir, SessionExportRecord.EmbeddedMetadataFileName),
				metaJson,
				ct).ConfigureAwait(false);

			string? zipPath = null;
			if (options.PackageAsZip)
			{
				progress?.Report("7/7 正在打包普通 Mod .zip 压缩包...");
				zipPath = Path.Combine(outputRoot, $"{safeName}.zip");
				if (File.Exists(zipPath))
					File.Delete(zipPath);
				ZipFile.CreateFromDirectory(outputDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
			}

			progress?.Report($"普通 HD2 Mod 导出完成（替换 {finalUnitCount} 个 Unit，隐藏 {hiddenUnitCount} 个原版部件）。");
			return new(
				true,
				zipPath ?? (isTempStage ? outputRoot : outputDir),
				zipPath,
				finalUnitCount,
				package.Materials.Count,
				warnings,
				errors,
				hiddenUnitCount);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			errors.Add(ex.Message);
			return new(false, options.OutputDirectory, null, 0, 0, warnings, errors);
		}
		finally
		{
			TryDeleteDirectory(sourceStageDir);
			if (isTempStage)
				TryDeleteDirectory(outputDir);
		}
	}

	/// <summary>
	/// 对齐原版 HD2ModManager 1.1.17 SectionalCompiler + SectionalUnitPatchWriter：
	/// - 最外层优先（PieceType 最大值）承载源模型部位，覆盖健壮/瘦弱/通用全部分形；
	/// - 支持「头身合并」：护甲胸部最外层放头、次外层放身体、目标头盔全隐藏；
	/// - 目标护甲与头盔中所有其余未映射 Unit（内层、双肩 Slot 8/9、配件等，排除披风 Slot 1）统一写成极小隐藏空壳（minifyCullingMeshes: true）；
	/// - 同时将材质 patch（patch_1* 等）原样复制到输出目录。
	/// </summary>
	private static async Task<(int RewrittenUnits, int HiddenUnits)> RewriteForTargetsAsync(
		VpkPackageResult sourcePackage,
		string sourceStageDir,
		string outputDir,
		ArmorTargetSummary? targetArmor,
		ArmorTargetSummary? targetHelmet,
		UnitTransformInfo avatar,
		bool mergeHeadIntoBody,
		List<string> warnings,
		IProgress<string>? progress,
		CancellationToken ct)
	{
		var sourcePatchPath = sourcePackage.TocPath!;

		// 1. 建立 BodyRegion → 来源 UnitId 的映射
		var sourceUnitIdByRegion = new Dictionary<BodyRegion, ulong>();
		foreach (var u in sourcePackage.Units)
		{
			if (!u.IsValid) continue;
			if (ulong.TryParse(u.UnitId, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed != 0)
				sourceUnitIdByRegion.TryAdd(u.Region, parsed);
		}

		// 2. 判断头身合并是否可执行（需要目标护甲胸部至少有 2 层，且源模型同时有头和胸）
		uint? mergedHeadLayer = null;
		uint? mergedBodyLayer = null;
		var headMergeApplied = false;

		if (mergeHeadIntoBody)
		{
			if (!sourceUnitIdByRegion.ContainsKey(BodyRegion.Head) || !sourceUnitIdByRegion.ContainsKey(BodyRegion.Chest))
			{
				warnings.Add("源模型缺少头部或胸部网格，无法执行头身合并，已自动回退为常规模式。");
			}
			else if (targetArmor is null)
			{
				warnings.Add("未指定目标护甲，无法执行头身合并，已自动回退为常规模式。");
			}
			else
			{
				var torsoLayers = targetArmor.RawRecord.Pieces
					.Where(p => p.Slot == CustomizationKitSlot.Torso && p.UnitAsset.NameHash != 0)
					.Select(p => p.PieceType)
					.Distinct()
					.OrderByDescending(pt => pt)
					.ToArray();

				if (torsoLayers.Length >= 2)
				{
					mergedHeadLayer = torsoLayers[0];
					mergedBodyLayer = torsoLayers[1];
					headMergeApplied = true;
					progress?.Report($"头身合并已启用：头 → 胸部最外层(pt={mergedHeadLayer})，身 → 次外层(pt={mergedBodyLayer})，目标头盔全隐藏。");
				}
				else
				{
					warnings.Add($"目标护甲「{targetArmor.Name}」胸部仅 {torsoLayers.Length} 层，装不下「头+身」两件几何，已自动回退为常规模式（头由目标头盔承载）。");
				}
			}
		}

		// 3. 计算目标 Unit → 来源 Unit 映射（最外层优先）以及剩余需隐藏的目标 Unit
		var replacements = new Dictionary<ulong, ulong>(); // targetUnitHash → sourceUnitHash
		var allTargetUnits = new HashSet<ulong>();

		void ProcessKit(ArmorTargetSummary? kit, bool isHelmetKit)
		{
			if (kit is null) return;

			var pieces = kit.RawRecord.Pieces
				.Where(p => p.UnitAsset.NameHash != 0 && p.Slot != CustomizationKitSlot.Cape)
				.ToArray();

			foreach (var piece in pieces)
				allTargetUnits.Add(piece.UnitAsset.NameHash);

			// 头身合并启用时，头盔套件全部交给隐藏壳，不承载任何模型
			if (headMergeApplied && isHelmetKit)
				return;

			var bySlot = pieces.GroupBy(p => p.Slot);
			foreach (var slotGroup in bySlot)
			{
				var slot = slotGroup.Key;
				if (!KitSlotToRegion.TryGetValue(slot, out var region))
					continue;

				if (headMergeApplied && !isHelmetKit && slot == CustomizationKitSlot.Torso)
				{
					if (mergedHeadLayer.HasValue && sourceUnitIdByRegion.TryGetValue(BodyRegion.Head, out var headSrc))
					{
						foreach (var p in slotGroup.Where(p => p.PieceType == mergedHeadLayer.Value))
							replacements.TryAdd(p.UnitAsset.NameHash, headSrc);
					}
					if (mergedBodyLayer.HasValue && sourceUnitIdByRegion.TryGetValue(BodyRegion.Chest, out var bodySrc))
					{
						foreach (var p in slotGroup.Where(p => p.PieceType == mergedBodyLayer.Value))
							replacements.TryAdd(p.UnitAsset.NameHash, bodySrc);
					}
					continue;
				}

				if (!sourceUnitIdByRegion.TryGetValue(region, out var srcUnitHash))
					continue;

				// 外层优先：选该槽位最大的 PieceType（2=Accessory > 1=Armor > 0=Undergarment）
				var outermostLayer = slotGroup.Max(p => p.PieceType);
				foreach (var p in slotGroup.Where(p => p.PieceType == outermostLayer))
					replacements.TryAdd(p.UnitAsset.NameHash, srcUnitHash);
			}
		}

		ProcessKit(targetArmor, isHelmetKit: false);
		ProcessKit(targetHelmet, isHelmetKit: true);

		var hiddenHashes = allTargetUnits
			.Where(h => !replacements.ContainsKey(h))
			.OrderBy(h => h)
			.ToArray();

		if (replacements.Count == 0)
			throw new InvalidDataException("所选目标护甲/头盔未匹配到任何可替换的部位 Unit，请检查游戏数据目录。");

		// 4. 扫描来源 patch_0 中的 Unit 条目并重写为「目标改名副本 + 极小隐藏空壳」
		var scanner = new PatchTocScanner();
		var entries = await scanner.ScanEntriesAsync(sourcePatchPath, ct).ConfigureAwait(false);
		var unitEntries = entries
			.Where(e => e.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId)
			.ToArray();

		if (unitEntries.Length == 0)
			throw new InvalidDataException($"来源 patch 中未找到 Unit 条目：{Path.GetFileName(sourcePatchPath)}");

		var entryByFileId = unitEntries.ToDictionary(e => e.AssetKey.FileId);
		var payloadReader = new PatchEntryPayloadReader();
		var payloadCache = new Dictionary<ulong, PatchEntryPayload>();

		async ValueTask<PatchEntryPayload> ReadPayloadAsync(PatchTocEntry entry)
		{
			if (payloadCache.TryGetValue(entry.AssetKey.FileId, out var cached))
				return cached;
			var loaded = await payloadReader.ReadPayloadAsync(entry, ct).ConfigureAwait(false);
			payloadCache[entry.AssetKey.FileId] = loaded;
			return loaded;
		}

		var additions = new List<PatchArchiveAdditionalEntry>(replacements.Count + hiddenHashes.Length);
		foreach (var (targetHash, sourceHash) in replacements.OrderBy(kv => kv.Key))
		{
			if (!entryByFileId.TryGetValue(sourceHash, out var srcEntry))
				continue;

			var payload = await ReadPayloadAsync(srcEntry).ConfigureAwait(false);
			additions.Add(new PatchArchiveAdditionalEntry(
				new AssetKey(PatchUnitMeshReader.UnitTypeId, targetHash),
				payload.TocData,
				payload.StreamData,
				payload.GpuResourceData,
				srcEntry.Unknown1,
				srcEntry.Unknown2,
				srcEntry.Unknown3,
				srcEntry.Unknown4));
		}

		if (hiddenHashes.Length > 0)
		{
			var baseEntry = unitEntries
				.OrderBy(e => e.TocDataSize)
				.ThenBy(e => e.AssetKey.FileId)
				.First();
			var basePayload = await ReadPayloadAsync(baseEntry).ConfigureAwait(false);
			var baseModel = new UnitMeshReader().Read(basePayload.TocData, basePayload.GpuResourceData);
			var selfMesh = new GameDataUnitMesh(baseEntry.AssetKey, baseEntry.SourceFileName, basePayload, baseModel);
			var hidden = new CanonicalHiddenUnitBuilder().Build(selfMesh, avatar, minifyCullingMeshes: true);

			foreach (var hiddenHash in hiddenHashes)
			{
				additions.Add(new PatchArchiveAdditionalEntry(
					new AssetKey(PatchUnitMeshReader.UnitTypeId, hiddenHash),
					hidden.Entry.EffectiveTocData,
					Array.Empty<byte>(),
					hidden.Entry.EffectiveGpuData,
					baseEntry.Unknown1,
					baseEntry.Unknown2,
					baseEntry.Unknown3,
					baseEntry.Unknown4));
			}
		}

		await new PatchArchiveWriter().WriteAsync(
			sourcePatchPath,
			outputDir,
			edits: Array.Empty<PatchUnitMeshEditResult>(),
			additionalEntries: additions,
			removedEntries: unitEntries,
			overwriteExisting: true,
			preserveOriginalStream: false,
			cancellationToken: ct).ConfigureAwait(false);

		// 5. 将同目录下的材质包（9ba626afa44a3aa3.patch_1* 等）一并复制到输出目录
		var unitPatchBaseName = Path.GetFileName(sourcePatchPath);
		foreach (var file in Directory.EnumerateFiles(sourceStageDir))
		{
			var name = Path.GetFileName(file);
			if (name.StartsWith(unitPatchBaseName, StringComparison.OrdinalIgnoreCase))
				continue;
			File.Copy(file, Path.Combine(outputDir, name), overwrite: true);
		}

		return (replacements.Count, hiddenHashes.Length);
	}

	/// <summary>
	/// 在普通 Mod 导出文件名后追加替换的目标护甲型号（如 DP-8“山峦鳞甲” → 角色名_DP-8）。
	/// </summary>
	public static string BuildOutputModName(string baseModName, ArmorTargetSummary? targetArmor, bool mergeHeadIntoBody = false)
	{
		var cleanBase = string.IsNullOrWhiteSpace(baseModName) ? "HD2ModelMod" : baseModName.Trim();
		var result = cleanBase;
		if (targetArmor is not null && !string.IsNullOrWhiteSpace(targetArmor.Name))
		{
			var armorTag = ExtractArmorModelCode(targetArmor.Name);
			if (!string.IsNullOrWhiteSpace(armorTag) &&
				!result.EndsWith("_" + armorTag, StringComparison.OrdinalIgnoreCase) &&
				!result.EndsWith("-" + armorTag, StringComparison.OrdinalIgnoreCase))
			{
				result = $"{result}_{armorTag}";
			}
		}

		if (mergeHeadIntoBody && !result.EndsWith("_头身合并", StringComparison.OrdinalIgnoreCase))
			result = $"{result}_头身合并";

		return result;
	}

	/// <summary>
	/// 从护甲显示名中提取型号编号（如 DP-8“山峦鳞甲” → DP-8，B-01 战术 → B-01）；无编号前缀时回退为清洗后的护甲名。
	/// </summary>
	public static string ExtractArmorModelCode(string armorName)
	{
		if (string.IsNullOrWhiteSpace(armorName))
			return string.Empty;

		var trimmed = armorName.Trim();
		var match = ArmorCodePrefixRegex().Match(trimmed);
		if (match.Success)
			return $"{match.Groups[1].Value.ToUpperInvariant()}-{match.Groups[2].Value.ToUpperInvariant()}";

		return SanitizeFileName(trimmed);
	}

	public static string GetOriginalSourceName(string sourcePath)
	{
		var trimmed = sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (Directory.Exists(trimmed))
			return Path.GetFileName(trimmed);

		var fileName = Path.GetFileName(trimmed);
		if (fileName.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase))
			return fileName[..^".pmx.zip".Length];
		return Path.GetFileNameWithoutExtension(fileName);
	}

	private static string SanitizeFileName(string raw)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var cleaned = new string(raw.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
		return string.IsNullOrWhiteSpace(cleaned) ? "HD2ModelMod" : cleaned;
	}

	private static void CopyDirectoryFiles(string sourceDir, string destinationDir)
	{
		Directory.CreateDirectory(destinationDir);
		foreach (var file in Directory.EnumerateFiles(sourceDir))
			File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
	}

	private static void TryDeleteDirectory(string? dir)
	{
		if (string.IsNullOrWhiteSpace(dir)) return;
		try
		{
			if (Directory.Exists(dir))
				Directory.Delete(dir, recursive: true);
		}
		catch
		{
			// 忽略临时目录占用
		}
	}
}
