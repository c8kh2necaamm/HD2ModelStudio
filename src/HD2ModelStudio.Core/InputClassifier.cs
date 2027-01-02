using System.IO.Compression;
using System.Text.Json;
using HD2SourceModel;
using SharpCompress.Archives;

namespace HD2ModelStudio.Core;

public enum StudioInputKind
{
	Unsupported,
	IasPackage,
	IasMissingMain,
	IasMissingCompanion,
	PatchMod,
	SourceModel,
	BatchFolder,
	Archive,
}

public sealed record InputClassification(StudioInputKind Kind, string? Hint = null);

/// <summary>
/// 统一单次扫描的拖入/导入文件识别器：
/// 1. 优先读取 .hd2modelstudio.json 的 mode（我们独有）；
/// 2. 按前 8 字节文件头（Magic Bytes）识别 zip / rar / 7z，不依赖扩展名；
/// 3. 单次枚举目录或压缩包外层条目，精确校验 *.patch_*（排除裸 .gpu_resources / .stream）；
/// 4. 支持 .rar / .7z 内的 IAS 包识别，并对半套主包/配套包给出明确提示。
/// </summary>
public static class InputClassifier
{
	public const string MissingMainHint = "这是 IAS 配套包（.hd2irpack.zip），需要和同一个 Mod 的主包一起拖进来。";
	public const string MissingCompanionHint = "缺少 IAS 配套包（.hd2irpack.zip），请和主包一起拖进来。";

	public static InputClassification ClassifyInput(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return new(StudioInputKind.Unsupported);

		try
		{
			var fullPath = Path.GetFullPath(path);
			if (Directory.Exists(fullPath))
				return ClassifyDirectory(fullPath);

			if (!File.Exists(fullPath))
				return new(StudioInputKind.Unsupported);

			var ext = Path.GetExtension(fullPath).ToLowerInvariant();
			if (ext is ".vpk" or ".gma" or ".pmx" or ".blend" or ".glb" or ".fbx" or ".vrm" or ".unitypackage")
				return new(StudioInputKind.SourceModel);

			if (TryDetectArchiveHeader(fullPath, out var isZip))
			{
				if (fullPath.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase))
					return new(StudioInputKind.SourceModel);

				// 若本身是带元数据标记的 zip，直接按元数据判断
				if (isZip)
				{
					var zipMode = TryReadEmbeddedModeFromZip(fullPath);
					if (string.Equals(zipMode, "ias", StringComparison.OrdinalIgnoreCase))
						return new(StudioInputKind.IasPackage);
					if (string.Equals(zipMode, "ordinary", StringComparison.OrdinalIgnoreCase))
						return new(StudioInputKind.PatchMod);
				}

				// 仅在文件名为伴随包时先检查是否单独拖入
				if (fullPath.EndsWith(".hd2irpack.zip", StringComparison.OrdinalIgnoreCase))
					return new(StudioInputKind.IasMissingMain, MissingMainHint);

				var entries = ListArchiveEntries(fullPath, isZip);
				var fromEntries = ClassifyEntries(entries);
				if (fromEntries.Kind != StudioInputKind.Unsupported)
					return fromEntries;

				return new(StudioInputKind.Archive);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
		{
			return new(StudioInputKind.Unsupported);
		}

		return new(StudioInputKind.Unsupported);
	}

	/// <summary>
	/// 按前 8 字节 Magic Bytes 判断是否为 zip / rar / 7z 压缩包。
	/// </summary>
	public static bool TryDetectArchiveHeader(string path, out bool isZip)
	{
		isZip = false;
		if (!File.Exists(path))
			return false;

		using var stream = File.OpenRead(path);
		Span<byte> header = stackalloc byte[8];
		var length = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
		var bytes = header[..length];
		isZip = bytes.StartsWith("PK\u0003\u0004"u8)
			|| bytes.StartsWith("PK\u0005\u0006"u8)
			|| bytes.StartsWith("PK\u0007\u0008"u8);
		ReadOnlySpan<byte> sevenZip = [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c];
		return isZip || bytes.StartsWith("Rar!\u001a\u0007"u8) || bytes.StartsWith(sevenZip);
	}

	private static InputClassification ClassifyDirectory(string dirPath)
	{
		var metaMode = TryReadEmbeddedModeFromDirectory(dirPath);
		if (string.Equals(metaMode, "ias", StringComparison.OrdinalIgnoreCase))
			return new(StudioInputKind.IasPackage);
		if (string.Equals(metaMode, "ordinary", StringComparison.OrdinalIgnoreCase))
			return new(StudioInputKind.PatchMod);

		if (PmxLooseSourceStaging.DirectoryContainsLoosePmx(dirPath) || HasGmodAddonInDirectory(dirPath))
			return new(StudioInputKind.SourceModel);

		var entries = Directory.EnumerateFiles(dirPath, "*", new EnumerationOptions
		{
			RecurseSubdirectories = true,
			AttributesToSkip = FileAttributes.ReparsePoint,
			IgnoreInaccessible = true,
		}).ToList();

		// 若目录顶层本身含 IAS 双包/单包 zip，也视作 IAS 包
		if (entries.Any(e => IsIasMarkerFile(e)))
			return new(StudioInputKind.IasPackage);

		var topZips = Directory.EnumerateFiles(dirPath, "*.zip", SearchOption.TopDirectoryOnly).ToArray();
		if (topZips.Any(z => TryReadEmbeddedModeFromZip(z) == "ias" || IsIasMarkerInZip(z)))
			return new(StudioInputKind.IasPackage);

		var result = ClassifyEntries(entries);
		if (result.Kind is StudioInputKind.IasPackage or StudioInputKind.IasMissingMain or StudioInputKind.IasMissingCompanion or StudioInputKind.PatchMod)
			return result;

		return new(StudioInputKind.BatchFolder);
	}

	private static InputClassification ClassifyEntries(IEnumerable<string> entries)
	{
		var hasIasManifest = false;
		var hasModGroup = false;
		var hasCompanion = false;
		var hasMainMarker = false;
		var hasPatchPayload = false;
		var hasVpk = false;
		var hasSourceModel = false;
		var hasGmodScript = false;
		var hasSourceMdl = false;

		foreach (var entry in entries)
		{
			var name = Path.GetFileName(entry);
			if (IsIasMarkerFile(name))
				hasIasManifest = true;
			if (name.Equals("mod_group.json", StringComparison.OrdinalIgnoreCase))
				hasModGroup = true;
			if (name.EndsWith(".hd2irpack.zip", StringComparison.OrdinalIgnoreCase) || name.Contains("_IAS_Companion.", StringComparison.OrdinalIgnoreCase))
				hasCompanion = true;
			if (name.Contains("IAS_MainMod", StringComparison.OrdinalIgnoreCase))
				hasMainMarker = true;

			if (IsPatchPayload(name))
				hasPatchPayload = true;

			var ext = Path.GetExtension(name).ToLowerInvariant();
			if (ext == ".vpk")
				hasVpk = true;
			else if (ext is ".pmx" or ".blend" or ".gma" or ".glb" or ".fbx" or ".vrm" or ".unitypackage"
				|| name.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase))
				hasSourceModel = true;

			if (SourceAssetArchive.GetLooseGmodRoot(entry) is not null)
				hasGmodScript = true;
			if (ext == ".mdl")
				hasSourceMdl = true;
		}

		if (hasIasManifest || hasModGroup)
			return new(StudioInputKind.IasPackage);
		if (hasCompanion && !hasMainMarker && !hasPatchPayload)
			return new(StudioInputKind.IasMissingMain, MissingMainHint);
		if (hasMainMarker && !hasCompanion && !hasIasManifest && !hasModGroup)
			return new(StudioInputKind.IasMissingCompanion, MissingCompanionHint);
		if (hasCompanion && (hasMainMarker || hasPatchPayload))
			return new(StudioInputKind.IasPackage);
		if (hasPatchPayload)
			return new(StudioInputKind.PatchMod);
		if (hasVpk || hasSourceModel || (hasGmodScript && hasSourceMdl))
			return new(StudioInputKind.SourceModel);

		return new(StudioInputKind.Unsupported);
	}

	/// <summary>
	/// 精确校验 *.patch_N（纯数字后缀），排除裸 .gpu_resources / .stream 资源文件。
	/// </summary>
	public static bool IsPatchPayload(string fileName)
	{
		if (string.IsNullOrWhiteSpace(fileName))
			return false;
		if (fileName.EndsWith(".gpu_resources", StringComparison.OrdinalIgnoreCase)
			|| fileName.EndsWith(".stream", StringComparison.OrdinalIgnoreCase))
			return false;

		var ext = Path.GetExtension(fileName);
		return ext.StartsWith(".patch_", StringComparison.OrdinalIgnoreCase)
			&& ext.Length > 7
			&& ext[7..].All(char.IsAsciiDigit);
	}

	private static bool IsIasMarkerFile(string pathOrName)
	{
		var name = Path.GetFileName(pathOrName);
		return name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
			|| name.Equals("authored_manifest.json", StringComparison.OrdinalIgnoreCase)
			|| name.Equals("mod_group.json", StringComparison.OrdinalIgnoreCase);
	}

	private static bool HasGmodAddonInDirectory(string path)
	{
		try { return SourceAssetArchive.GetGmodPlayerModels(path).Count > 0; }
		catch { return false; }
	}

	private static List<string> ListArchiveEntries(string archivePath, bool isZip)
	{
		var list = new List<string>();
		if (isZip)
		{
			using var zip = ZipFile.OpenRead(archivePath);
			foreach (var entry in zip.Entries)
			{
				if (!string.IsNullOrWhiteSpace(entry.FullName))
					list.Add(entry.FullName);
			}
		}
		else
		{
			using var archive = ArchiveFactory.OpenArchive(archivePath);
			foreach (var entry in archive.Entries)
			{
				if (!entry.IsDirectory && !string.IsNullOrWhiteSpace(entry.Key))
					list.Add(entry.Key);
			}
		}
		return list;
	}

	private static bool IsIasMarkerInZip(string zipPath)
	{
		try
		{
			using var zip = ZipFile.OpenRead(zipPath);
			return zip.Entries.Any(e => IsIasMarkerFile(e.Name));
		}
		catch
		{
			return false;
		}
	}

	private static string? TryReadEmbeddedModeFromDirectory(string dirPath)
	{
		try
		{
			var meta = Path.Combine(dirPath, SessionExportRecord.EmbeddedMetadataFileName);
			if (!File.Exists(meta))
				return null;
			using var doc = JsonDocument.Parse(File.ReadAllText(meta));
			return doc.RootElement.TryGetProperty("mode", out var mode) ? mode.GetString() : null;
		}
		catch
		{
			return null;
		}
	}

	private static string? TryReadEmbeddedModeFromZip(string zipPath)
	{
		try
		{
			using var zip = ZipFile.OpenRead(zipPath);
			var entry = zip.Entries.FirstOrDefault(e =>
				e.Name.Equals(SessionExportRecord.EmbeddedMetadataFileName, StringComparison.OrdinalIgnoreCase));
			if (entry is null)
				return null;
			using var stream = entry.Open();
			using var doc = JsonDocument.Parse(stream);
			return doc.RootElement.TryGetProperty("mode", out var mode) ? mode.GetString() : null;
		}
		catch
		{
			return null;
		}
	}
}
