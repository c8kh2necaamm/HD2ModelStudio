using System.IO.Compression;
using System.Text;

namespace HD2ModelStudio.Core;

public sealed record IasDifferenceSwitchEntry(
	string EntryPath,
	bool IsHelmet,
	string PartId,
	string OriginalName,
	string DisplayName,
	bool Keep)
{
	public bool HasChanges => !Keep || !string.Equals(OriginalName, DisplayName.Trim(), StringComparison.Ordinal);
}

/// <summary>
/// 轻量读取与修改 IAS 2.0 压缩包内的 *.difference.ini（free_parts v6）。
/// 仅修改开关显示名或剔除整个开关项，不触碰几何、骨骼、贴图或物理数据。
/// </summary>
public static class IasDifferenceSwitchEditor
{
	public static IReadOnlyList<IasDifferenceSwitchEntry> ReadSwitchesFromZip(string zipPath)
	{
		if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath) || !zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			return [];

		var results = new List<IasDifferenceSwitchEntry>();
		try
		{
			using var archive = ZipFile.OpenRead(zipPath);
			foreach (var entry in archive.Entries.Where(e => e.Name.EndsWith(".difference.ini", StringComparison.OrdinalIgnoreCase))
				.OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
			{
				using var stream = entry.Open();
				using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
				var text = reader.ReadToEnd();
				results.AddRange(ParseDifferenceIni(entry.FullName, text));
			}
		}
		catch
		{
			return [];
		}

		return results;
	}

	private static IEnumerable<IasDifferenceSwitchEntry> ParseDifferenceIni(string entryPath, string text)
	{
		var lines = text.Replace("\r\n", "\n").Split('\n');
		var isHelmet = entryPath.Contains("helmet", StringComparison.OrdinalIgnoreCase);
		var parts = new List<(string PartId, string PartName)>();
		var displayNames = new Dictionary<string, string>(StringComparer.Ordinal);

		foreach (var raw in lines)
		{
			var line = raw.Trim();
			if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
				continue;

			var eq = line.IndexOf('=');
			if (eq <= 0) continue;
			var key = line[..eq].Trim();
			var val = line[(eq + 1)..].Trim();

			if (string.Equals(key, "equipment_slot", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(key, "slot", StringComparison.OrdinalIgnoreCase))
			{
				if (val.Contains("helmet", StringComparison.OrdinalIgnoreCase))
					isHelmet = true;
			}
			else if (string.Equals(key, "is_helmet", StringComparison.OrdinalIgnoreCase)
				|| string.Equals(key, "helmet", StringComparison.OrdinalIgnoreCase))
			{
				isHelmet = val is "1" or "true" or "True" or "TRUE";
			}
			else if (string.Equals(key, "free_part", StringComparison.OrdinalIgnoreCase))
			{
				var cols = val.Split('|');
				if (cols.Length >= 2 && !string.IsNullOrWhiteSpace(cols[0]))
					parts.Add((cols[0].Trim(), cols[1].Trim()));
			}
			else if (string.Equals(key, "free_part_display_name", StringComparison.OrdinalIgnoreCase))
			{
				var cols = val.Split('|');
				if (cols.Length >= 2 && !string.IsNullOrWhiteSpace(cols[0]))
					displayNames[cols[0].Trim()] = cols[1].Trim();
			}
		}

		foreach (var (partId, partName) in parts)
		{
			var name = displayNames.TryGetValue(partId, out var dn) && !string.IsNullOrWhiteSpace(dn)
				? dn
				: partName;
			yield return new IasDifferenceSwitchEntry(entryPath, isHelmet, partId, name, name, Keep: true);
		}
	}

	/// <summary>
	/// 将重命名 / 剔除结果写回目标 IAS .zip 包（支持原地保存或另存为新路径）。
	/// </summary>
	public static void ApplyEditsToZip(string sourceZipPath, string destinationZipPath, IReadOnlyList<IasDifferenceSwitchEntry> edits)
	{
		var changed = edits.Where(e => e.HasChanges).ToArray();
		if (changed.Length == 0)
			return;

		var byEntry = changed.GroupBy(e => e.EntryPath, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);

		var destFull = Path.GetFullPath(destinationZipPath);
		var destDir = Path.GetDirectoryName(destFull);
		if (!string.IsNullOrWhiteSpace(destDir))
			Directory.CreateDirectory(destDir);

		var tempZip = destFull + $".f4tmp_{Guid.NewGuid():N}";
		try
		{
			using (var srcArchive = ZipFile.OpenRead(sourceZipPath))
			using (var dstArchive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
			{
				foreach (var srcEntry in srcArchive.Entries)
				{
					var dstEntry = dstArchive.CreateEntry(srcEntry.FullName, CompressionLevel.Optimal);
					dstEntry.LastWriteTime = srcEntry.LastWriteTime;

					if (byEntry.TryGetValue(srcEntry.FullName, out var entryEdits))
					{
						string text;
						using (var sr = new StreamReader(srcEntry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
							text = sr.ReadToEnd();

						var updated = ApplyEditsToIniText(text, entryEdits);
						using var sw = new StreamWriter(dstEntry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
						sw.Write(updated);
					}
					else
					{
						using var inStream = srcEntry.Open();
						using var outStream = dstEntry.Open();
						inStream.CopyTo(outStream);
					}
				}
			}

			File.Move(tempZip, destFull, overwrite: true);
		}
		catch
		{
			if (File.Exists(tempZip))
				File.Delete(tempZip);
			throw;
		}
	}

	private static string ApplyEditsToIniText(string text, IReadOnlyList<IasDifferenceSwitchEntry> edits)
	{
		var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
		var lines = text.Replace("\r\n", "\n").Split('\n').ToList();

		var removeIds = edits.Where(e => !e.Keep)
			.Select(e => e.PartId)
			.ToHashSet(StringComparer.Ordinal);

		var renameMap = edits.Where(e => e.Keep && !string.Equals(e.OriginalName, e.DisplayName.Trim(), StringComparison.Ordinal))
			.ToDictionary(e => e.PartId, e => e.DisplayName.Trim(), StringComparer.Ordinal);

		var updatedDisplayIds = new HashSet<string>(StringComparer.Ordinal);
		var output = new List<string>(lines.Count + renameMap.Count);

		foreach (var line in lines)
		{
			var trimmed = line.Trim();
			var eq = trimmed.IndexOf('=');
			if (eq > 0 && !trimmed.StartsWith('#') && !trimmed.StartsWith(';'))
			{
				var key = trimmed[..eq].Trim();
				var val = trimmed[(eq + 1)..].Trim();
				var cols = val.Split('|');
				var rowPartId = cols.Length > 0 ? cols[0].Trim() : string.Empty;

				if (rowPartId.Length > 0 && removeIds.Contains(rowPartId) && IsFreePartKey(key))
					continue;

				if (string.Equals(key, "free_part_display_name", StringComparison.OrdinalIgnoreCase)
					&& rowPartId.Length > 0
					&& renameMap.TryGetValue(rowPartId, out var newName))
				{
					output.Add($"free_part_display_name={rowPartId}|{newName}");
					updatedDisplayIds.Add(rowPartId);
					continue;
				}
			}

			output.Add(line);
		}

		// 若原文件没有对应的 free_part_display_name 行，则补写到末尾
		foreach (var (partId, newName) in renameMap)
		{
			if (!updatedDisplayIds.Contains(partId))
				output.Add($"free_part_display_name={partId}|{newName}");
		}

		return string.Join(newline, output);
	}

	private static bool IsFreePartKey(string key) =>
		string.Equals(key, "free_part", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(key, "free_part_display_name", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(key, "free_option", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(key, "free_option_display_name", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(key, "free_route", StringComparison.OrdinalIgnoreCase);
}
