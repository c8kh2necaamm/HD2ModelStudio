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
}
