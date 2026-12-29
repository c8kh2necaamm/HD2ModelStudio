using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using HD2SourceModel;

namespace HD2ModelStudio.Core;

/// <summary>
/// 散装 .pmx 与含 .pmx 目录的零依赖暂存打包器（对齐原版 PmxSourcePackage 思路）。
/// 使用 NoCompression 打包到 PortablePaths.TempRoot\pmx_stage\，按路径+修改时间+大小缓存复用，
/// 退出软件时由 PortablePaths.CleanupTempDirectory() 统一清理。
/// </summary>
public static class PmxLooseSourceStaging
{
	private static readonly object StageLock = new();
	private static readonly EnumerationOptions SafeEnum = new()
	{
		RecurseSubdirectories = true,
		IgnoreInaccessible = true,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};

	public static bool IsLoosePmxFile(string? path) =>
		!string.IsNullOrWhiteSpace(path)
		&& File.Exists(path)
		&& path.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase);

	public static bool DirectoryContainsLoosePmx(string? path)
	{
		if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
			return false;

		try
		{
			return FindLoosePmxRelativePaths(path).Length > 0;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// 若输入是散装 .pmx 文件或含 .pmx 的目录，则返回暂存的 .zip 路径（自动命中缓存）；否则原样返回。
	/// </summary>
	public static string EnsureStagedZip(string sourcePath)
	{
		if (string.IsNullOrWhiteSpace(sourcePath))
			return sourcePath;

		var fullPath = Path.GetFullPath(sourcePath);
		if (ExternalArchiveStaging.IsExternalArchive(fullPath))
			fullPath = ExternalArchiveStaging.EnsureExtractedDirectory(fullPath);
		if (IsLoosePmxFile(fullPath))
		{
			var root = Path.GetDirectoryName(fullPath)!;
			var modelRel = Path.GetFileName(fullPath);
			return BuildOrReuseZip(fullPath, root, [modelRel]);
		}

		if (Directory.Exists(fullPath) && !HasGmodAddon(fullPath))
		{
			var models = FindLoosePmxRelativePaths(fullPath);
			if (models.Length > 0)
				return BuildOrReuseZip(fullPath, fullPath, models);
		}

		return fullPath;
	}

	private static bool HasGmodAddon(string dir)
	{
		try
		{
			return SourceAssetArchive.GetGmodPlayerModels(dir).Count > 0;
		}
		catch
		{
			return false;
		}
	}

	private static string[] FindLoosePmxRelativePaths(string root)
	{
		var allFiles = Directory.EnumerateFiles(root, "*", SafeEnum)
			.Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
			.Where(rel => !rel.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
			.ToArray();

		// 若目录内本身含 .zip / .vpk / .gma / .fbx / .glb / .vrm / .unitypackage，避免把混合下载目录误当成散装 PMX 目录
		if (allFiles.Any(rel =>
			SourceAssetArchive.HasSourceExtension(rel)
			|| rel.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
		{
			return [];
		}

		return allFiles
			.Where(rel => rel.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase))
			.OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	private static string BuildOrReuseZip(string keyPath, string root, IReadOnlyList<string> modelRelPaths)
	{
		lock (StageLock)
		{
			var stageRoot = Path.Combine(PortablePaths.TempRoot, "pmx_stage");
			Directory.CreateDirectory(stageRoot);

			var fingerprint = ComputeFingerprint(keyPath, root, modelRelPaths);
			var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)))[..12].ToLowerInvariant();
			var baseName = ExportNameFormatter.SanitizeFileName(ExportNameFormatter.GetOriginalSourceName(keyPath), "pmx_model");
			var targetZip = Path.Combine(stageRoot, $"{baseName}_{hash}.zip");
			if (File.Exists(targetZip) && new FileInfo(targetZip).Length > 0)
				return targetZip;

			var selected = modelRelPaths
				.Select(m => m.Replace('\\', '/'))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);

			var textureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var rel in selected)
			{
				var fullModel = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
				try
				{
					foreach (var texRef in PmxAssetArchive.ReadTextureReferences(fullModel, CancellationToken.None))
						textureNames.Add(Path.GetFileName(texRef.Replace('\\', '/')).TrimEnd());
				}
				catch
				{
					// 读取引用失败时仍保留 PMX 文件本身，交由后续解析器报出精确错误
				}
			}

			var tempZip = targetZip + ".tmp";
			if (File.Exists(tempZip))
				File.Delete(tempZip);

			try
			{
				using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
				{
					var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					foreach (var file in Directory.EnumerateFiles(root, "*", SafeEnum))
					{
						var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
						if (rel.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
							continue;

						var isSelectedModel = selected.Contains(rel);
						var isOtherModel = !isSelectedModel && rel.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase);
						var isReferencedTex = textureNames.Count == 0
							? !isOtherModel
							: textureNames.Contains(Path.GetFileName(rel).TrimEnd());

						if (!isSelectedModel && (isOtherModel || !isReferencedTex))
							continue;

						if (!added.Add(rel))
							continue;

						var entry = archive.CreateEntry(rel, CompressionLevel.NoCompression);
						using var outStream = entry.Open();
						using var inStream = File.OpenRead(file);
						inStream.CopyTo(outStream);
					}
				}

				File.Move(tempZip, targetZip, overwrite: true);
				return targetZip;
			}
			catch
			{
				if (File.Exists(tempZip))
					File.Delete(tempZip);
				throw;
			}
		}
	}

	private static string ComputeFingerprint(string keyPath, string root, IReadOnlyList<string> modelRelPaths)
	{
		var sb = new StringBuilder();
		sb.Append(keyPath.ToLowerInvariant()).Append('|');
		foreach (var rel in modelRelPaths.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
		{
			var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
			var fi = new FileInfo(full);
			sb.Append(rel).Append(':').Append(fi.Exists ? fi.Length : -1).Append(':').Append(fi.Exists ? fi.LastWriteTimeUtc.Ticks : -1).Append(';');
		}
		return sb.ToString();
	}
}
