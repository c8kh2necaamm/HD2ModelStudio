using HD2SourceModel;
using FileDecryptor;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.Segmentation;
using HD2SourceMigration.VpkConversion;

namespace HD2ModelStudio.Core;

public sealed record ArmorTargetSummary(
	uint KitId,
	uint KitType,
	string Name,
	string ArchiveHashHex,
	int PieceCount,
	GameItemAssetRecord RawRecord)
{
	public string KindLabel => KitType switch
	{
		CustomizationKitType.Armor => "护甲",
		CustomizationKitType.Helmet => "头盔",
		CustomizationKitType.Cape => "披风",
		_ => "装备",
	};

	public string DisplayLabel => $"{Name} (#{KitId})";
}

/// <summary>
/// 目标护甲/头盔在某一具体体型（健壮 Stocky / 瘦弱 Slim / 通用 Any）下的独立外壳与身份绑定。
/// </summary>
public sealed record TargetSlotBinding(UnitDonor Donor, VpkUnitIdentityOverride Identity);

public sealed record GenericDonorSet(
	byte[] HeaderTemplate,
	IReadOnlyDictionary<BodyRegion, UnitDonor> Donors,
	IReadOnlyList<string> MissingRegions);

public sealed record ResolvedDonorSet(
	string PrimaryArchiveHex,
	byte[] HeaderTemplate,
	IReadOnlyDictionary<BodyRegion, UnitDonor> FallbackDonors,
	IReadOnlyDictionary<BodyRegion, IReadOnlyList<TargetSlotBinding>> TargetBindings,
	IReadOnlyList<string> MissingRegions);

/// <summary>
/// 轻量化游戏资产工作区：直接读取 HD2 的 data/game/generated_customization_armor_sets.dl_bin
/// 与本地化字符串表，按需加载目标护甲双体型外壳（健壮 Stocky + 瘦弱 Slim）、HD2 标准骨架及动作库。
/// </summary>
public sealed class GameDataWorkspace
{
	public const string GlobalCarrierArchiveHex = "9ba626afa44a3aa3";
	private const string StringsArchiveId = GlobalCarrierArchiveHex;

	public static readonly IReadOnlyDictionary<BodyRegion, uint> RegionToKitSlot = new Dictionary<BodyRegion, uint>
	{
		[BodyRegion.Head] = CustomizationKitSlot.Helmet,
		[BodyRegion.Chest] = CustomizationKitSlot.Torso,
		[BodyRegion.Hips] = CustomizationKitSlot.Hips,
		[BodyRegion.LeftLeg] = CustomizationKitSlot.LeftLeg,
		[BodyRegion.RightLeg] = CustomizationKitSlot.RightLeg,
		[BodyRegion.LeftArm] = CustomizationKitSlot.LeftArm,
		[BodyRegion.RightArm] = CustomizationKitSlot.RightArm,
	};

	public static readonly IReadOnlyDictionary<BodyRegion, string> RegionToSlotName = new Dictionary<BodyRegion, string>
	{
		[BodyRegion.Head] = "Helmet",
		[BodyRegion.Chest] = "Torso",
		[BodyRegion.Hips] = "Hip",
		[BodyRegion.LeftLeg] = "LeftLeg",
		[BodyRegion.RightLeg] = "RightLeg",
		[BodyRegion.LeftArm] = "LeftArm",
		[BodyRegion.RightArm] = "RightArm",
	};

	private (UnitTransformInfo Avatar, Hd2Rig Rig)? cachedAvatarRig;
	private IasFitMotion? cachedMotion;
	private GenericDonorSet? cachedGenericDonors;

	public string GameDataDirectory { get; }
	public GameItemAssetCatalog? Catalog { get; private set; }
	public IReadOnlyList<ArmorTargetSummary> ArmorTargets { get; private set; } = [];
	public IReadOnlyList<ArmorTargetSummary> HelmetTargets { get; private set; } = [];

	public GameDataWorkspace(string gameDataDirectory)
	{
		GameDataDirectory = Path.GetFullPath(gameDataDirectory);
	}

	public static bool IsUnnamedPlaceholder(string? name)
	{
		if (string.IsNullOrWhiteSpace(name))
			return true;
		var trimmed = name.Trim();
		return trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
			|| trimmed.StartsWith("Armor #", StringComparison.OrdinalIgnoreCase)
			|| trimmed.StartsWith("底子护甲 (", StringComparison.OrdinalIgnoreCase)
			|| trimmed.StartsWith("底子头盔 (", StringComparison.OrdinalIgnoreCase);
	}

	public static bool IsValidGameDataDirectory(string? path)
	{
		if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
			return false;

		var armorBin = Path.Combine(path, "game", "generated_customization_armor_sets.dl_bin");
		return File.Exists(armorBin);
	}

	public static string? TryAutoDetectGameDataDirectory()
	{
		var candidates = new List<string>
		{
			@"C:\Program Files (x86)\Steam\steamapps\common\Helldivers 2\data",
			@"D:\SteamLibrary\steamapps\common\Helldivers 2\data",
			@"E:\SteamLibrary\steamapps\common\Helldivers 2\data",
			@"F:\SteamLibrary\steamapps\common\Helldivers 2\data",
			@"D:\Steam\steamapps\common\Helldivers 2\data",
			@"E:\Steam\steamapps\common\Helldivers 2\data",
		};

		foreach (var candidate in candidates)
		{
			if (IsValidGameDataDirectory(candidate))
				return candidate;
		}

		return null;
	}

	public async Task LoadCatalogAsync(bool preferChinese = true, CancellationToken ct = default)
	{
		var binPath = Path.Combine(GameDataDirectory, "game", "generated_customization_armor_sets.dl_bin");
		if (!File.Exists(binPath))
			throw new FileNotFoundException($"找不到游戏护甲清单：{binPath}", binPath);

		var encrypted = await File.ReadAllBytesAsync(binPath, ct).ConfigureAwait(false);
#pragma warning disable CS0618
		var decoded = Decryptor.CreateWithEmbeddedKeys().DecodeData(encrypted);
#pragma warning restore CS0618

		var names = await ReadLocalizationStringsCachedAsync(binPath, preferChinese, ct).ConfigureAwait(false);
		var catalog = CustomizationArmorSetsReader.Read(decoded, names);
		Catalog = catalog;

		var allSummaries = catalog.Items
			.Where(item => item.Pieces.Count > 0 && item.ArchiveHash != 0)
			.Select(item => new ArmorTargetSummary(
				item.Id,
				item.KitType,
				string.IsNullOrWhiteSpace(item.Name) ? $"Armor #{item.Id}" : item.Name.Trim(),
				item.ArchiveHashHex,
				item.Pieces.Count,
				item))
			.OrderBy(item => IsUnnamedPlaceholder(item.Name) ? 1 : 0)
			.ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
			.ThenBy(item => item.KitId)
			.ToArray();

		ArmorTargets = allSummaries.Where(item => item.KitType == CustomizationKitType.Armor).ToArray();
		HelmetTargets = allSummaries.Where(item => item.KitType == CustomizationKitType.Helmet).ToArray();
	}

	public async Task<(UnitTransformInfo Avatar, Hd2Rig Rig)> LoadAvatarAndRigAsync(CancellationToken ct = default)
	{
		if (cachedAvatarRig is { } cached)
			return cached;

		if (!File.Exists(PortablePaths.BoneHashPath))
			throw new FileNotFoundException($"找不到骨名哈希表：{PortablePaths.BoneHashPath}", PortablePaths.BoneHashPath);

		var resolver = new GameDataPackageResolver(GameDataDirectory);
		var avatarReader = new CanonicalAvatarRigReader(resolver);
		var avatar = await avatarReader.ReadTransformInfoAsync(cancellationToken: ct).ConfigureAwait(false);
		var rig = await SourceRetargetPipeline.LoadGameRigAsync(
			avatar, PortablePaths.BoneHashPath, GameDataDirectory, ct).ConfigureAwait(false);

		cachedAvatarRig = (avatar, rig);
		return cachedAvatarRig.Value;
	}

	/// <summary>
	/// 纯 C# 读取原版潜兵护甲 + 头盔网格用于 3D 视口身高/体型对照（继承原版 IasModelFitDialog 对比体验）。
	/// </summary>
	public async Task<PreviewModelData?> LoadReferenceHelldiverPreviewAsync(
		ArmorTargetSummary? armor = null,
		ArmorTargetSummary? helmet = null,
		CancellationToken ct = default)
	{
		if (Catalog is null)
			await LoadCatalogAsync(ct: ct).ConfigureAwait(false);

		var refArmor = armor ?? ArmorTargets.FirstOrDefault();
		var refHelmet = helmet ?? HelmetTargets.FirstOrDefault();
		if (refArmor is null && refHelmet is null)
			return null;

		var resolver = new GameDataPackageResolver(GameDataDirectory);
		var meshReader = new GameDataUnitMeshReader(resolver);
		var parts = new List<PreviewMeshPart>();
		var min = new Vec3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
		var max = new Vec3(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);

		async Task AppendKitAsync(ArmorTargetSummary? kit, bool isHelmet)
		{
			if (kit is null) return;
			var pieces = kit.RawRecord.Pieces
				.Where(p => p.UnitAsset.NameHash != 0 && (isHelmet ? p.Slot == CustomizationKitSlot.Helmet : p.Slot != CustomizationKitSlot.Helmet))
				.GroupBy(p => p.Slot)
				.Select(g => g.OrderBy(p => BodyTypeRank(p.BodyType)).First())
				.ToArray();

			foreach (var piece in pieces)
			{
				ct.ThrowIfCancellationRequested();
				try
				{
					var unit = await meshReader.ReadAsync(
						kit.ArchiveHashHex,
						new AssetKey(PatchUnitMeshReader.UnitTypeId, piece.UnitAsset.NameHash),
						cancellationToken: ct,
						options: UnitMeshReadOptions.Preview).ConfigureAwait(false);

					var model = unit.Model;
					foreach (var raw in model.RawMeshData.Where(r => r.LodIndex == 0))
					{
						var info = model.Meshes.FirstOrDefault(m => m.Index == raw.MeshInfoIndex);
						if (info is null || info.SemanticInfo.IsCullingBody) continue;
						var world = Hd2RigReader.FromHd2RowVector(model.TransformInfo.Matrices[(int)info.TransformIndex].Values);
						var points = new List<Vec3>();
						var uvs = new List<(float U, float V)>();
						var indices = new List<int>();
						var remap = new Dictionary<uint, int>();

						int AddV(uint idx)
						{
							if (remap.TryGetValue(idx, out var mapped)) return mapped;
							if (idx >= raw.Vertices.Count) return -1;
							var posComp = raw.Vertices[(int)idx].Components.FirstOrDefault(c => c.Type == 0);
							if (posComp is null || posComp.FloatValues.Length < 3) return -1;
							var pt = world.TransformPoint(new(posComp.FloatValues[0], posComp.FloatValues[1], posComp.FloatValues[2]));
							if (!double.IsFinite(pt.X) || !double.IsFinite(pt.Y) || !double.IsFinite(pt.Z)) return -1;
							mapped = points.Count;
							remap[idx] = mapped;
							points.Add(pt);
							uvs.Add((0f, 0f));
							min = new(Math.Min(min.X, pt.X), Math.Min(min.Y, pt.Y), Math.Min(min.Z, pt.Z));
							max = new(Math.Max(max.X, pt.X), Math.Max(max.Y, pt.Y), Math.Max(max.Z, pt.Z));
							return mapped;
						}

						foreach (var section in raw.Sections)
						{
							foreach (var tri in section.Triangles)
							{
								var a = AddV(tri.A);
								var b = AddV(tri.B);
								var c = AddV(tri.C);
								if (a >= 0 && b >= 0 && c >= 0 && a != b && b != c && a != c)
								{
									indices.Add(a);
									indices.Add(b);
									indices.Add(c);
								}
							}
						}

						if (indices.Count > 0)
						{
							parts.Add(new PreviewMeshPart(
								parts.Count,
								$"{kit.Name} · Slot {piece.Slot}",
								"Helldiver",
								-1,
								"Vanilla",
								points.Count,
								indices.Count / 3,
								true,
								points.ToArray(),
								uvs.ToArray(),
								indices.ToArray()));
						}
					}
				}
				catch
				{
					// 忽略单个缺损件，保证其他原版件可正常对照
				}
			}
		}

		await AppendKitAsync(refArmor, isHelmet: false).ConfigureAwait(false);
		await AppendKitAsync(refHelmet, isHelmet: true).ConfigureAwait(false);
		if (parts.Count == 0 || double.IsInfinity(min.X))
			return null;

		var label = string.Join(" + ", new[] { refArmor?.Name, refHelmet?.Name }.Where(n => !string.IsNullOrWhiteSpace(n)));
		return new PreviewModelData(
			GameDataDirectory,
			string.IsNullOrWhiteSpace(label) ? "原版潜兵" : label,
			"HD2 原版对照",
			"",
			false,
			false,
			parts.Sum(p => p.VertexCount),
			parts.Sum(p => p.TriangleCount),
			0,
			0,
			[],
			null,
			parts,
			new Dictionary<int, IasPreviewTexture>(),
			[],
			[],
			min,
			max);
	}

	/// <summary>按需读取游戏本体的潜兵动作库（站立 / 行走 / 持枪 / 绑定），纯 C# 零 Python。</summary>
	public async Task<IasFitMotion?> TryLoadMotionAsync(CancellationToken ct = default)
	{
		if (cachedMotion is not null)
			return cachedMotion;

		try
		{
			var resolver = new GameDataPackageResolver(GameDataDirectory);
			cachedMotion = await IasFitMotion.ReadFromGameAsync(resolver, ct).ConfigureAwait(false);
			return cachedMotion;
		}
		catch
		{
			return null;
		}
	}


	/// <summary>
	/// 加载 7 个身体部位各 1 份带槽位记录的通用结构外壳 + 全局公共载体 9ba626afa44a3aa3 的 TOC 头部模板（结果缓存复用）。
	/// </summary>
	public async Task<GenericDonorSet> LoadGenericDonorsAsync(
		IProgress<string>? progress = null,
		CancellationToken ct = default)
	{
		if (cachedGenericDonors is not null)
			return cachedGenericDonors;

		if (Catalog is null)
			await LoadCatalogAsync(ct: ct).ConfigureAwait(false);

		var resolver = new GameDataPackageResolver(GameDataDirectory);
		var meshReader = new GameDataUnitMeshReader(resolver);
		var donors = new Dictionary<BodyRegion, UnitDonor>();
		var missing = new List<string>();

		foreach (var (region, kitSlot) in RegionToKitSlot)
		{
			ct.ThrowIfCancellationRequested();
			var candidates = BuildDonorCandidates(region, kitSlot, preferredKit: null);
			foreach (var (archiveHex, unitHash) in candidates)
			{
				ct.ThrowIfCancellationRequested();
				try
				{
					var mesh = await meshReader.ReadAsync(
						archiveHex,
						new AssetKey(PatchUnitMeshReader.UnitTypeId, unitHash),
						dependencyArchiveNames: null,
						allowGlobalDependencySearch: true,
						ct).ConfigureAwait(false);

					if (!mesh.Model.CustomizationInfo.HasValue || mesh.Model.CustomizationInfoOffset == 0)
						continue;

					donors[region] = new UnitDonor(
						archiveHex,
						unitHash,
						mesh.Model,
						mesh.Payload.TocData,
						mesh.Payload.Entry.Unknown1,
						mesh.Payload.Entry.Unknown2,
						mesh.Payload.Entry.Unknown3,
						mesh.Payload.Entry.Unknown4);
					progress?.Report($"已加载通用部位外壳：{region.Name()} (0x{unitHash:x16})");
					break;
				}
				catch (Exception ex) when (ex is IOException or InvalidDataException or FileNotFoundException or KeyNotFoundException)
				{
					// 尝试下一个候选
				}
			}

			if (!donors.ContainsKey(region))
				missing.Add(region.Name());
		}

		var headerTemplate = (await resolver.GetPackageTocAsync(GlobalCarrierArchiveHex, ct).ConfigureAwait(false))?.Data
			?? throw new InvalidDataException($"无法读取全局载体归档 {GlobalCarrierArchiveHex} 的 TOC 头部模板，请检查游戏 data 目录是否完整。");

		cachedGenericDonors = new GenericDonorSet(headerTemplate, donors, missing);
		return cachedGenericDonors;
	}

	/// <summary>
	/// 按目标护甲 + 可选目标头盔，解析各部位的双体型独立外壳（健壮 Stocky + 瘦弱 Slim）及身份覆盖。
	/// 每个体型均读取各自对应的原版 Unit 作为结构外壳，与原版逻辑完全一致。
	/// </summary>
	public async Task<ResolvedDonorSet> LoadDonorsForTargetAsync(
		ArmorTargetSummary? targetArmor,
		ArmorTargetSummary? targetHelmet,
		IProgress<string>? progress = null,
		CancellationToken ct = default)
	{
		if (Catalog is null)
			await LoadCatalogAsync(ct: ct).ConfigureAwait(false);

		var resolver = new GameDataPackageResolver(GameDataDirectory);
		var meshReader = new GameDataUnitMeshReader(resolver);

		var fallbackDonors = new Dictionary<BodyRegion, UnitDonor>();
		var targetBindings = new Dictionary<BodyRegion, IReadOnlyList<TargetSlotBinding>>();
		var missing = new List<string>();
		string? primaryArchiveHex = (targetArmor?.RawRecord.ArchiveHash ?? targetHelmet?.RawRecord.ArchiveHash) is ulong h and not 0 ? h.ToString("x16") : null;

		foreach (var (region, kitSlot) in RegionToKitSlot)
		{
			ct.ThrowIfCancellationRequested();
			var preferredKit = region == BodyRegion.Head ? targetHelmet : targetArmor;
			var bindings = new List<TargetSlotBinding>();

			// 1. 若用户指定了目标护甲/头盔，按体型（Stocky + Slim + Any）逐个读取目标自己的 Unit 外壳
			if (preferredKit is not null)
			{
				var targetPieces = preferredKit.RawRecord.Pieces
					.Where(p => p.Slot == kitSlot && p.UnitAsset.NameHash != 0)
					.OrderBy(p => BodyTypeRank(p.BodyType))
					.DistinctBy(p => p.UnitAsset.NameHash)
					.ToArray();

				foreach (var piece in targetPieces)
				{
					try
					{
						var mesh = await meshReader.ReadAsync(
							preferredKit.RawRecord.ArchiveHash.ToString("x16"),
							new AssetKey(PatchUnitMeshReader.UnitTypeId, piece.UnitAsset.NameHash),
							dependencyArchiveNames: null,
							allowGlobalDependencySearch: true,
							ct).ConfigureAwait(false);

						var info = mesh.Model.CustomizationInfo;
						if (!info.HasValue || mesh.Model.CustomizationInfoOffset == 0)
							continue;

						var donor = new UnitDonor(
							preferredKit.RawRecord.ArchiveHash.ToString("x16"),
							piece.UnitAsset.NameHash,
							mesh.Model,
							mesh.Payload.TocData,
							mesh.Payload.Entry.Unknown1,
							mesh.Payload.Entry.Unknown2,
							mesh.Payload.Entry.Unknown3,
							mesh.Payload.Entry.Unknown4);

						var identity = new VpkUnitIdentityOverride(
							piece.UnitAsset.NameHash.ToString("x16"),
							info.BodyType,
							info.Slot,
							info.PieceType,
							info.Weight);

						bindings.Add(new TargetSlotBinding(donor, identity));
						fallbackDonors.TryAdd(region, donor);
					}
					catch (Exception ex) when (ex is IOException or InvalidDataException or FileNotFoundException or KeyNotFoundException)
					{
						// 忽略个别不可读槽位
					}
				}
			}

			if (bindings.Count > 0)
			{
				targetBindings[region] = bindings;
				var bodies = string.Join("+", bindings.Select(b => ShortBodyName(b.Identity.BodyTypeName)).Distinct());
				progress?.Report($"已绑定目标部位外壳：{region.Name()}（{bodies}，共 {bindings.Count} 个 Unit）");
				continue;
			}

			// 2. 未指定目标或该槽位缺失时，从游戏装备库自动挑选可用结构外壳
			var candidates = BuildDonorCandidates(region, kitSlot, preferredKit);
			foreach (var (archiveHex, unitHash) in candidates)
			{
				ct.ThrowIfCancellationRequested();
				try
				{
					var mesh = await meshReader.ReadAsync(
						archiveHex,
						new AssetKey(PatchUnitMeshReader.UnitTypeId, unitHash),
						dependencyArchiveNames: null,
						allowGlobalDependencySearch: true,
						ct).ConfigureAwait(false);

					if (!mesh.Model.CustomizationInfo.HasValue || mesh.Model.CustomizationInfoOffset == 0)
						continue;

					fallbackDonors[region] = new UnitDonor(
						archiveHex,
						unitHash,
						mesh.Model,
						mesh.Payload.TocData,
						mesh.Payload.Entry.Unknown1,
						mesh.Payload.Entry.Unknown2,
						mesh.Payload.Entry.Unknown3,
						mesh.Payload.Entry.Unknown4);
					primaryArchiveHex ??= archiveHex;
					progress?.Report($"已加载通用部位外壳：{region.Name()} (0x{unitHash:x16})");
					break;
				}
				catch (Exception ex) when (ex is IOException or InvalidDataException or FileNotFoundException or KeyNotFoundException)
				{
					// 尝试下一个候选
				}
			}

			if (!fallbackDonors.ContainsKey(region))
				missing.Add(region.Name());
		}

		if (string.IsNullOrWhiteSpace(primaryArchiveHex))
			throw new InvalidDataException("无法确定目标归档哈希，请检查游戏 data 目录是否完整。");

		var headerTemplate = (await resolver.GetPackageTocAsync(primaryArchiveHex, ct).ConfigureAwait(false))?.Data
			?? throw new InvalidDataException($"无法读取归档 {primaryArchiveHex} 的 TOC 头部模板。");

		return new ResolvedDonorSet(primaryArchiveHex, headerTemplate, fallbackDonors, targetBindings, missing);
	}

	private static string ShortBodyName(string bodyTypeName)
	{
		if (bodyTypeName.Contains("Stocky", StringComparison.OrdinalIgnoreCase)) return "健壮";
		if (bodyTypeName.Contains("Slim", StringComparison.OrdinalIgnoreCase)) return "瘦弱";
		if (bodyTypeName.Contains("Any", StringComparison.OrdinalIgnoreCase)) return "通用";
		return bodyTypeName;
	}

	private IReadOnlyList<(string ArchiveHex, ulong UnitHash)> BuildDonorCandidates(
		BodyRegion region,
		uint kitSlot,
		ArmorTargetSummary? preferredKit)
	{
		var results = new List<(string ArchiveHex, ulong UnitHash)>();
		if (Catalog is null)
			return results;

		if (preferredKit is not null)
		{
			foreach (var piece in preferredKit.RawRecord.Pieces
				.Where(p => p.Slot == kitSlot && p.UnitAsset.NameHash != 0)
				.OrderBy(p => BodyTypeRank(p.BodyType)))
			{
				results.Add((preferredKit.RawRecord.ArchiveHash.ToString("x16"), piece.UnitAsset.NameHash));
			}
		}

		var expectedKitType = region == BodyRegion.Head ? CustomizationKitType.Helmet : CustomizationKitType.Armor;
		foreach (var kit in Catalog.Items.Where(k => k.KitType == expectedKitType && k.ArchiveHash != 0))
		{
			foreach (var piece in kit.Pieces
				.Where(p => p.Slot == kitSlot && p.UnitAsset.NameHash != 0)
				.OrderBy(p => BodyTypeRank(p.BodyType)))
			{
				results.Add((kit.ArchiveHash.ToString("x16"), piece.UnitAsset.NameHash));
				if (results.Count >= 48)
					return results.Distinct().ToArray();
			}
		}

		return results.Distinct().ToArray();
	}

	private static int BodyTypeRank(uint bodyType) => bodyType switch
	{
		0 => 0, // Stocky (健壮)
		1 => 1, // Slim (瘦弱)
		3 => 2, // Any (通用)
		_ => 3,
	};

	private sealed record CachedLocalizationStrings(
		string BinPath,
		long BinSize,
		long BinLastWriteUtcTicks,
		bool PreferChinese,
		Dictionary<uint, string> Entries);

	private async Task<IReadOnlyDictionary<uint, string>> ReadLocalizationStringsCachedAsync(string binPath, bool preferChinese, CancellationToken ct)
	{
		var cacheFile = Path.Combine(PortablePaths.CacheRoot, preferChinese ? "strings_zh_cache.json" : "strings_en_cache.json");
		FileInfo? binInfo = null;
		try
		{
			binInfo = new FileInfo(binPath);
			if (File.Exists(cacheFile))
			{
				var cached = System.Text.Json.JsonSerializer.Deserialize<CachedLocalizationStrings>(
					await File.ReadAllTextAsync(cacheFile, ct).ConfigureAwait(false));
				if (cached is not null
					&& string.Equals(cached.BinPath, binInfo.FullName, StringComparison.OrdinalIgnoreCase)
					&& cached.BinSize == binInfo.Length
					&& cached.BinLastWriteUtcTicks == binInfo.LastWriteTimeUtc.Ticks
					&& cached.PreferChinese == preferChinese
					&& cached.Entries is { Count: > 0 })
				{
					return cached.Entries;
				}
			}
		}
		catch
		{
			// Fall back to live read
		}

		var fresh = await ReadLocalizationStringsAsync(preferChinese, ct).ConfigureAwait(false);
		try
		{
			if (binInfo is not null && fresh.Count > 0)
			{
				Directory.CreateDirectory(PortablePaths.CacheRoot);
				var dict = fresh as Dictionary<uint, string> ?? fresh.ToDictionary(kv => kv.Key, kv => kv.Value);
				var record = new CachedLocalizationStrings(binInfo.FullName, binInfo.Length, binInfo.LastWriteTimeUtc.Ticks, preferChinese, dict);
				await File.WriteAllTextAsync(cacheFile, System.Text.Json.JsonSerializer.Serialize(record), ct).ConfigureAwait(false);
			}
		}
		catch
		{
			// Ignore cache write errors
		}
		return fresh;
	}

	private async Task<IReadOnlyDictionary<uint, string>> ReadLocalizationStringsAsync(bool preferChinese, CancellationToken ct)
	{
		var resolver = new GameDataPackageResolver(GameDataDirectory);
		var toc = await resolver.GetPackageTocAsync(StringsArchiveId, ct).ConfigureAwait(false);
		var preferred = new Dictionary<uint, string>();
		var fallbackEn = new Dictionary<uint, string>();

		if (toc is null)
			return preferred;

		var scanner = new PatchTocScanner();
		foreach (var entry in scanner.ScanEntries(toc.Data, StringsArchiveId, toc.UsesSlimEntryOffset)
			.Where(e => e.AssetKey.TypeId == GameDataStringsReader.AssetTypeId))
		{
			ct.ThrowIfCancellationRequested();
			if (entry.TocDataSize < 16)
				continue;

			var header = await resolver.GetPackageResourceAsync(StringsArchiveId, entry.TocDataOffset, 16, ct).ConfigureAwait(false);
			if (header is null || BitConverter.ToUInt32(header) != GameDataStringsReader.Magic)
				continue;

			var locale = GameDataLanguages.Resolve(BitConverter.ToUInt32(header, 12)).Locale;
			var isEn = string.Equals(locale, "en-US", StringComparison.OrdinalIgnoreCase);
			var isZh = locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
			if (!isEn && !(preferChinese && isZh))
				continue;

			var bytes = await resolver.GetPackageResourceAsync(StringsArchiveId, entry.TocDataOffset, entry.TocDataSize, ct).ConfigureAwait(false);
			if (bytes is null)
				continue;

			var table = GameDataStringsReader.Read(bytes, entry.AssetKey.FileId);
			var target = preferChinese && isZh ? preferred : fallbackEn;
			foreach (var (id, value) in table.Entries)
				target.TryAdd(id, value);
		}

		foreach (var (id, value) in fallbackEn)
			preferred.TryAdd(id, value);

		return preferred;
	}

	private Dictionary<ulong, List<(uint KitId, uint KitType, string Name)>>? sharedUnitIndex;

	private Dictionary<ulong, List<(uint KitId, uint KitType, string Name)>> EnsureSharedUnitIndex()
	{
		if (sharedUnitIndex is not null)
			return sharedUnitIndex;

		var index = new Dictionary<ulong, List<(uint KitId, uint KitType, string Name)>>();
		foreach (var kit in ArmorTargets.Concat(HelmetTargets))
		{
			var seen = new HashSet<ulong>();
			foreach (var piece in kit.RawRecord.Pieces)
			{
				if (piece.UnitAsset.NameHash == 0 || piece.Slot == CustomizationKitSlot.Cape)
					continue;
				if (!seen.Add(piece.UnitAsset.NameHash))
					continue;
				if (!index.TryGetValue(piece.UnitAsset.NameHash, out var list))
				{
					list = [];
					index[piece.UnitAsset.NameHash] = list;
				}
				list.Add((kit.KitId, kit.KitType, kit.Name));
			}
		}

		sharedUnitIndex = index;
		return index;
	}

	/// <summary>
	/// 纯内存分析当前所选普通 Mod 目标护甲/头盔的 Unit 部件（排除披风）是否被其他原版护甲/头盔共用。
	/// </summary>
	public SharedPartsReport AnalyzeSharedParts(ArmorTargetSummary? targetArmor, ArmorTargetSummary? targetHelmet)
	{
		if (targetArmor is null && targetHelmet is null)
			return SharedPartsReport.Empty;

		var index = EnsureSharedUnitIndex();
		var selectedKitIds = new HashSet<uint>();
		var targetHashes = new HashSet<ulong>();

		foreach (var kit in new[] { targetArmor, targetHelmet })
		{
			if (kit is null) continue;
			selectedKitIds.Add(kit.KitId);
			foreach (var piece in kit.RawRecord.Pieces)
			{
				if (piece.UnitAsset.NameHash != 0 && piece.Slot != CustomizationKitSlot.Cape)
					targetHashes.Add(piece.UnitAsset.NameHash);
			}
		}

		var allAffectedOtherKits = new Dictionary<uint, string>();
		var conflicts = new List<SharedUnitConflict>();

		foreach (var hash in targetHashes)
		{
			if (!index.TryGetValue(hash, out var kits))
				continue;

			var others = kits
				.Where(k => !selectedKitIds.Contains(k.KitId))
				.OrderBy(k => k.KitType)
				.ThenBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
				.ToArray();

			if (others.Length == 0)
				continue;

			var names = others.Select(k => k.Name).Distinct(StringComparer.Ordinal).ToArray();
			conflicts.Add(new SharedUnitConflict(hash, names));
			foreach (var k in others)
				allAffectedOtherKits.TryAdd(k.KitId, k.Name);
		}

		if (conflicts.Count == 0)
			return SharedPartsReport.Empty;

		var sortedConflicts = conflicts
			.OrderByDescending(c => c.OtherKitNames.Count)
			.ThenBy(c => c.UnitHash)
			.ToArray();

		var sortedOtherNames = allAffectedOtherKits.Values
			.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
			.ToArray();

		return new SharedPartsReport(sortedOtherNames.Length, sortedOtherNames, sortedConflicts);
	}
}

public sealed record SharedUnitConflict(ulong UnitHash, IReadOnlyList<string> OtherKitNames);

public sealed record SharedPartsReport(
	int AffectedOtherKitCount,
	IReadOnlyList<string> AffectedOtherKitNames,
	IReadOnlyList<SharedUnitConflict> UnitConflicts)
{
	public static readonly SharedPartsReport Empty = new(0, [], []);
	public bool HasConflicts => AffectedOtherKitCount > 0;
}
