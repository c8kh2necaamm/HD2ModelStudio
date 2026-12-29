using System.Text.Json;

namespace HD2ModelStudio.Core;

public sealed class StudioSettings
{
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
	};

	public string? GameDataDirectory { get; set; }
	public string? LastOutputDirectory { get; set; }
	public string? LastOrdinaryOutputDirectory { get; set; }
	public string? LastIasOutputDirectory { get; set; }
	public string? LastModelDirectory { get; set; }
	public string? CustomGeneratorDirectory { get; set; }
	public string? CustomAqSdkDirectory { get; set; }
	public string? CustomTexconvPath { get; set; }
	public bool AllowSystemPythonFallback { get; set; }
	public bool PreferChineseLocalization { get; set; } = true;
	public bool ExportAsZipByDefault { get; set; } = true;
	public bool DisableEyeDilation { get; set; }
	public bool ForceOpaqueEyeMaterials { get; set; }
	public double HeadScale { get; set; } = 8.0 / 7.0;
	public double IrisScale { get; set; } = 1.0;
	public string TextureEncodingDevice { get; set; } = "auto";

	public static StudioSettings Load()
	{
		try
		{
			if (!File.Exists(PortablePaths.SettingsPath))
				return new StudioSettings();

			var json = File.ReadAllText(PortablePaths.SettingsPath);
			return JsonSerializer.Deserialize<StudioSettings>(json, JsonOptions) ?? new StudioSettings();
		}
		catch
		{
			return new StudioSettings();
		}
	}

	public void Save()
	{
		Directory.CreateDirectory(PortablePaths.DataRoot);
		var json = JsonSerializer.Serialize(this, JsonOptions);
		File.WriteAllText(PortablePaths.SettingsPath, json);
	}

	/// <summary>
	/// 解析便携导出目录：若保存的路径属于旧程序目录下的默认 data\exports\*，自动重映射到当前程序目录。
	/// </summary>
	public static string ResolvePortableExportDirectory(string? savedPath, string defaultPortableDir)
	{
		if (string.IsNullOrWhiteSpace(savedPath))
			return defaultPortableDir;

		try
		{
			var normalizedSaved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(savedPath));
			var normalizedDefault = Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultPortableDir));
			if (string.Equals(normalizedSaved, normalizedDefault, StringComparison.OrdinalIgnoreCase))
				return defaultPortableDir;

			var normalizedAppRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(PortablePaths.AppRoot));
			var isInsideCurrentApp = normalizedSaved.StartsWith(normalizedAppRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
			if (!isInsideCurrentApp)
			{
				var slashSaved = normalizedSaved.Replace('/', '\\');
				if (slashSaved.EndsWith(@"\data\exports\ordinary", StringComparison.OrdinalIgnoreCase)
					|| slashSaved.EndsWith(@"\data\exports\ias", StringComparison.OrdinalIgnoreCase)
					|| slashSaved.EndsWith(@"\data\exports", StringComparison.OrdinalIgnoreCase))
				{
					return defaultPortableDir;
				}
			}

			return savedPath;
		}
		catch
		{
			return defaultPortableDir;
		}
	}

	/// <summary>
	/// 保存导出目录时，若等于当前默认便携目录则存 null，避免程序目录改名/移动后失效。
	/// </summary>
	public static string? NormalizeExportDirectoryForSave(string? currentPath, string defaultPortableDir)
	{
		if (string.IsNullOrWhiteSpace(currentPath))
			return null;

		try
		{
			var normalizedCurrent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath));
			var normalizedDefault = Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultPortableDir));
			return string.Equals(normalizedCurrent, normalizedDefault, StringComparison.OrdinalIgnoreCase)
				? null
				: currentPath;
		}
		catch
		{
			return currentPath;
		}
	}
}
