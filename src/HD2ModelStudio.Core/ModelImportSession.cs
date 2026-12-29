using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2ModelStudio.Core;

public readonly record struct PreviewSkinWeight(uint BoneHash, double Weight);

public sealed record PreviewMeshPart(
	int PartIndex,
	string Name,
	string BodyPart,
	int MaterialIndex,
	string MaterialName,
	int VertexCount,
	int TriangleCount,
	bool DefaultVisible,
	Vec3[] Points,
	(float U, float V)[] Uvs,
	int[] Indices,
	PreviewSkinWeight[][]? SkinWeights = null);

public sealed record PreviewModelData(
	string SourcePath,
	string DisplayName,
	string SourceFormat,
	string ModelPath,
	bool FlipVForPreview,
	bool HasMotionRig,
	int TotalVertices,
	int TotalTriangles,
	int BoneCount,
	int JiggleBoneCount,
	IReadOnlyList<string> AvailableModelStems,
	string? ActiveModelStem,
	IReadOnlyList<PreviewMeshPart> Parts,
	IReadOnlyDictionary<int, IasPreviewTexture> TexturesByMaterialIndex,
	IReadOnlyList<string> MaterialPaths,
	IReadOnlyList<string> Diagnostics,
	Vec3 BoundsMin,
	Vec3 BoundsMax)
{
	public double Height => Math.Max(0, BoundsMax.Z - BoundsMin.Z);
	public double Width => Math.Max(0, BoundsMax.X - BoundsMin.X);

	/// <summary>
	/// 按当前动作采样矩阵、整体倍率与头部倍率实时变换每个部件的顶点，供 3D 视口动作与尺寸预览使用。
	/// </summary>
	public Vec3[][] ComputeTransformedPoints(
		IReadOnlyDictionary<uint, Mat4>? poseMatrices,
		double uniformScale = 1.0,
		double headScale = 1.0)
	{
		var applyUniform = Math.Abs(uniformScale - 1.0) > 1e-4;
		var applyHead = Math.Abs(headScale - 1.0) > 1e-4;
		var zBase = BoundsMin.Z;
		var height = Math.Max(0.1, Height);
		// 颈部以上约占身高 82% 位置，用于头部分区平滑缩放预览
		var neckZ = zBase + height * 0.82;
		var cx = (BoundsMin.X + BoundsMax.X) * 0.5;
		var cy = (BoundsMin.Y + BoundsMax.Y) * 0.5;

		var result = new Vec3[Parts.Count][];
		for (var p = 0; p < Parts.Count; p++)
		{
			var part = Parts[p];
			var hasSkin = poseMatrices is not null && part.SkinWeights is not null && part.SkinWeights.Length == part.Points.Length;
			if (!hasSkin && !applyUniform && !applyHead)
			{
				result[p] = part.Points;
				continue;
			}

			var posed = new Vec3[part.Points.Length];
			for (var i = 0; i < part.Points.Length; i++)
			{
				var pt = part.Points[i];
				if (hasSkin)
				{
					var weights = part.SkinWeights![i];
					if (weights.Length > 0)
					{
						var sum = 0.0;
						var acc = Vec3.Zero;
						foreach (var sw in weights)
						{
							if (poseMatrices!.TryGetValue(sw.BoneHash, out var mat))
							{
								acc += mat.TransformPoint(pt) * sw.Weight;
								sum += sw.Weight;
							}
						}
						if (sum > 1e-6)
							pt = acc / sum;
					}
				}

				if (applyHead && pt.Z > neckZ)
				{
					var blend = Math.Clamp((pt.Z - neckZ) / (height * 0.06), 0.0, 1.0);
					var hs = 1.0 + (headScale - 1.0) * blend;
					pt = new Vec3(
						cx + (pt.X - cx) * hs,
						cy + (pt.Y - cy) * hs,
						neckZ + (pt.Z - neckZ) * hs);
				}

				if (applyUniform)
				{
					pt = new Vec3(
						cx + (pt.X - cx) * uniformScale,
						cy + (pt.Y - cy) * uniformScale,
						zBase + (pt.Z - zBase) * uniformScale);
				}

				posed[i] = pt;
			}
			result[p] = posed;
		}
		return result;
	}

	public Vec3[][] ComputePosedPoints(IReadOnlyDictionary<uint, Mat4>? poseMatrices) =>
		ComputeTransformedPoints(poseMatrices, 1.0, 1.0);
}

/// <summary>
/// 统一多格式源模型导入与 3D 预览数据构建器（纯 C#，零 Python / IAS 依赖）。
/// v0.2.1：修复 VTF Mipmap 下标（Mips[0] 全分辨率）、补全 DXT1_ONEBITALPHA 等全部 VTF 格式、
/// 自动收集同目录关联材质 VPK、修复默认全隐藏与异常包围盒导致的黑屏问题。
/// </summary>
public static class ModelImportSession
{
	public static bool IsSupportedInput(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return false;
		if (Directory.Exists(path))
			return SourceAssetArchive.GetGmodPlayerModels(path).Count > 0 || PmxLooseSourceStaging.DirectoryContainsLoosePmx(path);
		return File.Exists(path) && (SourceAssetArchive.IsSupportedPath(path) || PmxLooseSourceStaging.IsLoosePmxFile(path) || ExternalArchiveStaging.IsExternalArchive(path));
	}

	public static IReadOnlyList<string> EnumerateAvailableModels(string sourcePath)
	{
		if (ExternalArchiveStaging.IsExternalArchive(sourcePath))
			sourcePath = ExternalArchiveStaging.EnsureExtractedDirectory(sourcePath);

		if (PmxLooseSourceStaging.IsLoosePmxFile(sourcePath))
			return [Path.GetFileName(sourcePath)];

		if (Directory.Exists(sourcePath) && PmxLooseSourceStaging.DirectoryContainsLoosePmx(sourcePath))
		{
			var staged = PmxLooseSourceStaging.EnsureStagedZip(sourcePath);
			var pmxModels = SourceAssetArchive.ListPmxModels(staged);
			if (pmxModels.Count > 0)
				return pmxModels.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		}

		if (Directory.Exists(sourcePath) || sourcePath.EndsWith(".gma", StringComparison.OrdinalIgnoreCase))
		{
			return SourceAssetArchive.GetGmodPlayerModels(sourcePath)
				.Select(choice => Path.GetFileNameWithoutExtension(choice.Path))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
				.ToArray();
		}

		if (sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
		{
			var pmxModels = SourceAssetArchive.ListPmxModels(sourcePath);
			if (pmxModels.Count > 0)
				return pmxModels.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		}

		if (sourcePath.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
		{
			using var archive = VpkArchive.Open(sourcePath);
			return archive.WithExtension("mdl")
				.Select(e => Path.GetFileNameWithoutExtension(e.FileName))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
				.ToArray();
		}

		return [OrdinaryModExportService.GetOriginalSourceName(sourcePath)];
	}


	/// <summary>
	/// 解析最终传给下游转换器的模型条目名：
	/// - 对多 PMX 模之屋 .zip，保留包内完整 .pmx 相对路径，并兼容裸名回查；
	/// - 未指定条目且包内含多个 PMX 时（例如批量导出），自动优先选用主模型并输出提示。
	/// </summary>
	public static string? ResolveEffectiveModelStem(string sourcePath, string? requestedStem, out string? autoPickNote)
	{
		autoPickNote = null;
		if (string.IsNullOrWhiteSpace(sourcePath))
			return requestedStem;

		var resolvedPath = ExternalArchiveStaging.IsExternalArchive(sourcePath)
			? ExternalArchiveStaging.EnsureExtractedDirectory(sourcePath)
			: sourcePath;
		if (PmxLooseSourceStaging.IsLoosePmxFile(resolvedPath) || (Directory.Exists(resolvedPath) && PmxLooseSourceStaging.DirectoryContainsLoosePmx(resolvedPath)))
			resolvedPath = PmxLooseSourceStaging.EnsureStagedZip(resolvedPath);

		if (Directory.Exists(resolvedPath) || !resolvedPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			return requestedStem;

		sourcePath = resolvedPath;

		IReadOnlyList<string> pmxModels;
		try
		{
			pmxModels = SourceAssetArchive.ListPmxModels(sourcePath);
		}
		catch
		{
			return requestedStem;
		}

		if (pmxModels.Count == 0)
			return requestedStem;

		if (!string.IsNullOrWhiteSpace(requestedStem))
		{
			var normReq = requestedStem.Trim().Replace('\\', '/');
			var exact = pmxModels.FirstOrDefault(m => string.Equals(m.Replace('\\', '/'), normReq, StringComparison.OrdinalIgnoreCase));
			if (exact is not null)
				return exact;

			var byFileName = pmxModels.FirstOrDefault(m =>
				string.Equals(Path.GetFileName(m), normReq, StringComparison.OrdinalIgnoreCase) ||
				string.Equals(Path.GetFileName(m), normReq + ".pmx", StringComparison.OrdinalIgnoreCase));
			if (byFileName is not null)
				return byFileName;

			var byStem = pmxModels.FirstOrDefault(m =>
				string.Equals(Path.GetFileNameWithoutExtension(m), normReq, StringComparison.OrdinalIgnoreCase));
			if (byStem is not null)
				return byStem;

			return requestedStem;
		}

		if (pmxModels.Count == 1)
			return pmxModels[0];

		// 批量导出或未选定条目时：优先挑选非变体/非武器、路径更短的主角色模型
		IReadOnlyList<string> preferred = pmxModels;
		try
		{
			var charModels = PmxAssetArchive.ListCharacterModels(sourcePath);
			if (charModels.Count > 0)
				preferred = charModels;
		}
		catch
		{
			// 回退全部 PMX 列表
		}

		var chosen = preferred
			.OrderBy(m => m.Contains("变身", StringComparison.OrdinalIgnoreCase)
				|| m.Contains("形态", StringComparison.OrdinalIgnoreCase)
				|| m.Contains("武器", StringComparison.OrdinalIgnoreCase)
				|| m.Contains("weapon", StringComparison.OrdinalIgnoreCase)
				|| m.Contains("alt", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
			.ThenBy(m => m.Count(c => c is '/' or '\\'))
			.ThenBy(m => Path.GetFileNameWithoutExtension(m).Length)
			.ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
			.First();

		autoPickNote = $"多 PMX 模型包（共 {pmxModels.Count} 个）已自动选用主模型：{chosen}";
		return chosen;
	}

	public static async Task<PreviewModelData> LoadPreviewAsync(
		string sourcePath,
		string? modelStem = null,
		IReadOnlyList<string>? extraMaterialVpks = null,
		GameDataWorkspace? workspace = null,
		CancellationToken ct = default)
	{
		var fullPath = Path.GetFullPath(sourcePath);
		var format = Directory.Exists(fullPath) ? "GMod 散装" : SourceAssetArchive.DescribeSourceFormat(fullPath);
		var availableStems = await Task.Run(() => EnumerateAvailableModels(fullPath), ct).ConfigureAwait(false);
		var effectiveStem = ResolveEffectiveModelStem(fullPath, modelStem, out _);
		var isEmbedded = !Directory.Exists(fullPath) && SourceAssetArchive.IsEmbeddedCharacterPath(fullPath);

		IReadOnlyList<Vec3>? retargetedPoints = null;
		IReadOnlyDictionary<int, int>? resolvedBones = null;
		IReadOnlyList<uint>? hd2BoneHashes = null;

		if (workspace is not null)
		{
			try
			{
				var (avatar, rig) = await workspace.LoadAvatarAndRigAsync(ct).ConfigureAwait(false);
				var retarget = await Task.Run(() =>
				{
					var inputs = SourceRetargetPipeline.LoadSource(fullPath, effectiveStem);
					return SourceRetargetPipeline.Run(inputs, rig, null, null);
				}, ct).ConfigureAwait(false);
				retargetedPoints = retarget.Output;
				resolvedBones = retarget.Resolved;
				hd2BoneHashes = avatar.NameHashes;
			}
			catch
			{
				// 重定向失败不影响基础 3D 浏览，降级为原模型绑定姿势预览
			}
		}

		return await Task.Run(() =>
		{
			ct.ThrowIfCancellationRequested();
			using var archive = isEmbedded
				? SourceAssetArchive.OpenEmbeddedCharacter(fullPath, effectiveStem)
				: SourceAssetArchive.Open(fullPath);

			var (character, modelPath, _, _) = SourceAssetArchive.ReadCharacter(archive, fullPath, effectiveStem);
			var model = character.Model;
			var geometry = character.Geometry;
			var useRetargeted = retargetedPoints is not null
				&& retargetedPoints.Count == geometry.Vertices.Count
				&& resolvedBones is not null
				&& hd2BoneHashes is not null;

			var hiddenMaterialIndices = model.VisibilityOptions
				.Where(opt => !opt.DefaultEnabled)
				.SelectMany(opt => opt.Materials)
				.ToHashSet();

			var rawParts = new List<(PreviewMeshPart Part, int SourceModelIndex)>();

			for (var partIdx = 0; partIdx < geometry.Parts.Count; partIdx++)
			{
				ct.ThrowIfCancellationRequested();
				var part = geometry.Parts[partIdx];
				if (part.TriangleCount <= 0)
					continue;

				var byMaterial = new Dictionary<int, List<SourceTriangle>>();
				var endTri = Math.Min(part.TriangleStart + part.TriangleCount, geometry.Triangles.Count);
				for (var t = part.TriangleStart; t < endTri; t++)
				{
					var tri = geometry.Triangles[t];
					if (!byMaterial.TryGetValue(tri.MaterialIndex, out var list))
					{
						list = [];
						byMaterial[tri.MaterialIndex] = list;
					}
					list.Add(tri);
				}

				foreach (var (matIdx, tris) in byMaterial.OrderBy(kv => kv.Key))
				{
					var remap = new Dictionary<int, int>();
					var points = new List<Vec3>();
					var uvs = new List<(float U, float V)>();
					var skinList = useRetargeted ? new List<PreviewSkinWeight[]>() : null;
					var indices = new List<int>(tris.Count * 3);

					int AddVertex(int srcIdx)
					{
						if (remap.TryGetValue(srcIdx, out var mapped))
							return mapped;
						if (srcIdx < 0 || srcIdx >= geometry.Vertices.Count)
							return -1;

						var v = geometry.Vertices[srcIdx];
						var pos = useRetargeted ? retargetedPoints![srcIdx] : v.Position;
						if (!IsFinite(pos))
							pos = IsFinite(v.Position) ? v.Position : Vec3.Zero;

						mapped = points.Count;
						remap[srcIdx] = mapped;
						points.Add(pos);

						var uCoord = float.IsFinite(v.U) ? v.U : 0f;
						var rawV = float.IsFinite(v.V) ? v.V : 0f;
						var vCoord = isEmbedded ? 1f - rawV : rawV;
						uvs.Add((uCoord, vCoord));

						if (skinList is not null)
							skinList.Add(BuildVertexSkinWeights(v, resolvedBones!, hd2BoneHashes!));

						return mapped;
					}

					foreach (var tri in tris)
					{
						var a = AddVertex(tri.A);
						var b = AddVertex(tri.B);
						var c = AddVertex(tri.C);
						if (a >= 0 && b >= 0 && c >= 0 && a != b && b != c && a != c)
						{
							indices.Add(a);
							indices.Add(b);
							indices.Add(c);
						}
					}

					if (indices.Count == 0)
						continue;

					var matName = matIdx >= 0 && matIdx < model.MaterialPaths.Count
						? Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(model.MaterialPaths[matIdx]))
						: $"Material_{matIdx}";

					var partLabel = string.IsNullOrWhiteSpace(part.Model) || part.Model.Equals(part.BodyPart, StringComparison.OrdinalIgnoreCase)
						? $"{part.BodyPart} · {matName}"
						: $"{part.BodyPart}/{part.Model} · {matName}";

					var defaultVisible = !hiddenMaterialIndices.Contains(matIdx) && part.ModelIndex <= 0;
					var built = new PreviewMeshPart(
						rawParts.Count,
						partLabel,
						string.IsNullOrWhiteSpace(part.BodyPart) ? "Body" : part.BodyPart,
						matIdx,
						matName,
						points.Count,
						indices.Count / 3,
						defaultVisible,
						points.ToArray(),
						uvs.ToArray(),
						indices.ToArray(),
						skinList?.ToArray());

					rawParts.Add((built, part.ModelIndex));
				}
			}

			// 防黑屏兜底：如果所有分段都被 ModelIndex / VisibilityOptions 过滤掉，则回退显示最小 ModelIndex 或全部非空分段
			if (rawParts.Count > 0 && !rawParts.Any(p => p.Part.DefaultVisible))
			{
				var minModelIdx = rawParts.Min(p => p.SourceModelIndex);
				for (var i = 0; i < rawParts.Count; i++)
				{
					if (rawParts[i].SourceModelIndex == minModelIdx)
						rawParts[i] = (rawParts[i].Part with { DefaultVisible = true }, rawParts[i].SourceModelIndex);
				}
				if (!rawParts.Any(p => p.Part.DefaultVisible))
				{
					for (var i = 0; i < rawParts.Count; i++)
						rawParts[i] = (rawParts[i].Part with { DefaultVisible = true }, rawParts[i].SourceModelIndex);
				}
			}

			var previewParts = rawParts.Select(r => r.Part).ToList();

			// 仅按可见部件的有限顶点计算包围盒，避免隐藏件或极远控制点把相机拉飞导致黑屏
			var (min, max) = ComputeRobustBounds(previewParts.Where(p => p.DefaultVisible));
			if (double.IsInfinity(min.X))
				(min, max) = ComputeRobustBounds(previewParts);
			if (double.IsInfinity(min.X))
			{
				min = new(-1, -1, -1);
				max = new(1, 1, 1);
			}

			var textures = LoadPreviewTextures(fullPath, archive, model, extraMaterialVpks, ct);
			var diagnostics = model.Diagnostics.Select(d => $"{d.Code}: {d.Message}").ToArray();
			var displayName = OrdinaryModExportService.GetOriginalSourceName(fullPath);

			return new PreviewModelData(
				fullPath,
				displayName,
				format,
				modelPath,
				isEmbedded,
				useRetargeted,
				geometry.Vertices.Count,
				geometry.Triangles.Count,
				model.Bones.Count,
				model.JiggleBones.Count(),
				availableStems,
				effectiveStem ?? availableStems.FirstOrDefault(),
				previewParts,
				textures,
				model.MaterialPaths,
				diagnostics,
				min,
				max);
		}, ct).ConfigureAwait(false);
	}

	private static bool IsFinite(Vec3 p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);

	private static (Vec3 Min, Vec3 Max) ComputeRobustBounds(IEnumerable<PreviewMeshPart> parts)
	{
		var min = new Vec3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
		var max = new Vec3(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);

		foreach (var part in parts)
		{
			foreach (var p in part.Points)
			{
				if (!IsFinite(p)) continue;
				// 忽略极端离群坐标（例如超过 10000 的坏点）
				if (Math.Abs(p.X) > 10000 || Math.Abs(p.Y) > 10000 || Math.Abs(p.Z) > 10000)
					continue;
				min = new(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
				max = new(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
			}
		}

		return (min, max);
	}

	private static PreviewSkinWeight[] BuildVertexSkinWeights(
		SourceVertex v,
		IReadOnlyDictionary<int, int> resolvedBones,
		IReadOnlyList<uint> hd2BoneHashes)
	{
		var weights = new List<PreviewSkinWeight>(3);
		foreach (var inf in v.Influences())
		{
			if (resolvedBones.TryGetValue(inf.BoneIndex, out var hd2Idx) && hd2Idx >= 0 && hd2Idx < hd2BoneHashes.Count)
				weights.Add(new PreviewSkinWeight(hd2BoneHashes[hd2Idx], inf.Weight));
		}
		return weights.ToArray();
	}

	private static Dictionary<int, IasPreviewTexture> LoadPreviewTextures(
		string sourcePath,
		ISourceAssetArchive archive,
		SourceModelDocument model,
		IReadOnlyList<string>? extraMaterialVpks,
		CancellationToken ct)
	{
		var result = new Dictionary<int, IasPreviewTexture>();

		// 构建完整材质源：主包最优先 + 用户附加 VPK + 同目录下其他 VPK 兜底（对齐原版 MaterialSourceCollector）
		var sourcePaths = new List<string> { sourcePath };
		if (extraMaterialVpks is not null)
			sourcePaths.AddRange(extraMaterialVpks.Where(File.Exists));

		if (sourcePath.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
		{
			var parentDir = Path.GetDirectoryName(sourcePath);
			if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
			{
				foreach (var sibling in SourceMaterialSource.EnumerateDirectoryVpks([parentDir]))
				{
					if (sibling.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase) &&
						!string.Equals(sibling, sourcePath, StringComparison.OrdinalIgnoreCase))
					{
						sourcePaths.Add(sibling);
					}
				}
			}
		}

		var embedded = archive as EmbeddedCharacterArchive;
		SourceMaterialSource? materialSource = null;
		if (embedded is null)
		{
			try
			{
				var opened = SourceMaterialSource.Open(sourcePaths);
				materialSource = sourcePath.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)
					? opened.ScopedTo(sourcePath)
					: opened;
			}
			catch
			{
				// 回退
			}
		}

		var includeReader = materialSource?.CreateIncludeReader();

		for (var i = 0; i < model.MaterialPaths.Count; i++)
		{
			ct.ThrowIfCancellationRequested();
			var rawMatPath = model.MaterialPaths[i];
			var matStem = Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(rawMatPath));

			string? baseTexturePath = null;
			VmtDocument? parsedVmt = null;
			if (materialSource is not null && TryReadVmtWithFolders(materialSource, rawMatPath, model.MaterialFolders, out var vmtBytes))
			{
				try
				{
					parsedVmt = VmtDocument.Parse(vmtBytes, includeReader);
					baseTexturePath = parsedVmt.BaseTexture;
				}
				catch { /* 忽略格式异常的 VMT */ }
			}

			// 1. 嵌入式模型（PMX/GLB/FBX/VRM/Unity）优先读取原始高清 RGBA 贴图
			if (embedded is not null)
			{
				var img = TryReadEmbeddedImage(embedded, baseTexturePath, rawMatPath, matStem);
				if (img is not null && img.Width > 0 && img.Height > 0 && img.Rgba.Length >= img.Width * img.Height * 4)
				{
					var bgra = RgbaToBgra(img.Rgba, out var flat);
					result[i] = new IasPreviewTexture(img.Width, img.Height, bgra, flat);
					continue;
				}
			}

			// 2. 通过 SourceMaterialSource 查找 VTF（优先 $basetexture 完整路径与 stem，再兜底材质名）
			if (materialSource is not null)
			{
				byte[] vtfBytes = [];
				var foundVtf = false;
				if (!string.IsNullOrWhiteSpace(baseTexturePath))
				{
					var normBase = VmtDocument.NormalizePath(baseTexturePath);
					foundVtf = materialSource.TryReadVtf(normBase, out vtfBytes)
						|| materialSource.TryReadVtf(Path.GetFileNameWithoutExtension(normBase), out vtfBytes);
				}
				if (!foundVtf)
				{
					foundVtf = materialSource.TryReadVtf(rawMatPath, out vtfBytes)
						|| materialSource.TryReadVtf(matStem, out vtfBytes);
				}

				if (foundVtf && TryDecodeVtfPreview(vtfBytes, out var tex))
				{
					result[i] = tex;
					continue;
				}
			}

			// 3. 无 $basetexture 的二次元 NekoToon 金属/纯色 VMT：尝试使用 $color2 / $color 生成纯色底图
			if (parsedVmt is not null && TryParseVmtSolidColor(parsedVmt, out var solidTex))
			{
				result[i] = solidTex;
			}
		}

		return result;
	}

	private static bool TryParseVmtSolidColor(VmtDocument vmt, out IasPreviewTexture texture)
	{
		texture = null!;
		var raw = vmt.Values.GetValueOrDefault("$color2") ?? vmt.Values.GetValueOrDefault("$color");
		if (string.IsNullOrWhiteSpace(raw))
			return false;

		var tokens = raw.Trim('[', ']', '{', '}', ' ', '\t').Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Length < 3)
			return false;
		if (!double.TryParse(tokens[0], System.Globalization.CultureInfo.InvariantCulture, out var r) ||
			!double.TryParse(tokens[1], System.Globalization.CultureInfo.InvariantCulture, out var g) ||
			!double.TryParse(tokens[2], System.Globalization.CultureInfo.InvariantCulture, out var b))
			return false;

		var isByteScale = raw.Contains('{') || r > 1.0 || g > 1.0 || b > 1.0;
		byte ToByte(double v) => (byte)Math.Clamp(Math.Round(isByteScale ? v : v * 255.0), 0, 255);
		var br = ToByte(r);
		var bg = ToByte(g);
		var bb = ToByte(b);

		var bgra = new byte[4 * 4 * 4];
		for (var i = 0; i < bgra.Length; i += 4)
		{
			bgra[i] = bb;
			bgra[i + 1] = bg;
			bgra[i + 2] = br;
			bgra[i + 3] = 255;
		}
		texture = new IasPreviewTexture(4, 4, bgra, Flat: true);
		return true;
	}

	private static bool TryReadVmtWithFolders(
		SourceMaterialSource source,
		string rawMatPath,
		IReadOnlyList<string> materialFolders,
		out byte[] bytes)
	{
		if (source.TryReadVmt(rawMatPath, out bytes))
			return true;

		var clean = VmtDocument.NormalizePath(rawMatPath);
		foreach (var folder in materialFolders)
		{
			var candidate = string.IsNullOrWhiteSpace(folder) ? clean : $"{VmtDocument.NormalizePath(folder)}/{clean}";
			if (source.TryReadVmt(candidate, out bytes))
				return true;
		}

		var stem = Path.GetFileNameWithoutExtension(clean);
		return source.TryReadVmt(stem, out bytes);
	}

	private static SourceBaseImage? TryReadEmbeddedImage(
		EmbeddedCharacterArchive embedded,
		string? baseTexturePath,
		string rawMatPath,
		string matStem)
	{
		var candidates = new List<string>();
		if (!string.IsNullOrWhiteSpace(baseTexturePath))
		{
			candidates.Add(Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(baseTexturePath)));
			candidates.Add(VmtDocument.NormalizePath(baseTexturePath));
		}
		candidates.Add(matStem);
		candidates.Add(rawMatPath);

		foreach (var key in candidates.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase))
		{
			var img = embedded.ReadOriginalBaseImage(key);
			if (img is not null)
				return img;
		}
		return null;
	}

	private static bool TryDecodeVtfPreview(byte[] vtfBytes, out IasPreviewTexture texture)
	{
		texture = null!;
		try
		{
			var vtf = VtfFile.Read(vtfBytes);
			if (vtf.Mips.Count == 0 || vtf.Width <= 0 || vtf.Height <= 0)
				return false;

			// 关键修复：VtfFile.Read 已把 Mips 反转为下标 0 = 全分辨率（mip0）！
			var mip = vtf.Mips[0];
			var w = vtf.Width;
			var h = vtf.Height;
			byte[]? bgra = vtf.HighResFormat switch
			{
				0 => RgbaToBgra(mip, out _),                  // RGBA8888
				1 => AbgrToBgra(mip),                         // ABGR8888
				2 => RgbToBgra(mip, w, h, swapRb: true),      // RGB888
				3 => RgbToBgra(mip, w, h, swapRb: false),     // BGR888
				4 => Rgb565ToBgra(mip, w, h, swapRb: true),   // RGB565
				5 => GrayToBgra(mip, w, h, withAlpha: false), // I8
				6 => GrayToBgra(mip, w, h, withAlpha: true),  // IA88
				11 => ArgbToBgra(mip),                        // ARGB8888
				12 => (byte[])mip.Clone(),                    // BGRA8888
				13 => DecodeDxt1ToBgra(mip, w, h),            // DXT1
				14 => DecodeDxt3ToBgra(mip, w, h),            // DXT3
				15 => DecodeDxt5ToBgra(mip, w, h),            // DXT5
				16 => BgrxToBgra(mip),                        // BGRX8888
				17 => Rgb565ToBgra(mip, w, h, swapRb: false), // BGR565
				18 => Bgra5551ToBgra(mip, w, h, opaque: true),// BGRX5551
				19 => Bgra4444ToBgra(mip, w, h),              // BGRA4444
				20 => DecodeDxt1ToBgra(mip, w, h),            // DXT1_ONEBITALPHA（二次元头发/裙边常用）
				21 => Bgra5551ToBgra(mip, w, h, opaque: false),// BGRA5551
				_ => null,
			};

			if (bgra is null || bgra.Length < w * h * 4)
				return false;

			var flat = true;
			for (var p = 3; p < bgra.Length; p += 4)
			{
				if (bgra[p] < 250) { flat = false; break; }
			}
			texture = new IasPreviewTexture(w, h, bgra, flat);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static byte[] AbgrToBgra(byte[] src)
	{
		var dst = new byte[src.Length];
		for (var i = 0; i + 3 < src.Length; i += 4)
		{
			dst[i] = src[i + 1];     // B
			dst[i + 1] = src[i + 2]; // G
			dst[i + 2] = src[i + 3]; // R
			dst[i + 3] = src[i];     // A
		}
		return dst;
	}

	private static byte[] ArgbToBgra(byte[] src)
	{
		var dst = new byte[src.Length];
		for (var i = 0; i + 3 < src.Length; i += 4)
		{
			dst[i] = src[i + 3];     // B
			dst[i + 1] = src[i + 2]; // G
			dst[i + 2] = src[i + 1]; // R
			dst[i + 3] = src[i];     // A
		}
		return dst;
	}

	private static byte[] BgrxToBgra(byte[] src)
	{
		var dst = (byte[])src.Clone();
		for (var i = 3; i < dst.Length; i += 4)
			dst[i] = 255;
		return dst;
	}

	private static byte[] RgbaToBgra(byte[] rgba, out bool flat)
	{
		var bgra = new byte[rgba.Length];
		flat = true;
		for (var i = 0; i + 3 < rgba.Length; i += 4)
		{
			bgra[i] = rgba[i + 2];
			bgra[i + 1] = rgba[i + 1];
			bgra[i + 2] = rgba[i];
			var a = rgba[i + 3];
			bgra[i + 3] = a;
			if (a < 250) flat = false;
		}
		return bgra;
	}

	private static byte[] RgbToBgra(byte[] src, int w, int h, bool swapRb)
	{
		var dst = new byte[w * h * 4];
		for (int s = 0, d = 0; s + 2 < src.Length && d + 3 < dst.Length; s += 3, d += 4)
		{
			dst[d] = swapRb ? src[s + 2] : src[s];
			dst[d + 1] = src[s + 1];
			dst[d + 2] = swapRb ? src[s] : src[s + 2];
			dst[d + 3] = 255;
		}
		return dst;
	}

	private static byte[] Rgb565ToBgra(byte[] src, int w, int h, bool swapRb)
	{
		var dst = new byte[w * h * 4];
		for (int s = 0, d = 0; s + 1 < src.Length && d + 3 < dst.Length; s += 2, d += 4)
		{
			var c = (ushort)(src[s] | (src[s + 1] << 8));
			UnpackRgb565(c, out var r, out var g, out var b);
			dst[d] = swapRb ? b : r;
			dst[d + 1] = g;
			dst[d + 2] = swapRb ? r : b;
			dst[d + 3] = 255;
		}
		return dst;
	}

	private static byte[] Bgra5551ToBgra(byte[] src, int w, int h, bool opaque)
	{
		var dst = new byte[w * h * 4];
		for (int s = 0, d = 0; s + 1 < src.Length && d + 3 < dst.Length; s += 2, d += 4)
		{
			var c = (ushort)(src[s] | (src[s + 1] << 8));
			dst[d] = (byte)((c & 0x1F) * 255 / 31);
			dst[d + 1] = (byte)(((c >> 5) & 0x1F) * 255 / 31);
			dst[d + 2] = (byte)(((c >> 10) & 0x1F) * 255 / 31);
			dst[d + 3] = opaque ? (byte)255 : (byte)(((c >> 15) & 1) * 255);
		}
		return dst;
	}

	private static byte[] Bgra4444ToBgra(byte[] src, int w, int h)
	{
		var dst = new byte[w * h * 4];
		for (int s = 0, d = 0; s + 1 < src.Length && d + 3 < dst.Length; s += 2, d += 4)
		{
			var c = (ushort)(src[s] | (src[s + 1] << 8));
			dst[d] = (byte)((c & 0xF) * 17);
			dst[d + 1] = (byte)(((c >> 4) & 0xF) * 17);
			dst[d + 2] = (byte)(((c >> 8) & 0xF) * 17);
			dst[d + 3] = (byte)(((c >> 12) & 0xF) * 17);
		}
		return dst;
	}

	private static byte[] GrayToBgra(byte[] src, int w, int h, bool withAlpha)
	{
		var dst = new byte[w * h * 4];
		var step = withAlpha ? 2 : 1;
		for (int s = 0, d = 0; s + step - 1 < src.Length && d + 3 < dst.Length; s += step, d += 4)
		{
			var v = src[s];
			dst[d] = v;
			dst[d + 1] = v;
			dst[d + 2] = v;
			dst[d + 3] = withAlpha ? src[s + 1] : (byte)255;
		}
		return dst;
	}

	private static byte[] DecodeDxt1ToBgra(byte[] data, int width, int height)
	{
		var dst = new byte[width * height * 4];
		var bxCount = Math.Max(1, (width + 3) / 4);
		var byCount = Math.Max(1, (height + 3) / 4);
		var offset = 0;
		Span<byte> colors = stackalloc byte[16];

		for (var by = 0; by < byCount; by++)
		for (var bx = 0; bx < bxCount; bx++)
		{
			if (offset + 8 > data.Length) return dst;
			var c0 = (ushort)(data[offset] | (data[offset + 1] << 8));
			var c1 = (ushort)(data[offset + 2] | (data[offset + 3] << 8));
			var bits = BitConverter.ToUInt32(data, offset + 4);
			offset += 8;

			UnpackRgb565(c0, out var r0, out var g0, out var b0);
			UnpackRgb565(c1, out var r1, out var g1, out var b1);
			SetColor(colors, 0, b0, g0, r0, 255);
			SetColor(colors, 1, b1, g1, r1, 255);
			if (c0 > c1)
			{
				SetColor(colors, 2, (byte)((2 * b0 + b1) / 3), (byte)((2 * g0 + g1) / 3), (byte)((2 * r0 + r1) / 3), 255);
				SetColor(colors, 3, (byte)((b0 + 2 * b1) / 3), (byte)((g0 + 2 * g1) / 3), (byte)((r0 + 2 * r1) / 3), 255);
			}
			else
			{
				SetColor(colors, 2, (byte)((b0 + b1) / 2), (byte)((g0 + g1) / 2), (byte)((r0 + r1) / 2), 255);
				SetColor(colors, 3, 0, 0, 0, 0);
			}

			for (var py = 0; py < 4; py++)
			for (var px = 0; px < 4; px++)
			{
				var code = (int)((bits >> (2 * (py * 4 + px))) & 0x3);
				var x = bx * 4 + px;
				var y = by * 4 + py;
				if (x >= width || y >= height) continue;
				var d = (y * width + x) * 4;
				dst[d] = colors[code * 4];
				dst[d + 1] = colors[code * 4 + 1];
				dst[d + 2] = colors[code * 4 + 2];
				dst[d + 3] = colors[code * 4 + 3];
			}
		}
		return dst;
	}

	private static byte[] DecodeDxt3ToBgra(byte[] data, int width, int height)
	{
		var dst = new byte[width * height * 4];
		var bxCount = Math.Max(1, (width + 3) / 4);
		var byCount = Math.Max(1, (height + 3) / 4);
		var offset = 0;
		Span<byte> colors = stackalloc byte[16];

		for (var by = 0; by < byCount; by++)
		for (var bx = 0; bx < bxCount; bx++)
		{
			if (offset + 16 > data.Length) return dst;
			var alphaBits = BitConverter.ToUInt64(data, offset);
			var c0 = (ushort)(data[offset + 8] | (data[offset + 9] << 8));
			var c1 = (ushort)(data[offset + 10] | (data[offset + 11] << 8));
			var colorBits = BitConverter.ToUInt32(data, offset + 12);
			offset += 16;

			UnpackRgb565(c0, out var r0, out var g0, out var b0);
			UnpackRgb565(c1, out var r1, out var g1, out var b1);
			SetColor(colors, 0, b0, g0, r0, 255);
			SetColor(colors, 1, b1, g1, r1, 255);
			SetColor(colors, 2, (byte)((2 * b0 + b1) / 3), (byte)((2 * g0 + g1) / 3), (byte)((2 * r0 + r1) / 3), 255);
			SetColor(colors, 3, (byte)((b0 + 2 * b1) / 3), (byte)((g0 + 2 * g1) / 3), (byte)((r0 + 2 * r1) / 3), 255);

			for (var py = 0; py < 4; py++)
			for (var px = 0; px < 4; px++)
			{
				var idx = py * 4 + px;
				var a4 = (int)((alphaBits >> (4 * idx)) & 0xF);
				var cCode = (int)((colorBits >> (2 * idx)) & 0x3);
				var x = bx * 4 + px;
				var y = by * 4 + py;
				if (x >= width || y >= height) continue;
				var d = (y * width + x) * 4;
				dst[d] = colors[cCode * 4];
				dst[d + 1] = colors[cCode * 4 + 1];
				dst[d + 2] = colors[cCode * 4 + 2];
				dst[d + 3] = (byte)(a4 * 17);
			}
		}
		return dst;
	}

	private static byte[] DecodeDxt5ToBgra(byte[] data, int width, int height)
	{
		var dst = new byte[width * height * 4];
		var bxCount = Math.Max(1, (width + 3) / 4);
		var byCount = Math.Max(1, (height + 3) / 4);
		var offset = 0;
		Span<byte> alphas = stackalloc byte[8];
		Span<byte> colors = stackalloc byte[16];

		for (var by = 0; by < byCount; by++)
		for (var bx = 0; bx < bxCount; bx++)
		{
			if (offset + 16 > data.Length) return dst;
			var a0 = data[offset];
			var a1 = data[offset + 1];
			alphas[0] = a0;
			alphas[1] = a1;
			if (a0 > a1)
			{
				for (var i = 1; i <= 6; i++)
					alphas[i + 1] = (byte)(((7 - i) * a0 + i * a1) / 7);
			}
			else
			{
				for (var i = 1; i <= 4; i++)
					alphas[i + 1] = (byte)(((5 - i) * a0 + i * a1) / 5);
				alphas[6] = 0;
				alphas[7] = 255;
			}

			ulong alphaBits = 0;
			for (var i = 0; i < 6; i++)
				alphaBits |= (ulong)data[offset + 2 + i] << (8 * i);

			var c0 = (ushort)(data[offset + 8] | (data[offset + 9] << 8));
			var c1 = (ushort)(data[offset + 10] | (data[offset + 11] << 8));
			var colorBits = BitConverter.ToUInt32(data, offset + 12);
			offset += 16;

			UnpackRgb565(c0, out var r0, out var g0, out var b0);
			UnpackRgb565(c1, out var r1, out var g1, out var b1);
			SetColor(colors, 0, b0, g0, r0, 255);
			SetColor(colors, 1, b1, g1, r1, 255);
			SetColor(colors, 2, (byte)((2 * b0 + b1) / 3), (byte)((2 * g0 + g1) / 3), (byte)((2 * r0 + r1) / 3), 255);
			SetColor(colors, 3, (byte)((b0 + 2 * b1) / 3), (byte)((g0 + 2 * g1) / 3), (byte)((r0 + 2 * r1) / 3), 255);

			for (var py = 0; py < 4; py++)
			for (var px = 0; px < 4; px++)
			{
				var idx = py * 4 + px;
				var aCode = (int)((alphaBits >> (3 * idx)) & 0x7);
				var cCode = (int)((colorBits >> (2 * idx)) & 0x3);
				var x = bx * 4 + px;
				var y = by * 4 + py;
				if (x >= width || y >= height) continue;
				var d = (y * width + x) * 4;
				dst[d] = colors[cCode * 4];
				dst[d + 1] = colors[cCode * 4 + 1];
				dst[d + 2] = colors[cCode * 4 + 2];
				dst[d + 3] = alphas[aCode];
			}
		}
		return dst;
	}

	private static void UnpackRgb565(ushort c, out byte r, out byte g, out byte b)
	{
		r = (byte)(((c >> 11) & 0x1F) * 255 / 31);
		g = (byte)(((c >> 5) & 0x3F) * 255 / 63);
		b = (byte)((c & 0x1F) * 255 / 31);
	}

	private static void SetColor(Span<byte> buf, int slot, byte b, byte g, byte r, byte a)
	{
		buf[slot * 4] = b;
		buf[slot * 4 + 1] = g;
		buf[slot * 4 + 2] = r;
		buf[slot * 4 + 3] = a;
	}
}
