using System.Security.Cryptography;
using System.Text;
using HD2SourceModel;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace HD2ModelStudio.Core;

/// <summary>
/// 外部压缩包（.rar / .7z）便携解压暂存器（基于 MIT 协议纯托管库 SharpCompress）。
/// 按源路径 + 文件大小 + 修改时间缓存在 data\temp\archive_extract\ 下，
/// 随软件退出由 PortablePaths.CleanupTempDirectory() 统一清理。
/// </summary>
public static class ExternalArchiveStaging
{
	private static readonly object ExtractLock = new();

	public static bool IsExternalArchive(string? path)
	{
		if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
			return false;

		return path.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)
			|| path.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 若输入是 .rar / .7z，则解压到 data\temp\archive_extract\ 并返回解压后的目录或唯一内嵌源文件路径；
	/// 否则原样返回。
	/// </summary>
	public static string EnsureExtractedDirectory(string sourcePath)
	{
		if (string.IsNullOrWhiteSpace(sourcePath))
			return sourcePath;

		var fullPath = Path.GetFullPath(sourcePath);
		if (!IsExternalArchive(fullPath))
			return fullPath;

		lock (ExtractLock)
		{
			var info = new FileInfo(fullPath);
			var fingerprint = $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
			var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)))[..12].ToLowerInvariant();
			var baseName = ExportNameFormatter.SanitizeFileName(ExportNameFormatter.GetOriginalSourceName(fullPath), "archive");
			var extractRoot = Path.Combine(PortablePaths.TempRoot, "archive_extract", $"{baseName}_{hash}");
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
					using var archive = ArchiveFactory.OpenArchive(fullPath);
					foreach (var entry in archive.Entries)
					{
						if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
							continue;

						var normalizedKey = entry.Key.Replace('\\', Path.DirectorySeparatorChar)
							.Replace('/', Path.DirectorySeparatorChar)
							.TrimStart(Path.DirectorySeparatorChar);
						var targetPath = Path.GetFullPath(Path.Combine(rootFull, normalizedKey));
						if (!targetPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
							throw new InvalidDataException($"压缩包内包含越界路径：{entry.Key}");

						var targetDir = Path.GetDirectoryName(targetPath);
						if (!string.IsNullOrWhiteSpace(targetDir))
							Directory.CreateDirectory(targetDir);

						entry.WriteToFile(targetPath, new ExtractionOptions
						{
							ExtractFullPath = false,
							Overwrite = true,
						});
					}

					File.WriteAllText(doneMarker, "ok");
				}
				catch (Exception ex)
				{
					try { if (File.Exists(doneMarker)) File.Delete(doneMarker); } catch { }
					try { Directory.Delete(extractRoot, recursive: true); } catch { }
					throw new InvalidDataException($"无法解压 {Path.GetFileName(fullPath)}：{ex.Message}（暂不支持加密压缩包）。", ex);
				}
			}

			return ResolveExtractedTarget(extractRoot);
		}
	}

	private static string ResolveExtractedTarget(string extractRoot)
	{
		if (PmxLooseSourceStaging.DirectoryContainsLoosePmx(extractRoot))
			return extractRoot;

		try
		{
			if (SourceAssetArchive.GetGmodPlayerModels(extractRoot).Count > 0)
				return extractRoot;
		}
		catch
		{
			// 忽略非 GMod 目录检查异常
		}

		// 若包内只有一个顶层文件夹且直接包含散装 PMX / GMod，则直接定位到该子目录
		var subDirs = Directory.GetDirectories(extractRoot);
		var topFiles = Directory.GetFiles(extractRoot);

		if (topFiles.Length == 0 && subDirs.Length == 1)
		{
			var inner = ResolveExtractedTarget(subDirs[0]);
			if (!string.Equals(inner, subDirs[0], StringComparison.OrdinalIgnoreCase)
				|| PmxLooseSourceStaging.DirectoryContainsLoosePmx(subDirs[0]))
			{
				return inner;
			}
		}

		// 若解压后只有一个可直接导入的源文件（如嵌套的 .pmx.zip / .zip / .vpk / .gma / .glb），直接返回该文件
		var supportedFiles = Directory.EnumerateFiles(extractRoot, "*", SearchOption.AllDirectories)
			.Where(SourceAssetArchive.IsSupportedPath)
			.ToArray();
		if (supportedFiles.Length == 1)
			return supportedFiles[0];

		return extractRoot;
	}
}
