using System.Buffers.Binary;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;

namespace HD2SourceMigration.IasConversion;

public sealed record IasOwnerSwitchEntry(
	string Domain,
	string PartId,
	bool IsHelmet,
	string OriginalName,
	string DisplayName,
	bool Keep)
{
	public bool HasChanges => !Keep || !string.Equals(OriginalName, DisplayName.Trim(), StringComparison.Ordinal);
}

public sealed partial class IasStandardConverter
{
	public static async Task<IReadOnlyList<IasOwnerSwitchEntry>> ListOwnerSwitchesAsync(
		IasPreviewPart outfit, CancellationToken ct)
	{
		if (outfit.Owner is not { } owner)
			return [];
		return await RunPhysicsWorkerAsync<IasOwnerSwitchEntry[]>(
			new { differenceOwner = owner.Text }, ct).ConfigureAwait(false);
	}

	private static async Task WriteOwnerSwitchesAsync(
		IasPreviewPart outfit,
		IReadOnlyList<IasOwnerSwitchEntry> changes,
		Dictionary<string, string> outputs,
		string stage,
		CancellationToken ct)
	{
		var owner = outfit.Owner ?? throw new InvalidDataException("无法定位角色的外观表。");
		var original = owner.Entry.SourceFilePath;
		var source = outputs.GetValueOrDefault(original) ?? original;
		var entry = (await scanner.ScanEntriesAsync(source, ct).ConfigureAwait(false))
			.Single(e => e.AssetKey == owner.Entry.AssetKey);
		var reader = new PatchEntryPayloadReader();
		var payload = await reader.ReadPayloadAsync(entry, ct).ConfigureAwait(false);
		if (entry.AssetKey.TypeId != LuaAssetKeys.LuaTypeId || payload.TocData.Length < 8 ||
			BinaryPrimitives.ReadUInt32LittleEndian(payload.TocData.AsSpan(4)) != LuaResourceFormat.LegacySourceVersion)
			throw new InvalidDataException("成品外观表格式不支持，无法保存 F4 差分。");

		// 基于当前待写入文件里的最新 Lua 文本做拼接，避免覆盖同一批次的挂点修改
		var currentText = Encoding.UTF8.GetString(payload.TocData, 8, payload.TocData.Length - 8).TrimEnd('\0');
		var replacement = await RunPhysicsWorkerAsync<string>(
			new { differenceOwner = currentText, changes }, ct).ConfigureAwait(false);

		var bytes = new byte[8 + Encoding.UTF8.GetByteCount(replacement)];
		BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length - 8);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), LuaResourceFormat.LegacySourceVersion);
		Encoding.UTF8.GetBytes(replacement, bytes.AsSpan(8));

		var written = await new PatchArchiveWriter().WriteAsync(
			source,
			Path.Combine(stage, Guid.NewGuid().ToString("N")),
			[new(entry, payload, bytes, payload.GpuResourceData)],
			cancellationToken: ct).ConfigureAwait(false);

		var read = (await scanner.ScanEntriesAsync(written.TocFilePath, ct).ConfigureAwait(false))
			.Single(e => e.AssetKey == entry.AssetKey);
		if (!(await reader.ReadPayloadAsync(read, ct).ConfigureAwait(false)).TocData.SequenceEqual(bytes))
			throw new InvalidDataException("成品 F4 差分回读校验不一致。");

		foreach (var suffix in new[] { "", ".gpu_resources", ".stream" })
			if (File.Exists(original + suffix) && File.Exists(written.TocFilePath + suffix))
				outputs[original + suffix] = written.TocFilePath + suffix;
	}
}
