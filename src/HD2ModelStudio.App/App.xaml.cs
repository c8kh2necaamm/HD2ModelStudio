using System.Windows;
using HD2ModelStudio.Core;

namespace HD2ModelStudio.App;

public partial class App : Application
{
	protected override void OnStartup(StartupEventArgs e)
	{
		base.OnStartup(e);

		var settings = StudioSettings.Load();
		PortablePaths.Initialize(settings.AllowSystemPythonFallback);

		if (!PortablePaths.IsAppRootWritable())
		{
			MessageBox.Show(
				$"当前程序目录不可写：{PortablePaths.AppRoot}\n\n" +
				"HD2 Model Studio 采用便携式目录结构，请将程序文件夹移动到非系统受保护目录（例如 D:\\Tools\\HD2ModelStudio）后再运行。",
				"目录权限提示 - HD2 Model Studio",
				MessageBoxButton.OK,
				MessageBoxImage.Warning);
		}

		var mainWindow = new MainWindow(settings);
		MainWindow = mainWindow;
		mainWindow.Show();
	}

	protected override void OnExit(ExitEventArgs e)
	{
		PortablePaths.CleanupTempDirectory();
		base.OnExit(e);
	}
}
