using System.ComponentModel;
using System.Runtime.CompilerServices;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2ModelStudio.Core;

public enum BatchExportMode
{
	OrdinaryMod,
	IasMod,
}

public enum BatchJobStatus
{
	Pending,
	Running,
	Succeeded,
	Failed,
	Skipped,
}

public sealed class BatchJobItem : INotifyPropertyChanged
{
	private BatchJobStatus status = BatchJobStatus.Pending;
	private string statusDetail = "等待中";
	private string modName;
	private string? outputArtifactPath;

	public BatchJobItem(string sourcePath, string? modelStem = null)
	{
		SourcePath = Path.GetFullPath(sourcePath);
		ModelStem = string.IsNullOrWhiteSpace(modelStem) ? null : modelStem;
		SourceFormat = Directory.Exists(SourcePath) ? "GMod 散装" : SourceAssetArchive.DescribeSourceFormat(SourcePath);
		modName = ModelStem is not null
			? Path.GetFileNameWithoutExtension(ModelStem)
			: OrdinaryModExportService.GetOriginalSourceName(SourcePath);
	}

	public string SourcePath { get; }
	public string? ModelStem { get; }
	public string SourceFormat { get; }

	public string ModName
	{
		get => modName;
		set => SetField(ref modName, value);
	}

	public BatchJobStatus Status
	{
		get => status;
		set
		{
			if (SetField(ref status, value))
				OnPropertyChanged(nameof(StatusLabel));
		}
	}

	public string StatusLabel => Status switch
	{
		BatchJobStatus.Pending => "等待",
		BatchJobStatus.Running => "处理中",
		BatchJobStatus.Succeeded => "成功",
		BatchJobStatus.Failed => "失败",
		BatchJobStatus.Skipped => "已跳过",
		_ => "",
	};

	public string StatusDetail
	{
		get => statusDetail;
		set => SetField(ref statusDetail, value);
	}

	public string? OutputArtifactPath
	{
		get => outputArtifactPath;
		set => SetField(ref outputArtifactPath, value);
	}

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

public sealed record BatchExportRequest(
	BatchExportMode Mode,
	string OutputDirectory,
	ArmorTargetSummary? TargetArmor,
	ArmorTargetSummary? TargetHelmet,
	bool PackageAsZip,
	IasRigGender IasRigGender,
	bool IasWithPhysics,
	bool IasAutoPhysics,
	IReadOnlyList<string> ExtraMaterialVpks,
	StudioSettings Settings,
	string? IasBodyArchive = null,
	string? IasHelmetArchive = null,
	bool DisableEyeDilation = false,
	bool ForceOpaqueEyeMaterials = false,
	bool OrdinaryMergeHeadIntoBody = false,
	bool IasRotateBases = true,
	bool IasSyncMatchingHelmet = true,
	IReadOnlyList<IasBaseArchiveOption>? IasAvailableBodies = null,
	IReadOnlyList<IasBaseArchiveOption>? IasAvailableHelmets = null,
	double HeadScale = 8.0 / 7.0,
	double IrisScale = 1.0,
	Action<SessionExportRecord>? OnExported = null);

public sealed record BatchExportSummary(int Total, int Succeeded, int Failed, int Skipped);

/// <summary>
/// 批量模型扫描与顺序转换导出服务（单条失败自动隔离，支持取消与仅重试失败项）。
/// </summary>
public sealed class BatchExportService
{
	private readonly OrdinaryModExportService ordinaryService = new();
	private readonly IasModExportService iasService = new();

	public static IReadOnlyList<string> ScanDirectoryForModels(string directory)
	{
		if (!Directory.Exists(directory))
			return [];

		var found = new List<string>();
		if (ModelImportSession.IsSupportedInput(directory))
		{
			found.Add(Path.GetFullPath(directory));
			return found;
		}

		foreach (var subDir in Directory.EnumerateDirectories(directory))
		{
			if (ModelImportSession.IsSupportedInput(subDir))
				found.Add(Path.GetFullPath(subDir));
		}

		foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
		{
			if (SourceAssetArchive.IsSupportedPath(file) || ExternalArchiveStaging.IsExternalArchive(file))
				found.Add(Path.GetFullPath(file));
		}

		return found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	public async Task<BatchExportSummary> RunAsync(
		GameDataWorkspace workspace,
		IReadOnlyList<BatchJobItem> jobs,
		BatchExportRequest request,
		bool failedOnly,
		IProgress<string>? progress = null,
		CancellationToken ct = default)
	{
		Directory.CreateDirectory(request.OutputDirectory);
		var succeeded = 0;
		var failed = 0;
		var skipped = 0;
		int iasRotatedIndex = 0;
		int iasHelmetFallbackIndex = 0;
		bool iasWrappedLogged = false;
		var iasNamedBodies = (request.IasAvailableBodies ?? [])
			.Where(b => !GameDataWorkspace.IsUnnamedPlaceholder(b.Name))
			.ToList();
		if (iasNamedBodies.Count == 0 && request.IasAvailableBodies is { Count: > 0 })
			iasNamedBodies.AddRange(request.IasAvailableBodies);
		var iasNamedHelmets = (request.IasAvailableHelmets ?? [])
			.Where(h => !GameDataWorkspace.IsUnnamedPlaceholder(h.Name))
			.ToList();
		if (iasNamedHelmets.Count == 0 && request.IasAvailableHelmets is { Count: > 0 })
			iasNamedHelmets.AddRange(request.IasAvailableHelmets);
		int iasStartBodyIdx = 0;
		int iasStartHelmetIdx = 0;
		if (request.Mode == BatchExportMode.IasMod && request.IasRotateBases && iasNamedBodies.Count > 0)
		{
			var idx = iasNamedBodies.FindIndex(b => string.Equals(b.Archive, request.IasBodyArchive, StringComparison.OrdinalIgnoreCase));
			if (idx >= 0)
				iasStartBodyIdx = idx;
			else if (!string.IsNullOrWhiteSpace(request.IasBodyArchive))
				progress?.Report("当前选中的 IAS 底子为无名占位条目，批量自动轮换已从第一件正式护甲开始。");
			if (iasNamedHelmets.Count > 0)
			{
				var hidx = iasNamedHelmets.FindIndex(h => string.Equals(h.Archive, request.IasHelmetArchive, StringComparison.OrdinalIgnoreCase));
				if (hidx >= 0)
					iasStartHelmetIdx = hidx;
			}
		}

		var targets = failedOnly
			? jobs.Where(j => j.Status == BatchJobStatus.Failed).ToArray()
			: jobs.ToArray();

		for (var i = 0; i < targets.Length; i++)
		{
			ct.ThrowIfCancellationRequested();
			var job = targets[i];
			job.Status = BatchJobStatus.Running;
			job.StatusDetail = $"正在处理 ({i + 1}/{targets.Length})...";
			progress?.Report($"[批量 {i + 1}/{targets.Length}] 开始转换：{job.ModName}");

			try
			{
				if (request.Mode == BatchExportMode.OrdinaryMod)
				{
					var options = new OrdinaryModExportOptions(
						job.SourcePath,
						request.OutputDirectory,
						job.ModName,
						ModelStem: job.ModelStem,
						request.TargetArmor,
						request.TargetHelmet,
						request.ExtraMaterialVpks,
						request.PackageAsZip,
						request.Settings.CustomTexconvPath,
						request.Settings.CustomAqSdkDirectory,
						request.DisableEyeDilation,
						request.ForceOpaqueEyeMaterials,
						request.OrdinaryMergeHeadIntoBody,
						request.HeadScale,
						request.IrisScale,
						request.Settings.TextureEncodingDevice);

					var res = await ordinaryService.ExportAsync(workspace, options, progress, ct).ConfigureAwait(false);
					if (res.Success)
					{
						job.Status = BatchJobStatus.Succeeded;
						job.OutputArtifactPath = res.ZipPath ?? res.OutputPath;
						job.StatusDetail = $"成功（替换:{res.UnitCount}, 隐藏:{res.HiddenUnitCount}, 材质:{res.MaterialCount}）";
						succeeded++;
						request.OnExported?.Invoke(new SessionExportRecord(
							BatchExportMode.OrdinaryMod,
							job.SourcePath,
							null,
							request.ExtraMaterialVpks,
							request.OutputDirectory,
							job.OutputArtifactPath,
							job.ModName,
							request.PackageAsZip,
							request.TargetArmor?.DisplayLabel ?? "默认",
							request.TargetArmor,
							request.TargetHelmet,
							false,
							request.OrdinaryMergeHeadIntoBody,
							null,
							null,
							request.IasRigGender,
							false,
							false,
							request.DisableEyeDilation,
							request.ForceOpaqueEyeMaterials,
							request.HeadScale,
							request.IrisScale));
					}
					else
					{
						job.Status = BatchJobStatus.Failed;
						job.StatusDetail = res.Errors.FirstOrDefault() ?? "导出失败";
						failed++;
					}
				}
				else
				{
					var bodyArchive = request.IasBodyArchive;
					var helmetArchive = request.IasHelmetArchive;
					var bodyName = iasNamedBodies.FirstOrDefault(b => string.Equals(b.Archive, bodyArchive, StringComparison.OrdinalIgnoreCase))?.Name;
					var helmetName = iasNamedHelmets.FirstOrDefault(h => string.Equals(h.Archive, helmetArchive, StringComparison.OrdinalIgnoreCase))?.Name;
					string? usedBaseTag = null;
					if (request.IasRotateBases && iasNamedBodies.Count > 0)
					{
						if (!iasWrappedLogged && iasRotatedIndex >= iasNamedBodies.Count)
						{
							iasWrappedLogged = true;
							progress?.Report("可用正式底子数量不足，已从头循环复用。");
						}
						var pickedBody = iasNamedBodies[(iasStartBodyIdx + iasRotatedIndex) % iasNamedBodies.Count];
						iasRotatedIndex++;
						bodyArchive = pickedBody.Archive;
						bodyName = pickedBody.Name;
						IasBaseArchiveOption? pickedHelmet = null;
						if (request.IasSyncMatchingHelmet && iasNamedHelmets.Count > 0)
							pickedHelmet = IasModExportService.FindMatchingIasHelmet(pickedBody, iasNamedHelmets);
						if (pickedHelmet is null && iasNamedHelmets.Count > 0)
						{
							pickedHelmet = iasNamedHelmets[(iasStartHelmetIdx + iasHelmetFallbackIndex) % iasNamedHelmets.Count];
							iasHelmetFallbackIndex++;
						}
						helmetArchive = pickedHelmet?.Archive ?? helmetArchive;
						helmetName = pickedHelmet?.Name ?? helmetName;
						var bName = string.IsNullOrWhiteSpace(pickedBody.Name) ? pickedBody.Archive : pickedBody.Name;
						var hName = pickedHelmet is null ? (helmetArchive ?? "默认") : (string.IsNullOrWhiteSpace(pickedHelmet.Name) ? pickedHelmet.Archive : pickedHelmet.Name);
						usedBaseTag = $"底子: {bName} / {hName}";
						progress?.Report($"[{job.ModName}] 分配 IAS 底子：{bName} / {hName}");
					}

					var options = new IasModExportOptions(
						job.SourcePath,
						request.OutputDirectory,
						workspace.GameDataDirectory,
						job.ModName,
						ModelStem: job.ModelStem,
						request.IasRigGender,
						request.IasWithPhysics,
						request.IasAutoPhysics,
						request.ExtraMaterialVpks,
						request.Settings.CustomGeneratorDirectory,
						request.Settings.CustomAqSdkDirectory,
						request.Settings.CustomTexconvPath,
						bodyArchive,
						helmetArchive,
						request.DisableEyeDilation,
						request.ForceOpaqueEyeMaterials,
						request.HeadScale,
						request.IrisScale,
						request.Settings.TextureEncodingDevice,
						bodyName,
						helmetName);

					var res = await iasService.ExportAsync(options, progress, ct).ConfigureAwait(false);
					if (res.IsSuccess)
					{
						job.Status = BatchJobStatus.Succeeded;
						job.OutputArtifactPath = res.SinglePatchZip ?? Path.GetDirectoryName(res.MainModZip) ?? res.MainModZip;
						var baseInfo = usedBaseTag is null ? "" : $"，{usedBaseTag}";
						job.StatusDetail = res.UsedSinglePatchMode
							? $"IAS 2.0 单包成功 (.zip){baseInfo}"
							: $"IAS 双包成功（未启用单包转换器）{baseInfo}";
						succeeded++;
						var bLabel = usedBaseTag ?? (bodyArchive ?? "默认");
						request.OnExported?.Invoke(new SessionExportRecord(
							BatchExportMode.IasMod,
							job.SourcePath,
							null,
							request.ExtraMaterialVpks,
							request.OutputDirectory,
							job.OutputArtifactPath ?? request.OutputDirectory,
							job.ModName,
							true,
							bLabel.Replace("底子: ", ""),
							null,
							null,
							request.IasSyncMatchingHelmet,
							false,
							bodyArchive,
							helmetArchive,
							request.IasRigGender,
							request.IasWithPhysics,
							request.IasAutoPhysics,
							request.DisableEyeDilation,
							request.ForceOpaqueEyeMaterials,
							request.HeadScale,
							request.IrisScale));
					}
					else
					{
						job.Status = BatchJobStatus.Failed;
						job.StatusDetail = res.Errors.FirstOrDefault() ?? "IAS 打包失败";
						failed++;
					}
				}
			}
			catch (OperationCanceledException)
			{
				job.Status = BatchJobStatus.Skipped;
				job.StatusDetail = "已取消";
				skipped++;
				throw;
			}
			catch (Exception ex)
			{
				job.Status = BatchJobStatus.Failed;
				job.StatusDetail = ex.Message;
				failed++;
			}
		}

		progress?.Report($"批量导出完成：成功 {succeeded}，失败 {failed}，跳过 {skipped}。");
		return new BatchExportSummary(targets.Length, succeeded, failed, skipped);
	}
}
