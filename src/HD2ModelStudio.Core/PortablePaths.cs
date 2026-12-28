using System.Diagnostics;
using HD2SourceMigration.IasConversion;

namespace HD2ModelStudio.Core;

/// <summary>
/// 严格便携式目录布局管理。所有配置、缓存、临时文件以及可选的 Python / IAS 运行环境
/// 均约束在程序目录内（不写入注册表或宿主环境变量，不污染主机 Python）。
/// </summary>
public static class PortablePaths
{
	public static string AppRoot => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

	public static string DataRoot => Path.Combine(AppRoot, "data");
	public static string SettingsPath => Path.Combine(DataRoot, "settings.json");
	public static string CacheRoot => Path.Combine(DataRoot, "cache");
	public static string TempRoot => Path.Combine(DataRoot, "temp");
	public static string BackupsRoot => Path.Combine(DataRoot, "backups");
	public static string ExportsRoot => Path.Combine(DataRoot, "exports");
	public static string OrdinaryExportsRoot => Path.Combine(ExportsRoot, "ordinary");
	public static string IasExportsRoot => Path.Combine(ExportsRoot, "ias");
	public static string ResourcesRoot => Path.Combine(DataRoot, "resources");
	public static string IasScriptsRoot => Path.Combine(ResourcesRoot, "ias");
	public static string BoneHashPath => Path.Combine(IasScriptsRoot, "bonehash.txt");
	public static string PhysBoneAssetsRoot => Path.Combine(AppRoot, "assets", "physbone");

	public static string RuntimeRoot => Path.Combine(AppRoot, "runtime");
	public static string PythonRoot => Path.Combine(RuntimeRoot, "python");
	public static string PythonExePath => Path.Combine(PythonRoot, "python.exe");
	public static string IasGeneratorRoot => Path.Combine(RuntimeRoot, "ias", "generator");
	public static string AqSdkRoot => Path.Combine(RuntimeRoot, "ias", "aqsdk");
	public static string ToolsRoot => Path.Combine(RuntimeRoot, "tools");
	public static string TexconvExePath => Path.Combine(ToolsRoot, "texconv.exe");

	/// <summary>
	/// 初始化便携目录并将 vendor 层的 Python 探测路径重定向至本程序目录，
	/// 默认禁止回退到宿主系统 Python。
	/// </summary>
	public static void Initialize(bool allowSystemPythonFallback = false)
	{
		Directory.CreateDirectory(DataRoot);
		Directory.CreateDirectory(CacheRoot);
		Directory.CreateDirectory(TempRoot);
		Directory.CreateDirectory(BackupsRoot);
		Directory.CreateDirectory(RuntimeRoot);

		IasPreviewPython.CustomRoot = PythonRoot;
		IasPreviewPython.AllowSystemFallback = allowSystemPythonFallback;
	}


	/// <summary>清空便携临时目录 data\temp，不影响 data\backups 中的原版回滚备份。</summary>
	public static void CleanupTempDirectory()
	{
		if (!Directory.Exists(TempRoot))
			return;
		foreach (var file in Directory.EnumerateFiles(TempRoot))
		{
			try { File.Delete(file); } catch { }
		}
		foreach (var dir in Directory.EnumerateDirectories(TempRoot))
		{
			try { Directory.Delete(dir, recursive: true); } catch { }
		}
	}

	/// <summary>检查当前程序目录是否可写（若放在 Program Files 等只读目录中会给出提示）。</summary>
	public static bool IsAppRootWritable()
	{
		try
		{
			Directory.CreateDirectory(DataRoot);
			var probe = Path.Combine(DataRoot, $".write-probe-{Guid.NewGuid():N}");
			File.WriteAllText(probe, "ok");
			File.Delete(probe);
			return true;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// 查找可用的 texconv.exe：优先使用便携目录 runtime\tools\texconv.exe，
	/// 其次尝试便携 AQSDK 自带的 deps\texconv.exe。
	/// </summary>
	public static string? ResolveTexconvPath(string? customTexconvPath = null, string? customAqSdkRoot = null)
	{
		var candidates = new[]
		{
			customTexconvPath,
			TexconvExePath,
			Path.Combine(string.IsNullOrWhiteSpace(customAqSdkRoot) ? AqSdkRoot : customAqSdkRoot, "deps", "texconv.exe"),
			Path.Combine(AppRoot, "texconv.exe"),
		};

		foreach (var candidate in candidates)
		{
			if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
				return Path.GetFullPath(candidate);
		}

		return null;
	}

	/// <summary>
	/// 构造隔离的便携 Python 进程启动配置：强制 -I -B，禁用用户 site-packages，
	/// 并将 TMP/TEMP/HOME 限制在程序目录内的 temp 文件夹。
	/// </summary>
	public static ProcessStartInfo CreateIsolatedPythonStartInfo(string pythonExe, params string[] arguments)
	{
		Directory.CreateDirectory(TempRoot);
		var psi = new ProcessStartInfo(pythonExe)
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = TempRoot,
		};

		psi.ArgumentList.Add("-I");
		psi.ArgumentList.Add("-B");
		foreach (var arg in arguments)
			psi.ArgumentList.Add(arg);

		psi.Environment["PYTHONNOUSERSITE"] = "1";
		psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
		psi.Environment["PYTHONUTF8"] = "1";
		psi.Environment["TMP"] = TempRoot;
		psi.Environment["TEMP"] = TempRoot;
		psi.Environment.Remove("PYTHONPATH");
		psi.Environment.Remove("PYTHONHOME");

		return psi;
	}
}
