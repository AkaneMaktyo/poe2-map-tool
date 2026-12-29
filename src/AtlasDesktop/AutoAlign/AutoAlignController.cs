using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AtlasDesktop.AutoAlign;

internal enum AlignVisualTone
{
	Idle,
	Working,
	Locked,
	Warning
}

internal sealed record AlignUiUpdate(
	string StatusText,
	AlignVisualTone Tone,
	bool HasCandidates,
	string? CandidateHint = null);

internal sealed class AutoAlignController : IDisposable
{
	private readonly ClientLogWatcher _logWatcher = new();
	private readonly Dictionary<string, MapOrientation> _seedOrientationCache = new(StringComparer.OrdinalIgnoreCase);
	private readonly PlayerPositionTracker _playerTracker = new();
	private readonly CornerMapAccumulator _cornerAccumulator = new();
	private readonly object _cornerAccSync = new();

	private CancellationTokenSource? _trackingCts;
	private CancellationTokenSource? _livePosCts;
	private readonly SemaphoreSlim _captureGate = new(1, 1);

	private List<OrientationCandidate> _lastCandidates = new();
	private int _candidateIndex;
	private string? _lastMatchedSvgPath;
	private MapOrientation? _lockedOrientation;
	private int _lockedConfidence;
	private int _lockedActivePixels;
	private string? _lockedSeedKey;
	private bool _userManualOverride;
	private volatile bool _forceMosaicRelocalize;
	private int _lastRefinePixels;
	private int _lastRefineIcons;
	private DateTime _lastRefineUtc = DateTime.MinValue;
	private string? _activeAreaCode;
	private string? _activeSeed;
	private string? _previousZoneName;

	public bool AutoAlignEnabled { get; set; } = true;
	public bool AutoSwitchZoneEnabled { get; set; } = true;
	public bool LivePositionTrackingEnabled { get; set; } = true;
	public float? CalibratedTabScale { get; set; }
	public float? CalibratedCornerScale { get; set; }
	public bool SaveDebugCaptures { get; set; }

	public string? ClientLogPath => _logWatcher.LogPath;
	public bool IsLogConnected => _logWatcher.IsConnected;
	public string? LastDetectedZone => _logWatcher.CurrentZoneName;
	public ZoneEnteredEvent? GetInitialZoneSnapshot() => _logWatcher.GetCurrentZoneSnapshot();
	public void PollLogNow() => _logWatcher.PollNow();
	public bool HasCandidates => _lastCandidates.Count > 1;
	public PlayerLocationSnapshot? CurrentPlayerLocation => _playerTracker.GetCurrentSnapshot();
	public LiveMosaicExport? GetCurrentLiveMosaic()
	{
		lock (_cornerAccSync) { return _cornerAccumulator.ExportCompanionLiveMap(); }
	}

	public event Action<ZoneEnteredEvent>? ZoneDetected;
	public event Action<MapOrientation, AlignmentResult, bool>? OrientationReady;
	public event Action<AlignUiUpdate>? UiStatusChanged;
	public event Action<PlayerLocationSnapshot?>? PlayerLocationUpdated;
	public event Action<LiveMosaicExport?>? LiveMosaicUpdated;
	public event Action? CalibrationScaleUpdated;

	public AutoAlignController()
	{
		_logWatcher.ZoneEntered += OnLogZoneEntered;
	}

	public bool InitializeLogWatcher(string? preferredPath)
	{
		string? resolved = ClientLogWatcher.AutoDiscoverClientLog(preferredPath);
		bool ok = _logWatcher.Start(resolved);
		_previousZoneName = _logWatcher.PreviousZoneName;
		_activeAreaCode = _logWatcher.CurrentAreaCode;
		_activeSeed = _logWatcher.CurrentSeed;

		if (ok)
		{
			string zonePart = string.IsNullOrWhiteSpace(_logWatcher.CurrentZoneName) ? "" : $" · {_logWatcher.CurrentZoneName}";
			EmitStatus($"已连日志{zonePart}", AlignVisualTone.Idle);
		}
		else
		{
			EmitStatus("未连日志（点“日志”指定，或按 F8）", AlignVisualTone.Warning);
		}
		return ok;
	}

	public void OnEnteredUnmappedZone(string zoneName, Func<IReadOnlyList<nint>>? getSelfHandles = null)
	{
		CancelTracking();
		StopLivePositionTracking();
		_playerTracker.Reset();
		_userManualOverride = false;
		_lastRefinePixels = 0;
		_lastRefineIcons = 0;
		lock (_cornerAccSync) { _cornerAccumulator.Reset(); }
		PlayerLocationUpdated?.Invoke(null);
		LiveMosaicUpdated?.Invoke(null);
		EmitStatus($"当前在 [{zoneName}] · 实时真地图拼接中（无预设攻略图）", AlignVisualTone.Idle);
		// Even on unmapped side zones (e.g. 泥穴), keep live real-map mosaic stitching running for the phone!
		if (LivePositionTrackingEnabled && getSelfHandles != null)
		{
			StartLivePositionTracking(null, new MapOrientation(false, 0), null, getSelfHandles);
		}
	}

	public void OnTaskChanged(string? svgPath)
	{
		if (!string.Equals(_lastMatchedSvgPath, svgPath, StringComparison.OrdinalIgnoreCase))
		{
			StopLivePositionTracking();
			_lastCandidates.Clear();
			_candidateIndex = 0;
			_lastMatchedSvgPath = svgPath;
			_lockedOrientation = null;
			_lockedConfidence = 0;
			_lockedActivePixels = 0;
			_lockedSeedKey = null;
			_userManualOverride = false;
			_lastRefinePixels = 0;
			_lastRefineIcons = 0;
			_playerTracker.Reset(svgPath);
			lock (_cornerAccSync) { _cornerAccumulator.Reset(); }
			PlayerLocationUpdated?.Invoke(null);
			LiveMosaicUpdated?.Invoke(null);
		}
	}

	public void NotifyManualOrientationChanged(string? svgPath, MapOrientation orient, Func<string, string>? nameResolver, Func<IReadOnlyList<nint>> getSelfHandles)
	{
		// User explicitly chose an orientation -> stop background auto-calibration & set manual override so we never fight manual adjustments!
		// Keep the stitched pixel minimap intact and immediately re-register it onto the new orientation!
		CancelTracking();
		_userManualOverride = true;
		_forceMosaicRelocalize = true;
		_lockedOrientation = orient;
		_lockedConfidence = 80;
		_lockedSeedKey = BuildSeedKey(_activeAreaCode, _activeSeed, svgPath);
		_lastMatchedSvgPath = svgPath;
		_playerTracker.Reset(svgPath, orient);
		PlayerLocationUpdated?.Invoke(null);
		if (LivePositionTrackingEnabled && !string.IsNullOrWhiteSpace(svgPath) && File.Exists(svgPath))
		{
			StartLivePositionTracking(svgPath, orient, nameResolver, getSelfHandles);
		}
	}

	public void SetLivePositionTracking(bool enabled, string? svgPath, MapOrientation currentOrient, Func<string, string>? nameResolver, Func<IReadOnlyList<nint>> getSelfHandles)
	{
		LivePositionTrackingEnabled = enabled;
		if (!enabled)
		{
			StopLivePositionTracking();
			_playerTracker.Reset(svgPath);
			PlayerLocationUpdated?.Invoke(null);
		}
		else if (!string.IsNullOrWhiteSpace(svgPath) && File.Exists(svgPath))
		{
			StartLivePositionTracking(svgPath, _lockedOrientation ?? currentOrient, nameResolver, getSelfHandles);
		}
	}

	private void OnLogZoneEntered(ZoneEnteredEvent ev)
	{
		_activeAreaCode = ev.AreaCode;
		_activeSeed = ev.Seed;
		_previousZoneName = ev.PreviousZoneName;
		ZoneDetected?.Invoke(ev);
	}

	/// <summary>
	/// Called by CampaignWindow after switching (or keeping) the task for a newly entered zone.
	/// Supports BOTH immediate start (after [LOADING SCREEN]) and 1.8s delayed start (after [SCENE], in case a fast zone transition omits [LOADING SCREEN]).
	/// </summary>
	public void StartAutoTrackForZone(
		ZoneEnteredEvent ev,
		string? svgPath,
		Func<string, string>? nameResolver,
		Func<IReadOnlyList<nint>> getSelfHandles,
		int initialDelayMs = 450)
	{
		CancelTracking();
		if (!AutoAlignEnabled || string.IsNullOrWhiteSpace(svgPath) || !File.Exists(svgPath))
		{
			return;
		}

		// If returning to an already-solved exact instance seed (e.g. came back from town portal), restore orientation instantly
		// (only accept physically valid 45° isometric orientations, and keep _lockedConfidence=70 so a big mosaic can still refine it!)
		string? seedKey = BuildSeedKey(ev.AreaCode, ev.Seed, svgPath);
		if (seedKey != null && _seedOrientationCache.TryGetValue(seedKey, out MapOrientation cached) &&
		    Math.Abs(((cached.SliderDegrees % 90) + 90) % 90 - 45) <= 2)
		{
			_lockedOrientation = cached;
			_lockedConfidence = 70;
			_lockedActivePixels = 800;
			_playerTracker.Reset(svgPath, cached);
			PlayerLocationUpdated?.Invoke(null);
			var synthetic = new AlignmentResult
			{
				Status = AlignMatchStatus.Locked,
				DetectedSource = MapCaptureSource.TabOverlay,
				Best = new OrientationCandidate(cached, 1f, 1f, 1f, CalibratedTabScale ?? 1f, 0, 0, true, true),
				RankedCandidates = new List<OrientationCandidate> { new(cached, 1f, 1f, 1f, 1f, 0, 0, true, true) },
				ConfidencePercent = 85,
				Margin = 0.25f,
				ActiveEdgePixels = 800,
				ElapsedMs = 0,
				Summary = $"同实例已恢复 {cached.DisplayLabel}",
			};
			OrientationReady?.Invoke(cached, synthetic, true);
			EmitStatus($"同实例已恢复 {cached.DisplayLabel}", AlignVisualTone.Locked);
			if (LivePositionTrackingEnabled)
			{
				StartLivePositionTracking(svgPath, cached, nameResolver, getSelfHandles);
			}
			return;
		}

		CancellationTokenSource cts = new();
		_trackingCts = cts;
		_ = RunAutoTrackLoopAsync(ev, svgPath, seedKey, nameResolver, getSelfHandles, initialDelayMs, cts.Token);
	}

	private async Task RunAutoTrackLoopAsync(
		ZoneEnteredEvent ev,
		string svgPath,
		string? seedKey,
		Func<string, string>? nameResolver,
		Func<IReadOnlyList<nint>> getSelfHandles,
		int initialDelayMs,
		CancellationToken ct)
	{
		// Fresh zone entry -> reset Corner mosaic & start live real-map stitching immediately!
		_userManualOverride = false;
		_lastRefinePixels = 0;
		_lastRefineIcons = 0;
		_lastRefineUtc = DateTime.MinValue;
		lock (_cornerAccSync) { _cornerAccumulator.Reset(); }
		LiveMosaicUpdated?.Invoke(null);
		if (LivePositionTrackingEnabled)
		{
			StartLivePositionTracking(svgPath, _lockedOrientation ?? new MapOrientation(false, 0), nameResolver, getSelfHandles);
		}

		// Two-phase hands-free auto-calibration:
		// Phase 1 (first ~8s): fast burst right after entering zone (catches entrance icons/walls immediately!)
		// Phase 2 (up to ~95s): continuous background auto-refinement as player walks (stitches Corner Minimap mosaic!),
		// plus ongoing milestone re-verification inside RunLivePositionLoopAsync!
		int[] fastDelaysMs = { Math.Max(350, initialDelayMs), 900, 1100, 1200, 1300, 1400 };
		const int maxTotalAttempts = 55;

		var voteScores = new Dictionary<MapOrientation, float>();
		MapOrientation? appliedOrient = null;
		int appliedConfidence = 0;
		MapOrientation? lastCandidateOrient = null;
		int consecutiveAgree = 0;
		bool trackingStarted = false;

		EmitStatus($"进图 [{ev.ZoneName}] 自动校准方向中...", AlignVisualTone.Working);

		PreparedSvgTemplate template;
		try
		{
			template = await Task.Run(() => SvgTemplateBuilder.LoadOrGet(svgPath, nameResolver), ct);
		}
		catch
		{
			return;
		}

		for (int attempt = 0; attempt < maxTotalAttempts; attempt++)
		{
			int delay = attempt < fastDelaysMs.Length ? fastDelaysMs[attempt] : 1400;
			try
			{
				await Task.Delay(delay, ct);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			if (!AutoAlignEnabled || ct.IsCancellationRequested) return;

			// Use PrintWindow (requireGameForeground: false) so auto-calibration STILL works when user clicked our overlay or alt-tabbed briefly!
			AlignmentResult? res = await CaptureAndMatchOnceAsync(
				template,
				getSelfHandles(),
				useEntrancePrior: attempt <= 3,
				previousZoneName: ev.PreviousZoneName,
				requireGameForeground: false,
				allowDesktopFallback: false,
				ct);

			if (ct.IsCancellationRequested || res == null) continue;
			if (res.Status == AlignMatchStatus.NoMapDetected || res.RankedCandidates.Count == 0) continue;

			// Accumulate confidence-weighted votes across frames so exploring more rooms converges cleanly!
			float frameWeight = res.DetectedSource == MapCaptureSource.TabOverlay ? 1.25f : 0.90f;
			float confFactor = res.ConfidencePercent / 100f;
			var top = res.RankedCandidates[0];
			voteScores[top.Orientation] = voteScores.GetValueOrDefault(top.Orientation) + MathF.Max(0.05f, top.Score) * frameWeight * (0.45f + confFactor);
			if (res.RankedCandidates.Count > 1)
			{
				var sec = res.RankedCandidates[1];
				voteScores[sec.Orientation] = voteScores.GetValueOrDefault(sec.Orientation) + MathF.Max(0.01f, sec.Score) * frameWeight * 0.20f;
			}

			_lastCandidates = res.RankedCandidates;
			_candidateIndex = 0;
			_lastMatchedSvgPath = svgPath;

			if (lastCandidateOrient.HasValue && lastCandidateOrient.Value == res.Best.Orientation)
			{
				consecutiveAgree++;
			}
			else
			{
				lastCandidateOrient = res.Best.Orientation;
				consecutiveAgree = 1;
			}

			bool strongLock = res.Status == AlignMatchStatus.Locked ||
			                  (consecutiveAgree >= 2 && res.ConfidencePercent >= 56 && res.Margin >= 0.055f);

			if (strongLock)
			{
				if (seedKey != null && res.ConfidencePercent >= 80 && res.Margin >= 0.12f && (res.ActiveEdgePixels >= 1200 || res.Best.NearEntrance))
				{
					_seedOrientationCache[seedKey] = res.Best.Orientation;
				}
				_lockedOrientation = res.Best.Orientation;
				_lockedConfidence = res.ConfidencePercent;
				_lockedActivePixels = Math.Max(_lockedActivePixels, res.ActiveEdgePixels);
				_lockedSeedKey = seedKey;
				if (res.ConfidencePercent >= 80 && res.Margin >= 0.14f)
				{
					UpdateCalibratedScale(res.DetectedSource, res.Best.MatchedScale);
				}
				OrientationReady?.Invoke(res.Best.Orientation, res, true);
				var seeded = SeedPlayerFromAlignment(template, res);
				PlayerLocationUpdated?.Invoke(seeded);
				string srcTag = res.DetectedSource == MapCaptureSource.TabOverlay ? "Tab" : "小地图";
				EmitStatus($"已自动锁定 {res.Best.Orientation.DisplayLabel} · {res.ConfidencePercent}% [{srcTag}]", AlignVisualTone.Locked,
					_lastCandidates.Count > 1 ? $"候选 1/{Math.Min(8, _lastCandidates.Count)}" : null);
				if (LivePositionTrackingEnabled)
				{
					StartLivePositionTracking(svgPath, res.Best.Orientation, nameResolver, getSelfHandles);
				}
				return;
			}

			// Fast immediate tentative orientation update (never leave user staring at an unrotated 0° map!)
			bool shouldApplyTentative =
				(res.Status == AlignMatchStatus.Tentative && (!appliedOrient.HasValue || res.ConfidencePercent >= appliedConfidence + 6)) ||
				(!appliedOrient.HasValue && attempt >= 1 && res.Best.Score >= 0.20f) ||
				(appliedOrient.HasValue && consecutiveAgree >= 3 && res.Best.Orientation != appliedOrient.Value && res.ConfidencePercent >= appliedConfidence + 8);

			if (shouldApplyTentative)
			{
				appliedOrient = res.Best.Orientation;
				appliedConfidence = res.ConfidencePercent;
				_lockedOrientation = res.Best.Orientation;
				_lockedConfidence = res.ConfidencePercent;
				_lockedActivePixels = res.ActiveEdgePixels;
				OrientationReady?.Invoke(res.Best.Orientation, res, false);
				if (res.ConfidencePercent >= 48)
				{
					var seeded = SeedPlayerFromAlignment(template, res);
					PlayerLocationUpdated?.Invoke(seeded);
				}
				string srcTag = res.DetectedSource == MapCaptureSource.TabOverlay ? "Tab" : "小地图";
				EmitStatus($"自动初对齐 {res.Best.Orientation.DisplayLabel} · {res.ConfidencePercent}% [{srcTag}]（边走边精校中...）",
					AlignVisualTone.Working,
					_lastCandidates.Count > 1 ? $"候选 1/{Math.Min(8, _lastCandidates.Count)}" : null);

				if (LivePositionTrackingEnabled)
				{
					trackingStarted = true;
					StartLivePositionTracking(svgPath, res.Best.Orientation, nameResolver, getSelfHandles);
				}
			}
		}

		// Background refine window finished (95s): keep best voted orientation cleanly & enable candidate switching
		if (!ct.IsCancellationRequested && voteScores.Count > 0)
		{
			var sorted = voteScores.OrderByDescending(kv => kv.Value).ToList();
			MapOrientation winner = sorted[0].Key;
			var match = _lastCandidates.FirstOrDefault(c => c.Orientation == winner);
			bool clearWinner = sorted.Count == 1 || sorted[0].Value > sorted[1].Value * 1.18f;
			if (match.Score > 0.14f)
			{
				if (!appliedOrient.HasValue || (clearWinner && appliedOrient.Value != winner))
				{
					_lockedOrientation = winner;
					var finalRes = new AlignmentResult
					{
						Status = clearWinner ? AlignMatchStatus.Tentative : AlignMatchStatus.Ambiguous,
						DetectedSource = MapCaptureSource.TabOverlay,
						Best = match,
						RankedCandidates = _lastCandidates,
						ConfidencePercent = Math.Clamp((int)(match.OrientedOverlap * 100f + 25f), 40, 82),
						Margin = clearWinner ? 0.08f : 0.02f,
						ActiveEdgePixels = 0,
						ElapsedMs = 0,
						Summary = clearWinner
							? $"已自动对齐 {winner.DisplayLabel}"
							: $"随机迷宫已按墙角对齐 {winner.DisplayLabel}（可点“换候选”）",
					};
					OrientationReady?.Invoke(winner, finalRes, false);
				}
				EmitStatus(
					clearWinner
						? $"已自动对齐 {winner.DisplayLabel}"
						: $"已按墙角对齐 {winner.DisplayLabel}（若方向反了点“换候选”）",
					clearWinner ? AlignVisualTone.Idle : AlignVisualTone.Warning,
					_lastCandidates.Count > 1 ? $"候选 1/{Math.Min(8, _lastCandidates.Count)}" : null);
				if (LivePositionTrackingEnabled && !trackingStarted)
				{
					StartLivePositionTracking(svgPath, winner, nameResolver, getSelfHandles);
				}
			}
		}
	}

	/// <summary>
	/// Triggered immediately by F8 global hotkey or clicking the Calibrate button.
	/// </summary>
	public async Task TriggerManualAlignAsync(
		string? svgPath,
		Func<string, string>? nameResolver,
		IReadOnlyList<nint> selfHandles,
		bool saveDebugSnapshot = false)
	{
		CancelTracking();
		bool prevDebug = SaveDebugCaptures;
		if (saveDebugSnapshot) SaveDebugCaptures = true;
		try
		{
			if (string.IsNullOrWhiteSpace(svgPath) || !File.Exists(svgPath))
			{
				EmitStatus("当前小节暂无预设地图可校准", AlignVisualTone.Warning);
				return;
			}

			EmitStatus("正在截屏识别当前地图方向...", AlignVisualTone.Working);

			PreparedSvgTemplate template;
			try
			{
				template = await Task.Run(() => SvgTemplateBuilder.LoadOrGet(svgPath, nameResolver));
			}
			catch (Exception ex)
			{
				EmitStatus("地图模板解析失败：" + ex.Message, AlignVisualTone.Warning);
				return;
			}

			AlignmentResult? res = await CaptureAndMatchOnceAsync(
				template,
				selfHandles,
				useEntrancePrior: false,
				previousZoneName: _previousZoneName,
				requireGameForeground: false,
				allowDesktopFallback: false,
				CancellationToken.None);

			if (res == null)
			{
				EmitStatus("未找到《流放之路2》游戏窗口（请确认游戏未最小化）", AlignVisualTone.Warning);
				return;
			}

			if (res.Status == AlignMatchStatus.NoMapDetected || res.RankedCandidates.Count == 0)
			{
				EmitStatus(res.Summary, AlignVisualTone.Warning);
				return;
			}

			_lastCandidates = res.RankedCandidates;
			_candidateIndex = 0;
			_lastMatchedSvgPath = svgPath;

			string? seedKey = BuildSeedKey(_activeAreaCode, _activeSeed, svgPath);
			bool sameLockedInstance =
				_lockedOrientation.HasValue &&
				_lockedConfidence >= 65 &&
				((seedKey != null && seedKey == _lockedSeedKey) ||
				 (seedKey == null && string.Equals(_lastMatchedSvgPath, svgPath, StringComparison.OrdinalIgnoreCase)));

			// Anti-regression guard: if we already have a strong locked orientation for this exact instance,
			// do NOT overwrite it with a weak/ambiguous single-frame snapshot from an empty patch of snow/field!
			// Still trigger mosaic-to-guide coordinate re-sync so the full map dot refreshes immediately.
			if (sameLockedInstance && res.Status == AlignMatchStatus.Ambiguous && res.ConfidencePercent < _lockedConfidence - 12 &&
			    res.Best.Orientation != _lockedOrientation!.Value)
			{
				_forceMosaicRelocalize = true;
				string dbgSuffixKeep = saveDebugSnapshot ? " · 已存诊断图" : "";
				EmitStatus($"保持已锁定 {_lockedOrientation.Value.DisplayLabel}（已重对拼图坐标，换向请点“换候选”）{dbgSuffixKeep}",
					AlignVisualTone.Locked,
					_lastCandidates.Count > 1 ? $"候选 1/{Math.Min(8, _lastCandidates.Count)}" : null);
				return;
			}

			_lockedOrientation = res.Best.Orientation;
			_lockedConfidence = res.ConfidencePercent;
			_lockedActivePixels = res.ActiveEdgePixels;
			_lockedSeedKey = seedKey;

			if (res.Status == AlignMatchStatus.Locked)
			{
				if (seedKey != null && res.ConfidencePercent >= 80 && res.Margin >= 0.12f && (res.ActiveEdgePixels >= 1200 || res.Best.NearEntrance))
				{
					_seedOrientationCache[seedKey] = res.Best.Orientation;
				}
				if (res.ConfidencePercent >= 80 && res.Margin >= 0.14f)
				{
					UpdateCalibratedScale(res.DetectedSource, res.Best.MatchedScale);
				}
			}

			OrientationReady?.Invoke(res.Best.Orientation, res, res.Status == AlignMatchStatus.Locked);
			if (res.Status != AlignMatchStatus.Ambiguous || res.ConfidencePercent >= 48)
			{
				var seeded = SeedPlayerFromAlignment(template, res);
				PlayerLocationUpdated?.Invoke(seeded);
			}
			else
			{
				_forceMosaicRelocalize = true;
				_playerTracker.Reset(svgPath, res.Best.Orientation);
				PlayerLocationUpdated?.Invoke(null);
			}
			if (LivePositionTrackingEnabled)
			{
				StartLivePositionTracking(svgPath, res.Best.Orientation, nameResolver, () => selfHandles);
			}
			AlignVisualTone tone = res.Status == AlignMatchStatus.Locked ? AlignVisualTone.Locked
				: res.Status == AlignMatchStatus.Tentative ? AlignVisualTone.Idle
				: AlignVisualTone.Warning;
			string srcTag = res.DetectedSource == MapCaptureSource.TabOverlay ? "Tab" : "小地图";
			string dbgSuffix = saveDebugSnapshot ? " · 已存诊断图" : "";
			EmitStatus($"{res.Best.Orientation.DisplayLabel} · {res.ConfidencePercent}% [{srcTag}] ({res.ElapsedMs}ms){dbgSuffix}", tone,
				_lastCandidates.Count > 1 ? $"候选 1/{_lastCandidates.Count}" : null);
		}
		finally
		{
			SaveDebugCaptures = prevDebug;
		}
	}

	/// <summary>
	/// Cycles through top ranked D8 orientation candidates (up to all 8 matching-parity isometric orientations!).
	/// </summary>
	public MapOrientation? CycleNextCandidate()
	{
		if (_lastCandidates.Count <= 1) return null;
		int displayCount = Math.Min(8, _lastCandidates.Count);
		_candidateIndex = (_candidateIndex + 1) % displayCount;
		var cand = _lastCandidates[_candidateIndex];
		EmitStatus($"已切候选 {_candidateIndex + 1}/{displayCount}：{cand.Orientation.DisplayLabel}", AlignVisualTone.Idle,
			$"候选 {_candidateIndex + 1}/{displayCount}");

		string? seedKey = BuildSeedKey(_activeAreaCode, _activeSeed, _lastMatchedSvgPath);
		if (seedKey != null) _seedOrientationCache[seedKey] = cand.Orientation;

		return cand.Orientation;
	}

	private async Task<AlignmentResult?> CaptureAndMatchOnceAsync(
		PreparedSvgTemplate template,
		IReadOnlyList<nint> selfHandles,
		bool useEntrancePrior,
		string? previousZoneName,
		bool requireGameForeground,
		bool allowDesktopFallback,
		CancellationToken ct)
	{
		if (!await _captureGate.WaitAsync(400, ct))
		{
			return null;
		}
		try
		{
			return await Task.Run(() =>
			{
				if (requireGameForeground)
				{
					nint hwnd = GameScreenCapture.FindGameWindow(out _);
					if (hwnd == IntPtr.Zero || !GameScreenCapture.IsGameForeground(hwnd))
					{
						return null;
					}
				}

				CapturedFrame? frame = GameScreenCapture.CaptureGameWindow(selfHandles, allowDesktopFallback);
				if (frame == null) return null;

				if (SaveDebugCaptures)
				{
					try
					{
						var (tab, corner) = MinimapExtractor.ExtractBoth(frame.Bgra, frame.Width, frame.Height, frame.ExclusionRects);
						string dbgDir = Path.Combine(AppContext.BaseDirectory, "data");
						GameScreenCapture.SaveWireframeDebugPng(tab, Path.Combine(dbgDir, "debug-tab-wireframe.png"));
						GameScreenCapture.SaveWireframeDebugPng(corner, Path.Combine(dbgDir, "debug-corner-wireframe.png"));
					}
					catch
					{
					}
				}

				List<(float DxScreen, float DyScreen)> trailOffsets;
				(float DxScreen, float DyScreen)? spawnOff;
				lock (_cornerAccSync)
				{
					trailOffsets = _cornerAccumulator.GetRelativeTrailScreenOffsets();
					spawnOff = _cornerAccumulator.GetSpawnOffsetScreen();
				}

				bool nearSpawn = useEntrancePrior ||
					(spawnOff.HasValue && (spawnOff.Value.DxScreen * spawnOff.Value.DxScreen + spawnOff.Value.DyScreen * spawnOff.Value.DyScreen) <= 95f * 95f);

				var opts = new MatchRequestOptions
				{
					UseEntrancePrior = nearSpawn,
					PreviousZoneName = previousZoneName,
					CalibratedTabScale = CalibratedTabScale,
					CalibratedCornerScale = CalibratedCornerScale,
					// PoE2's camera is strictly fixed at a 45° isometric projection relative to world-grid SVGs (±45°, ±135° x {Normal, FlipH})!
					Isometric45Only = true,
					ApplyIsometricUnsquash = true,
					WalkedTrailScreenOffsets = trailOffsets,
					SpawnOffsetScreen = spawnOff,
				};

				// Corner-First + Multi-Frame Unified Mosaic Stitching (supports continuous Tab-open & Corner handoff!):
				ExtractedFrameBundle bundle = MinimapExtractor.ExtractAll(frame.Bgra, frame.Width, frame.Height, frame.ExclusionRects);
				if (bundle.CornerMinimapExclusive)
				{
					ExtractedWireframe cornerInput;
					LiveMosaicExport? mosaicExport;
					lock (_cornerAccSync)
					{
						cornerInput = _cornerAccumulator.AddAndBuild(bundle.Corner);
						mosaicExport = _cornerAccumulator.ExportCompanionLiveMap();
						opts = new MatchRequestOptions
						{
							UseEntrancePrior = opts.UseEntrancePrior,
							PreviousZoneName = opts.PreviousZoneName,
							CalibratedTabScale = opts.CalibratedTabScale,
							CalibratedCornerScale = opts.CalibratedCornerScale,
							Isometric45Only = true,
							ApplyIsometricUnsquash = true,
							WalkedTrailScreenOffsets = _cornerAccumulator.GetRelativeTrailScreenOffsets(),
							SpawnOffsetScreen = _cornerAccumulator.GetSpawnOffsetScreen(),
						};
					}
					if (mosaicExport != null) LiveMosaicUpdated?.Invoke(mosaicExport);
					return MapOrientationMatcher.MatchSingleWireframe(cornerInput, template, opts);
				}

				// User has Tab open -> continuously stitch half/full-zone Tab outline via Tab visual odometry!
				if (bundle.WideTab.ActiveEdgePixels >= 140)
				{
					LiveMosaicExport? tabExport = null;
					ExtractedWireframe? stitchedTabWf = null;
					lock (_cornerAccSync)
					{
						if (_cornerAccumulator.IntegrateTabSnapshot(bundle.WideTab))
						{
							tabExport = _cornerAccumulator.ExportCompanionLiveMap();
							opts = new MatchRequestOptions
							{
								UseEntrancePrior = opts.UseEntrancePrior,
								PreviousZoneName = opts.PreviousZoneName,
								CalibratedTabScale = opts.CalibratedTabScale,
								CalibratedCornerScale = opts.CalibratedCornerScale,
								Isometric45Only = true,
								ApplyIsometricUnsquash = true,
								WalkedTrailScreenOffsets = _cornerAccumulator.GetRelativeTrailScreenOffsets(),
								SpawnOffsetScreen = _cornerAccumulator.GetSpawnOffsetScreen(),
							};
							// If stitched multi-frame Tab canvas captured notably MORE of the zone than 1 single cropped Tab frame, match the fuller silhouette!
							if (_cornerAccumulator.ActivePixelCount >= bundle.WideTab.ActiveEdgePixels * 1.15f &&
							    _cornerAccumulator.ActivePixelCount >= 400)
							{
								stitchedTabWf = _cornerAccumulator.ExportCurrentStitchedWireframe();
							}
						}
					}
					if (tabExport != null) LiveMosaicUpdated?.Invoke(tabExport);
					if (stitchedTabWf != null && stitchedTabWf.ActiveEdgePixels >= bundle.WideTab.ActiveEdgePixels)
					{
						return MapOrientationMatcher.MatchSingleWireframe(stitchedTabWf, template, opts);
					}
				}

				return MapOrientationMatcher.MatchFullFrame(
					frame.Bgra, frame.Width, frame.Height, template, frame.ExclusionRects, opts);
			}, ct);
		}
		catch (OperationCanceledException)
		{
			return null;
		}
		finally
		{
			_captureGate.Release();
		}
	}

	private void UpdateCalibratedScale(MapCaptureSource source, float matchedScale)
	{
		if (matchedScale < 0.58f || matchedScale > 2.20f) return;
		if (source == MapCaptureSource.TabOverlay)
		{
			CalibratedTabScale = CalibratedTabScale.HasValue
				? CalibratedTabScale.Value * 0.65f + matchedScale * 0.35f
				: matchedScale;
			CalibrationScaleUpdated?.Invoke();
		}
		else if (source == MapCaptureSource.CornerMinimap)
		{
			CalibratedCornerScale = CalibratedCornerScale.HasValue
				? CalibratedCornerScale.Value * 0.65f + matchedScale * 0.35f
				: matchedScale;
			CalibrationScaleUpdated?.Invoke();
		}
	}

	private PlayerLocationSnapshot SeedPlayerFromAlignment(PreparedSvgTemplate template, AlignmentResult res)
	{
		long epoch;
		float wx, wy;
		bool hasMosaic;
		lock (_cornerAccSync)
		{
			epoch = _cornerAccumulator.Epoch;
			wx = _cornerAccumulator.WorldPlayerX;
			wy = _cornerAccumulator.WorldPlayerY;
			hasMosaic = _cornerAccumulator.ActivePixelCount >= 35;
		}
		return _playerTracker.SeedMosaicAnchorFromAlignment(template, res, epoch, wx, wy, hasMosaic);
	}

	private static string? BuildSeedKey(string? areaCode, string? seed, string? svgPath)
	{
		if (string.IsNullOrWhiteSpace(seed) || seed == "1" || string.IsNullOrWhiteSpace(svgPath)) return null;
		return $"{areaCode ?? ""}|{seed}|{Path.GetFileName(svgPath)}";
	}

	private void EmitStatus(string text, AlignVisualTone tone, string? candidateHint = null)
	{
		UiStatusChanged?.Invoke(new AlignUiUpdate(text, tone, _lastCandidates.Count > 1, candidateHint));
	}

	public void StartLivePositionTracking(
		string? svgPath,
		MapOrientation lockedOrientation,
		Func<string, string>? nameResolver,
		Func<IReadOnlyList<nint>> getSelfHandles)
	{
		StopLivePositionTracking();
		if (!LivePositionTrackingEnabled) return;

		CancellationTokenSource cts = new();
		_livePosCts = cts;
		_ = RunLivePositionLoopAsync(svgPath, lockedOrientation, nameResolver, getSelfHandles, cts.Token);
	}

	private async Task RunLivePositionLoopAsync(
		string? svgPath,
		MapOrientation initialOrientation,
		Func<string, string>? nameResolver,
		Func<IReadOnlyList<nint>> getSelfHandles,
		CancellationToken ct)
	{
		PreparedSvgTemplate? template = null;
		if (!string.IsNullOrWhiteSpace(svgPath) && File.Exists(svgPath))
		{
			try
			{
				template = await Task.Run(() => SvgTemplateBuilder.LoadOrGet(svgPath, nameResolver), ct);
			}
			catch
			{
				template = null;
			}
		}

		long lastPublishedMosaicVer = -1;
		int idleHeartbeat = 0;
		int consecutiveTabOnlyTicks = 0;

		while (!ct.IsCancellationRequested && LivePositionTrackingEnabled)
		{
			try
			{
				await Task.Delay(380, ct);
			}
			catch (OperationCanceledException)
			{
				break;
			}

			if (ct.IsCancellationRequested || !LivePositionTrackingEnabled) break;
			if (!await _captureGate.WaitAsync(0, ct)) continue;

			try
			{
				IReadOnlyList<nint> selfHandles = getSelfHandles();
				MapOrientation activeOri = _lockedOrientation ?? initialOrientation;

				var tickOut = await Task.Run(() =>
				{
					CapturedFrame? frame = GameScreenCapture.CaptureGameWindow(selfHandles, allowDesktopFallback: false);
					if (frame == null) return (Snap: (PlayerLocationSnapshot?)null, Mosaic: (LiveMosaicExport?)null, Refined: (AlignmentResult?)null);

					ExtractedFrameBundle bundle = MinimapExtractor.ExtractAll(frame.Bgra, frame.Width, frame.Height, frame.ExclusionRects);

					// 1. Always keep the real-map mosaic alive & stitched (Corner live stitching + 0.5s Tab-flash full sync!)
					LiveMosaicExport? mosaic = null;
					int activePx = 0, iconCnt = 0, mosaicFw = frame.Width, mosaicFh = frame.Height;
					long mosaicEpoch = 0;
					float mosaicWx = 0f, mosaicWy = 0f, mosaicPxPerCell = 1.4f;
					List<(float Wx, float Wy)> mosaicWorldTrail = new();
					bool tabJustSynced = false;

					lock (_cornerAccSync)
					{
						if (bundle.CornerMinimapExclusive)
						{
							_cornerAccumulator.AddAndBuild(bundle.Corner);
							consecutiveTabOnlyTicks = 0;
						}
						else if (bundle.WideTab.ActiveEdgePixels >= 140)
						{
							tabJustSynced = _cornerAccumulator.IntegrateTabSnapshot(bundle.WideTab);
							consecutiveTabOnlyTicks++;
						}

						activePx = _cornerAccumulator.ActivePixelCount;
						iconCnt = _cornerAccumulator.IconCount;
						mosaicEpoch = _cornerAccumulator.Epoch;
						mosaicWx = _cornerAccumulator.WorldPlayerX;
						mosaicWy = _cornerAccumulator.WorldPlayerY;
						mosaicPxPerCell = _cornerAccumulator.ScreenPxPerCanvasCell;
						if (_cornerAccumulator.GameFrameWidth > 0) mosaicFw = _cornerAccumulator.GameFrameWidth;
						if (_cornerAccumulator.GameFrameHeight > 0) mosaicFh = _cornerAccumulator.GameFrameHeight;
						if (activePx >= 35) mosaicWorldTrail = _cornerAccumulator.GetWorldTrailSnapshot();

						if (_cornerAccumulator.LiveMapVersion != lastPublishedMosaicVer || (++idleHeartbeat % 3 == 0))
						{
							mosaic = _cornerAccumulator.ExportCompanionLiveMap();
							if (mosaic != null) lastPublishedMosaicVer = mosaic.Version;
						}
					}

					// 2. Progressive Milestone Orientation Refinement (never permanently stuck on a weak early single-room lock!)
					AlignmentResult? refined = null;
					if (template != null && !_userManualOverride && AutoAlignEnabled &&
					    (DateTime.UtcNow - _lastRefineUtc).TotalSeconds >= 3.5)
					{
						bool hitAreaMilestone =
							(_lastRefinePixels < 450 && activePx >= 450) ||
							(_lastRefinePixels < 1100 && activePx >= 1100) ||
							(_lastRefinePixels < 2200 && activePx >= 2200) ||
							(_lastRefinePixels < 3800 && activePx >= 3800) ||
							(_lastRefinePixels < 6000 && activePx >= 6000) ||
							(_lastRefinePixels < 9000 && activePx >= 9000);
						bool hitNewIcon = iconCnt > _lastRefineIcons && iconCnt >= 2 && activePx >= 300;
						bool currentIsNonIso = Math.Abs(((activeOri.SliderDegrees % 90) + 90) % 90 - 45) > 2;

						if (hitAreaMilestone || hitNewIcon || (currentIsNonIso && activePx >= 250))
						{
							ExtractedWireframe? stitchedWf;
							List<(float DxScreen, float DyScreen)> trailOffsets;
							(float DxScreen, float DyScreen)? spawnOff;
							lock (_cornerAccSync)
							{
								stitchedWf = _cornerAccumulator.ExportCurrentStitchedWireframe();
								trailOffsets = _cornerAccumulator.GetRelativeTrailScreenOffsets();
								spawnOff = _cornerAccumulator.GetSpawnOffsetScreen();
							}
							_lastRefinePixels = activePx;
							_lastRefineIcons = iconCnt;
							_lastRefineUtc = DateTime.UtcNow;

							if (stitchedWf != null && stitchedWf.ActiveEdgePixels >= 200)
							{
								var rOpts = new MatchRequestOptions
								{
									UseEntrancePrior = false,
									PreviousZoneName = _previousZoneName,
									CalibratedTabScale = CalibratedTabScale,
									CalibratedCornerScale = CalibratedCornerScale,
									Isometric45Only = true,
									ApplyIsometricUnsquash = true,
									WalkedTrailScreenOffsets = trailOffsets,
									SpawnOffsetScreen = spawnOff,
								};
								var rRes = MapOrientationMatcher.MatchSingleWireframe(stitchedWf, template, rOpts);
								if (rRes.Status != AlignMatchStatus.NoMapDetected && rRes.RankedCandidates.Count > 0)
								{
									// Multi-room / full-zone stitched outline has vastly more geometric evidence than an early spawn guess!
									bool multiRoomAuthority =
										activePx >= Math.Max(1600, _lockedActivePixels * 2) &&
										rRes.Best.Orientation != activeOri &&
										rRes.Margin >= 0.04f &&
										rRes.ConfidencePercent >= Math.Max(48, _lockedConfidence - 8);
									bool better =
										currentIsNonIso ||
										multiRoomAuthority ||
										(rRes.Status == AlignMatchStatus.Locked && rRes.ConfidencePercent >= Math.Max(70, _lockedConfidence + 3)) ||
										(rRes.Status == AlignMatchStatus.Locked && _lockedConfidence < 72) ||
										(rRes.ConfidencePercent >= _lockedConfidence + 10 && rRes.Margin >= 0.06f);
									if (better) refined = rRes;
								}
							}
						}
					}

					// 3. Unified Single-Source-of-Truth Guide Map Position Sync:
					//    Both Tab-open continuous odometry AND Corner minimap odometry feed _cornerAccumulator seamlessly
					//    and drive the full 2.5D guide map's player dot & trail without mode-switch glitches!
					PlayerLocationSnapshot? snap = null;
					if (template != null)
					{
						MapOrientation effectiveOri = refined?.Best.Orientation ?? activeOri;
						bool forceReloc = _forceMosaicRelocalize;
						_forceMosaicRelocalize = false;

						if (refined != null)
						{
							snap = _playerTracker.SeedMosaicAnchorFromAlignment(
								template, refined, mosaicEpoch, mosaicWx, mosaicWy, activePx >= 35);
						}
						else if (activePx >= 35)
						{
							snap = _playerTracker.SyncFromStitchedMosaic(
								template,
								effectiveOri,
								mosaicEpoch,
								mosaicWx,
								mosaicWy,
								mosaicWorldTrail,
								mosaicPxPerCell,
								mosaicFw,
								mosaicFh,
								activePx,
								iconCnt,
								() => { lock (_cornerAccSync) { return _cornerAccumulator.ExportCurrentStitchedWireframe(); } },
								CalibratedCornerScale,
								CalibratedTabScale,
								forceRelocalize: forceReloc,
								applyIsoUnsquash: true,
								tabJustSynced: tabJustSynced && consecutiveTabOnlyTicks == 1);
						}
						else
						{
							snap = _playerTracker.TrackFrame(
								frame.Bgra, frame.Width, frame.Height,
								template, effectiveOri,
								CalibratedTabScale, CalibratedCornerScale,
								frame.ExclusionRects,
								applyIsoUnsquash: true);
						}
					}

					return (Snap: snap, Mosaic: mosaic, Refined: refined);
				}, ct);

				if (ct.IsCancellationRequested) break;

				if (tickOut.Mosaic != null)
				{
					LiveMosaicUpdated?.Invoke(tickOut.Mosaic);
				}

				if (tickOut.Refined != null)
				{
					var r = tickOut.Refined;
					_lastCandidates = r.RankedCandidates;
					_candidateIndex = 0;
					_lockedOrientation = r.Best.Orientation;
					_lockedConfidence = r.ConfidencePercent;
					_lockedActivePixels = Math.Max(_lockedActivePixels, r.ActiveEdgePixels);
					string? sKey = BuildSeedKey(_activeAreaCode, _activeSeed, svgPath);
					if (sKey != null && r.Status == AlignMatchStatus.Locked && r.ConfidencePercent >= 80 && r.Margin >= 0.12f)
					{
						_seedOrientationCache[sKey] = r.Best.Orientation;
					}
					OrientationReady?.Invoke(r.Best.Orientation, r, r.Status == AlignMatchStatus.Locked);
					EmitStatus($"已渐进精校 {r.Best.Orientation.DisplayLabel} · {r.ConfidencePercent}% [拼图复核]",
						r.Status == AlignMatchStatus.Locked ? AlignVisualTone.Locked : AlignVisualTone.Idle,
						_lastCandidates.Count > 1 ? $"候选 1/{Math.Min(8, _lastCandidates.Count)}" : null);
				}

				if (tickOut.Snap != null)
				{
					PlayerLocationUpdated?.Invoke(tickOut.Snap);
				}
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch
			{
			}
			finally
			{
				_captureGate.Release();
			}
		}
	}

	public void StopLivePositionTracking()
	{
		CancellationTokenSource? prev = Interlocked.Exchange(ref _livePosCts, null);
		if (prev != null)
		{
			try { prev.Cancel(); } catch { }
			prev.Dispose();
		}
	}

	public void CancelTracking()
	{
		CancellationTokenSource? prev = Interlocked.Exchange(ref _trackingCts, null);
		if (prev != null)
		{
			try { prev.Cancel(); } catch { }
			prev.Dispose();
		}
	}

	public void Dispose()
	{
		CancelTracking();
		StopLivePositionTracking();
		_logWatcher.Dispose();
		_captureGate.Dispose();
	}
}
