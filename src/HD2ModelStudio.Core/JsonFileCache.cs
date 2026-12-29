using System.Text.Json;

namespace HD2ModelStudio.Core;

/// <summary>
/// 便携目录 data\cache\ 下的轻量 JSON 缓存读写助手，统一容错逻辑。
/// </summary>
internal static class JsonFileCache
{
	public static async Task<T?> ReadAsync<T>(string filePath, CancellationToken ct = default) where T : class
	{
		if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
			return null;
		try
		{
			var json = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
			return JsonSerializer.Deserialize<T>(json);
		}
		catch
		{
			return null;
		}
	}

	public static async Task WriteAsync<T>(string filePath, T value, CancellationToken ct = default)
	{
		if (string.IsNullOrWhiteSpace(filePath))
			return;
		try
		{
			var dir = Path.GetDirectoryName(filePath);
			if (!string.IsNullOrWhiteSpace(dir))
				Directory.CreateDirectory(dir);
			var json = JsonSerializer.Serialize(value);
			await File.WriteAllTextAsync(filePath, json, ct).ConfigureAwait(false);
		}
		catch
		{
			// 缓存写入失败不影响主流程
		}
	}
}
