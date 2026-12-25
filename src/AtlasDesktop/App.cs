using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace AtlasDesktop;

public class App : Application
{
	private bool _snapshotStarted;

	private bool _contentLoaded;

	public static int StartupChapter { get; private set; } = 1;


	public static int StartupTask { get; private set; }

	protected override void OnStartup(StartupEventArgs e)
	{
		base.OnStartup(e);
		int num = Array.FindIndex(e.Args, (string arg) => string.Equals(arg, "--chapter", StringComparison.OrdinalIgnoreCase));
		if (num >= 0 && num + 1 < e.Args.Length && int.TryParse(e.Args[num + 1], out var result))
		{
			StartupChapter = Math.Clamp(result, 1, 6);
		}
		int num2 = Array.FindIndex(e.Args, (string arg) => string.Equals(arg, "--task", StringComparison.OrdinalIgnoreCase));
		if (num2 >= 0 && num2 + 1 < e.Args.Length && int.TryParse(e.Args[num2 + 1], out var result2) && result2 > 0)
		{
			StartupTask = result2;
		}
		int num3 = Array.FindIndex(e.Args, (string arg) => string.Equals(arg, "--campaign-snapshot", StringComparison.OrdinalIgnoreCase));
		if (num3 >= 0 && num3 + 1 < e.Args.Length)
		{
			CampaignWindow campaignWindow = new CampaignWindow();
			ApplySnapshotSize(campaignWindow, e.Args);
			campaignWindow.SetInitialCompactView(!string.Equals(GetArgumentValue(e.Args, "--compact-view"), "map", StringComparison.OrdinalIgnoreCase));
			base.MainWindow = campaignWindow;
			ShowSnapshot(campaignWindow, e.Args[num3 + 1], campaignWindow.SaveSnapshot);
			return;
		}
		int num4 = Array.FindIndex(e.Args, (string arg) => string.Equals(arg, "--snapshot", StringComparison.OrdinalIgnoreCase));
		if (num4 >= 0 && num4 + 1 < e.Args.Length)
		{
			MainWindow mainWindow = (MainWindow)(base.MainWindow = new MainWindow());
			ShowSnapshot(mainWindow, e.Args[num4 + 1], mainWindow.SaveSnapshot);
		}
		else
		{
			CampaignWindow campaignWindow2 = (CampaignWindow)(base.MainWindow = new CampaignWindow());
			campaignWindow2.Show();
		}
	}

	private static void ApplySnapshotSize(Window window, string[] args)
	{
		string? argumentValue = GetArgumentValue(args, "--width");
		string argumentValue2 = GetArgumentValue(args, "--height");
		if (double.TryParse(argumentValue, out var result) && result >= window.MinWidth)
		{
			window.Width = result;
		}
		if (double.TryParse(argumentValue2, out var result2) && result2 >= window.MinHeight)
		{
			window.Height = result2;
		}
	}

	private static string? GetArgumentValue(string[] args, string name)
	{
		string name2 = name;
		int num = Array.FindIndex(args, (string arg) => string.Equals(arg, name2, StringComparison.OrdinalIgnoreCase));
		if (num < 0 || num + 1 >= args.Length)
		{
			return null;
		}
		return args[num + 1];
	}

	private void ShowSnapshot(Window window, string requestedPath, Action<string> saveSnapshot)
	{
		Action<string> saveSnapshot2 = saveSnapshot;
		Window window2 = window;
		string snapshotPath = Path.GetFullPath(requestedPath);
		window2.ShowActivated = false;
		window2.ShowInTaskbar = false;
		window2.WindowStartupLocation = WindowStartupLocation.Manual;
		window2.Left = 30.0;
		window2.Top = 30.0;
		window2.ContentRendered += async delegate
		{
			if (_snapshotStarted)
			{
				return;
			}
			_snapshotStarted = true;
			int exitCode = 0;
			try
			{
				await Task.Delay(700);
				string directoryName = Path.GetDirectoryName(snapshotPath);
				if (!string.IsNullOrWhiteSpace(directoryName))
				{
					Directory.CreateDirectory(directoryName);
				}
				saveSnapshot2(snapshotPath);
			}
			catch (Exception ex)
			{
				exitCode = 1;
				File.WriteAllText(snapshotPath + ".error.txt", ex.ToString());
			}
			finally
			{
				window2.Close();
				Shutdown(exitCode);
			}
		};
		window2.Show();
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	public void InitializeComponent()
	{
		if (!_contentLoaded)
		{
			_contentLoaded = true;
			Uri resourceLocator = new Uri("/欣艺流放之路剧情工具;V1.5.6.0;component/app.xaml", UriKind.Relative);
			Application.LoadComponent(this, resourceLocator);
		}
	}

	[STAThread]
	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	public static void Main()
	{
		App app = new App();
		app.InitializeComponent();
		app.Run();
	}
}
