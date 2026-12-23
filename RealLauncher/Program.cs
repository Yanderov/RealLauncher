using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RealLauncher;

internal static class Program
{
	[STAThread]
	private static void Main()
	{
		using Mutex mutex = new Mutex(false, "Global\\RealLauncherSingleInstance");
		bool ownsMutex;
		try
		{
			ownsMutex = mutex.WaitOne(0);
		}
		catch (AbandonedMutexException)
		{
			ownsMutex = true;
		}
		if (!ownsMutex)
		{
			Process[] processesByName = Process.GetProcessesByName("RealLauncher");
			foreach (Process process in processesByName)
			{
				if (process.MainWindowHandle != IntPtr.Zero)
				{
					ShowWindow(process.MainWindowHandle, 9);
					SetForegroundWindow(process.MainWindowHandle);
				}
			}
			return;
		}
		ApplicationConfiguration.Initialize();
		AppDomain.CurrentDomain.UnhandledException += (object _, UnhandledExceptionEventArgs e) =>
		{
			try
			{
				LauncherForm.LogDebug("UNHANDLED: " + e.ExceptionObject);
			}
			catch
			{
			}
		};
		Application.ThreadException += (object _, ThreadExceptionEventArgs e) =>
		{
			try
			{
				LauncherForm.LogDebug("THREAD EXC: " + e.Exception);
			}
			catch
			{
			}
		};
		string webDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RealLauncher", "web");
		LauncherForm launcher = new LauncherForm(webDir);
		try
		{
			SplashForm splash = new SplashForm();
			try
			{
				launcher.Load += async (object? _, EventArgs _) =>
				{
					Stopwatch sw = Stopwatch.StartNew();
					try
					{
						splash.Show();
						LauncherForm.LogDebug("startup: splash shown");
						string webDir2 = await Task.Run((Func<string>)ExtractWebAssets);
						LauncherForm.LogDebug("startup: assets extracted");
						await launcher.InitializeAsync(webDir2);
						LauncherForm.LogDebug("startup: navigation completed");
						long elapsedMilliseconds = sw.ElapsedMilliseconds;
						if (elapsedMilliseconds < 650)
						{
							await Task.Delay((int)(650 - elapsedMilliseconds));
						}
						await FadeOpacity(splash, 1.0, 0.0, 150);
						splash.Close();
						launcher.Opacity = 0.0;
						launcher.Show();
						LauncherForm.LogDebug("startup: launcher shown");
						await FadeOpacity(launcher, 0.0, 1.0, 180);
						launcher.Opacity = 1.0;
					}
					catch (Exception ex)
					{
						LauncherForm.LogDebug("startup failed: " + ex);
						try
						{
							splash.Close();
						}
						catch
						{
						}
						try
						{
							launcher.Show();
						}
						catch
						{
						}
					}
				};
				Application.Run(launcher);
				mutex.ReleaseMutex();
			}
			finally
			{
				if (splash != null)
				{
					((IDisposable)splash).Dispose();
				}
			}
		}
		finally
		{
			if (launcher != null)
			{
				((IDisposable)launcher).Dispose();
			}
		}
	}

	private static async Task FadeOpacity(Form form, double from, double to, int ms)
	{
		Stopwatch sw = Stopwatch.StartNew();
		form.Opacity = from;
		while (sw.ElapsedMilliseconds < ms)
		{
			double num = (double)sw.ElapsedMilliseconds / (double)ms;
			form.Opacity = from + (to - from) * num;
			await Task.Delay(16);
		}
		form.Opacity = to;
	}

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(nint hWnd, int nCmdShow);

	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(nint hWnd);

	private static string ExtractWebAssets()
	{
		string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RealLauncher", "web");
		Assembly executingAssembly = Assembly.GetExecutingAssembly();
		// Собираем список (ресурс -> целевой файл) один раз.
		var entries = new System.Collections.Generic.List<(string Resource, string Path)>();
		foreach (string resourceName in executingAssembly.GetManifestResourceNames())
		{
			if (!resourceName.StartsWith("web__", StringComparison.Ordinal))
			{
				continue;
			}
			string relative = resourceName.Substring("web__".Length).Replace('\\', '/');
			entries.Add((resourceName, Path.Combine(text, relative.Replace('/', Path.DirectorySeparatorChar))));
		}
		// Оптимизация: если всё уже распаковано и размеры совпадают - выходим сразу.
		// Раньше каждый запуск сносил папку и переписывал ~5 МБ ассетов с диска.
		bool upToDate = entries.Count > 0;
		foreach (var (resource, path) in entries)
		{
			using Stream probe = executingAssembly.GetManifestResourceStream(resource);
			FileInfo info = new FileInfo(path);
			if (probe == null || !info.Exists || info.Length != probe.Length)
			{
				upToDate = false;
				break;
			}
		}
		if (upToDate)
		{
			return text;
		}
		if (Directory.Exists(text))
		{
			Directory.Delete(text, recursive: true);
		}
		Directory.CreateDirectory(text);
		var createdDirs = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { text };
		foreach (var (resource, path) in entries)
		{
			string? dir = Path.GetDirectoryName(path);
			if (dir != null && createdDirs.Add(dir))
			{
				Directory.CreateDirectory(dir);
			}
			using Stream stream = executingAssembly.GetManifestResourceStream(resource);
			using FileStream destination = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: false);
			stream.CopyTo(destination);
		}
		return text;
	}
}
