using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2SourceMigration.IasPackaging;

namespace HD2ModelStudio.Core;

/// <summary>
/// 当前会话内已导出 Mod 的内存配方记录（不写入 .zip，不落盘，关闭软件自动清空）。
/// 支持单个「回填再编辑」与批量「用当前参数重建」。
/// </summary>
public sealed class SessionExportRecord : INotifyPropertyChanged
{
	private string statusText = "已导出";
	private DateTime exportedAt;
	private string outputPath;
	private double headScale;
	private double irisScale;
	private bool disableEyeDilation;
	private bool forceOpaqueEyeMaterials;
	private bool mergeHeadIntoBody;
	private bool withIasPhysics;
	private bool autoIasPhysics;
	private string baseSummary;
	private bool isSelected = true;

	public SessionExportRecord(
		BatchExportMode mode,
		string sourcePath,
		string? modelStem,
		IReadOnlyList<string> extraMaterialVpks,
		string outputDirectory,
		string outputPath,
		string modName,
		bool packageAsZip,
		string baseSummary,
		ArmorTargetSummary? targetArmor,
		ArmorTargetSummary? targetHelmet,
		bool syncMatchingHelmet,
		bool mergeHeadIntoBody,
		string? iasBodyArchive,
		string? iasHelmetArchive,
		IasRigGender iasRigGender,
		bool withIasPhysics,
		bool autoIasPhysics,
		bool disableEyeDilation,
		bool forceOpaqueEyeMaterials,
		double headScale,
		double irisScale)
	{
		Id = Guid.NewGuid().ToString("N")[..8];
		Mode = mode;
		SourcePath = Path.GetFullPath(sourcePath);
		ModelStem = modelStem;
		ExtraMaterialVpks = extraMaterialVpks.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
		OutputDirectory = Path.GetFullPath(outputDirectory);
		this.outputPath = outputPath;
		ModName = modName;
		PackageAsZip = packageAsZip;
		this.baseSummary = baseSummary;
		TargetArmor = targetArmor;
		TargetHelmet = targetHelmet;
		SyncMatchingHelmet = syncMatchingHelmet;
		this.mergeHeadIntoBody = mergeHeadIntoBody;
		IasBodyArchive = iasBodyArchive;
		IasHelmetArchive = iasHelmetArchive;
		IasRigGender = iasRigGender;
		this.withIasPhysics = withIasPhysics;
		this.autoIasPhysics = autoIasPhysics;
		this.disableEyeDilation = disableEyeDilation;
		this.forceOpaqueEyeMaterials = forceOpaqueEyeMaterials;
		this.headScale = headScale;
		this.irisScale = irisScale;
		exportedAt = DateTime.Now;
	}

	public string Id { get; }
	public BatchExportMode Mode { get; }
	public string ModeLabel => Mode == BatchExportMode.OrdinaryMod ? "普通" : "IAS";
	public string SourcePath { get; }
	public string? ModelStem { get; }
	public IReadOnlyList<string> ExtraMaterialVpks { get; }
	public string OutputDirectory { get; }
	public string ModName { get; }
	public bool PackageAsZip { get; }

	public ArmorTargetSummary? TargetArmor { get; set; }
	public ArmorTargetSummary? TargetHelmet { get; set; }
	public bool SyncMatchingHelmet { get; set; }
	public string? IasBodyArchive { get; set; }
	public string? IasHelmetArchive { get; set; }
	public IasRigGender IasRigGender { get; set; }

	public string OutputPath
	{
		get => outputPath;
		set
		{
			if (SetField(ref outputPath, value))
				OnPropertyChanged(nameof(OutputFileName));
		}
	}

	public string OutputFileName => Path.GetFileName(outputPath);

	public string BaseSummary
	{
		get => baseSummary;
		set => SetField(ref baseSummary, value);
	}

	public bool MergeHeadIntoBody
	{
		get => mergeHeadIntoBody;
		set => SetField(ref mergeHeadIntoBody, value);
	}

	public bool WithIasPhysics
	{
		get => withIasPhysics;
		set => SetField(ref withIasPhysics, value);
	}

	public bool AutoIasPhysics
	{
		get => autoIasPhysics;
		set => SetField(ref autoIasPhysics, value);
	}

	public bool DisableEyeDilation
	{
		get => disableEyeDilation;
		set => SetField(ref disableEyeDilation, value);
	}

	public bool ForceOpaqueEyeMaterials
	{
		get => forceOpaqueEyeMaterials;
		set => SetField(ref forceOpaqueEyeMaterials, value);
	}

	public double HeadScale
	{
		get => headScale;
		set
		{
			if (SetField(ref headScale, value))
				OnPropertyChanged(nameof(ParamsSummary));
		}
	}

	public double IrisScale
	{
		get => irisScale;
		set
		{
			if (SetField(ref irisScale, value))
				OnPropertyChanged(nameof(ParamsSummary));
		}
	}

	public DateTime ExportedAt
	{
		get => exportedAt;
		set
		{
			if (SetField(ref exportedAt, value))
				OnPropertyChanged(nameof(TimeLabel));
		}
	}

	public string TimeLabel => exportedAt.ToString("HH:mm:ss");

	public string StatusText
	{
		get => statusText;
		set => SetField(ref statusText, value);
	}

	public bool IsSelected
	{
		get => isSelected;
		set => SetField(ref isSelected, value);
	}

	public string ParamsSummary => $"头 {headScale:F2} · 虹膜 {irisScale:F2}";

	public event PropertyChangedEventHandler? PropertyChanged;

	private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
	{
		if (EqualityComparer<T>.Default.Equals(field, value))
			return false;
		field = value;
		OnPropertyChanged(name);
		return true;
	}

	private void OnPropertyChanged([CallerMemberName] string? name = null) =>
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

	/// <summary>
	/// 原子备份旧的 .zip 文件到便携目录 data\backups\（仅当旧文件存在时）。
	/// 返回备份路径，供日志提示使用。
	/// </summary>
	public static string? BackupExistingZip(string? zipPath)
	{
		if (string.IsNullOrWhiteSpace(zipPath) ||
			!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
			!File.Exists(zipPath))
		{
			return null;
		}

		Directory.CreateDirectory(PortablePaths.BackupsRoot);
		var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(zipPath))))[..8].ToLowerInvariant();
		var stem = Path.GetFileNameWithoutExtension(zipPath);
		var backupName = $"rebuild_{stem}_{hash}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
		var backupPath = Path.Combine(PortablePaths.BackupsRoot, backupName);
		File.Copy(zipPath, backupPath, overwrite: true);
		return backupPath;
	}

	/// <summary>
	/// 退出软件时统一清空 data\backups\ 下的所有临时备份（rebuild_*.zip、ias_phys_*.zip、ias_orig_*.zip）。
	/// </summary>
	public static void CleanupAllSessionBackups()
	{
		try
		{
			if (!Directory.Exists(PortablePaths.BackupsRoot))
				return;
			foreach (var pattern in new[] { "rebuild_*.zip", "ias_phys_*.zip", "ias_orig_*.zip" })
			{
				foreach (var file in Directory.EnumerateFiles(PortablePaths.BackupsRoot, pattern))
				{
					try { File.Delete(file); } catch { }
				}
			}
		}
		catch (Exception ex)
		{
			System.Diagnostics.Debug.WriteLine($"[HD2ModelStudio] 清理临时备份失败：{ex.Message}");
		}
	}

	public const string EmbeddedMetadataFileName = ".hd2modelstudio.json";

	private static readonly Regex LeadingModelCodeRegex = new(@"^[A-Za-z]{1,4}-\d{1,4}[A-Za-z]?", RegexOptions.Compiled);

	private static readonly JsonSerializerOptions MetadataJsonOptions = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	public static string? ExtractLeadingModelCode(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
			return null;
		var normalized = raw.Trim()
			.Replace('‐', '-')
			.Replace('‑', '-')
			.Replace('‒', '-')
			.Replace('–', '-')
			.Replace('—', '-')
			.Replace('−', '-');
		var m = LeadingModelCodeRegex.Match(normalized);
		return m.Success ? m.Value.ToUpperInvariant() : raw.Trim();
	}

	public static string SerializeModMetadata(
		string mode,
		string? baseArmor,
		string? baseArmorArchive,
		string? baseHelmet,
		string? baseHelmetArchive,
		double headScale,
		double irisScale,
		bool disableEyeDilation,
		bool forceOpaqueEyeMaterials,
		string? sourceModelPath = null,
		IReadOnlyList<IasPhysicsRegion>? physicsRegions = null)
	{
		var payload = new
		{
			mode,
			baseArmor = ExtractLeadingModelCode(baseArmor),
			baseArmorArchive,
			baseHelmet = ExtractLeadingModelCode(baseHelmet),
			baseHelmetArchive,
			headScale = Math.Round(double.IsFinite(headScale) ? headScale : (8.0 / 7.0), 4),
			irisScale = Math.Round(double.IsFinite(irisScale) ? irisScale : 1.0, 4),
			disableEyeDilation,
			forceOpaqueEyeMaterials,
			sourceModelPath,
			physicsRegions = physicsRegions is { Count: > 0 } ? physicsRegions : null,
		};
		return JsonSerializer.Serialize(payload, MetadataJsonOptions);
	}

	public static void WriteMetadataToZip(
		string zipPath,
		string mode,
		string? baseArmor,
		string? baseArmorArchive,
		string? baseHelmet,
		string? baseHelmetArchive,
		double headScale,
		double irisScale,
		bool disableEyeDilation,
		bool forceOpaqueEyeMaterials,
		IProgress<string>? progress = null,
		string? sourceModelPath = null,
		IReadOnlyList<IasPhysicsRegion>? physicsRegions = null)
	{
		if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
			return;
		try
		{
			var json = SerializeModMetadata(
				mode, baseArmor, baseArmorArchive, baseHelmet, baseHelmetArchive,
				headScale, irisScale, disableEyeDilation, forceOpaqueEyeMaterials,
				sourceModelPath, physicsRegions);
			using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update);
			archive.GetEntry(EmbeddedMetadataFileName)?.Delete();
			var entry = archive.CreateEntry(EmbeddedMetadataFileName, CompressionLevel.Optimal);
			using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
			writer.Write(json);
		}
		catch (Exception ex)
		{
			var msg = $"[警告] 写入 {EmbeddedMetadataFileName} 失败：{ex.Message}";
			System.Diagnostics.Debug.WriteLine(msg);
			progress?.Report(msg);
		}
	}

	public static (string? SourceModelPath, IReadOnlyList<IasPhysicsRegion> PhysicsRegions) ReadPhysicsRecipeFromZip(string zipPath)
	{
		if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath) || !zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
			return (null, []);
		try
		{
			using var archive = ZipFile.OpenRead(zipPath);
			var entry = archive.GetEntry(EmbeddedMetadataFileName);
			if (entry is null) return (null, []);
			using var stream = entry.Open();
			using var doc = JsonDocument.Parse(stream);
			var root = doc.RootElement;
			string? sourcePath = root.TryGetProperty("sourceModelPath", out var sp) && sp.ValueKind == JsonValueKind.String
				? sp.GetString()
				: null;
			IReadOnlyList<IasPhysicsRegion> regions = [];
			if (root.TryGetProperty("physicsRegions", out var pr) && pr.ValueKind == JsonValueKind.Array)
			{
				regions = JsonSerializer.Deserialize<IasPhysicsRegion[]>(pr.GetRawText(), MetadataJsonOptions) ?? [];
			}
			return (sourcePath, regions);
		}
		catch
		{
			return (null, []);
		}
	}
}
