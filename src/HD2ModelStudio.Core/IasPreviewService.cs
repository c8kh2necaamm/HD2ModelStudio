using System.IO.Compression;
using System.Text.Json;
using HD2SourceMigration.IasConversion;

namespace HD2ModelStudio.Core;

public sealed record LoadedIasPhysicsPackage(
	string SourcePath,
	string DisplayName,
	IReadOnlyList<IasPreviewPart> Parts,
	string WorkingDirectory,
	string[] PatchFiles,
	bool IsZipSource);

public sealed record LoadedIasEquipmentEditor(
	IasPreviewPart Outfit,
	IasFitModel Body,
	IReadOnlyDictionary<ulong, IasPreviewTexture> Textures,
	IasEquipmentSession Session);

/// <summary>
/// 原版 HD2ModManager 物理与模型预览及装备挂点数据服务：
/// 支持直接读取 IAS 2.0 单包（.zip）、含 *.patch_* 的目录或双包导出目录，
/// 通过原版 IasStandardConverter 提取角色分件、物理骨链、碰撞体、贴图索引与装备挂点。
/// </summary>
public sealed class IasPreviewService
{
	public static bool LooksLikeIasPackage(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
			return false;

		if (Directory.Exists(path))
		{
			var metaMode = TryReadEmbeddedModeFromDirectory(path);
			if (string.Equals(metaMode, "ordinary", StringComparison.OrdinalIgnoreCase))
				return false;
			if (string.Equals(metaMode, "ias", StringComparison.OrdinalIgnoreCase))
				return true;

			// 若目录本身是源模型（GMod / 散装 PMX），不误判为 IAS 包
			if (PmxLooseSourceStaging.DirectoryContainsLoosePmx(path) || HasGmodAddonInDirectory(path))
				return false;

			if (DirectoryContainsIasMarker(path))
				return true;

			var zips = Directory.EnumerateFiles(path, "*.zip", SearchOption.TopDirectoryOnly).ToArray();
			return zips.Any(LooksLikeIasZip);
		}

		if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			return LooksLikeIasZip(path);

		return false;
	}

	private static bool HasGmodAddonInDirectory(string path)
	{
		try { return HD2SourceModel.SourceAssetArchive.GetGmodPlayerModels(path).Count > 0; }
		catch { return false; }
	}

	private static bool DirectoryContainsIasMarker(string dirPath)
	{
		try
		{
			var candidateDirs = new List<string> { dirPath };
			candidateDirs.AddRange(Directory.EnumerateDirectories(dirPath, "*", SearchOption.TopDirectoryOnly));
			foreach (var dir in candidateDirs)
			{
				if (File.Exists(Path.Combine(dir, "manifest.json"))
					|| File.Exists(Path.Combine(dir, "authored_manifest.json"))
					|| Directory.EnumerateFiles(dir, "*.patch_*", SearchOption.TopDirectoryOnly).Any())
				{
					return true;
				}
			}
			return false;
		}
		catch
		{
			return false;
		}
	}

	private static bool LooksLikeIasZip(string zipPath)
	{
		var metaMode = TryReadEmbeddedModeFromZip(zipPath);
		if (string.Equals(metaMode, "ordinary", StringComparison.OrdinalIgnoreCase))
			return false;
		if (string.Equals(metaMode, "ias", StringComparison.OrdinalIgnoreCase))
			return true;

		// 仅依据压缩包实际内容判定，避免如 Krorina_IAS_Ready.zip 这类含 IAS 字样的源模型包被误判
		return ContainsIasManifestOrPatchEntry(zipPath);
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

	private static string? TryReadEmbeddedModeFromZip(string zipPath)
	{
		try
		{
			using var archive = ZipFile.OpenRead(zipPath);
			var entry = archive.GetEntry(SessionExportRecord.EmbeddedMetadataFileName);
			if (entry is null)
				return null;
			using var stream = entry.Open();
			using var doc = JsonDocument.Parse(stream);
			return doc.RootElement.TryGetProperty("mode", out var modeProp) ? modeProp.GetString() : null;
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine($"[HD2ModelStudio] 读取 {SessionExportRecord.EmbeddedMetadataFileName} 失败（{zipPath}）：{ex.Message}");
			return null;
		}
	}

	private static bool ContainsIasManifestOrPatchEntry(string zipPath)
	{
		try
		{
			using var archive = ZipFile.OpenRead(zipPath);
			return archive.Entries.Any(e =>
				string.Equals(e.Name, "manifest.json", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(e.Name, "authored_manifest.json", StringComparison.OrdinalIgnoreCase)
				|| e.Name.Contains(".patch_", StringComparison.OrdinalIgnoreCase));
		}
		catch
		{
			return false;
		}
	}

	public async Task<LoadedIasPhysicsPackage> ReadPhysicsPartsAsync(
		string inputPath,
		string? gameDataDirectory,
		CancellationToken ct = default)
	{
		IasPreviewPython.CustomRoot = PortablePaths.PythonRoot;

		var (patchFiles, displayName, workingDir, isZip) = await Task.Run(() => PreparePatchFiles(inputPath, ct), ct).ConfigureAwait(false);
		if (patchFiles.Length == 0)
			throw new InvalidDataException("未找到可用的 IAS 2.0 .patch_* 文件。");

		var parts = await IasStandardConverter.ReadOutfitAsync(patchFiles, ct, variants: false).ConfigureAwait(false);
		if (parts.Count == 0)
			throw new InvalidDataException("该 IAS 包中没有可供预览的可见分件。");

		foreach (var part in parts)
			part.ToneGameData = gameDataDirectory;

		return new LoadedIasPhysicsPackage(Path.GetFullPath(inputPath), displayName, parts, workingDir, patchFiles, isZip);
	}

	public async Task<LoadedIasEquipmentEditor> OpenEquipmentEditorAsync(
		LoadedIasPhysicsPackage package,
		string gameDataDirectory,
		CancellationToken ct = default)
	{
		IasPreviewPython.CustomRoot = PortablePaths.PythonRoot;

		var parts = await IasStandardConverter.ReadOutfitAsync(package.PatchFiles, ct, variants: true).ConfigureAwait(false);
		var outfit = parts.FirstOrDefault(p => p.Appearances.Length > 0)
			?? parts.FirstOrDefault()
			?? throw new InvalidDataException("当前 IAS 包不包含可编辑的装备挂点外观表。");

		outfit.ToneGameData = gameDataDirectory;
		var body = await IasStandardConverter.ReadEditorModelAsync(outfit, ct).ConfigureAwait(false);
		var textures = await IasStandardConverter.ReadEditorTexturesAsync(outfit, body, gameDataDirectory, ct).ConfigureAwait(false);
		var session = await IasStandardConverter.OpenEquipmentAsync(outfit, body, gameDataDirectory, ct).ConfigureAwait(false);
		return new LoadedIasEquipmentEditor(outfit, body, textures, session);
	}

	public async Task<IReadOnlyList<IasPreviewPart>> ReadEditorPartsAsync(
		LoadedIasPhysicsPackage package,
		string? gameDataDirectory,
		CancellationToken ct = default)
	{
		IasPreviewPython.CustomRoot = PortablePaths.PythonRoot;
		var parts = await IasStandardConverter.ReadOutfitAsync(package.PatchFiles, ct, variants: true).ConfigureAwait(false);
		foreach (var part in parts)
			part.ToneGameData = gameDataDirectory;
		return parts;
	}

	private static string BackupPathFor(LoadedIasPhysicsPackage package)
	{
		var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
			System.Text.Encoding.UTF8.GetBytes(package.SourcePath.ToLowerInvariant())))[..12];
		return Path.Combine(PortablePaths.BackupsRoot, $"ias_orig_{hash}.zip");
	}

	public bool CanRestoreOriginal(LoadedIasPhysicsPackage package) =>
		package.IsZipSource && File.Exists(BackupPathFor(package));

	public Task<string> RestoreOriginalAsync(LoadedIasPhysicsPackage package, CancellationToken ct = default)
	{
		ct.ThrowIfCancellationRequested();
		var backup = BackupPathFor(package);
		if (!package.IsZipSource || !File.Exists(backup))
			throw new InvalidDataException("当前包没有可恢复的编辑前备份。");
		File.Copy(backup, package.SourcePath, overwrite: true);
		if (File.Exists(backup))
			File.Delete(backup);
		return Task.FromResult(package.SourcePath);
	}

	public Task<string> SaveEquipmentEditsAsync(
		LoadedIasPhysicsPackage package,
		IasPreviewPart outfit,
		IReadOnlyDictionary<string, IasSocketFrame?> changes,
		string? saveAsZipPath,
		CancellationToken ct = default) =>
		SaveModelEditsAsync(package, outfit, new IasModelEdit(0, 0, 0, []) { Sockets = changes }, saveAsZipPath, ct);

	public async Task<string> SaveModelEditsAsync(
		LoadedIasPhysicsPackage package,
		IasPreviewPart outfit,
		IasModelEdit edit,
		string? saveAsZipPath,
		CancellationToken ct = default)
	{
		IasPreviewPython.CustomRoot = PortablePaths.PythonRoot;

		var stageDir = Path.Combine(PortablePaths.TempRoot, $"ias_edit_save_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
		Directory.CreateDirectory(stageDir);

		try
		{
			if (string.IsNullOrWhiteSpace(saveAsZipPath) && package.IsZipSource && File.Exists(package.SourcePath))
			{
				var backup = BackupPathFor(package);
				if (!File.Exists(backup))
				{
					Directory.CreateDirectory(PortablePaths.BackupsRoot);
					File.Copy(package.SourcePath, backup, overwrite: false);
				}
			}

			var written = await IasStandardConverter.WriteEditorAsync(outfit, edit, stageDir, ct).ConfigureAwait(false);
			if (written.Count == 0)
				throw new InvalidDataException("未产生任何可保存的挂点修改。");

			foreach (var pair in written)
			{
				var destDir = Path.GetDirectoryName(pair.Key);
				if (!string.IsNullOrWhiteSpace(destDir))
					Directory.CreateDirectory(destDir);
				File.Copy(pair.Value, pair.Key, overwrite: true);
			}

			if (!string.IsNullOrWhiteSpace(saveAsZipPath))
			{
				var fullTarget = Path.GetFullPath(saveAsZipPath);
				var targetDir = Path.GetDirectoryName(fullTarget);
				if (!string.IsNullOrWhiteSpace(targetDir))
					Directory.CreateDirectory(targetDir);

				var tmpZip = fullTarget + ".tmp";
				if (File.Exists(tmpZip))
					File.Delete(tmpZip);
				ZipFile.CreateFromDirectory(package.WorkingDirectory, tmpZip, CompressionLevel.Optimal, includeBaseDirectory: false);
				File.Move(tmpZip, fullTarget, overwrite: true);
				return fullTarget;
			}

			if (package.IsZipSource)
			{
				var targetZip = package.SourcePath;
				var tmpZip = targetZip + ".tmp";
				if (File.Exists(tmpZip))
					File.Delete(tmpZip);
				ZipFile.CreateFromDirectory(package.WorkingDirectory, tmpZip, CompressionLevel.Optimal, includeBaseDirectory: false);
				File.Move(tmpZip, targetZip, overwrite: true);
				return targetZip;
			}

			return package.WorkingDirectory;
		}
		finally
		{
			try
			{
				if (Directory.Exists(stageDir))
					Directory.Delete(stageDir, recursive: true);
			}
			catch
			{
				// 忽略临时目录清理异常
			}
		}
	}

	public async Task<string> SavePhysicsCandidateAsync(
		LoadedIasPhysicsPackage package,
		IasPhysicsScene scene,
		string saveAsZipPath,
		CancellationToken ct = default)
	{
		if (!scene.Improved)
			throw new InvalidOperationException("当前没有可导出的更优物理候选配置，请先运行「自动优化」。");

		var fullTarget = Path.GetFullPath(saveAsZipPath);
		if (package.IsZipSource && string.Equals(fullTarget, Path.GetFullPath(package.SourcePath), StringComparison.OrdinalIgnoreCase))
			throw new IOException("请另选文件名，另存候选包不会覆盖原包。");

		IasPreviewPython.CustomRoot = PortablePaths.PythonRoot;

		var stamp = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
		var patchStage = Path.Combine(PortablePaths.TempRoot, $"ias_phys_patch_{stamp}");
		var copyRoot = Path.Combine(PortablePaths.TempRoot, $"ias_phys_copy_{stamp}");
		Directory.CreateDirectory(patchStage);
		Directory.CreateDirectory(copyRoot);

		try
		{
			// 在独立副本目录上写入候选补丁，避免修改原文件或当前预览工作目录
			CopyDirectoryRecursive(package.WorkingDirectory, copyRoot);
			var replacements = await scene.WritePatchesAsync(patchStage, ct).ConfigureAwait(false);
			if (replacements.Count == 0)
				throw new InvalidDataException("未能生成候选物理补丁文件。");

			var workingFull = Path.GetFullPath(package.WorkingDirectory);
			foreach (var (origPath, newPath) in replacements)
			{
				var rel = Path.GetRelativePath(workingFull, Path.GetFullPath(origPath));
				var dest = Path.Combine(copyRoot, rel);
				var destDir = Path.GetDirectoryName(dest);
				if (!string.IsNullOrWhiteSpace(destDir))
					Directory.CreateDirectory(destDir);
				File.Copy(newPath, dest, overwrite: true);
			}

			var targetDir = Path.GetDirectoryName(fullTarget);
			if (!string.IsNullOrWhiteSpace(targetDir))
				Directory.CreateDirectory(targetDir);

			var tmpZip = fullTarget + ".tmp";
			if (File.Exists(tmpZip))
				File.Delete(tmpZip);

			ZipFile.CreateFromDirectory(copyRoot, tmpZip, CompressionLevel.Optimal, includeBaseDirectory: false);
			await scene.VerifyArchiveAsync(tmpZip, ct).ConfigureAwait(false);
			ct.ThrowIfCancellationRequested();
			File.Move(tmpZip, fullTarget, overwrite: true);
			return fullTarget;
		}
		finally
		{
			TryDeleteDirectory(patchStage);
			TryDeleteDirectory(copyRoot);
		}
	}

	private static (string Orig, string Prev) PhysicsBackupPathsFor(LoadedIasPhysicsPackage package)
	{
		var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
			System.Text.Encoding.UTF8.GetBytes(package.SourcePath.ToLowerInvariant())))[..12];
		return (
			Path.Combine(PortablePaths.BackupsRoot, $"ias_phys_orig_{hash}.zip"),
			Path.Combine(PortablePaths.BackupsRoot, $"ias_phys_prev_{hash}.zip"));
	}

	public (bool CanUndo, bool CanRestore) GetPhysicsHistory(LoadedIasPhysicsPackage package)
	{
		if (!package.IsZipSource)
			return (false, false);
		var (orig, prev) = PhysicsBackupPathsFor(package);
		return (File.Exists(prev), File.Exists(orig));
	}

	public async Task<string> ApplyPhysicsCandidateAsync(
		LoadedIasPhysicsPackage package,
		IasPhysicsScene scene,
		CancellationToken ct = default)
	{
		if (!package.IsZipSource)
			throw new InvalidOperationException("原地应用仅支持单个 IAS .zip 包；目录来源请使用「另存候选包」。");
		if (!scene.Improved)
			throw new InvalidOperationException("当前没有可应用的更优物理候选配置，请先运行「自动优化」。");

		var fullTarget = Path.GetFullPath(package.SourcePath);
		var (origBackup, prevBackup) = PhysicsBackupPathsFor(package);
		Directory.CreateDirectory(PortablePaths.BackupsRoot);

		var stamp = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
		var stagedZip = Path.Combine(PortablePaths.TempRoot, $"ias_phys_apply_{stamp}.zip");
		await SavePhysicsCandidateAsync(package, scene, stagedZip, ct).ConfigureAwait(false);
		try
		{
			// 首次写回前保留最原始备份；每次写回前保留上一步备份
			if (!File.Exists(origBackup))
				File.Copy(fullTarget, origBackup, overwrite: false);
			File.Copy(fullTarget, prevBackup, overwrite: true);

			var tmpTarget = fullTarget + ".tmp";
			if (File.Exists(tmpTarget))
				File.Delete(tmpTarget);
			File.Move(stagedZip, tmpTarget);
			File.Move(tmpTarget, fullTarget, overwrite: true);
			return fullTarget;
		}
		finally
		{
			try { if (File.Exists(stagedZip)) File.Delete(stagedZip); } catch { }
		}
	}

	public Task<string> UndoPhysicsApplyAsync(LoadedIasPhysicsPackage package, CancellationToken ct = default)
	{
		ct.ThrowIfCancellationRequested();
		if (!package.IsZipSource)
			throw new InvalidOperationException("原地撤销仅支持单个 IAS .zip 包。");
		var (_, prevBackup) = PhysicsBackupPathsFor(package);
		if (!File.Exists(prevBackup))
			throw new InvalidDataException("没有可撤销的上一步物理备份。");
		File.Copy(prevBackup, package.SourcePath, overwrite: true);
		File.Delete(prevBackup);
		return Task.FromResult(package.SourcePath);
	}

	public Task<string> RestoreOriginalPhysicsAsync(LoadedIasPhysicsPackage package, CancellationToken ct = default)
	{
		ct.ThrowIfCancellationRequested();
		if (!package.IsZipSource)
			throw new InvalidOperationException("恢复原始物理仅支持单个 IAS .zip 包。");
		var (origBackup, prevBackup) = PhysicsBackupPathsFor(package);
		if (!File.Exists(origBackup))
			throw new InvalidDataException("没有可恢复的原始物理备份。");
		File.Copy(origBackup, package.SourcePath, overwrite: true);
		if (File.Exists(prevBackup))
			File.Delete(prevBackup);
		if (File.Exists(origBackup))
			File.Delete(origBackup);
		return Task.FromResult(package.SourcePath);
	}

	private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
	{
		Directory.CreateDirectory(destinationDir);
		foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
		{
			var rel = Path.GetRelativePath(sourceDir, file);
			var dest = Path.Combine(destinationDir, rel);
			var destDir = Path.GetDirectoryName(dest);
			if (!string.IsNullOrWhiteSpace(destDir))
				Directory.CreateDirectory(destDir);
			File.Copy(file, dest, overwrite: true);
		}
	}

	private static void TryDeleteDirectory(string path)
	{
		try
		{
			if (Directory.Exists(path))
				Directory.Delete(path, recursive: true);
		}
		catch
		{
			// 忽略临时目录清理异常
		}
	}

	private static (string[] PatchFiles, string DisplayName, string WorkingDirectory, bool IsZipSource) PreparePatchFiles(string inputPath, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		var full = Path.GetFullPath(inputPath);

		if (File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
		{
			var stageDir = ExtractZipToTemp(full);
			var files = FindPatchTocFiles(stageDir);
			var name = Path.GetFileNameWithoutExtension(full)
				.Replace("_Patch", "", StringComparison.OrdinalIgnoreCase)
				.Replace("_MainMod", "", StringComparison.OrdinalIgnoreCase);
			return (files, string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(full) : name, stageDir, true);
		}

		if (Directory.Exists(full))
		{
			var direct = FindPatchTocFiles(full);
			if (direct.Length > 0)
			{
				var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
				return (direct, name, full, false);
			}

			var zips = Directory.EnumerateFiles(full, "*.zip", SearchOption.TopDirectoryOnly).ToArray();
			var patchZip = zips.FirstOrDefault(z => Path.GetFileName(z).EndsWith("_Patch.zip", StringComparison.OrdinalIgnoreCase))
				?? zips.FirstOrDefault(ContainsPatchToc);
			if (patchZip is not null)
			{
				var stageDir = ExtractZipToTemp(patchZip);
				var files = FindPatchTocFiles(stageDir);
				var name = Path.GetFileNameWithoutExtension(patchZip)
					.Replace("_Patch", "", StringComparison.OrdinalIgnoreCase)
					.Replace("_MainMod", "", StringComparison.OrdinalIgnoreCase);
				return (files, string.IsNullOrWhiteSpace(name) ? Path.GetFileName(full) : name, stageDir, false);
			}
		}

		throw new InvalidDataException("请选择 IAS 2.0 单包 (.zip) 或包含 .patch_* 文件的目录。");
	}

	private static string ExtractZipToTemp(string zipPath)
	{
		var info = new FileInfo(zipPath);
		var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
			System.Text.Encoding.UTF8.GetBytes($"{zipPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..12];
		var stageDir = Path.Combine(PortablePaths.TempRoot, "ias_phys_" + hash);
		if (Directory.Exists(stageDir))
			Directory.Delete(stageDir, recursive: true);
		Directory.CreateDirectory(stageDir);
		ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);
		return stageDir;
	}

	private static bool ContainsPatchToc(string zipPath)
	{
		try
		{
			using var archive = ZipFile.OpenRead(zipPath);
			return archive.Entries.Any(e => IsPatchTocEntryName(e.Name));
		}
		catch
		{
			return false;
		}
	}

	private static string[] FindPatchTocFiles(string directory) =>
		Directory.EnumerateFiles(directory, "*.patch_*", SearchOption.AllDirectories)
			.Where(p => IsPatchTocEntryName(Path.GetFileName(p)))
			.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
			.ToArray();

	private static bool IsPatchTocEntryName(string fileName)
	{
		var idx = fileName.LastIndexOf(".patch_", StringComparison.OrdinalIgnoreCase);
		if (idx < 0) return false;
		var suffix = fileName[(idx + 7)..];
		return suffix.Length > 0 && int.TryParse(suffix, out _);
	}
}
