using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2ModelStudio.Core;

public enum SourceArchiveKind
{
	Unknown,
	Model,
	MaterialOnly,
}

/// <summary>
/// 自动识别 .vpk / .gma 模型包与附属材质包，用于同目录自动配对与多文件拖放识别。
/// </summary>
public static class SourceMaterialAutoDetector
{
	public static bool IsVpkOrGma(string path) =>
		!string.IsNullOrWhiteSpace(path)
		&& !Directory.Exists(path)
		&& (path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)
			|| path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase));

	public static SourceArchiveKind ClassifyVpkOrGma(string path)
	{
		if (!IsVpkOrGma(path) || !File.Exists(path))
			return SourceArchiveKind.Unknown;

		try
		{
			using var archive = SourceAssetArchive.Open(path);
			if (SourceAssetArchive.HasModel(archive))
				return SourceArchiveKind.Model;
			if (archive.WithExtension("vmt").Any() || archive.WithExtension("vtf").Any())
				return SourceArchiveKind.MaterialOnly;
		}
		catch
		{
			// 无法打开时按未知处理
		}

		return SourceArchiveKind.Unknown;
	}

	/// <summary>
	/// 扫描模型所在目录下的纯材质 VPK/GMA，筛选出真正包含模型所引用材质(.vmt/.vtf)的候选包。
	/// </summary>
	public static IReadOnlyList<string> DetectCompanionMaterialVpks(string modelPath)
	{
		if (!IsVpkOrGma(modelPath) || !File.Exists(modelPath))
			return [];

		var fullModel = Path.GetFullPath(modelPath);
		var parentDir = Path.GetDirectoryName(fullModel);
		if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
			return [];

		var candidates = SourceMaterialSource.EnumerateDirectoryVpks([parentDir])
			.Where(p => IsVpkOrGma(p) && !string.Equals(Path.GetFullPath(p), fullModel, StringComparison.OrdinalIgnoreCase))
			.ToArray();
		if (candidates.Length == 0)
			return [];

		// 收集模型引用到的材质名集合；若无法读取，则只收纯材质包
		var neededStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var ownMaterialStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		try
		{
			using var modelArchive = SourceAssetArchive.Open(fullModel);
			foreach (var e in modelArchive.WithExtension("vmt"))
				ownMaterialStems.Add(Path.GetFileNameWithoutExtension(e.FileName));
			foreach (var e in modelArchive.WithExtension("vtf"))
				ownMaterialStems.Add(Path.GetFileNameWithoutExtension(e.FileName));

			var mdlEntries = modelArchive.WithExtension("mdl").ToArray();
			if (mdlEntries.Length > 0)
			{
				var (character, _, _, _) = SourceAssetArchive.ReadCharacter(modelArchive, fullModel);
				foreach (var matPath in character.Model.MaterialPaths)
				{
					var stem = Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(matPath));
					if (!string.IsNullOrWhiteSpace(stem) && !ownMaterialStems.Contains(stem))
						neededStems.Add(stem);
				}
			}
		}
		catch
		{
			// 读取模型材质引用失败时退回仅按纯材质包匹配
		}

		var matched = new List<string>();
		foreach (var candidate in candidates)
		{
			try
			{
				using var arch = SourceAssetArchive.Open(candidate);
				if (SourceAssetArchive.HasModel(arch))
					continue;

				var vmts = arch.WithExtension("vmt").ToArray();
				var vtfs = arch.WithExtension("vtf").ToArray();
				if (vmts.Length == 0 && vtfs.Length == 0)
					continue;

				if (neededStems.Count == 0)
				{
					matched.Add(Path.GetFullPath(candidate));
					continue;
				}

				var hit = vmts.Any(e => neededStems.Contains(Path.GetFileNameWithoutExtension(e.FileName)))
					|| vtfs.Any(e => neededStems.Contains(Path.GetFileNameWithoutExtension(e.FileName)));
				if (hit)
					matched.Add(Path.GetFullPath(candidate));
			}
			catch
			{
				// 忽略损坏或无法读取的候选包
			}
		}

		return matched;
	}
}
