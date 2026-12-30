using System.Text.RegularExpressions;

namespace HD2ModelStudio.Core;

/// <summary>
/// 统一管理普通 Mod 与 IAS Mod 的导出文件名规范，确保界面预览与实际导出完全一致。
/// </summary>
public static partial class ExportNameFormatter
{
	public const string OrdinaryDefaultName = "HD2ModelMod";
	public const string IasDefaultName = "HD2_IAS_Model";
	public const string MergedSuffix = "_merged";
	public const string IasSuffix = "_IAS";
	public const string PatchToIasSuffix = "_P2IAS";

	/// <summary>
	/// 构建普通 Mod 最终导出名：基础名 → 护甲型号（可选） → _merged（开启头身合并时）。
	/// </summary>
	public static string BuildOrdinaryName(
		string? baseModName,
		ArmorTargetSummary? targetArmor,
		bool mergeHeadIntoBody = false)
	{
		var result = SanitizeFileName(baseModName, OrdinaryDefaultName);
		if (targetArmor is not null && !string.IsNullOrWhiteSpace(targetArmor.Name))
		{
			var armorTag = ExtractArmorModelCode(targetArmor.Name);
			if (!string.IsNullOrWhiteSpace(armorTag) &&
				!result.EndsWith("_" + armorTag, StringComparison.OrdinalIgnoreCase) &&
				!result.EndsWith("-" + armorTag, StringComparison.OrdinalIgnoreCase))
			{
				result = $"{result}_{armorTag}";
			}
		}

		if (mergeHeadIntoBody && !result.EndsWith(MergedSuffix, StringComparison.OrdinalIgnoreCase))
			result = $"{result}{MergedSuffix}";

		return result;
	}

	/// <summary>
	/// 构建 IAS Mod 最终导出名：基础名 → _IAS（已带 _IAS 后缀时不重复追加）。
	/// </summary>
	public static string BuildIasName(string? baseModName)
	{
		var result = SanitizeFileName(baseModName, IasDefaultName);
		if (!result.EndsWith(IasSuffix, StringComparison.OrdinalIgnoreCase))
			result = $"{result}{IasSuffix}";
		return result;
	}

	/// <summary>
	/// 构建普通 Mod 转 IAS 2.0 的导出名：基础名 → _P2IAS（不再追加 _IAS）。
	/// </summary>
	public static string BuildPatchToIasName(string? baseModName)
	{
		var result = SanitizeFileName(baseModName, IasDefaultName);
		if (!result.EndsWith(PatchToIasSuffix, StringComparison.OrdinalIgnoreCase))
			result = $"{result}{PatchToIasSuffix}";
		return result;
	}

	/// <summary>
	/// 从护甲显示名中提取型号编号（如 DP-8“山峦鳞甲” → DP-8）；无编号前缀时回退为清洗后的护甲名。
	/// </summary>
	public static string ExtractArmorModelCode(string armorName)
	{
		if (string.IsNullOrWhiteSpace(armorName))
			return string.Empty;

		var trimmed = armorName.Trim();
		var match = ArmorCodePrefixRegex().Match(trimmed);
		if (match.Success)
			return $"{match.Groups[1].Value.ToUpperInvariant()}-{match.Groups[2].Value.ToUpperInvariant()}";

		return SanitizeFileName(trimmed, string.Empty);
	}

	public static string GetOriginalSourceName(string sourcePath)
	{
		var trimmed = sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (Directory.Exists(trimmed))
			return Path.GetFileName(trimmed);

		var fileName = Path.GetFileName(trimmed);
		if (fileName.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase))
			return fileName[..^".pmx.zip".Length];
		return Path.GetFileNameWithoutExtension(fileName);
	}

	public static string SanitizeFileName(string? raw, string fallback = OrdinaryDefaultName)
	{
		if (string.IsNullOrWhiteSpace(raw))
			return fallback;

		var invalid = Path.GetInvalidFileNameChars();
		var cleaned = new string(raw.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
		return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
	}

	[GeneratedRegex(@"^\s*([A-Za-z]+)-(\d+)", RegexOptions.CultureInvariant)]
	private static partial Regex ArmorCodePrefixRegex();
}
