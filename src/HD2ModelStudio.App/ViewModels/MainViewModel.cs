using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HD2ModelStudio.Core;

namespace HD2ModelStudio.App.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
	private string gameDataDirectory = "";
	private string gameDataStatus = "未配置游戏 data 目录";
	private string runtimeSummary = "普通 Mod 就绪 · IAS 依赖按需加载";
	private string? currentSourcePath;
	private string currentSourceFormat = "";
	private string modelHeader = "尚未选择待转换源模型";
	private string modelStats = "打开或拖入模型后，在右侧选择模式点击导出；多文件添加到「批量队列」后点击「批量导出」。";
	private string modName = "";
	private string ordinaryOutputDirectory = "";
	private string iasOutputDirectory = "";
	private string armorSearchText = "";
	private string helmetSearchText = "";
	private string iasArmorSearchText = "";
	private string iasHelmetSearchText = "";
	private string helmetSyncHint = "";
	private bool isHelmetSyncWarning;
	private bool hasSharedPartsConflict;
	private string sharedPartsHeadline = "";
	private string sharedPartsDetails = "";
	private bool packageAsZip = true;
	private bool disableEyeDilation;
	private bool forceOpaqueEyeMaterials;
	private double headScale = 8.0 / 7.0;
	private string headScaleText = "1.1429";
	private double irisScale = 1.0;
	private string irisScaleText = "1.00";
	private bool rebuildKeepOriginalBases = true;
	private bool mergeHeadIntoBody;
	private bool syncMatchingHelmet = true;
	private bool iasRigFemale = true;
	private bool iasWithPhysics = true;
	private bool iasAutoPhysics;
	private bool iasFullPhysics;
	private bool iasEnableLilToon = false;
	private bool isBusy;
	private bool canCancelExport;
	private string statusMessage = "就绪";
	private string? selectedModelStem;
	private ArmorTargetSummary? selectedArmor;
	private ArmorTargetSummary? selectedHelmet;
	private IasBaseArchiveOption? selectedIasBaseArmor;
	private IasBaseArchiveOption? selectedIasBaseHelmet;
	private bool iasSyncMatchingHelmet = true;
	private bool iasBatchRotateBases = true;
	private string iasHelmetSyncHint = "";
	private bool isIasHelmetSyncWarning;
	private BatchJobItem? selectedBatchJob;
	private string logText = "";

	private readonly List<ArmorTargetSummary> allArmors = [];
	private readonly List<ArmorTargetSummary> allHelmets = [];

	public MainViewModel()
	{
		BatchJobs.CollectionChanged += (_, _) => NotifyBatchCountsChanged();
		SessionExports.CollectionChanged += (_, _) =>
		{
			OnPropertyChanged(nameof(SessionExportsTabHeader));
			OnPropertyChanged(nameof(HasSessionExports));
			OnPropertyChanged(nameof(SessionExportsSummaryText));
			NotifyRebuildSelectionChanged();
		};
	}

	public ObservableCollection<string> AvailableModelStems { get; } = [];
	public ObservableCollection<string> ExtraMaterialVpks { get; } = [];
	public ObservableCollection<ArmorTargetSummary> FilteredArmors { get; } = [];
	public ObservableCollection<ArmorTargetSummary> FilteredHelmets { get; } = [];
	public ObservableCollection<IasBaseArchiveOption> IasBaseArmors { get; } = [];
	public ObservableCollection<IasBaseArchiveOption> IasBaseHelmets { get; } = [];
	public ObservableCollection<IasBaseArchiveOption> FilteredIasBaseArmors { get; } = [];
	public ObservableCollection<IasBaseArchiveOption> FilteredIasBaseHelmets { get; } = [];
	public ObservableCollection<BatchJobItem> BatchJobs { get; } = [];
	public ObservableCollection<SessionExportRecord> SessionExports { get; } = [];

	public GameDataWorkspace? Workspace { get; set; }
	public PortableRuntimeStatus? RuntimeStatus { get; set; }

	public string BatchTabHeader => $"批量队列 ({BatchJobs.Count})";
	public bool HasBatchJobs => BatchJobs.Count > 0;
	public int FailedBatchJobCount => BatchJobs.Count(j => j.Status == BatchJobStatus.Failed);
	public string BatchExportButtonText => $"批量导出 ({BatchJobs.Count})";
	public string BatchRetryButtonText => $"重试失败 ({FailedBatchJobCount})";
	public bool CanBatchExport => IsNotBusy && BatchJobs.Count > 0;
	public bool CanBatchRetry => IsNotBusy && FailedBatchJobCount > 0;

	public void NotifyBatchCountsChanged()
	{
		OnPropertyChanged(nameof(BatchTabHeader));
		OnPropertyChanged(nameof(BatchSummaryText));
		OnPropertyChanged(nameof(HasBatchJobs));
		OnPropertyChanged(nameof(FailedBatchJobCount));
		OnPropertyChanged(nameof(BatchExportButtonText));
		OnPropertyChanged(nameof(BatchRetryButtonText));
		OnPropertyChanged(nameof(CanBatchExport));
		OnPropertyChanged(nameof(CanBatchRetry));
	}

	public string SessionExportsTabHeader => $"已导出 ({SessionExports.Count})";
	public bool HasSessionExports => SessionExports.Count > 0;
	public string SessionExportsSummaryText => SessionExports.Count == 0
		? "导出成功后显示在这里"
		: $"共 {SessionExports.Count} 条 · 点击加载预览";

	public int SelectedRebuildCount => SessionExports.Count(r => r.IsSelected);
	public bool AllSessionExportsSelected => SessionExports.Count > 0 && SessionExports.All(r => r.IsSelected);
	public string RebuildSelectedButtonText => $"重建勾选 ({SelectedRebuildCount})";
	public string ToggleSelectAllButtonText => AllSessionExportsSelected ? "取消全选" : "全选";
	public bool CanRebuildSelected => IsNotBusy && SelectedRebuildCount > 0;

	public void NotifyRebuildSelectionChanged()
	{
		OnPropertyChanged(nameof(SelectedRebuildCount));
		OnPropertyChanged(nameof(AllSessionExportsSelected));
		OnPropertyChanged(nameof(RebuildSelectedButtonText));
		OnPropertyChanged(nameof(ToggleSelectAllButtonText));
		OnPropertyChanged(nameof(CanRebuildSelected));
	}

	public void AddOrUpdateSessionExport(SessionExportRecord record)
	{
		var existing = SessionExports.FirstOrDefault(r =>
			string.Equals(r.OutputPath, record.OutputPath, StringComparison.OrdinalIgnoreCase));
		if (existing is not null)
		{
			existing.TargetArmor = record.TargetArmor;
			existing.TargetHelmet = record.TargetHelmet;
			existing.SyncMatchingHelmet = record.SyncMatchingHelmet;
			existing.MergeHeadIntoBody = record.MergeHeadIntoBody;
			existing.IasBodyArchive = record.IasBodyArchive;
			existing.IasHelmetArchive = record.IasHelmetArchive;
			existing.IasRigGender = record.IasRigGender;
			existing.WithIasPhysics = record.WithIasPhysics;
			existing.AutoIasPhysics = record.AutoIasPhysics;
			existing.DisableEyeDilation = record.DisableEyeDilation;
			existing.ForceOpaqueEyeMaterials = record.ForceOpaqueEyeMaterials;
			existing.HeadScale = record.HeadScale;
			existing.IrisScale = record.IrisScale;
			existing.BaseSummary = record.BaseSummary;
			existing.ExportedAt = record.ExportedAt;
			existing.StatusText = record.StatusText;
			NotifyRebuildSelectionChanged();
			return;
		}
		record.PropertyChanged += (_, e) =>
		{
			if (e.PropertyName == nameof(SessionExportRecord.IsSelected))
				NotifyRebuildSelectionChanged();
		};
		SessionExports.Insert(0, record);
	}
	public bool HasCurrentSource => !string.IsNullOrWhiteSpace(currentSourcePath);

	public string BatchSummaryText => BatchJobs.Count == 0
		? "队列为空：可多选文件、扫描目录或一次拖入多个源模型。"
		: $"共 {BatchJobs.Count} 项（点击列表项可切换为当前待导出源模型）";

	public string? CurrentSourcePath
	{
		get => currentSourcePath;
		set
		{
			if (SetField(ref currentSourcePath, value))
				OnPropertyChanged(nameof(HasCurrentSource));
		}
	}

	public string CurrentSourceFormat
	{
		get => currentSourceFormat;
		set => SetField(ref currentSourceFormat, value);
	}

	public string GameDataDirectory
	{
		get => gameDataDirectory;
		set => SetField(ref gameDataDirectory, value);
	}

	public string GameDataStatus
	{
		get => gameDataStatus;
		set => SetField(ref gameDataStatus, value);
	}

	public string RuntimeSummary
	{
		get => runtimeSummary;
		set => SetField(ref runtimeSummary, value);
	}

	public string ModelHeader
	{
		get => modelHeader;
		set => SetField(ref modelHeader, value);
	}

	public string ModelStats
	{
		get => modelStats;
		set => SetField(ref modelStats, value);
	}

	public string ModName
	{
		get => modName;
		set
		{
			if (SetField(ref modName, value))
			{
				OnPropertyChanged(nameof(OrdinaryExportNamePreview));
				OnPropertyChanged(nameof(IasExportNamePreview));
			}
		}
	}

	public string OrdinaryOutputDirectory
	{
		get => ordinaryOutputDirectory;
		set => SetField(ref ordinaryOutputDirectory, value);
	}

	public string IasOutputDirectory
	{
		get => iasOutputDirectory;
		set => SetField(ref iasOutputDirectory, value);
	}

	public string ArmorSearchText
	{
		get => armorSearchText;
		set
		{
			if (SetField(ref armorSearchText, value))
				ApplyArmorFilter();
		}
	}

	public string HelmetSearchText
	{
		get => helmetSearchText;
		set
		{
			if (SetField(ref helmetSearchText, value))
				ApplyHelmetFilter();
		}
	}

	public string IasArmorSearchText
	{
		get => iasArmorSearchText;
		set
		{
			if (SetField(ref iasArmorSearchText, value))
				ApplyIasArmorFilter();
		}
	}

	public string IasHelmetSearchText
	{
		get => iasHelmetSearchText;
		set
		{
			if (SetField(ref iasHelmetSearchText, value))
				ApplyIasHelmetFilter();
		}
	}

	public bool PackageAsZip
	{
		get => packageAsZip;
		set
		{
			if (SetField(ref packageAsZip, value))
				OnPropertyChanged(nameof(OrdinaryExportNamePreview));
		}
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
			var clamped = double.IsFinite(value) ? Math.Clamp(value, 0.5, 2.0) : (8.0 / 7.0);
			if (SetField(ref headScale, clamped))
			{
				var formatted = clamped.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
				if (!string.Equals(headScaleText, formatted, StringComparison.Ordinal))
				{
					headScaleText = formatted;
					OnPropertyChanged(nameof(HeadScaleText));
				}
			}
		}
	}

	public string HeadScaleText
	{
		get => headScaleText;
		set
		{
			if (SetField(ref headScaleText, value)
				&& double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
				&& double.IsFinite(parsed))
			{
				headScale = Math.Clamp(parsed, 0.5, 2.0);
				OnPropertyChanged(nameof(HeadScale));
			}
		}
	}

	public double IrisScale
	{
		get => irisScale;
		set
		{
			var clamped = double.IsFinite(value) ? Math.Clamp(value, 0.5, 1.5) : 1.0;
			if (SetField(ref irisScale, clamped))
			{
				var formatted = clamped.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
				if (!string.Equals(irisScaleText, formatted, StringComparison.Ordinal))
				{
					irisScaleText = formatted;
					OnPropertyChanged(nameof(IrisScaleText));
				}
			}
		}
	}

	public string IrisScaleText
	{
		get => irisScaleText;
		set
		{
			if (SetField(ref irisScaleText, value)
				&& double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
				&& double.IsFinite(parsed))
			{
				irisScale = Math.Clamp(parsed, 0.5, 1.5);
				OnPropertyChanged(nameof(IrisScale));
			}
		}
	}

	public bool RebuildKeepOriginalBases
	{
		get => rebuildKeepOriginalBases;
		set => SetField(ref rebuildKeepOriginalBases, value);
	}

	public bool MergeHeadIntoBody
	{
		get => mergeHeadIntoBody;
		set
		{
			if (SetField(ref mergeHeadIntoBody, value))
				OnPropertyChanged(nameof(OrdinaryExportNamePreview));
		}
	}

	public bool SyncMatchingHelmet
	{
		get => syncMatchingHelmet;
		set
		{
			if (SetField(ref syncMatchingHelmet, value))
			{
				OnPropertyChanged(nameof(IsManualHelmetSelectionEnabled));
				if (value)
					SyncHelmetToSelectedArmor();
				else
				{
					HelmetSyncHint = "手动选择模式：可输入关键词联想任意头盔";
					IsHelmetSyncWarning = false;
				}
			}
		}
	}

	public bool IsManualHelmetSelectionEnabled => !syncMatchingHelmet;

	public string HelmetSyncHint
	{
		get => helmetSyncHint;
		private set => SetField(ref helmetSyncHint, value);
	}

	public bool IsHelmetSyncWarning
	{
		get => isHelmetSyncWarning;
		private set => SetField(ref isHelmetSyncWarning, value);
	}

	public bool IasRigFemale
	{
		get => iasRigFemale;
		set => SetField(ref iasRigFemale, value);
	}

	public bool IasWithPhysics
	{
		get => iasWithPhysics;
		set => SetField(ref iasWithPhysics, value);
	}

	public bool IasAutoPhysics
	{
		get => iasAutoPhysics;
		set => SetField(ref iasAutoPhysics, value);
	}

	public bool IasFullPhysics
	{
		get => iasFullPhysics;
		set => SetField(ref iasFullPhysics, value);
	}

	public bool IasEnableLilToon
	{
		get => iasEnableLilToon;
		set => SetField(ref iasEnableLilToon, value);
	}

	public bool IsBusy
	{
		get => isBusy;
		set
		{
			if (SetField(ref isBusy, value))
			{
				OnPropertyChanged(nameof(IsNotBusy));
				OnPropertyChanged(nameof(CanRebuildSelected));
				OnPropertyChanged(nameof(CanBatchExport));
				OnPropertyChanged(nameof(CanBatchRetry));
			}
		}
	}

	public bool IsNotBusy => !isBusy;

	public bool CanCancelExport
	{
		get => canCancelExport;
		set => SetField(ref canCancelExport, value);
	}

	public string StatusMessage
	{
		get => statusMessage;
		set => SetField(ref statusMessage, value);
	}

	public string? SelectedModelStem
	{
		get => selectedModelStem;
		set => SetField(ref selectedModelStem, value);
	}

	public ArmorTargetSummary? SelectedArmor
	{
		get => selectedArmor;
		set
		{
			if (SetField(ref selectedArmor, value))
			{
				OnPropertyChanged(nameof(OrdinaryExportNamePreview));
				if (syncMatchingHelmet)
					SyncHelmetToSelectedArmor();
				UpdateSharedPartsWarning();
			}
		}
	}

	public string OrdinaryExportNamePreview
	{
		get
		{
			var effective = ExportNameFormatter.BuildOrdinaryName(modName, selectedArmor, mergeHeadIntoBody);
			return packageAsZip ? $"将导出：{effective}.zip" : $"将导出：{effective}/";
		}
	}

	public string IasExportNamePreview
	{
		get
		{
			var effective = ExportNameFormatter.BuildIasName(modName);
			return $"将导出：{effective}.zip";
		}
	}

	public ArmorTargetSummary? SelectedHelmet
	{
		get => selectedHelmet;
		set
		{
			if (SetField(ref selectedHelmet, value))
				UpdateSharedPartsWarning();
		}
	}

	public bool HasSharedPartsConflict
	{
		get => hasSharedPartsConflict;
		private set => SetField(ref hasSharedPartsConflict, value);
	}

	public string SharedPartsHeadline
	{
		get => sharedPartsHeadline;
		private set => SetField(ref sharedPartsHeadline, value);
	}

	public string SharedPartsDetails
	{
		get => sharedPartsDetails;
		private set => SetField(ref sharedPartsDetails, value);
	}

	private void UpdateSharedPartsWarning()
	{
		if (Workspace is null || (selectedArmor is null && selectedHelmet is null))
		{
			HasSharedPartsConflict = false;
			SharedPartsHeadline = "";
			SharedPartsDetails = "";
			return;
		}

		var report = Workspace.AnalyzeSharedParts(selectedArmor, selectedHelmet);
		if (!report.HasConflicts)
		{
			HasSharedPartsConflict = false;
			SharedPartsHeadline = "";
			SharedPartsDetails = "";
			return;
		}

		var previewNames = report.AffectedOtherKitNames.Take(4).ToArray();
		var suffix = report.AffectedOtherKitNames.Count > 4 ? $" 等 {report.AffectedOtherKitCount} 套" : "";
		SharedPartsHeadline = $"⚠ 共用部件会连带影响其他 {report.AffectedOtherKitCount} 套：{string.Join("、", previewNames)}{suffix}";

		SharedPartsDetails = string.Join(Environment.NewLine, report.UnitConflicts.Select(c =>
		{
			var shortHash = c.UnitHash.ToString("x16")[..8];
			var list = string.Join("、", c.OtherKitNames.Take(5));
			var more = c.OtherKitNames.Count > 5 ? " 等" : "";
			return $"部件 {shortHash}...：{c.OtherKitNames.Count} 套（{list}{more}）";
		}));
		HasSharedPartsConflict = true;
	}

	public bool IasSyncMatchingHelmet
	{
		get => iasSyncMatchingHelmet;
		set
		{
			if (SetField(ref iasSyncMatchingHelmet, value))
			{
				OnPropertyChanged(nameof(IsManualIasHelmetSelectionEnabled));
				if (value)
					SyncIasHelmetToSelectedArmor();
				else
				{
					IasHelmetSyncHint = "手动选择模式：可任意指定 IAS 底子头盔";
					IsIasHelmetSyncWarning = false;
				}
			}
		}
	}

	public bool IsManualIasHelmetSelectionEnabled => !iasSyncMatchingHelmet;

	public bool IasBatchRotateBases
	{
		get => iasBatchRotateBases;
		set => SetField(ref iasBatchRotateBases, value);
	}

	public string IasHelmetSyncHint
	{
		get => iasHelmetSyncHint;
		set => SetField(ref iasHelmetSyncHint, value);
	}

	public bool IsIasHelmetSyncWarning
	{
		get => isIasHelmetSyncWarning;
		set => SetField(ref isIasHelmetSyncWarning, value);
	}

	public IasBaseArchiveOption? SelectedIasBaseArmor
	{
		get => selectedIasBaseArmor;
		set
		{
			if (SetField(ref selectedIasBaseArmor, value) && iasSyncMatchingHelmet)
				SyncIasHelmetToSelectedArmor();
		}
	}

	public IasBaseArchiveOption? SelectedIasBaseHelmet
	{
		get => selectedIasBaseHelmet;
		set => SetField(ref selectedIasBaseHelmet, value);
	}

	private void SyncIasHelmetToSelectedArmor()
	{
		if (selectedIasBaseArmor is null || IasBaseHelmets.Count == 0)
		{
			IasHelmetSyncHint = "";
			IsIasHelmetSyncWarning = false;
			return;
		}

		var matched = IasModExportService.FindMatchingIasHelmet(selectedIasBaseArmor, IasBaseHelmets);
		if (matched is not null)
		{
			SelectedIasBaseHelmet = matched;
			IasHelmetSyncHint = $"已匹配同套装底子头盔：{matched.Name}";
			IsIasHelmetSyncWarning = false;
		}
		else
		{
			if (SelectedIasBaseHelmet is null)
				SelectedIasBaseHelmet = IasBaseHelmets[0];
			IasHelmetSyncHint = "兼容列表中无同套装头盔，已保留当前底子头盔";
			IsIasHelmetSyncWarning = true;
		}
	}

	public BatchJobItem? SelectedBatchJob
	{
		get => selectedBatchJob;
		set => SetField(ref selectedBatchJob, value);
	}

	public string LogText
	{
		get => logText;
		set => SetField(ref logText, value);
	}

	public void SetCatalog(IReadOnlyList<ArmorTargetSummary> armors, IReadOnlyList<ArmorTargetSummary> helmets)
	{
		allArmors.Clear();
		allArmors.AddRange(armors);
		allHelmets.Clear();
		allHelmets.AddRange(helmets);

		ApplyArmorFilter();
		ApplyHelmetFilter();

		if (SelectedArmor is null && FilteredArmors.Count > 0)
			SelectedArmor = FilteredArmors[0];

		if (syncMatchingHelmet)
			SyncHelmetToSelectedArmor();
		else if (SelectedHelmet is null && FilteredHelmets.Count > 0)
			SelectedHelmet = FilteredHelmets[0];

		UpdateSharedPartsWarning();
	}

	public void SetIasBaseTargets(IReadOnlyList<IasBaseArchiveOption> bodies, IReadOnlyList<IasBaseArchiveOption> helmets)
	{
		var prevBody = SelectedIasBaseArmor?.Archive;
		var prevHelmet = SelectedIasBaseHelmet?.Archive;

		IasBaseArmors.Clear();
		foreach (var item in bodies)
			IasBaseArmors.Add(item);

		IasBaseHelmets.Clear();
		foreach (var item in helmets)
			IasBaseHelmets.Add(item);

		ApplyIasArmorFilter();
		ApplyIasHelmetFilter();

		SelectedIasBaseHelmet = helmets.FirstOrDefault(h => string.Equals(h.Archive, prevHelmet, StringComparison.OrdinalIgnoreCase))
			?? helmets.FirstOrDefault();
		SelectedIasBaseArmor = bodies.FirstOrDefault(b => string.Equals(b.Archive, prevBody, StringComparison.OrdinalIgnoreCase))
			?? bodies.FirstOrDefault();
		if (iasSyncMatchingHelmet)
			SyncIasHelmetToSelectedArmor();
	}

	public void AppendLog(string message)
	{
		var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
		LogText = string.IsNullOrEmpty(LogText) ? line : LogText + Environment.NewLine + line;
		StatusMessage = message;
	}

	private static readonly Regex ArmorCodeRegex = new(@"^[A-Za-z]{1,4}-\d{1,4}[A-Za-z]?", RegexOptions.Compiled);

	private static string NormalizeItemName(string? name) =>
		string.IsNullOrWhiteSpace(name)
			? ""
			: Regex.Replace(name.Trim(), @"\s+", " ").ToLowerInvariant();

	private static string? ExtractArmorCode(string? name)
	{
		if (string.IsNullOrWhiteSpace(name)) return null;
		var m = ArmorCodeRegex.Match(name.Trim());
		return m.Success ? m.Value.ToUpperInvariant() : null;
	}

	private static int CommonPrefixLength(string a, string b)
	{
		var len = Math.Min(a.Length, b.Length);
		var i = 0;
		while (i < len && char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[i]))
			i++;
		return i;
	}

	private void SyncHelmetToSelectedArmor()
	{
		if (selectedArmor is null || allHelmets.Count == 0)
		{
			HelmetSyncHint = "";
			IsHelmetSyncWarning = false;
			return;
		}

		var armorNorm = NormalizeItemName(selectedArmor.Name);
		var armorCode = ExtractArmorCode(selectedArmor.Name);
		var armorSetId = selectedArmor.RawRecord.SetId;
		var armorDlcId = selectedArmor.RawRecord.DlcId;

		ArmorTargetSummary? matched = null;

		// 1. 同 SetId 且名称完全一致（优先区分同 SetId 下的多套变体，如多款 B-01）
		if (armorSetId != 0 && !string.IsNullOrEmpty(armorNorm))
		{
			matched = allHelmets.FirstOrDefault(h =>
				h.RawRecord.SetId == armorSetId &&
				NormalizeItemName(h.Name) == armorNorm);
		}

		// 2. 名称完全一致（忽略空格/大小写）
		if (matched is null && !string.IsNullOrEmpty(armorNorm))
		{
			matched = allHelmets.FirstOrDefault(h => NormalizeItemName(h.Name) == armorNorm);
		}

		// 3. 型号代号精确匹配（如 DP-40 / B-01 / FS-05 / PH-9，不依赖空格）
		if (matched is null && !string.IsNullOrEmpty(armorCode))
		{
			var codeMatches = allHelmets
				.Where(h => string.Equals(ExtractArmorCode(h.Name), armorCode, StringComparison.OrdinalIgnoreCase))
				.OrderByDescending(h => armorSetId != 0 && h.RawRecord.SetId == armorSetId ? 1 : 0)
				.ThenByDescending(h => h.RawRecord.DlcId == armorDlcId ? 1 : 0)
				.ThenByDescending(h => CommonPrefixLength(h.Name, selectedArmor.Name))
				.ToList();
			matched = codeMatches.FirstOrDefault();
		}

		// 4. 兜底按同 SetId（多候选时优先同 DlcId + 名称最接近）
		if (matched is null && armorSetId != 0)
		{
			matched = allHelmets
				.Where(h => h.RawRecord.SetId == armorSetId)
				.OrderByDescending(h => h.RawRecord.DlcId == armorDlcId ? 1 : 0)
				.ThenByDescending(h => CommonPrefixLength(h.Name, selectedArmor.Name))
				.FirstOrDefault();
		}

		if (matched is null)
		{
			SelectedHelmet = null;
			helmetSearchText = "";
			OnPropertyChanged(nameof(HelmetSearchText));
			HelmetSyncHint = "未找到官方同套装头盔，可取消勾选后手动联想选择";
			IsHelmetSyncWarning = true;
			return;
		}

		if (!FilteredHelmets.Contains(matched))
		{
			helmetSearchText = "";
			OnPropertyChanged(nameof(HelmetSearchText));
			ApplyHelmetFilter();
		}

		SelectedHelmet = matched;
		HelmetSyncHint = $"已匹配同套装头盔：{matched.Name}";
		IsHelmetSyncWarning = false;
	}

	private static string NormalizeSearchText(string? value) =>
		string.IsNullOrEmpty(value)
			? ""
			: value
				.Replace('‐', '-')
				.Replace('‑', '-')
				.Replace('‒', '-')
				.Replace('–', '-')
				.Replace('—', '-')
				.Replace('−', '-');

	private static int ScoreSearchMatch(ArmorTargetSummary item, string query)
	{
		if (string.IsNullOrEmpty(query))
			return 0;

		var normQuery = NormalizeSearchText(query);
		var name = NormalizeSearchText(item.Name);
		if (name.StartsWith(normQuery, StringComparison.OrdinalIgnoreCase))
			return 0;

		var tokens = name.Split([' ', '-', '_', '·', '(', ')', '（', '）', '“', '”'], StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Any(t => t.StartsWith(normQuery, StringComparison.OrdinalIgnoreCase)))
			return 1;

		if (name.Contains(normQuery, StringComparison.OrdinalIgnoreCase))
			return 2;

		if (item.KitId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
			return 3;

		return -1;
	}

	private static void ApplyRankedFilter(List<ArmorTargetSummary> source, ObservableCollection<ArmorTargetSummary> target, string rawQuery)
	{
		target.Clear();
		var query = (rawQuery ?? "").Trim();
		if (string.IsNullOrEmpty(query))
		{
			foreach (var item in source)
				target.Add(item);
			return;
		}

		var ranked = source
			.Select(item => (Item: item, Score: ScoreSearchMatch(item, query)))
			.Where(x => x.Score >= 0)
			.OrderBy(x => x.Score)
			.ThenBy(x => x.Item.Name, StringComparer.OrdinalIgnoreCase);

		foreach (var entry in ranked)
			target.Add(entry.Item);
	}

	private void ApplyArmorFilter() => ApplyRankedFilter(allArmors, FilteredArmors, armorSearchText);

	private void ApplyHelmetFilter() => ApplyRankedFilter(allHelmets, FilteredHelmets, helmetSearchText);

	private static int ScoreIasSearchMatch(IasBaseArchiveOption item, string query)
	{
		if (string.IsNullOrEmpty(query))
			return 0;

		var normQuery = NormalizeSearchText(query);
		var name = NormalizeSearchText(item.Name);
		if (name.StartsWith(normQuery, StringComparison.OrdinalIgnoreCase))
			return 0;

		var tokens = name.Split([' ', '-', '_', '·', '(', ')', '（', '）', '“', '”'], StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Any(t => t.StartsWith(normQuery, StringComparison.OrdinalIgnoreCase)))
			return 1;

		if (name.Contains(normQuery, StringComparison.OrdinalIgnoreCase))
			return 2;

		if (item.Archive.Contains(query, StringComparison.OrdinalIgnoreCase))
			return 3;

		return -1;
	}

	private static void ApplyIasRankedFilter(ObservableCollection<IasBaseArchiveOption> source, ObservableCollection<IasBaseArchiveOption> target, string rawQuery)
	{
		target.Clear();
		var query = (rawQuery ?? "").Trim();
		if (string.IsNullOrEmpty(query))
		{
			foreach (var item in source)
				target.Add(item);
			return;
		}

		var ranked = source
			.Select((item, idx) => (Item: item, Score: ScoreIasSearchMatch(item, query), Index: idx))
			.Where(x => x.Score >= 0)
			.OrderBy(x => x.Score)
			.ThenBy(x => x.Index);

		foreach (var entry in ranked)
			target.Add(entry.Item);
	}

	private void ApplyIasArmorFilter() => ApplyIasRankedFilter(IasBaseArmors, FilteredIasBaseArmors, iasArmorSearchText);

	private void ApplyIasHelmetFilter() => ApplyIasRankedFilter(IasBaseHelmets, FilteredIasBaseHelmets, iasHelmetSearchText);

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
}
