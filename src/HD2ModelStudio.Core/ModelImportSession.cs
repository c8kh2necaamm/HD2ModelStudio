using HD2SourceMigration.IasConversion;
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
}
