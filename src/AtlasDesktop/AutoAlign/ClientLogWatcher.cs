using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AtlasDesktop.AutoAlign;

internal sealed record ZoneEnteredEvent(
	string ZoneName,
	string? AreaCode,
	string? Seed,
	string? PreviousZoneName,
	bool IsLoadingComplete);

internal sealed class ClientLogWatcher : IDisposable
{
	// [DEBUG Client 18960] Generating level 5 area "G1_5" with seed 3959979913
	private static readonly Regex GeneratingAreaRegex = new(
		@"Generating\s+level\s+\d+\s+area\s+""(?<area>[^""]+)""\s+with\s+seed\s+(?<seed>\d+)",
		RegexOptions.Compiled | RegexOptions.IgnoreCase);

	// [INFO Client 18960] [SCENE] Set Source [红谷]
	private static readonly Regex SceneSourceRegex = new(
		@"\[SCENE\]\s+Set\s+Source\s+\[(?<zone>[^\]]+)\]",
		RegexOptions.Compiled);

	// [INFO Client 18960] [LOADING SCREEN] (红谷) Duration = 1.26343 seconds
	private static readonly Regex LoadingScreenRegex = new(
		@"\[LOADING SCREEN\]\s+\((?<zone>[^)]+)\)\s+Duration\s*=",
		RegexOptions.Compiled);

	// Ignore non-zone scene names like "(null)", "(unknown)", "Login", "第1章"
	private static readonly Regex IgnoreSceneRegex = new(
		@"^(?:\(null\)|\(unknown\)|Login|CharacterSelect|第\d+章|异界)$",
		RegexOptions.Compiled | RegexOptions.IgnoreCase);
	// Strip PoE2 markup & third-party localization tags like "<EF5>{【Lv.2 · 傳送點】}" or "【Lv.2】"
	private static readonly Regex StripMarkupTagRegex = new(
		@"<[^>]*>|\{[^}]*\}|【[^】]*】|\[[^\]]*\]",
		RegexOptions.Compiled);
	// International / TW / Standard CN chat-log fallback: ": You have entered Red Vale." or ": 你已进入 红谷。"
	private static readonly Regex EnteredFallbackRegex = new(
		@"\[INFO Client \d+\]\s*:\s*(?:You have entered|你已进入|你已進入)\s*(?<zone>[^。.\r\n]+)",
		RegexOptions.Compiled);

	private readonly object _sync = new();
	private Timer? _pollTimer;
	private string? _logPath;
	private bool _allowAutoSwitch = true;
	private DateTime _lastSwitchCheckUtc = DateTime.MinValue;
	private long _fileOffset;
	private string _lineRemainder = "";

	private string? _pendingAreaCode;
	private string? _pendingSeed;
	private string? _pendingSceneZone;
	private string? _currentZoneName;
	private string? _previousZoneName;
	private DateTime _lastLoadEventUtc = DateTime.MinValue;
	private string? _lastEmittedLoadKey;
	private DateTime _lastSceneEventUtc = DateTime.MinValue;
	private string? _lastEmittedSceneKey;

	public event Action<ZoneEnteredEvent>? ZoneEntered;

	public string? LogPath => _logPath;
	public bool IsConnected => !string.IsNullOrWhiteSpace(_logPath) && File.Exists(_logPath);
	public string? CurrentZoneName => _currentZoneName;
	public string? PreviousZoneName => _previousZoneName;
	public string? CurrentAreaCode => _pendingAreaCode;
	public string? CurrentSeed => _pendingSeed;

	public ZoneEnteredEvent? GetCurrentZoneSnapshot()
	{
		lock (_sync)
		{
			if (string.IsNullOrWhiteSpace(_currentZoneName)) return null;
			return new ZoneEnteredEvent(_currentZoneName, _pendingAreaCode, _pendingSeed, _previousZoneName, IsLoadingComplete: true);
		}
	}

	/// <summary>
	/// Immediately reads any newly appended lines in Client.txt (called before manual F8 calibration).
	/// </summary>
	public void PollNow() => PollTick(null);

	public static string CleanZoneName(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw)) return "";
		string s = raw.Trim();
		if (IgnoreSceneRegex.IsMatch(s)) return "";
		s = StripMarkupTagRegex.Replace(s, "").Trim();
		s = s.TrimEnd('。', '.', ' ', '\t');
		if (string.IsNullOrWhiteSpace(s) || IgnoreSceneRegex.IsMatch(s)) return "";
		return s;
	}

	/// <summary>
	/// Returns the Client.txt belonging to a currently running Path of Exile 2 process (Steam / WeGame / Standalone),
	/// ensuring switching between clients never gets stuck on a stale saved ClientLogPath.
	/// </summary>
	public static string? TryGetActiveProcessClientLog()
	{
		try
		{
			foreach (Process proc in Process.GetProcesses())
			{
				try
				{
					string name = proc.ProcessName;
					if (!name.StartsWith("PathOfExile", StringComparison.OrdinalIgnoreCase)) continue;
					string? exePath = proc.MainModule?.FileName;
					if (string.IsNullOrWhiteSpace(exePath)) continue;
					string? dir = Path.GetDirectoryName(exePath);
					if (string.IsNullOrWhiteSpace(dir)) continue;
					string log = Path.Combine(dir, "logs", "Client.txt");
					if (File.Exists(log)) return log;
				}
				catch
				{
				}
				finally
				{
					proc.Dispose();
				}
			}
		}
		catch
		{
		}
		return null;
	}

	public static string? AutoDiscoverClientLog(string? preferredPath = null, bool strictPreferred = false)
	{
		if (strictPreferred && !string.IsNullOrWhiteSpace(preferredPath) && File.Exists(preferredPath))
		{
			return preferredPath;
		}

		// 1. Highest priority: Client.txt of the currently running PoE2 process!
		string? activeProcLog = TryGetActiveProcessClientLog();
		if (!string.IsNullOrWhiteSpace(activeProcLog))
		{
			return activeProcLog;
		}

		// 2. Otherwise collect ALL known installations (plus preferredPath) and pick the most recently written one!
		var candidates = new List<FileInfo>();
		if (!string.IsNullOrWhiteSpace(preferredPath))
		{
			TryAddCandidate(candidates, preferredPath);
		}
		string[] drives = { "C:", "D:", "E:", "F:", "G:" };
		string[] relativePaths =
		{
			@"Program Files (x86)\Steam\steamapps\common\Path of Exile 2\logs\Client.txt",
			@"SteamLibrary\steamapps\common\Path of Exile 2\logs\Client.txt",
			@"Steam\steamapps\common\Path of Exile 2\logs\Client.txt",
			@"Program Files (x86)\Grinding Gear Games\Path of Exile 2\logs\Client.txt",
			@"Program Files\Grinding Gear Games\Path of Exile 2\logs\Client.txt",
			@"Games\Path of Exile 2\logs\Client.txt",
		};

		foreach (string drive in drives)
		{
			foreach (string rel in relativePaths)
			{
				TryAddCandidate(candidates, Path.Combine(drive + "\\", rel));
			}

			// WeGame CN PoE2 install folder (e.g. D:\WeGameApps\rail_apps\流放之路：降临(2002052)\logs\Client.txt)
			string wgRoot = Path.Combine(drive + "\\", "WeGameApps", "rail_apps");
			if (Directory.Exists(wgRoot))
			{
				try
				{
					foreach (string sub in Directory.EnumerateDirectories(wgRoot))
					{
						string name = Path.GetFileName(sub);
						if (name.Contains("流放之路", StringComparison.Ordinal) || name.Contains("Path of Exile", StringComparison.OrdinalIgnoreCase))
						{
							TryAddCandidate(candidates, Path.Combine(sub, "logs", "Client.txt"));
						}
					}
				}
				catch
				{
				}
			}
		}

		// Pick the most recently written Client.txt if multiple installations exist
		return candidates
			.OrderByDescending(f => f.LastWriteTimeUtc)
			.Select(f => f.FullName)
			.FirstOrDefault();
	}

	private static void TryAddCandidate(List<FileInfo> list, string fullPath)
	{
		try
		{
			if (File.Exists(fullPath))
			{
				list.Add(new FileInfo(fullPath));
			}
		}
		catch
		{
		}
	}

	public bool Start(string? logPath, bool allowAutoSwitch = true)
	{
		Stop();
		if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
		{
			_logPath = logPath;
			return false;
		}

		lock (_sync)
		{
			_logPath = logPath;
			_allowAutoSwitch = allowAutoSwitch;
			_lastSwitchCheckUtc = DateTime.UtcNow;
			_lineRemainder = "";
			PrimeRecentStateFromTail(logPath);
			_pollTimer = new Timer(PollTick, null, 350, 350);
		}
		return true;
	}

	public void Stop()
	{
		lock (_sync)
		{
			_pollTimer?.Dispose();
			_pollTimer = null;
		}
	}

	private void PrimeRecentStateFromTail(string path)
	{
		try
		{
			using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			long len = fs.Length;
			_fileOffset = len;

			// Read last 512KB to reliably seed current zone / previous zone / seed even after long combat log spam
			long start = Math.Max(0, len - 524288);
			fs.Seek(start, SeekOrigin.Begin);
			byte[] buf = new byte[len - start];
			int read = fs.Read(buf, 0, buf.Length);
			if (read <= 0) return;

			string text = Encoding.UTF8.GetString(buf, 0, read);
			foreach (string line in text.Split('\n'))
			{
				ProcessLine(line.TrimEnd('\r'), emitEvents: false);
			}
		}
		catch
		{
		}
	}

	private void PollTick(object? state)
	{
		List<ZoneEnteredEvent>? eventsToEmit = null;
		lock (_sync)
		{
			// Periodically check if a different PoE2 client (e.g. Steam vs WeGame) became active and hot-switch!
			if (_allowAutoSwitch && (DateTime.UtcNow - _lastSwitchCheckUtc).TotalSeconds >= 4.0)
			{
				_lastSwitchCheckUtc = DateTime.UtcNow;
				string? activeLog = TryGetActiveProcessClientLog();
				if (!string.IsNullOrWhiteSpace(activeLog) &&
				    !string.Equals(activeLog, _logPath, StringComparison.OrdinalIgnoreCase))
				{
					_logPath = activeLog;
					_lineRemainder = "";
					_currentZoneName = null;
					_previousZoneName = null;
					_pendingAreaCode = null;
					_pendingSeed = null;
					_pendingSceneZone = null;
					PrimeRecentStateFromTail(activeLog);
					if (!string.IsNullOrWhiteSpace(_currentZoneName))
					{
						eventsToEmit ??= new List<ZoneEnteredEvent>();
						eventsToEmit.Add(new ZoneEnteredEvent(_currentZoneName, _pendingAreaCode, _pendingSeed, _previousZoneName, IsLoadingComplete: true));
					}
				}
			}

			if (string.IsNullOrWhiteSpace(_logPath) || !File.Exists(_logPath)) return;
			try
			{
				using FileStream fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				long len = fs.Length;
				if (len < _fileOffset)
				{
					// Log file was truncated / rotated
					_fileOffset = 0;
					_lineRemainder = "";
				}
				if (len == _fileOffset) return;

				long toRead = Math.Min(len - _fileOffset, 512 * 1024);
				fs.Seek(_fileOffset, SeekOrigin.Begin);
				byte[] buf = new byte[toRead];
				int read = fs.Read(buf, 0, buf.Length);
				if (read <= 0) return;
				_fileOffset += read;

				string chunk = _lineRemainder + Encoding.UTF8.GetString(buf, 0, read);
				int lastNl = chunk.LastIndexOf('\n');
				if (lastNl < 0)
				{
					_lineRemainder = chunk;
					return;
				}

				string complete = chunk.Substring(0, lastNl);
				_lineRemainder = chunk.Substring(lastNl + 1);

				foreach (string rawLine in complete.Split('\n'))
				{
					var ev = ProcessLine(rawLine.TrimEnd('\r'), emitEvents: true);
					if (ev != null)
					{
						eventsToEmit ??= new List<ZoneEnteredEvent>();
						eventsToEmit.Add(ev);
					}
				}
			}
			catch
			{
			}
		}

		if (eventsToEmit != null)
		{
			foreach (var ev in eventsToEmit)
			{
				ZoneEntered?.Invoke(ev);
			}
		}
	}

	private ZoneEnteredEvent? ProcessLine(string line, bool emitEvents)
	{
		if (string.IsNullOrEmpty(line)) return null;

		if (line.Contains("Generating level", StringComparison.Ordinal))
		{
			Match m = GeneratingAreaRegex.Match(line);
			if (m.Success)
			{
				_pendingAreaCode = m.Groups["area"].Value.Trim();
				_pendingSeed = m.Groups["seed"].Value.Trim();
				_pendingSceneZone = null;
			}
			return null;
		}

		if (line.Contains("[SCENE] Set Source", StringComparison.Ordinal))
		{
			Match m = SceneSourceRegex.Match(line);
			if (m.Success)
			{
				string zone = CleanZoneName(m.Groups["zone"].Value);
				if (!string.IsNullOrEmpty(zone))
				{
					_pendingSceneZone = zone;
					// Emit immediate pre-switch event (IsLoadingComplete=false) so UI & phone switch map instantly during loading screen!
					return CommitZoneEntry(zone, isLoadingComplete: false, emitEvents);
				}
			}
			return null;
		}

		if (line.Contains("[LOADING SCREEN]", StringComparison.Ordinal))
		{
			Match m = LoadingScreenRegex.Match(line);
			if (m.Success)
			{
				string zone = CleanZoneName(m.Groups["zone"].Value);
				if (string.IsNullOrEmpty(zone)) zone = _pendingSceneZone ?? "";
				if (!string.IsNullOrEmpty(zone))
				{
					return CommitZoneEntry(zone, isLoadingComplete: true, emitEvents);
				}
			}
			return null;
		}

		if (line.Contains("You have entered", StringComparison.Ordinal) ||
		    line.Contains("你已进入", StringComparison.Ordinal) ||
		    line.Contains("你已進入", StringComparison.Ordinal))
		{
			Match m = EnteredFallbackRegex.Match(line);
			if (m.Success)
			{
				string zone = CleanZoneName(m.Groups["zone"].Value);
				if (!string.IsNullOrEmpty(zone))
				{
					return CommitZoneEntry(zone, isLoadingComplete: true, emitEvents);
				}
			}
		}

		return null;
	}

	private ZoneEnteredEvent? CommitZoneEntry(string zoneName, bool isLoadingComplete, bool emitEvents)
	{
		if (!string.Equals(_currentZoneName, zoneName, StringComparison.Ordinal))
		{
			_previousZoneName = _currentZoneName;
			_currentZoneName = zoneName;
		}

		if (!emitEvents) return null;

		string key = $"{zoneName}|{_pendingAreaCode}|{_pendingSeed}";
		DateTime now = DateTime.UtcNow;

		if (isLoadingComplete)
		{
			if (key == _lastEmittedLoadKey && (now - _lastLoadEventUtc).TotalSeconds < 2.5)
			{
				return null;
			}
			_lastEmittedLoadKey = key;
			_lastLoadEventUtc = now;
		}
		else
		{
			if (key == _lastEmittedSceneKey && (now - _lastSceneEventUtc).TotalSeconds < 2.5)
			{
				return null;
			}
			_lastEmittedSceneKey = key;
			_lastSceneEventUtc = now;
		}

		return new ZoneEnteredEvent(
			zoneName,
			_pendingAreaCode,
			_pendingSeed,
			_previousZoneName,
			isLoadingComplete);
	}

	public void Dispose()
	{
		Stop();
	}
}
