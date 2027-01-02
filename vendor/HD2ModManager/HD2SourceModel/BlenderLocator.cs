using System.Diagnostics;

namespace HD2SourceModel;

public static class BlenderLocator
{
    internal static string Home => Path.Combine(AppContext.BaseDirectory, "data", "blender");
    public static string? ConfiguredPath { get; set; }
    public static Func<IEnumerable<string>>? SteamLibraries { get; set; }
    public static Func<string?, string?>? PickExecutable { get; set; }

    public enum Source { EnvironmentVariable, Saved, Detected, Missing }

    public static (string? Path, Source Origin) Inspect()
    {
        if (IsCompatible(ConfiguredPath)) return (ConfiguredPath, Source.Saved);
        var found = Candidates().Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(IsCompatible);
        return (found, found == null ? Source.Missing : Source.Detected);
    }

    public static void Save(string path)
    {
        if (!IsCompatible(path))
            throw new FileNotFoundException("请选择 Blender 5.3 的 blender.exe。");
        ConfiguredPath = path;
    }

    public static string Resolve()
    {
        var (path, origin) = Inspect();
        if (origin is Source.EnvironmentVariable or Source.Saved) return path!;
        if (PickExecutable is { } pick)
        {
            var selected = pick(path) ?? throw new OperationCanceledException("已取消 Blender 设置。");
            Save(selected);
            return selected;
        }
        if (path == null)
            throw new FileNotFoundException("未找到 Blender 5.3，请在右上角「依赖管理」第 5 项选择 Blender 5.3 安装目录。");
        return path;
    }

    public static bool IsCompatible(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
        if (!OperatingSystem.IsWindows()) return Path.GetFileName(path) == "blender";
        if (!Path.GetFileName(path).Equals("blender.exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return v.ProductName == "Blender" && v.FileMajorPart == 5 && v.FileMinorPart == 3;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static IEnumerable<string> Candidates()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        foreach (var root in SteamLibraries?.Invoke() ?? [])
            yield return Path.Combine(root, "steamapps", "common", "Blender", "blender.exe");
        var roots = new List<string>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
            foreach (string folder in new[] { "Program Files", "ProgramData", "Apps", "Programs", "" })
                roots.Add(Path.Combine(drive.Name, folder));
        foreach (var root in roots)
            foreach (string folder in new[] { @"Blender Foundation\Blender 5.3", "Blender 5.3", "Blender" })
                yield return Path.Combine(root, folder, "blender.exe");
    }
}
