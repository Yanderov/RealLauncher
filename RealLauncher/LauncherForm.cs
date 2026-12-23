using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RealLauncher;

internal sealed class LauncherForm : Form
{
	private sealed record DlFile(string Url, string Rel, long Size, string? Sha1, string? Sha256, string Kind);

	private const string GameRoot = "C:\\RealClient";

	private static readonly HttpClient Http = CreateHttpClient();

	// --- Буферизованное логирование -------------------------------------
	// Раньше каждый LogDebug делал File.AppendAllText (открытие файла +
	// запись + закрытие на каждый вызов, в т.ч. с UI-потока при drag-событиях).
	// Теперь писатели держатся открытыми с буфером 8 КБ и сбрасываются
	// пачкой (каждые 20 строк или по таймеру), пути считаются один раз.
	private static readonly string LocalAppDataDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

	private static readonly string DebugLogPath = Path.Combine(LocalAppDataDir, "RealLauncher", "debug.log");

	private static readonly object _logLock = new object();

	private static StreamWriter? _debugWriter;

	private static StreamWriter? _gameWriter;

	private static string? _gameWriterPath;

	private static int _debugPending;

	private static int _gamePending;

	private static long _lastLogFlushTicks;

	private static readonly JsonSerializerOptions ProgressJsonOptions = new JsonSerializerOptions();

	// Троттлинг пересоздания скруглённого Region при ресайзе окна.
	private readonly System.Windows.Forms.Timer _regionTimer = new System.Windows.Forms.Timer { Interval = 40 };

	private Size _regionSize;

	private int _regionDpi = -1;

	private readonly WebView2 _webView = new WebView2();

	private CoreWebView2? _core;

	private bool _dragging;

	private Point _dragFormStart;

	private Point _cursorStart;

	private bool _downloading;

	private Process? _gameProcess;

	private readonly TaskCompletionSource _ready = new TaskCompletionSource();

	private const int HotkeyId = 1;

	private const int HotkeyIdFolder = 2;

	private const int WM_HOTKEY = 786;

	private const int WM_DPICHANGED = 736;

	private static HttpClient CreateHttpClient()
	{
		// Переиспользование соединений пула + прозрачная распаковка CDN-ответов:
		// тысячи asset-объектов Mojang идут с одних хостов, без этого каждый
		// запрос платил лишние TLS/handshake и качал сжатый... вернее несжатый трафик.
		SocketsHttpHandler handler = new SocketsHttpHandler
		{
			AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
			PooledConnectionLifetime = TimeSpan.FromMinutes(10.0),
			MaxConnectionsPerServer = 16
		};
		HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
		httpClient.Timeout = TimeSpan.FromMinutes(10L);
		httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RealClient-Launcher/1.0");
		return httpClient;
	}

	private static StreamWriter OpenLogWriter(string path)
	{
		string? dir = Path.GetDirectoryName(path);
		if (!string.IsNullOrEmpty(dir))
		{
			Directory.CreateDirectory(dir);
		}
		FileStream stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 8192, useAsync: false);
		return new StreamWriter(stream) { AutoFlush = false };
	}

	private static void FlushLogsLocked(bool force)
	{
		long now = DateTime.UtcNow.Ticks;
		// Пачечный сброс: не чаще раза в 500 мс, если только не попросили принудительно.
		if (!force && now - Interlocked.Read(ref _lastLogFlushTicks) < TimeSpan.FromMilliseconds(500.0).Ticks)
		{
			return;
		}
		_debugWriter?.Flush();
		_gameWriter?.Flush();
		_debugPending = 0;
		_gamePending = 0;
		Interlocked.Exchange(ref _lastLogFlushTicks, now);
	}

	internal static void FlushLogs()
	{
		try
		{
			lock (_logLock)
			{
				FlushLogsLocked(force: true);
			}
		}
		catch
		{
		}
	}

	public LauncherForm(string webDir)
	{
		Text = "RealClient";
		Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
		FormBorderStyle = FormBorderStyle.None;
		ClientSize = new Size(800, 480);
		StartPosition = FormStartPosition.CenterScreen;
		BackColor = Color.FromArgb(8, 8, 8);
		_webView.Dock = DockStyle.Fill;
		_webView.DefaultBackgroundColor = Color.FromArgb(8, 8, 8);
		Controls.Add(_webView);
		Visible = false;
		_regionTimer.Tick += (object? _, EventArgs _) =>
		{
			_regionTimer.Stop();
			ApplyRoundedRegion();
		};
		ApplyRoundedRegion();
		SizeChanged += (object? _, EventArgs _) =>
		{
			// Дебаунс: при драге окна SizeChanged летит десятками в секунду,
			// а Region (GDI) нужен только финальный.
			_regionTimer.Stop();
			_regionTimer.Start();
		};
		RegisterHotKey(Handle, 1, 0u, 120u);
		RegisterHotKey(Handle, 2, 0u, 119u);
	}

	private void ApplyRoundedRegion()
	{
		try
		{
			// Не пересоздаём GDI-Region, если размер и DPI не изменились.
			if (ClientSize == _regionSize && DeviceDpi == _regionDpi)
			{
				return;
			}
			_regionSize = ClientSize;
			_regionDpi = DeviceDpi;
			Region? region = Region;
			Region = CreateRoundedRegion(ClientSize, DeviceDpi);
			region?.Dispose();
		}
		catch
		{
		}
	}

	internal static Region CreateRoundedRegion(Size size, int dpi)
	{
		int r = (int)Math.Round(12.0 * (double)dpi / 96.0);
		using GraphicsPath path = RoundedRectPath(new Rectangle(0, 0, size.Width, size.Height), r);
		return new Region(path);
	}

	private static GraphicsPath RoundedRectPath(Rectangle b, int r)
	{
		r = Math.Min(r, Math.Min(b.Width, b.Height) / 2);
		int num = r * 2;
		GraphicsPath graphicsPath = new GraphicsPath();
		graphicsPath.AddArc(b.X, b.Y, num, num, 180f, 90f);
		graphicsPath.AddArc(b.Right - num, b.Y, num, num, 270f, 90f);
		graphicsPath.AddArc(b.Right - num, b.Bottom - num, num, num, 0f, 90f);
		graphicsPath.AddArc(b.X, b.Bottom - num, num, num, 90f, 90f);
		graphicsPath.CloseFigure();
		return graphicsPath;
	}

	private void OpenGameFolder()
	{
		try
		{
			Directory.CreateDirectory("C:\\RealClient");
			Process.Start(new ProcessStartInfo("explorer.exe", "C:\\RealClient")
			{
				UseShellExecute = true
			});
			LogDebug("opened folder C:\\RealClient");
		}
		catch (Exception ex)
		{
			LogDebug("open folder failed: " + ex.Message);
		}
	}

	[DllImport("user32.dll")]
	private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

	[DllImport("user32.dll")]
	private static extern bool UnregisterHotKey(nint hWnd, int id);

	protected override void WndProc(ref Message m)
	{
		if (m.Msg == 736)
		{
			base.WndProc(ref m);
			BeginInvoke(ApplyRoundedRegion);
		}
		else if (m.Msg == 786 && ((IntPtr)m.WParam).ToInt32() == 1)
		{
			_core?.ExecuteScriptAsync("document.querySelector('._contentButtonStart_10but_49')?.click()");
		}
		else if (m.Msg == 786 && ((IntPtr)m.WParam).ToInt32() == 2)
		{
			OpenGameFolder();
		}
		else
		{
			base.WndProc(ref m);
		}
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			try
			{
				_regionTimer.Stop();
				_regionTimer.Dispose();
				UnregisterHotKey(Handle, 1);
				UnregisterHotKey(Handle, 2);
			}
			catch
			{
			}
			FlushLogs();
		}
		base.Dispose(disposing);
	}

	public async Task InitializeAsync(string webDir)
	{
		string userDataFolder = Path.Combine(LocalAppDataDir, "RealLauncher", "WebView2");
		CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
		await _webView.EnsureCoreWebView2Async(environment);
		CoreWebView2 core = _webView.CoreWebView2;
		_core = core;
		core.Settings.AreDefaultContextMenusEnabled = false;
		core.Settings.IsStatusBarEnabled = false;
		core.SetVirtualHostNameToFolderMapping("launcher.local", webDir, CoreWebView2HostResourceAccessKind.Allow);
		core.WebMessageReceived += OnWebMessage;
		core.DownloadStarting += OnDownloadStarting;
		core.NavigationCompleted += async (object? _, CoreWebView2NavigationCompletedEventArgs _) =>
		{
			_ready.TrySetResult();
			await LogPageMetrics(core, "completed");
		};
		await core.AddScriptToExecuteOnDocumentCreatedAsync("try{history.replaceState(null,'','/');}catch(e){}window.addEventListener('error',e=>{try{window.chrome.webview.postMessage(JSON.stringify({action:'PAGE_LOG',level:'error',text:String(e.message||'')+' @'+(e.lineno||'')+':'+(e.colno||'')}))}catch(_){}});const __ce=console.error.bind(console);console.error=(...a)=>{try{window.chrome.webview.postMessage(JSON.stringify({action:'PAGE_LOG',level:'console.error',text:a.map(x=>String(x)).join(' ').slice(0,400)}))}catch(_){}__ce(...a);};");
		core.Navigate("https://launcher.local/index.html");
		Task.Delay(6000).ContinueWith((Task _) => _ready.TrySetResult());
		await _ready.Task;
	}

	private async Task LogPageMetrics(CoreWebView2 core, string stage)
	{
		try
		{
			string javaScript = "JSON.stringify({w:innerWidth,h:innerHeight,dpr:devicePixelRatio,ping:(()=>{try{window.chrome.webview.postMessage(JSON.stringify({action:'PING_TEST'}));return 'sent'}catch(e){return String(e)}})(),zoom:getComputedStyle(document.documentElement).zoom,root:document.getElementById('root')?.getBoundingClientRect().toJSON(),bodyBg:getComputedStyle(document.body).backgroundColor})";
			string value = await core.ExecuteScriptAsync(javaScript);
			LogDebug($"[{stage}] formClient={ClientSize} webViewBounds={_webView.Bounds} dpi={DeviceDpi} page={value}");
		}
		catch
		{
		}
	}

	private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
	{
		try
		{
			string path = (string.IsNullOrWhiteSpace(e.ResultFilePath) ? "download.bin" : Path.GetFileName(e.ResultFilePath));
			Directory.CreateDirectory("C:\\RealClient");
			e.ResultFilePath = Path.Combine("C:\\RealClient", path);
			e.Handled = true;
		}
		catch
		{
			e.Handled = false;
		}
	}

	private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
	{
		try
		{
			string text = e.TryGetWebMessageAsString();
			if (string.IsNullOrWhiteSpace(text))
			{
				return;
			}
			// Раньше сюда писался КАЖДЫЙ WebMessage в debug.log синхронно с UI-потока,
			// включая mousemove при драге окна - главный источник микро-фризов драга.
			// PAGE_LOG и важные действия логируются ниже через LogDebug.
			using JsonDocument jsonDocument = JsonDocument.Parse(text);
			JsonElement rootElement = jsonDocument.RootElement;
			string text2 = (rootElement.TryGetProperty("action", out var value) ? value.GetString() : null);
			string text3 = (rootElement.TryGetProperty("type", out var value2) ? value2.GetString() : null);
			switch (text2)
			{
			case "WINDOW_EXIT":
				LogDebug("WINDOW_EXIT requested by page");
				Close();
				return;
			case "WINDOW_MINIMIZE":
				WindowState = FormWindowState.Minimized;
				return;
			case "OPEN_CLIENT_RESOURCES":
				OpenGameFolder();
				return;
			case "PAGE_LOG":
			{
				string text4 = (rootElement.TryGetProperty("level", out var value6) ? (value6.GetString() ?? "?") : "?");
				string text5 = (rootElement.TryGetProperty("text", out var value7) ? (value7.GetString() ?? "") : "");
				LogDebug("page[" + text4 + "] " + text5);
				return;
			}
			case "START_CLIENT":
			{
				if (rootElement.TryGetProperty("downloadPlan", out var value3) && value3.ValueKind == JsonValueKind.Object)
				{
					string userName = (rootElement.TryGetProperty("userName", out var value4) ? (value4.GetString() ?? "RealClient") : "RealClient");
					string memory = (rootElement.TryGetProperty("memoryCount", out var value5) ? (value5.GetString() ?? "2048") : "2048");
					StartDownload(value3.Clone(), userName, memory);
				}
				return;
			}
			}
			switch (text3)
			{
			case "start_drag":
				_dragging = true;
				_dragFormStart = Location;
				_cursorStart = Control.MousePosition;
				break;
			case "dragging":
				if (_dragging)
				{
					Point mousePosition = Control.MousePosition;
					Location = new Point(_dragFormStart.X + (mousePosition.X - _cursorStart.X), _dragFormStart.Y + (mousePosition.Y - _cursorStart.Y));
				}
				break;
			case "end_drag":
				_dragging = false;
				break;
			}
		}
		catch
		{
		}
	}

	private void StartDownload(JsonElement plan, string userName, string memory)
	{
		if (_downloading)
		{
			return;
		}
		_downloading = true;
		Task.Run(async () =>
		{
			try
			{
				await DownloadAndLaunchAsync(plan, userName, memory);
			}
			finally
			{
				_downloading = false;
			}
		});
	}

	private async Task DownloadAndLaunchAsync(JsonElement plan, string userName, string memory)
	{
		try
		{
			Directory.CreateDirectory("C:\\RealClient");
			List<DlFile> files = new List<DlFile>();
			foreach (JsonElement item in plan.GetProperty("files").EnumerateArray())
			{
				files.Add(new DlFile(item.GetProperty("url").GetString() ?? "", item.GetProperty("path").GetString() ?? "", item.TryGetProperty("size", out var value) ? value.GetInt64() : 0, item.TryGetProperty("sha1", out var value2) ? value2.GetString() : null, item.TryGetProperty("sha256", out var value3) ? value3.GetString() : null, item.TryGetProperty("kind", out var value4) ? (value4.GetString() ?? "") : ""));
			}
			long total = (plan.TryGetProperty("totalSize", out var value5) ? value5.GetInt64() : 0);
			if (total <= 0)
			{
				total = files.Sum((DlFile f) => f.Size);
			}
			long downloaded = 0L;
			int doneFiles = 0;
			int lastPct = -1;
			int lastMile = -1;
			PostProgress("Downloading client to C:\\RealClient...", 0);
			LogDebug($"download start files={files.Count} total={total}");
			List<DlFile> remaining = files;
			for (int round = 1; round <= 3; round++)
			{
				if (remaining.Count <= 0)
				{
					break;
				}
				ConcurrentBag<DlFile> failed = new ConcurrentBag<DlFile>();
				await Parallel.ForEachAsync(remaining, new ParallelOptions
				{
					MaxDegreeOfParallelism = 8
				}, async (DlFile f, CancellationToken _) =>
				{
					try
					{
						long value6 = await DownloadOneAsync(f);
						long num = Interlocked.Add(ref downloaded, value6);
						int value7 = Interlocked.Increment(ref doneFiles);
						int num2 = (int)((total > 0) ? (num * 100 / total) : 0);
						if (num2 != lastPct)
						{
							lastPct = num2;
							string text;
							switch (f.Kind)
							{
							case "asset":
							case "asset-index":
								text = "assets";
								break;
							case "client":
								text = "client";
								break;
							case "fabric-api":
								text = "Fabric API";
								break;
							case "mod":
								text = "RealClient mod";
								break;
							default:
								text = "libraries";
								break;
							}
							string value8 = text;
							PostProgress($"Downloading {value8}... ({value7}/{files.Count} files)", num2);
							if (num2 / 10 != lastMile)
							{
								lastMile = num2 / 10;
								LogDebug($"download {num2}% files={value7}/{files.Count}");
							}
						}
					}
					catch (Exception ex2)
					{
						failed.Add(f);
						LogDebug($"file failed (round {round}): {f.Rel} :: {ex2.Message}");
					}
				});
				remaining = failed.ToList();
				if (remaining.Count > 0 && round < 3)
				{
					int percent = (int)((total > 0) ? (downloaded * 100 / total) : 0);
					PostProgress($"Retrying {remaining.Count} failed files...", percent);
					LogDebug($"download round {round} done, {remaining.Count} failed, retrying");
					await Task.Delay(3000 * round);
				}
			}
			if (remaining.Count > 0)
			{
				LogDebug($"WARNING: {remaining.Count} files failed after all rounds");
			}
			PostProgress("Download complete. Starting client...", 100);
			LogDebug($"download complete files={files.Count} bytes={downloaded}");
			LaunchGame(plan, userName, memory);
		}
		catch (Exception ex)
		{
			LogDebug("download failed: " + ex);
			PostProgress("Download failed: " + ex.Message, 0);
		}
	}

	private async Task<long> DownloadOneAsync(DlFile f)
	{
		string dest = Path.Combine("C:\\RealClient", f.Rel.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(dest));
		for (int attempt = 1; attempt <= 3; attempt++)
		{
			if (VerifyFile(dest, f, out long existingLength))
			{
				return existingLength;
			}
			string tmp = dest + ".part";
			long length;
			try
			{
				using HttpResponseMessage resp = await Http.GetAsync(f.Url, HttpCompletionOption.ResponseHeadersRead);
				resp.EnsureSuccessStatusCode();
				await using Stream src = await resp.Content.ReadAsStreamAsync();
				await using FileStream dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
				await src.CopyToAsync(dst, 131072);
				length = dst.Length;
			}
			catch (Exception)
			{
				if (attempt == 3)
				{
					throw;
				}
				await Task.Delay(2000 * attempt);
				continue;
			}
			// length уже известен из стрима - второй FileInfo/проход по файлу не нужен.
			if ((f.Size != 0L && length != f.Size) || !VerifyFile(tmp, f, out _))
			{
				try
				{
					File.Delete(tmp);
				}
				catch
				{
				}
				if (attempt == 3)
				{
					throw new IOException("Verification failed for " + f.Rel);
				}
				await Task.Delay(500);
				continue;
			}
			File.Move(tmp, dest, overwrite: true);
			return length;
		}
		throw new IOException("Failed to download " + f.Rel);
	}

	private bool VerifyFile(string path, DlFile f, out long length)
	{
		length = 0L;
		try
		{
			FileInfo info = new FileInfo(path);
			if (!info.Exists)
			{
				return false;
			}
			length = info.Length;
			if (f.Size > 0 && length != f.Size)
			{
				return false;
			}
			if (!string.IsNullOrEmpty(f.Sha256))
			{
				return string.Equals(ComputeFileHash(path, sha256: true), f.Sha256, StringComparison.OrdinalIgnoreCase);
			}
			if (!string.IsNullOrEmpty(f.Sha1))
			{
				return string.Equals(ComputeFileHash(path, sha256: false), f.Sha1, StringComparison.OrdinalIgnoreCase);
			}
			return length > 0;
		}
		catch
		{
			return false;
		}
	}

	private static string ComputeFileHash(string path, bool sha256)
	{
		// SequentialScan + большой буфер: хешируем гигабайты ассетов, дефолтный
		// File.OpenRead (буфер 4 КБ, RandomAccess) тут заметно медленнее.
		using FileStream inputStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
		return sha256 ? Convert.ToHexStringLower(SHA256.HashData(inputStream)) : Convert.ToHexStringLower(SHA1.HashData(inputStream));
	}

	private void LaunchGame(JsonElement plan, string userName, string memory)
	{
		try
		{
			if (_gameProcess != null && !_gameProcess.HasExited)
			{
				LogDebug("game already running, not launching a second copy");
				PostProgress("Client is already running", 100);
				return;
			}
			string text = (plan.TryGetProperty("gameVersion", out var value) ? (value.GetString() ?? "1.21.11") : "1.21.11");
			string path = Path.Combine("C:\\RealClient", "versions", text);
			string path2 = Path.Combine(path, text + ".json");
			int num = 21;
			string text2 = "29";
			if (File.Exists(path2))
			{
				using JsonDocument jsonDocument = JsonDocument.Parse(File.ReadAllText(path2));
				JsonElement rootElement = jsonDocument.RootElement;
				if (rootElement.TryGetProperty("javaVersion", out var value2) && value2.TryGetProperty("majorVersion", out var value3))
				{
					num = value3.GetInt32();
				}
				if (rootElement.TryGetProperty("assetIndex", out var value4) && value4.TryGetProperty("id", out var value5))
				{
					text2 = value5.GetString() ?? text2;
				}
			}
			string path3 = Path.Combine("C:\\RealClient", "libraries");
			string text3 = Path.Combine(path, "natives");
			Directory.CreateDirectory(text3);
			// Рекурсивный скан libraries делался ДВАЖДЫ (natives + classpath).
			// Теперь один раз, массив переиспользуется ниже.
			string[] jarFiles = Directory.Exists(path3) ? Directory.GetFiles(path3, "*.jar", SearchOption.AllDirectories) : Array.Empty<string>();
			string? lastNativeDir = null;
			foreach (string item4 in jarFiles)
			{
				if (!Path.GetFileName(item4).Contains("natives", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				try
				{
					using ZipArchive zipArchive = ZipFile.OpenRead(item4);
					foreach (ZipArchiveEntry entry in zipArchive.Entries)
					{
						if (string.IsNullOrEmpty(entry.Name))
						{
							continue;
						}
						string text4 = Path.Combine(text3, entry.FullName);
						// Пропускаем уже распакованное с той же длиной: раньше каждый
						// запуск заново распаковавал ВСЕ natives-бандлы поверх.
						FileInfo existing = new FileInfo(text4);
						if (existing.Exists && existing.Length == entry.Length)
						{
							continue;
						}
						string? entryDir = Path.GetDirectoryName(text4);
						if (entryDir != lastNativeDir)
						{
							Directory.CreateDirectory(entryDir);
							lastNativeDir = entryDir;
						}
						entry.ExtractToFile(text4, overwrite: true);
					}
				}
				catch
				{
				}
			}
			string text5 = FindJava(num);
			List<string> list = new List<string>(jarFiles);
			list.Add(Path.Combine(path, text + ".jar"));
			string item = string.Join(";", list);
			int value6 = ((int.TryParse(memory, out var result) && result > 0) ? result : 2048);
			ProcessStartInfo processStartInfo = new ProcessStartInfo
			{
				FileName = text5,
				WorkingDirectory = "C:\\RealClient",
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			processStartInfo.ArgumentList.Add($"-Xmx{value6}M");
			processStartInfo.ArgumentList.Add("-Xms512M");
			processStartInfo.ArgumentList.Add("-Djava.library.path=" + text3);
			processStartInfo.ArgumentList.Add("-Drealclient.root=C:\\RealClient");
			processStartInfo.ArgumentList.Add("-cp");
			processStartInfo.ArgumentList.Add(item);
			processStartInfo.ArgumentList.Add("net.fabricmc.loader.impl.launch.knot.KnotClient");
			(string, string)[] array = new (string, string)[11]
			{
				("--username", userName),
				("--version", text),
				("--accessToken", "0"),
				("--uuid", OfflineUuid(userName)),
				("--userType", "offline"),
				("--versionType", "release"),
				("--gameDirectory", "C:\\RealClient"),
				("--assetsDir", Path.Combine("C:\\RealClient", "assets")),
				("--assetIndex", text2),
				("--width", "854"),
				("--height", "480")
			};
			for (int num2 = 0; num2 < array.Length; num2++)
			{
				var (item2, item3) = array[num2];
				processStartInfo.ArgumentList.Add(item2);
				processStartInfo.ArgumentList.Add(item3);
			}
			string gameLog = Path.Combine("C:\\RealClient", "launcher-game.log");
			AppendGameLog(gameLog, $"--- launching java={text5} user={userName} mem={value6} requiredJava={num}");
			Process proc = new Process
			{
				StartInfo = processStartInfo,
				EnableRaisingEvents = true
			};
			proc.OutputDataReceived += (object _, DataReceivedEventArgs e) =>
			{
				if (e.Data != null)
				{
					AppendGameLog(gameLog, e.Data);
				}
			};
			proc.ErrorDataReceived += (object _, DataReceivedEventArgs e) =>
			{
				if (e.Data != null)
				{
					AppendGameLog(gameLog, e.Data);
				}
			};
			proc.Exited += (object? _, EventArgs _) =>
			{
				try
				{
					LogDebug($"game exited code={proc.ExitCode}");
				}
				catch
				{
				}
			};
			proc.Start();
			proc.BeginOutputReadLine();
			proc.BeginErrorReadLine();
			_gameProcess = proc;
			LogDebug($"game launched pid={proc.Id} java={text5}");
			BeginInvoke(() =>
			{
				Close();
			});
		}
		catch (Exception ex)
		{
			LogDebug("launch failed: " + ex);
			PostProgress("Launch failed: " + ex.Message, 0);
		}
	}

	private static void AppendGameLog(string path, string line)
	{
		try
		{
			lock (_logLock)
			{
				if (_gameWriter == null || _gameWriterPath != path)
				{
					_gameWriter?.Dispose();
					_gameWriter = OpenLogWriter(path);
					_gameWriterPath = path;
					_gamePending = 0;
				}
				_gameWriter.WriteLine(line);
				// Вывод игры идёт потоком от двух процессов-подписчиков; буферный
				// писатель + сброс пачкой вместо AppendAllText на каждую строку.
				// FlushLogsLocked сам троттлит до раза в 500 мс.
				_gamePending++;
				FlushLogsLocked(force: false);
			}
		}
		catch
		{
		}
	}

	private static string FindJava(int major)
	{
		List<(int ver, string exe)> candidates = new List<(int, string)>();
		string environmentVariable = Environment.GetEnvironmentVariable("JAVA_HOME");
		if (!string.IsNullOrEmpty(environmentVariable))
		{
			Consider(Path.Combine(environmentVariable, "bin", "java.exe"));
		}
		string folderPath = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
		string[] array = new string[3]
		{
			Path.Combine(folderPath, "Eclipse Adoptium"),
			Path.Combine(folderPath, "Java"),
			Path.Combine(folderPath, "Microsoft")
		};
		foreach (string path in array)
		{
			try
			{
				if (Directory.Exists(path))
				{
					string[] directories = Directory.GetDirectories(path);
					foreach (string path2 in directories)
					{
						Consider(Path.Combine(path2, "bin", "java.exe"));
					}
				}
			}
			catch
			{
			}
		}
		(int, string) tuple = (from c in candidates
			where c.ver == major
			orderby c.ver descending
			select c).FirstOrDefault();
		if (!string.IsNullOrEmpty(tuple.Item2))
		{
			return tuple.Item2;
		}
		(int, string) tuple2 = candidates.OrderByDescending(((int ver, string exe) c) => c.ver).FirstOrDefault();
		if (string.IsNullOrEmpty(tuple2.Item2))
		{
			return "java";
		}
		return tuple2.Item2;
		void Consider(string? exe)
		{
			if (!string.IsNullOrEmpty(exe) && Path.GetFileName(exe).Equals("java.exe", StringComparison.OrdinalIgnoreCase))
			{
				string text = Path.Combine(Path.GetDirectoryName(exe), "javaw.exe");
				if (File.Exists(text))
				{
					exe = text;
				}
			}
			if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
			{
				// Версию достаём вручную из "jdk-<N>": без компиляции Regex на каждый кандидат.
				int result = 0;
				int idx = exe.IndexOf("jdk-", StringComparison.OrdinalIgnoreCase);
				if (idx >= 0)
				{
					int i = idx + 4;
					while (i < exe.Length && char.IsDigit(exe[i]))
					{
						result = result * 10 + (exe[i++] - '0');
					}
				}
				candidates.Add((result, exe));
			}
		}
	}

	private static string OfflineUuid(string userName)
	{
		byte[] array = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + userName));
		array[6] = (byte)((array[6] & 0xF) | 0x30);
		array[8] = (byte)((array[8] & 0x3F) | 0x80);
		return new Guid(array).ToString();
	}

	private void PostProgress(string status, int percent)
	{
		CoreWebView2 core = _core;
		if (core == null)
		{
			return;
		}
		string json = JsonSerializer.Serialize(new
		{
			action = "CHANGE_LOADER_TEXT_WITH_PERCENT",
			value = new { status, percent }
		}, ProgressJsonOptions);
		if (InvokeRequired)
		{
			BeginInvoke(() =>
			{
				try
				{
					core.PostWebMessageAsJson(json);
				}
				catch
				{
				}
			});
			return;
		}
		try
		{
			core.PostWebMessageAsJson(json);
		}
		catch
		{
		}
	}

	internal static void LogDebug(string msg)
	{
		try
		{
			lock (_logLock)
			{
				_debugWriter ??= OpenLogWriter(DebugLogPath);
				_debugWriter.WriteLine($"{DateTime.Now:HH:mm:ss} {msg}");
				_debugPending++;
				FlushLogsLocked(force: false);
			}
		}
		catch
		{
		}
	}
}
