using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace AtlasDesktop.AutoAlign;

internal readonly record struct SvgPoint(float X, float Y);

internal sealed class PlayerLocationSnapshot
{
	public required float SvgX { get; init; }
	public required float SvgY { get; init; }
	public required float GridX { get; init; }
	public required float GridY { get; init; }
	public required int ConfidencePercent { get; init; }
	public required MapCaptureSource Source { get; init; }
	public required DateTime UpdatedAtUtc { get; init; }
	public required List<SvgPoint> Trail { get; init; }
	public required long ElapsedMs { get; init; }
}

/// <summary>
/// Rock-solid, drift-free real-time player localizer combining:
/// 1) ZUPT (Zero-Velocity Update) Hysteresis State Machine over Keyframe + Frame-to-Frame Visual Odometry
///    -> literal 0.00 px drift while standing still in snowy/spell-heavy scenes, zero swallowed slow-walk motion!
/// 2) Wall-Verified Icon Anchoring (requires either 3 distinct icon types or 2 icons verified against local template walls,
///    plus 2-tick confirmation for distant jumps -> immune to orange campfire + blue ice false teleports!)
/// 3) High-Confidence Template Correction Gate (never lets 20%-35% noisy template peaks pull the dot!)
/// 4) Smart Tab-vs-Corner Disambiguation with independent per-source scale locks & exact screen-center projection.
/// </summary>
internal sealed class PlayerPositionTracker
{
	private const int MaxTrailPoints = 56;
	private const int OdomGridSize = 128;

	private static readonly float[] InitialTabScaleLadder = { 0.65f, 0.78f, 0.92f, 1.08f, 1.26f, 1.48f, 1.72f };
	private static readonly float[] InitialCornerScaleLadder = { 0.68f, 0.82f, 0.98f, 1.16f, 1.38f, 1.64f, 1.94f };

	private readonly object _sync = new();
	private string? _activeSvgPath;
	private MapOrientation _activeOrientation;

	// Separate per-source scale locks (Tab overlay zoom != Corner minimap zoom in PoE2!)
	private float _activeTabScale = 1.08f;
	private bool _hasTabScale;
	private float _activeCornerScale = 1.18f;
	private bool _hasCornerScale;

	private bool _hasPosition;
	private float _smoothGridX;
	private float _smoothGridY;
	private float _lastSvgX;
	private float _lastSvgY;
	private int _lastConfidence;
	private MapCaptureSource _lastSource = MapCaptureSource.None;
	private DateTime _lastUpdateUtc = DateTime.MinValue;
	private readonly List<SvgPoint> _trail = new(MaxTrailPoints);

	// ZUPT Hysteresis state: Stationary requires stronger displacement to start moving; Moving tracks smoothly down to sub-cell!
	private bool _isMoving;
	private int _stillTicks;

	// Keyframe visual odometry state: anchored at the last COMMITTED position (_keyGridX, _keyGridY)
	private float[]? _keyOdomSpecRe;
	private float[]? _keyOdomSpecIm;
	private MapCaptureSource _keyOdomSource = MapCaptureSource.None;
	private float _keyOdomScreenPxPerCell;
	private float _keyOdomEnergy;
	private float _keyGridX;
	private float _keyGridY;
	private DateTime _keyOdomUtc = DateTime.MinValue;

	// Previous-frame visual odometry spectrum (detects instant stopping after a walk!)
	private float[]? _prevFrameSpecRe;
	private float[]? _prevFrameSpecIm;
	private MapCaptureSource _prevFrameSource = MapCaptureSource.None;
	private float _prevFramePxPerCell;
	private float _prevFrameEnergy;
	private DateTime _prevFrameUtc = DateTime.MinValue;

	// Anti-teleport guard for template global relock (requires 3 consecutive ticks with consistent offset vector)
	private float _pendingOffX;
	private float _pendingOffY;
	private int _pendingJumpHits;

	// 2-tick confirmation guard for distant icon jumps (>10 grid cells)
	private float _pendingIconGx;
	private float _pendingIconGy;
	private int _pendingIconHits;

	// 3-tick consistent initial-position acquisition for procedurally shuffled dungeons (e.g. Crypt / Tomb)
	private float _pendingInitGx;
	private float _pendingInitGy;
	private int _pendingInitHits;

	public void Reset(string? svgPath = null, MapOrientation? orientation = null)
	{
		lock (_sync)
		{
			_activeSvgPath = svgPath;
			if (orientation.HasValue) _activeOrientation = orientation.Value;
			_hasPosition = false;
			_lastConfidence = 0;
			_lastSource = MapCaptureSource.None;
			_lastUpdateUtc = DateTime.MinValue;
			_trail.Clear();
			_isMoving = false;
			_stillTicks = 0;
			_pendingJumpHits = 0;
			_pendingIconHits = 0;
			_pendingInitHits = 0;
			ClearOdometryLocked();
		}
	}

	private void ClearOdometryLocked()
	{
		_keyOdomSpecRe = null;
		_keyOdomSpecIm = null;
		_keyOdomSource = MapCaptureSource.None;
		_keyOdomEnergy = 0f;
		_prevFrameSpecRe = null;
		_prevFrameSpecIm = null;
		_prevFrameSource = MapCaptureSource.None;
		_prevFrameEnergy = 0f;
	}

	public PlayerLocationSnapshot SeedFromAlignment(PreparedSvgTemplate template, AlignmentResult alignment)
	{
		var slice = FindSlice(template, alignment.Best.Orientation);
		float gx = alignment.Best.PlayerGridX;
		float gy = alignment.Best.PlayerGridY;
		SnapToWalkable(slice.WalkableMask, slice.GridSize, ref gx, ref gy, maxRadius: 4);
		var svgPt = SliceGridToSvg(template, slice.Orientation, gx, gy);
		lock (_sync)
		{
			_activeSvgPath = template.SvgPath;
			_activeOrientation = slice.Orientation;
			if (alignment.Best.MatchedScale >= 0.55f && alignment.Best.MatchedScale <= 2.25f)
			{
				if (alignment.DetectedSource == MapCaptureSource.CornerMinimap)
				{
					_activeCornerScale = alignment.Best.MatchedScale;
					_hasCornerScale = true;
				}
				else
				{
					_activeTabScale = alignment.Best.MatchedScale;
					_hasTabScale = true;
				}
			}
			_hasPosition = true;
			_smoothGridX = gx;
			_smoothGridY = gy;
			_keyGridX = gx;
			_keyGridY = gy;
			_lastSvgX = svgPt.X;
			_lastSvgY = svgPt.Y;
			_lastConfidence = alignment.ConfidencePercent;
			_lastSource = alignment.DetectedSource;
			_lastUpdateUtc = DateTime.UtcNow;
			_trail.Clear();
			_trail.Add(svgPt);
			_isMoving = false;
			_stillTicks = 0;
			_pendingJumpHits = 0;
			_pendingIconHits = 0;
			_pendingInitHits = 0;
			ClearOdometryLocked();
			return BuildSnapshotLocked(alignment.ElapsedMs);
		}
	}

	public PlayerLocationSnapshot? GetCurrentSnapshot()
	{
		lock (_sync)
		{
			if (!_hasPosition) return null;
			return BuildSnapshotLocked(0);
		}
	}

	private readonly record struct SourceEval(
		ExtractedWireframe Wf,
		float[]? OdomRe,
		float[]? OdomIm,
		float OdomPxPerCell,
		float OdomEnergy,
		bool HasKeyOdom,
		float KeyMoveScreenX,
		float KeyMoveScreenY,
		float KeyOdomConf,
		bool HasPrevOdom,
		float PrevMoveScreenX,
		float PrevMoveScreenY,
		float PrevMoveScreenDist,
		float PrevOdomConf,
		bool UsedPrevOdomFallback,
		bool StationaryFrame,
		float PredGx,
		float PredGy,
		bool TemplateMatched,
		float LocalGx,
		float LocalGy,
		float LocalScore,
		float LocalPsr,
		float GlobalGx,
		float GlobalGy,
		float GlobalScore,
		float GlobalPsr,
		float MatchedScale,
		float QualityMetric);

	public PlayerLocationSnapshot? TrackFrame(
		byte[] bgra,
		int frameW,
		int frameH,
		PreparedSvgTemplate template,
		MapOrientation lockedOrientation,
		float? calibratedTabScale,
		float? calibratedCornerScale,
		IReadOnlyList<PixelRect>? exclusionRects = null,
		bool applyIsoUnsquash = false)
	{
		Stopwatch sw = Stopwatch.StartNew();
		OrientedTemplateSlice slice = FindSlice(template, lockedOrientation);
		float yScale = applyIsoUnsquash ? MapOrientationMatcher.InvIsoSquashY : 1f;

		lock (_sync)
		{
			if (!string.Equals(_activeSvgPath, template.SvgPath, StringComparison.OrdinalIgnoreCase) ||
			    _activeOrientation != lockedOrientation)
			{
				_activeSvgPath = template.SvgPath;
				_activeOrientation = lockedOrientation;
				_hasPosition = false;
				_trail.Clear();
				_isMoving = false;
				_stillTicks = 0;
				_pendingJumpHits = 0;
				_pendingIconHits = 0;
				_pendingInitHits = 0;
				ClearOdometryLocked();
			}
		}

		ExtractedFrameBundle bundle = MinimapExtractor.ExtractAll(bgra, frameW, frameH, exclusionRects);
		bool cornerClearlyActive = bundle.CornerMinimapExclusive;

		// 1. Wall-Verified Pinpoint Icon-Anchored Localization (check Corner directly when Corner Minimap is active, else Tab!)
		bool iconOk = false;
		float iconGx = 0, iconGy = 0, iconScale = 1.18f;
		int iconConf = 0;
		MapCaptureSource iconSrc = cornerClearlyActive ? MapCaptureSource.CornerMinimap : MapCaptureSource.TabOverlay;
		if (cornerClearlyActive)
		{
			iconOk = TryLocalizeByIconsVerified(bundle.Corner, template, slice, frameW, frameH, calibratedCornerScale,
				out iconGx, out iconGy, out iconScale, out iconConf);
		}
		else
		{
			iconOk = TryLocalizeByIconsVerified(bundle.CenterTab, template, slice, frameW, frameH, calibratedTabScale,
				out iconGx, out iconGy, out iconScale, out iconConf);
			if (!iconOk)
			{
				iconOk = TryLocalizeByIconsVerified(bundle.WideTab, template, slice, frameW, frameH, calibratedTabScale,
					out iconGx, out iconGy, out iconScale, out iconConf);
			}
		}

		if (iconOk)
		{
			var iconSnap = TryCommitIconAnchor(template, slice, iconGx, iconGy, iconScale, iconConf, iconSrc, sw.ElapsedMilliseconds);
			if (iconSnap != null)
			{
				ExtractedWireframe odomWf = cornerClearlyActive
					? bundle.Corner
					: (bundle.WideTab.ActiveEdgePixels >= 75 ? bundle.WideTab : bundle.CenterTab);
				StoreKeyframeFromWireframe(odomWf, frameW, frameH, iconSnap.GridX, iconSnap.GridY);
				return iconSnap;
			}
		}
		else
		{
			lock (_sync) { _pendingIconHits = 0; }
		}

		// 2. Collect viable candidate wireframes (when Corner Minimap is clearly active, Tab is guaranteed CLOSED in PoE2!)
		ExtractedWireframe? tabWf = cornerClearlyActive
			? null
			: (bundle.WideTab.ActiveEdgePixels >= 80 && bundle.WideTab.ConnectedComponentCount >= 2) ? bundle.WideTab
			: (bundle.CenterTab.ActiveEdgePixels >= 70 && bundle.CenterTab.ConnectedComponentCount >= 2) ? bundle.CenterTab
			: null;
		ExtractedWireframe? cornerWf =
			(bundle.Corner.ActiveEdgePixels >= 42 && bundle.Corner.ConnectedComponentCount >= 1) ? bundle.Corner
			: null;

		if (tabWf == null && cornerWf == null)
		{
			return null;
		}

		bool hasPrev, wasMoving;
		float prevGx, prevGy;
		MapCaptureSource lastSrc;
		lock (_sync)
		{
			hasPrev = _hasPosition;
			wasMoving = _isMoving;
			prevGx = _smoothGridX;
			prevGy = _smoothGridY;
			lastSrc = _lastSource;
		}

		SourceEval? tabEval = tabWf != null
			? EvaluateSource(tabWf, frameW, frameH, template, slice, calibratedTabScale, hasPrev, wasMoving, prevGx, prevGy, lastSrc, yScale)
			: null;
		SourceEval? cornerEval = cornerWf != null
			? EvaluateSource(cornerWf, frameW, frameH, template, slice, calibratedCornerScale, hasPrev, wasMoving, prevGx, prevGy, lastSrc, yScale)
			: null;

		SourceEval? chosen = PickBestSourceEval(tabEval, cornerEval, lastSrc);
		if (!chosen.HasValue)
		{
			return null;
		}

		var ev = chosen.Value;

		// Always update previous-frame spectrum for next tick's instant-stop detector
		StorePrevFrameSpectrum(ev.OdomRe, ev.OdomIm, ev.Wf.Source, ev.OdomPxPerCell, ev.OdomEnergy);

		// ZUPT Stationary Lock: LITERAL ZERO DRIFT while standing still!
		if (hasPrev && ev.StationaryFrame)
		{
			lock (_sync)
			{
				_stillTicks++;
				if (_stillTicks >= 2) _isMoving = false;
				_lastUpdateUtc = DateTime.UtcNow;
				_lastSource = ev.Wf.Source;
				// Keep keyframe alive while stationary (prevents >10s idle deadlock!), and gently refresh texture every 6s!
				if (ev.HasKeyOdom && ev.KeyOdomConf >= 0.34f)
				{
					float moveDist = MathF.Sqrt(ev.KeyMoveScreenX * ev.KeyMoveScreenX + ev.KeyMoveScreenY * ev.KeyMoveScreenY);
					if (moveDist <= 1.8f && ev.KeyOdomConf >= 0.42f &&
					    (DateTime.UtcNow - _keyOdomUtc).TotalSeconds > 6.0 &&
					    ev.OdomRe != null && ev.OdomIm != null)
					{
						_keyOdomSpecRe = ev.OdomRe;
						_keyOdomSpecIm = ev.OdomIm;
						_keyOdomSource = ev.Wf.Source;
						_keyOdomScreenPxPerCell = ev.OdomPxPerCell;
						_keyOdomEnergy = ev.OdomEnergy;
					}
					_keyOdomUtc = DateTime.UtcNow;
				}
				else if (!ev.HasKeyOdom && ev.OdomRe != null && ev.OdomIm != null && ev.OdomEnergy >= 12f)
				{
					// Keyframe expired or source switched while standing still -> immediately re-anchor at current stationary position!
					_keyOdomSpecRe = ev.OdomRe;
					_keyOdomSpecIm = ev.OdomIm;
					_keyOdomSource = ev.Wf.Source;
					_keyOdomScreenPxPerCell = ev.OdomPxPerCell;
					_keyOdomEnergy = ev.OdomEnergy;
					_keyGridX = _smoothGridX;
					_keyGridY = _smoothGridY;
					_keyOdomUtc = DateTime.UtcNow;
				}
				return BuildSnapshotLocked(sw.ElapsedMilliseconds);
			}
		}

		// Case A: First position acquisition ->
		//   1) Single-frame immediate lock on sharp global peak (GlobalScore>=0.36, PSR>=2.5), OR
		//   2) Single-Entrance walkable-footprint projection on WideTab, OR
		//   3) 3-tick consistent lock on procedural dungeons (GlobalScore>=0.22, PSR>=1.85 agreeing within 6 cells)
		if (!hasPrev)
		{
			if (ev.TemplateMatched && ev.GlobalScore >= 0.36f && ev.GlobalPsr >= 2.5f)
			{
				int initConf = ComputeConf(ev.GlobalScore, ev.GlobalPsr);
				LearnSourceScale(ev.Wf.Source, ev.MatchedScale, ev.GlobalPsr >= 2.8f);
				var initSnap = CommitInitialPosition(template, slice, ev.GlobalGx, ev.GlobalGy, initConf, ev.Wf.Source, sw.ElapsedMilliseconds);
				StoreKeyframeDirect(ev.OdomRe, ev.OdomIm, ev.Wf.Source, ev.OdomPxPerCell, ev.OdomEnergy, initSnap.GridX, initSnap.GridY);
				return initSnap;
			}

			// Fallback A2: Single visible Entrance + walkable footprint projection (Corner when Corner is active, else WideTab!)
			ExtractedWireframe fpWf = cornerClearlyActive ? bundle.Corner : bundle.WideTab;
			float? fpCal = cornerClearlyActive ? calibratedCornerScale : calibratedTabScale;
			if (TryLocalizeByEntranceFootprint(fpWf, template, slice, frameW, frameH, fpCal,
				    out float entGx, out float entGy, out float entScale, out int entConf))
			{
				LearnSourceScale(fpWf.Source, entScale, strongPeak: false);
				var entSnap = CommitInitialPosition(template, slice, entGx, entGy, entConf, fpWf.Source, sw.ElapsedMilliseconds);
				StoreKeyframeFromWireframe(fpWf, frameW, frameH, entSnap.GridX, entSnap.GridY);
				return entSnap;
			}

			// Fallback A3: 3-frame consistent lower-threshold lock for procedurally shuffled crypts/dungeons & Corner Minimap
			if (ev.TemplateMatched && ev.Wf.ActiveEdgePixels >= 120 && ev.GlobalScore >= 0.22f && ev.GlobalPsr >= 1.75f)
			{
				int gxI = Math.Clamp((int)MathF.Round(ev.GlobalGx), 0, slice.GridSize - 1);
				int gyI = Math.Clamp((int)MathF.Round(ev.GlobalGy), 0, slice.GridSize - 1);
				if (slice.DilatedWalkableMask[gyI * slice.GridSize + gxI] != 0)
				{
					bool acquired = false;
					float acqGx = ev.GlobalGx, acqGy = ev.GlobalGy;
					lock (_sync)
					{
						float dx = ev.GlobalGx - _pendingInitGx;
						float dy = ev.GlobalGy - _pendingInitGy;
						if (_pendingInitHits > 0 && dx * dx + dy * dy <= 36f)
						{
							_pendingInitHits++;
							_pendingInitGx = _pendingInitGx * 0.5f + ev.GlobalGx * 0.5f;
							_pendingInitGy = _pendingInitGy * 0.5f + ev.GlobalGy * 0.5f;
						}
						else
						{
							_pendingInitGx = ev.GlobalGx;
							_pendingInitGy = ev.GlobalGy;
							_pendingInitHits = 1;
						}
						if (_pendingInitHits >= 3)
						{
							acquired = true;
							acqGx = _pendingInitGx;
							acqGy = _pendingInitGy;
							_pendingInitHits = 0;
						}
					}
					if (acquired)
					{
						int initConf = Math.Clamp(ComputeConf(ev.GlobalScore, ev.GlobalPsr), 48, 72);
						var initSnap = CommitInitialPosition(template, slice, acqGx, acqGy, initConf, ev.Wf.Source, sw.ElapsedMilliseconds);
						StoreKeyframeDirect(ev.OdomRe, ev.OdomIm, ev.Wf.Source, ev.OdomPxPerCell, ev.OdomEnergy, initSnap.GridX, initSnap.GridY);
						return initSnap;
					}
				}
			}
			return null;
		}

		// Case C: Pure Visual Odometry Motion Fusion (removed Case B unanchored global teleports & Case C static-sample wall pulling!)
		// Static sample SVGs have procedurally shifted interior walls; pulling toward sample walls causes sideways drift & teleports.
		float finalGx = ev.PredGx;
		float finalGy = ev.PredGy;
		int finalConf = _lastConfidence;
		bool hasReliableUpdate = false;

		if ((ev.HasKeyOdom && ev.KeyOdomConf >= 0.36f) || (ev.UsedPrevOdomFallback && ev.PrevOdomConf >= 0.38f))
		{
			finalGx = ev.PredGx;
			finalGy = ev.PredGy;
			float odomConf = (ev.HasKeyOdom && ev.KeyOdomConf >= 0.36f) ? ev.KeyOdomConf : ev.PrevOdomConf;
			finalConf = Math.Clamp((int)(odomConf * 86f), 45, 86);
			hasReliableUpdate = true;

			// Learn steady scale ONLY on unmistakably sharp template peaks, without yanking position into fake walls!
			if (ev.TemplateMatched && ev.LocalScore >= 0.44f && ev.LocalPsr >= 3.0f)
			{
				LearnSourceScale(ev.Wf.Source, ev.MatchedScale, strongPeak: true);
				finalConf = Math.Max(finalConf, ComputeConf(ev.LocalScore, ev.LocalPsr));
			}
		}
		else if (ev.TemplateMatched && ev.LocalScore >= 0.48f && ev.LocalPsr >= 3.1f)
		{
			// Odometry temporarily unavailable -> gentle step only on very high-confidence peak
			LearnSourceScale(ev.Wf.Source, ev.MatchedScale, strongPeak: true);
			const float noOdomAlpha = 0.28f;
			float dx = (ev.LocalGx - prevGx) * noOdomAlpha;
			float dy = (ev.LocalGy - prevGy) * noOdomAlpha;
			float d = MathF.Sqrt(dx * dx + dy * dy);
			const float maxNoOdomStep = 1.8f;
			if (d > maxNoOdomStep) { dx *= maxNoOdomStep / d; dy *= maxNoOdomStep / d; }
			finalGx = prevGx + dx;
			finalGy = prevGy + dy;
			finalConf = ComputeConf(ev.LocalScore, ev.LocalPsr);
			hasReliableUpdate = true;
		}

		// No reliable odometry AND no high-confidence template peak -> HOLD ROCK-STEADY (0 drift!)
		if (!hasReliableUpdate)
		{
			EnsureInitialKeyframe(ev.OdomRe, ev.OdomIm, ev.Wf.Source, ev.OdomPxPerCell, ev.OdomEnergy, prevGx, prevGy);
			lock (_sync)
			{
				_stillTicks++;
				if (_stillTicks >= 2) _isMoving = false;
				return BuildSnapshotLocked(sw.ElapsedMilliseconds);
			}
		}

		// Hard velocity clamp per 450ms tick: a PoE2 character cannot walk > 4.8 grid cells in 450ms!
		float stepDx = finalGx - prevGx;
		float stepDy = finalGy - prevGy;
		float stepDist = MathF.Sqrt(stepDx * stepDx + stepDy * stepDy);
		const float maxStepGrid = 4.8f;
		if (stepDist > maxStepGrid)
		{
			float ratio = maxStepGrid / stepDist;
			finalGx = prevGx + stepDx * ratio;
			finalGy = prevGy + stepDy * ratio;
			stepDist = maxStepGrid;
		}

		// Sub-pixel jitter deadband: suppress tiny < 0.32 grid-cell noise WITHOUT overwriting keyframe
		if (stepDist < 0.32f)
		{
			EnsureInitialKeyframe(ev.OdomRe, ev.OdomIm, ev.Wf.Source, ev.OdomPxPerCell, ev.OdomEnergy, prevGx, prevGy);
			lock (_sync)
			{
				_stillTicks++;
				if (_stillTicks >= 2) _isMoving = false;
				_lastUpdateUtc = DateTime.UtcNow;
				_lastSource = ev.Wf.Source;
				return BuildSnapshotLocked(sw.ElapsedMilliseconds);
			}
		}

		// Soft outer envelope constraint ONLY (never hard-snap to integer walkable grid cells around random interior obstacles!)
		ClampToDilatedEnvelope(slice.DilatedWalkableMask, slice.GridSize, ref finalGx, ref finalGy, maxRadius: 5);

		PlayerLocationSnapshot committed;
		lock (_sync)
		{
			_pendingJumpHits = 0;
			_isMoving = true;
			_stillTicks = 0;
			_smoothGridX = finalGx;
			_smoothGridY = finalGy;
			SvgPoint svgPt = SliceGridToSvg(template, slice.Orientation, finalGx, finalGy);
			_lastSvgX = svgPt.X;
			_lastSvgY = svgPt.Y;
			_lastConfidence = finalConf;
			_lastSource = ev.Wf.Source;
			_lastUpdateUtc = DateTime.UtcNow;
			AppendTrailLocked(svgPt, template.SvgUnitsPerGridPixel);
			committed = BuildSnapshotLocked(sw.ElapsedMilliseconds);
		}

		// Spatial keyframe update: advance keyframe only after real displacement >= 14 screen px (or prev-frame fallback)
		// so sub-cell rounding error never accumulates tick-by-tick!
		float keyDistPx = MathF.Sqrt(ev.KeyMoveScreenX * ev.KeyMoveScreenX + ev.KeyMoveScreenY * ev.KeyMoveScreenY);
		if (!ev.HasKeyOdom || ev.UsedPrevOdomFallback || keyDistPx >= 14.0f)
		{
			StoreKeyframeDirect(ev.OdomRe, ev.OdomIm, ev.Wf.Source, ev.OdomPxPerCell, ev.OdomEnergy, finalGx, finalGy);
		}
		return committed;
	}

	private SourceEval EvaluateSource(
		ExtractedWireframe wf,
		int frameW, int frameH,
		PreparedSvgTemplate template,
		OrientedTemplateSlice slice,
		float? calibratedScale,
		bool hasPrev,
		bool wasMoving,
		float prevGx,
		float prevGy,
		MapCaptureSource lastSrc,
		float yScale = 1f)
	{
		float[] scales = BuildTrackingScales(wf.Source, calibratedScale, hasPrev, out float lockedScale);
		float heightNorm = 1080f / Math.Max(480, frameH);
		float gridPerScreenPx = (lockedScale * heightNorm) / template.SvgUnitsPerGridPixel;

		// 1. Visual Odometry against stored Keyframe AND previous frame (read-only!)
		BuildOdometrySpectrum(wf, frameW, frameH, out float[]? curRe, out float[]? curIm, out float curPxPerCell, out float curEnergy);
		bool hasKeyOdom = MeasureOdometryAgainstStored(
			isKeyframe: true, wf.Source, curRe, curIm, curPxPerCell, curEnergy,
			out float keyMoveX, out float keyMoveY, out float keyOdomConf,
			out float anchorGx, out float anchorGy);
		bool hasPrevOdom = MeasureOdometryAgainstStored(
			isKeyframe: false, wf.Source, curRe, curIm, curPxPerCell, curEnergy,
			out float prevMoveX, out float prevMoveY, out float prevOdomConf,
			out _, out _);

		float prevMoveDist = hasPrevOdom ? MathF.Sqrt(prevMoveX * prevMoveX + prevMoveY * prevMoveY) : 999f;
		float predGx = prevGx;
		float predGy = prevGy;
		bool stationaryFrame = false;
		bool usedPrevOdomFallback = false;

		if (hasPrev && hasKeyOdom)
		{
			float keyMoveDist = MathF.Sqrt(keyMoveX * keyMoveX + keyMoveY * keyMoveY);
			// ZUPT Hysteresis thresholds:
			// - When currently Stationary: need >= 4.2 screen px displacement from keyframe to wake up!
			// - When currently Moving: track smoothly down to 2.0 screen px, or hold still if prev-frame stopped!
			float wakeThresholdPx = wasMoving ? 2.0f : 4.2f;
			if (keyMoveDist < wakeThresholdPx && keyOdomConf >= 0.36f)
			{
				stationaryFrame = true;
				predGx = anchorGx;
				predGy = anchorGy;
			}
			else if (hasPrevOdom && prevMoveDist <= 1.6f && prevOdomConf >= 0.48f && keyMoveDist < 6.0f)
			{
				// Instant stop detection: consecutive frames are virtually identical!
				stationaryFrame = true;
				predGx = prevGx;
				predGy = prevGy;
			}
			else if (keyMoveDist <= 165f)
			{
				predGx = anchorGx + keyMoveX * gridPerScreenPx;
				predGy = anchorGy + keyMoveY * yScale * gridPerScreenPx;
				ClampToDilatedEnvelope(slice.DilatedWalkableMask, slice.GridSize, ref predGx, ref predGy, maxRadius: 4);
			}
		}
		else if (hasPrev && hasPrevOdom && prevOdomConf >= 0.38f)
		{
			// Keyframe unavailable (e.g. just resumed from pause, fast dash >28 cells, or Tab/Corner switch):
			// seamlessly use consecutive-frame Visual Odometry so the player dot NEVER freezes!
			if (prevMoveDist <= 1.8f && prevOdomConf >= 0.44f)
			{
				stationaryFrame = true;
				predGx = prevGx;
				predGy = prevGy;
			}
			else if (prevMoveDist >= 3.0f && prevMoveDist <= 155f)
			{
				predGx = prevGx + prevMoveX * gridPerScreenPx;
				predGy = prevGy + prevMoveY * yScale * gridPerScreenPx;
				ClampToDilatedEnvelope(slice.DilatedWalkableMask, slice.GridSize, ref predGx, ref predGy, maxRadius: 4);
				usedPrevOdomFallback = true;
			}
		}

		// Fast path: stationary on active source -> skip FFT template correlation completely!
		if (stationaryFrame && wf.Source == lastSrc)
		{
			return new SourceEval(
				wf, curRe, curIm, curPxPerCell, curEnergy,
				hasKeyOdom, keyMoveX, keyMoveY, keyOdomConf,
				hasPrevOdom, prevMoveX, prevMoveY, prevMoveDist, prevOdomConf, false, true,
				predGx, predGy,
				false, predGx, predGy, 0f, 0f, predGx, predGy, 0f, 0f, lockedScale,
				QualityMetric: 1.6f + MathF.Max(keyOdomConf, prevOdomConf));
		}

		// 2. Single-slice tight template correlation (±5.0 grid cells around odometry prediction)
		bool matched = TryLocalizeTemplateSingleSlice(
			wf, frameW, frameH, template, slice, scales,
			hasPrev, predGx, predGy,
			out float localGx, out float localGy, out float localScore, out float localPsr,
			out float globalGx, out float globalGy, out float globalScore, out float globalPsr,
			out float matchedScale);

		float tplMetric = 0f;
		if (matched)
		{
			float sc = hasPrev ? MathF.Max(localScore, globalScore * 0.85f) : globalScore;
			float pr = hasPrev ? MathF.Max(localPsr, globalPsr * 0.85f) : globalPsr;
			if (sc >= 0.30f && pr >= 2.0f)
			{
				tplMetric = sc * MathF.Min(4.5f, pr);
			}
		}
		float odomMetric = (hasKeyOdom && keyOdomConf >= 0.38f) ? (0.45f + keyOdomConf * 0.90f)
			: (usedPrevOdomFallback ? (0.40f + prevOdomConf * 0.80f) : 0f);
		float hysteresis = wf.Source == lastSrc ? 0.14f : 0f;
		float quality = MathF.Max(tplMetric, odomMetric) + (tplMetric > 0f && odomMetric > 0f ? 0.35f : 0f) + hysteresis;

		return new SourceEval(
			wf, curRe, curIm, curPxPerCell, curEnergy,
			hasKeyOdom, keyMoveX, keyMoveY, keyOdomConf,
			hasPrevOdom, prevMoveX, prevMoveY, prevMoveDist, prevOdomConf, usedPrevOdomFallback, stationaryFrame,
			predGx, predGy,
			matched, localGx, localGy, localScore, localPsr,
			globalGx, globalGy, globalScore, globalPsr, matchedScale,
			quality);
	}

	private static SourceEval? PickBestSourceEval(SourceEval? tab, SourceEval? corner, MapCaptureSource lastSrc)
	{
		if (tab == null) return corner;
		if (corner == null) return tab;

		bool tabValid = tab.Value.QualityMetric > 0.35f;
		bool cornerValid = corner.Value.QualityMetric > 0.35f;
		if (!tabValid && !cornerValid)
		{
			return lastSrc == MapCaptureSource.CornerMinimap ? corner : tab;
		}
		return (tab.Value.QualityMetric + 0.08f >= corner.Value.QualityMetric) ? tab : corner;
	}

	private float[] BuildTrackingScales(MapCaptureSource source, float? calibrated, bool hasPrev, out float lockedScale)
	{
		if (calibrated.HasValue && calibrated.Value >= 0.58f && calibrated.Value <= 2.20f)
		{
			lockedScale = calibrated.Value;
			return hasPrev ? new[] { lockedScale } : new[] { lockedScale * 0.88f, lockedScale, lockedScale * 1.14f };
		}

		lock (_sync)
		{
			bool hasSrcScale = source == MapCaptureSource.CornerMinimap ? _hasCornerScale : _hasTabScale;
			lockedScale = source == MapCaptureSource.CornerMinimap
				? Math.Clamp(_activeCornerScale, 0.65f, 2.05f)
				: Math.Clamp(_activeTabScale, 0.62f, 1.95f);

			if (hasSrcScale)
			{
				return hasPrev ? new[] { lockedScale } : new[] { lockedScale * 0.88f, lockedScale, lockedScale * 1.14f };
			}
		}

		return source == MapCaptureSource.CornerMinimap ? InitialCornerScaleLadder : InitialTabScaleLadder;
	}

	private void LearnSourceScale(MapCaptureSource source, float matchedScale, bool strongPeak)
	{
		if (!strongPeak || matchedScale < 0.58f || matchedScale > 2.20f) return;
		lock (_sync)
		{
			if (source == MapCaptureSource.CornerMinimap)
			{
				_activeCornerScale = _hasCornerScale ? _activeCornerScale * 0.75f + matchedScale * 0.25f : matchedScale;
				_hasCornerScale = true;
			}
			else
			{
				_activeTabScale = _hasTabScale ? _activeTabScale * 0.75f + matchedScale * 0.25f : matchedScale;
				_hasTabScale = true;
			}
		}
	}

	private void StoreKeyframeFromWireframe(ExtractedWireframe wf, int frameW, int frameH, float gx, float gy)
	{
		BuildOdometrySpectrum(wf, frameW, frameH, out float[]? re, out float[]? im, out float pxPerCell, out float energy);
		StoreKeyframeDirect(re, im, wf.Source, pxPerCell, energy, gx, gy);
		StorePrevFrameSpectrum(re, im, wf.Source, pxPerCell, energy);
	}

	private void StoreKeyframeDirect(
		float[]? re, float[]? im, MapCaptureSource source, float pxPerCell, float energy, float gx, float gy)
	{
		if (re == null || im == null || energy < 12f) return;
		lock (_sync)
		{
			_keyOdomSpecRe = re;
			_keyOdomSpecIm = im;
			_keyOdomSource = source;
			_keyOdomScreenPxPerCell = pxPerCell;
			_keyOdomEnergy = energy;
			_keyGridX = gx;
			_keyGridY = gy;
			_keyOdomUtc = DateTime.UtcNow;
		}
	}

	private void StorePrevFrameSpectrum(
		float[]? re, float[]? im, MapCaptureSource source, float pxPerCell, float energy)
	{
		if (re == null || im == null || energy < 12f) return;
		lock (_sync)
		{
			_prevFrameSpecRe = re;
			_prevFrameSpecIm = im;
			_prevFrameSource = source;
			_prevFramePxPerCell = pxPerCell;
			_prevFrameEnergy = energy;
			_prevFrameUtc = DateTime.UtcNow;
		}
	}

	private void EnsureInitialKeyframe(
		float[]? re, float[]? im, MapCaptureSource source, float pxPerCell, float energy, float gx, float gy)
	{
		if (re == null || im == null || energy < 12f) return;
		lock (_sync)
		{
			// CRITICAL: Also refresh when _keyOdomUtc expired (> 8s) or pixel-scale shifted so Visual Odometry can NEVER deadlock!
			bool expired = (DateTime.UtcNow - _keyOdomUtc).TotalSeconds > 8.0;
			bool scaleChanged = MathF.Abs(_keyOdomScreenPxPerCell - pxPerCell) > 0.25f;
			if (_keyOdomSpecRe == null || _keyOdomSource != source || expired || scaleChanged)
			{
				_keyOdomSpecRe = re;
				_keyOdomSpecIm = im;
				_keyOdomSource = source;
				_keyOdomScreenPxPerCell = pxPerCell;
				_keyOdomEnergy = energy;
				_keyGridX = gx;
				_keyGridY = gy;
				_keyOdomUtc = DateTime.UtcNow;
			}
		}
	}

	private bool MeasureOdometryAgainstStored(
		bool isKeyframe,
		MapCaptureSource source,
		float[]? curRe, float[]? curIm, float curPxPerCell, float curEnergy,
		out float playerMoveScreenX, out float playerMoveScreenY, out float confidence,
		out float keyGridX, out float keyGridY)
	{
		playerMoveScreenX = 0f;
		playerMoveScreenY = 0f;
		confidence = 0f;
		keyGridX = 0f;
		keyGridY = 0f;

		if (curRe == null || curIm == null || curEnergy < 12f)
		{
			return false;
		}

		float[]? refRe, refIm;
		MapCaptureSource refSrc;
		float refPxPerCell, refEnergy;
		DateTime refUtc;

		lock (_sync)
		{
			if (isKeyframe)
			{
				refRe = _keyOdomSpecRe;
				refIm = _keyOdomSpecIm;
				refSrc = _keyOdomSource;
				refPxPerCell = _keyOdomScreenPxPerCell;
				refEnergy = _keyOdomEnergy;
				keyGridX = _keyGridX;
				keyGridY = _keyGridY;
				refUtc = _keyOdomUtc;
			}
			else
			{
				refRe = _prevFrameSpecRe;
				refIm = _prevFrameSpecIm;
				refSrc = _prevFrameSource;
				refPxPerCell = _prevFramePxPerCell;
				refEnergy = _prevFrameEnergy;
				refUtc = _prevFrameUtc;
			}
		}

		double maxAgeSec = isKeyframe ? 30.0 : 3.5;
		if (refRe == null || refIm == null || refSrc != source ||
		    MathF.Abs(refPxPerCell - curPxPerCell) > 0.25f ||
		    (DateTime.UtcNow - refUtc).TotalSeconds > maxAgeSec)
		{
			return false;
		}

		int n = OdomGridSize;
		int total = n * n;
		float[] corrRe = new float[total];
		float[] corrIm = new float[total];
		Fft2D.CrossCorrelateSpectral(refRe, refIm, curRe, curIm, corrRe, corrIm, n);

		const int maxShift = 28;
		float bestVal = float.NegativeInfinity;
		int bestDx = 0, bestDy = 0;
		double sumBg = 0;
		int bgCount = 0;

		for (int dy = -maxShift; dy <= maxShift; dy++)
		{
			int ty = (dy + n) & (n - 1);
			int row = ty * n;
			for (int dx = -maxShift; dx <= maxShift; dx++)
			{
				int tx = (dx + n) & (n - 1);
				float v = corrRe[row + tx];
				sumBg += v;
				bgCount++;
				if (v > bestVal)
				{
					bestVal = v;
					bestDx = dx;
					bestDy = dy;
				}
			}
		}

		float normDenom = MathF.Sqrt(MathF.Max(1f, refEnergy * curEnergy));
		float normPeak = bestVal / normDenom;
		float meanBg = (float)(sumBg / Math.Max(1, bgCount)) / normDenom;
		float peakRatio = normPeak / MathF.Max(0.05f, meanBg + 0.08f);

		if (normPeak < 0.18f || peakRatio < 1.75f)
		{
			return false;
		}

		float subDx = bestDx;
		float subDy = bestDy;
		float vC = corrRe[((bestDy + n) & (n - 1)) * n + ((bestDx + n) & (n - 1))];
		float vL = corrRe[((bestDy + n) & (n - 1)) * n + ((bestDx - 1 + n) & (n - 1))];
		float vR = corrRe[((bestDy + n) & (n - 1)) * n + ((bestDx + 1 + n) & (n - 1))];
		float vU = corrRe[((bestDy - 1 + n) & (n - 1)) * n + ((bestDx + n) & (n - 1))];
		float vD = corrRe[((bestDy + 1 + n) & (n - 1)) * n + ((bestDx + n) & (n - 1))];
		float denomX = vL - 2f * vC + vR;
		float denomY = vU - 2f * vC + vD;
		if (MathF.Abs(denomX) > 1e-4f) subDx += Math.Clamp(0.5f * (vL - vR) / denomX, -0.5f, 0.5f);
		if (MathF.Abs(denomY) > 1e-4f) subDy += Math.Clamp(0.5f * (vU - vD) / denomY, -0.5f, 0.5f);

		playerMoveScreenX = subDx * curPxPerCell;
		playerMoveScreenY = subDy * curPxPerCell;
		confidence = Math.Clamp((normPeak - 0.12f) / 0.45f, 0.1f, 0.98f);
		return true;
	}

	private static void BuildOdometrySpectrum(
		ExtractedWireframe wf, int frameW, int frameH,
		out float[]? specRe, out float[]? specIm, out float screenPxPerOdomCell, out float energy)
	{
		int n = OdomGridSize;
		int halfN = n / 2;
		float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.X + wf.Roi.Width * 0.50f
			: frameW * 0.50f;
		float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.Y + wf.Roi.Height * 0.50f
			: frameH * 0.48f;

		// Fixed canonical window span dependent ONLY on frame dimensions (immune to WideTab ROI width toggles!)
		float windowScreenSpan = wf.Source == MapCaptureSource.CornerMinimap
			? Math.Clamp((int)MathF.Round(frameH * 0.254f), 140, Math.Min(frameW / 3, frameH / 2)) * 1.05f
			: Math.Min(frameW, frameH) * 0.50f;
		screenPxPerOdomCell = MathF.Max(1.5f, windowScreenSpan / (n * 0.78f));

		float[] grid = new float[n * n];
		int count = 0;
		bool isCorner = wf.Source == MapCaptureSource.CornerMinimap;
		float scaleFactor = frameH / 1080f;
		float centerMaskRadSq = isCorner ? (14f * scaleFactor) * (14f * scaleFactor) : 0f;
		float hannMaxR = n * 0.44f;

		for (int y = 0; y < wf.Height; y++)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			float dsy = sy - playerScreenY;
			int gy = (int)MathF.Round(dsy / screenPxPerOdomCell + halfN);
			if (gy < 4 || gy >= n - 4) continue;
			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x++)
			{
				float e = wf.Edge[row + x];
				if (e <= 0f) continue;
				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				float dsx = sx - playerScreenX;
				if (isCorner && dsx * dsx + dsy * dsy <= centerMaskRadSq) continue;

				int gx = (int)MathF.Round(dsx / screenPxPerOdomCell + halfN);
				if (gx < 4 || gx >= n - 4) continue;

				float val = e;
				if (isCorner)
				{
					// Radial Hann apodization prevents square aperture border clipping from biasing Corner odometry!
					float r = MathF.Sqrt((gx - halfN) * (gx - halfN) + (gy - halfN) * (gy - halfN));
					float hann = r >= hannMaxR ? 0f : 0.5f * (1f + MathF.Cos(MathF.PI * r / hannMaxR));
					val = e * (0.15f + 0.85f * hann);
				}

				int idx = gy * n + gx;
				if (val > grid[idx]) grid[idx] = val;
				count++;
			}
		}

		if (count < 18)
		{
			specRe = specIm = null;
			energy = 0f;
			return;
		}

		float[] blurred = SvgTemplateBuilder.GaussianBlur2D(grid, n, 1.10f);
		float sumSq = 0f;
		for (int i = 0; i < blurred.Length; i++) sumSq += blurred[i] * blurred[i];
		energy = sumSq;

		specRe = blurred;
		specIm = new float[n * n];
		Fft2D.Transform2D(specRe, specIm, n, inverse: false);
	}

	private static bool TryLocalizeTemplateSingleSlice(
		ExtractedWireframe wf,
		int frameW, int frameH,
		PreparedSvgTemplate template,
		OrientedTemplateSlice slice,
		float[] scales,
		bool hasPrev,
		float predGx,
		float predGy,
		out float localBestGx,
		out float localBestGy,
		out float localBestScore,
		out float localPsr,
		out float globalBestGx,
		out float globalBestGy,
		out float globalBestScore,
		out float globalPsr,
		out float matchedScale)
	{
		localBestGx = predGx; localBestGy = predGy;
		localBestScore = float.NegativeInfinity; localPsr = 0f;
		globalBestGx = predGx; globalBestGy = predGy;
		globalBestScore = float.NegativeInfinity; globalPsr = 0f;
		matchedScale = scales[0];

		int n = slice.GridSize;
		int total = n * n;
		int halfN = n / 2;
		float heightNorm = 1080f / Math.Max(480, frameH);

		float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.X + wf.Roi.Width * 0.50f
			: frameW * 0.50f;
		float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.Y + wf.Roi.Height * 0.50f
			: frameH * 0.48f;

		float[] edgeCorrRe = new float[total];
		float[] edgeCorrIm = new float[total];
		float[] orientCorrRe = new float[total];
		float[] orientCorrIm = new float[total];
		float[] scoreMap = new float[total];

		int margin = Math.Max(6, n / 12);
		const float tightRad = 5.0f;
		const float tightRadSq = tightRad * tightRad;

		foreach (float scale in scales)
		{
			float gridPerScreenPx = (scale * heightNorm) / template.SvgUnitsPerGridPixel;

			if (!BuildCenteredObservationSpectraWithHalo(
				wf, playerScreenX, playerScreenY, n, gridPerScreenPx,
				out float[] obsEdgeRe, out float[] obsEdgeIm,
				out float[] obsOrientRe, out float[] obsOrientIm,
				out float posEnergy, out float span))
			{
				continue;
			}

			float minSpan = hasPrev
				? (wf.Source == MapCaptureSource.CornerMinimap ? 7f : 9f)
				: (wf.Source == MapCaptureSource.CornerMinimap ? 9f : 12f);
			if (span < minSpan || span > n * 0.94f || posEnergy < 9f) continue;

			Fft2D.CrossCorrelateSpectral(slice.EdgeSpecRe, slice.EdgeSpecIm, obsEdgeRe, obsEdgeIm, edgeCorrRe, edgeCorrIm, n);
			Fft2D.CrossCorrelateSpectral(slice.OrientSpecRe, slice.OrientSpecIm, obsOrientRe, obsOrientIm, orientCorrRe, orientCorrIm, n);

			float invE = 1f / MathF.Max(1f, posEnergy);
			Array.Fill(scoreMap, float.NegativeInfinity);

			float scaleLocalObj = float.NegativeInfinity;
			float scaleLocalRaw = float.NegativeInfinity;
			int scaleLocalX = (int)predGx, scaleLocalY = (int)predGy;
			float scaleGlobalBest = float.NegativeInfinity;
			int scaleGlobalX = halfN, scaleGlobalY = halfN;

			double sumAll = 0, sumAllSq = 0;
			int cntAll = 0;

			for (int py = margin; py < n - margin; py++)
			{
				int ty = (py - halfN + n) & (n - 1);
				int corrRow = ty * n;
				int tplRow = py * n;

				for (int px = margin; px < n - margin; px++)
				{
					int tx = (px - halfN + n) & (n - 1);
					int cIdx = corrRow + tx;
					float edgeOv = edgeCorrRe[cIdx] * invE;
					if (edgeOv < 0.02f) continue;

					float orientOv = orientCorrRe[cIdx] * invE;
					float locNorm = 1f / (0.90f + 0.32f * slice.LocalEnergy[tplRow + px]);
					float sc = (0.64f * orientOv + 0.36f * edgeOv) * locNorm;
					sc += IsWalkableNear(slice.WalkableMask, n, px, py) ? 0.045f : -0.10f;
					scoreMap[tplRow + px] = sc;

					sumAll += sc;
					sumAllSq += sc * sc;
					cntAll++;

					if (sc > scaleGlobalBest)
					{
						scaleGlobalBest = sc;
						scaleGlobalX = px;
						scaleGlobalY = py;
					}

					if (hasPrev)
					{
						float dx = px - predGx;
						float dy = py - predGy;
						float d2 = dx * dx + dy * dy;
						if (d2 <= tightRadSq)
						{
							float localObj = sc + 0.030f * MathF.Exp(-d2 / (2f * 3.2f * 3.2f));
							if (localObj > scaleLocalObj)
							{
								scaleLocalObj = localObj;
								scaleLocalRaw = sc;
								scaleLocalX = px;
								scaleLocalY = py;
							}
						}
					}
				}
			}

			if (cntAll < 10) continue;
			float mean = (float)(sumAll / cntAll);
			float variance = MathF.Max(1e-5f, (float)(sumAllSq / cntAll) - mean * mean);
			float std = MathF.Sqrt(variance);

			if (scaleGlobalBest > globalBestScore)
			{
				globalBestScore = scaleGlobalBest;
				RefineSubPixelPeak(scoreMap, n, scaleGlobalX, scaleGlobalY, out globalBestGx, out globalBestGy);
				globalPsr = (scaleGlobalBest - mean) / std;
				matchedScale = scale;
			}
			if (hasPrev && scaleLocalRaw > localBestScore)
			{
				localBestScore = scaleLocalRaw;
				RefineSubPixelPeak(scoreMap, n, scaleLocalX, scaleLocalY, out localBestGx, out localBestGy);
				localPsr = (scaleLocalRaw - mean) / std;
				if (scales.Length > 1) matchedScale = scale;
			}
		}

		return globalBestScore > 0.15f;
	}

	private static void RefineSubPixelPeak(float[] scoreMap, int n, int px, int py, out float rx, out float ry)
	{
		rx = px;
		ry = py;
		if (px <= 1 || px >= n - 2 || py <= 1 || py >= n - 2) return;
		float vC = scoreMap[py * n + px];
		float vL = scoreMap[py * n + px - 1];
		float vR = scoreMap[py * n + px + 1];
		float vU = scoreMap[(py - 1) * n + px];
		float vD = scoreMap[(py + 1) * n + px];
		if (!float.IsFinite(vC)) return;
		if (float.IsFinite(vL) && float.IsFinite(vR))
		{
			float denom = vL - 2f * vC + vR;
			if (denom < -1e-4f) rx += Math.Clamp(0.5f * (vL - vR) / denom, -0.45f, 0.45f);
		}
		if (float.IsFinite(vU) && float.IsFinite(vD))
		{
			float denom = vU - 2f * vC + vD;
			if (denom < -1e-4f) ry += Math.Clamp(0.5f * (vU - vD) / denom, -0.45f, 0.45f);
		}
	}

	private static bool BuildCenteredObservationSpectraWithHalo(
		ExtractedWireframe wf,
		float playerScreenX, float playerScreenY,
		int n, float gridPerScreenPx,
		out float[] edgeSpecRe, out float[] edgeSpecIm,
		out float[] orientSpecRe, out float[] orientSpecIm,
		out float posEnergy, out float obsGridSpan)
	{
		int total = n * n;
		float[] obsEdge = new float[total];
		float[] obsU = new float[total];
		float[] obsV = new float[total];
		float[] weightAcc = new float[total];
		byte[] hasPos = new byte[total];

		int halfN = n / 2;
		int minGx = n, maxGx = 0, minGy = n, maxGy = 0, count = 0;

		for (int y = 0; y < wf.Height; y++)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			int gy = (int)MathF.Round((sy - playerScreenY) * gridPerScreenPx + halfN);
			if (gy < 2 || gy >= n - 2) continue;

			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x++)
			{
				float e = wf.Edge[row + x];
				if (e <= 0f) continue;

				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				int gx = (int)MathF.Round((sx - playerScreenX) * gridPerScreenPx + halfN);
				if (gx < 2 || gx >= n - 2) continue;

				int gIdx = gy * n + gx;
				weightAcc[gIdx] += e;
				obsU[gIdx] += wf.OrientU[row + x];
				obsV[gIdx] += wf.OrientV[row + x];
				hasPos[gIdx] = 1;

				if (gx < minGx) minGx = gx;
				if (gx > maxGx) maxGx = gx;
				if (gy < minGy) minGy = gy;
				if (gy > maxGy) maxGy = gy;
				count++;
			}
		}

		if (count < 15)
		{
			edgeSpecRe = edgeSpecIm = orientSpecRe = orientSpecIm = Array.Empty<float>();
			posEnergy = 0f; obsGridSpan = 0f;
			return false;
		}

		obsGridSpan = Math.Max(maxGx - minGx + 1, maxGy - minGy + 1);
		posEnergy = 0f;
		for (int i = 0; i < total; i++)
		{
			float w = weightAcc[i];
			if (w > 1e-4f)
			{
				float en = MathF.Min(1f, w);
				obsEdge[i] = en;
				float u = obsU[i] / w, v = obsV[i] / w;
				float mag = MathF.Sqrt(u * u + v * v);
				if (mag > 0.15f) { obsU[i] = (u / mag) * en; obsV[i] = (v / mag) * en; }
				else { obsU[i] = 0f; obsV[i] = 0f; }
				posEnergy += en;
			}
		}

		int pad = 6;
		int bx0 = Math.Max(2, minGx - pad);
		int bx1 = Math.Min(n - 3, maxGx + pad);
		int by0 = Math.Max(2, minGy - pad);
		int by1 = Math.Min(n - 3, maxGy + pad);
		byte[] near2 = DilateMask(hasPos, n, bx0, by0, bx1, by1, 2);
		byte[] near6 = DilateMask(hasPos, n, bx0, by0, bx1, by1, 6);
		int haloCount = 0;
		for (int y = by0; y <= by1; y++)
		{
			int row = y * n;
			for (int x = bx0; x <= bx1; x++)
				if (near6[row + x] != 0 && near2[row + x] == 0) haloCount++;
		}
		if (haloCount > 0)
		{
			float negW = -MathF.Min(0.20f, (posEnergy * 0.44f) / haloCount);
			for (int y = by0; y <= by1; y++)
			{
				int row = y * n;
				for (int x = bx0; x <= bx1; x++)
					if (near6[row + x] != 0 && near2[row + x] == 0) obsEdge[row + x] = negW;
			}
		}

		edgeSpecRe = obsEdge;
		edgeSpecIm = new float[total];
		Fft2D.Transform2D(edgeSpecRe, edgeSpecIm, n, inverse: false);

		orientSpecRe = obsU;
		orientSpecIm = obsV;
		Fft2D.Transform2D(orientSpecRe, orientSpecIm, n, inverse: false);
		return true;
	}

	private readonly record struct LocalWallSample(float ScreenX, float ScreenY, float Edge, float U, float V);

	/// <summary>
	/// Strict wall-verified icon localization: prevents orange campfire / spell sparks + blue ice crystals from
	/// hallucinating fake icon pairs and teleporting the player across the map!
	/// </summary>
	private static bool TryLocalizeByIconsVerified(
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		OrientedTemplateSlice slice,
		int frameW, int frameH,
		float? calibratedTabScale,
		out float playerGx, out float playerGy, out float matchedScale, out int confidence)
	{
		playerGx = 0; playerGy = 0; matchedScale = 1.08f; confidence = 0;
		if (wf.Icons.Count < 2 || slice.Markers.Count < 2) return false;
		if (!wf.Icons.Any(i => i.Kind == DetectedIconKind.Entrance)) return false;

		float heightNorm = 1080f / Math.Max(480, frameH);
		float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.X + wf.Roi.Width * 0.50f
			: frameW * 0.50f;
		float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.Y + wf.Roi.Height * 0.50f
			: frameH * 0.48f;

		// Pre-collect local walls near icons for geometric wall verification!
		var localWalls = CollectWallsNearIcons(wf, radiusScreenPx: 220f);

		float bestScore = 0f, bestPx = 0f, bestPy = 0f, bestSc = 1.08f;
		int bestMatched = 0;

		for (int i = 0; i < wf.Icons.Count; i++)
		{
			var icA = wf.Icons[i];
			for (int j = i + 1; j < wf.Icons.Count; j++)
			{
				var icB = wf.Icons[j];
				float dxObs = icB.ScreenX - icA.ScreenX;
				float dyObs = icB.ScreenY - icA.ScreenY;
				float distObs = MathF.Sqrt(dxObs * dxObs + dyObs * dyObs);
				if (distObs < 22f || distObs > 420f) continue;
				float angObs = MathF.Atan2(dyObs, dxObs);

				for (int ma = 0; ma < slice.Markers.Count; ma++)
				{
					var mA = slice.Markers[ma];
					if (!Compatible(icA.Kind, mA)) continue;
					for (int mb = 0; mb < slice.Markers.Count; mb++)
					{
						if (ma == mb) continue;
						var mB = slice.Markers[mb];
						if (!Compatible(icB.Kind, mB)) continue;

						float dxTpl = mB.GridX - mA.GridX;
						float dyTpl = mB.GridY - mA.GridY;
						float distTpl = MathF.Sqrt(dxTpl * dxTpl + dyTpl * dyTpl);
						if (distTpl < 1.5f) continue;

						float angDiff = MathF.Abs(NormalizeAngle(angObs - MathF.Atan2(dyTpl, dxTpl)));
						if (angDiff > 0.30f) continue;

						float svgUnitsPer1080Px = (distTpl * template.SvgUnitsPerGridPixel / distObs) / heightNorm;
						if (svgUnitsPer1080Px < 0.55f || svgUnitsPer1080Px > 2.25f) continue;
						if (calibratedTabScale.HasValue && calibratedTabScale.Value >= 0.55f &&
						    MathF.Abs(svgUnitsPer1080Px - calibratedTabScale.Value) > calibratedTabScale.Value * 0.38f)
						{
							continue;
						}

						float gridPerPx = distTpl / distObs;
						float tol = Math.Clamp(distTpl * 0.22f, 2.0f, 4.0f);
						int matched = 0;
						float fitSum = 0f;
						var usedMarkers = new HashSet<int>();
						var matchedKinds = new HashSet<DetectedIconKind>();

						foreach (var ic in wf.Icons)
						{
							float gx = mA.GridX + (ic.ScreenX - icA.ScreenX) * gridPerPx;
							float gy = mA.GridY + (ic.ScreenY - icA.ScreenY) * gridPerPx;
							int bestMk = -1; float bestD = float.MaxValue;
							for (int mk = 0; mk < slice.Markers.Count; mk++)
							{
								if (!Compatible(ic.Kind, slice.Markers[mk])) continue;
								float d = MathF.Sqrt((slice.Markers[mk].GridX - gx) * (slice.Markers[mk].GridX - gx) +
								                     (slice.Markers[mk].GridY - gy) * (slice.Markers[mk].GridY - gy));
								if (d < bestD) { bestD = d; bestMk = mk; }
							}
							if (bestMk >= 0 && bestD <= tol && usedMarkers.Add(bestMk))
							{
								matched++;
								matchedKinds.Add(ic.Kind);
								fitSum += MathF.Exp(-(bestD * bestD) / (2f * (tol * 0.5f) * (tol * 0.5f)));
							}
						}

						if (matched < 2) continue;

						// MANDATORY LOCAL WALL CHECK: eliminates fake orange fire + blue ice matches on snowy/combat maps!
						VerifyLocalWalls(localWalls, slice, icA.ScreenX, icA.ScreenY, mA.GridX, mA.GridY, gridPerPx,
							out float wallEdgeOv, out float wallOrientOv, out int wallSamples);

						bool wallVerified = matchedKinds.Count >= 3
							? (wallSamples < 14 || wallEdgeOv >= 0.28f)
							: (wallSamples >= 18 && wallOrientOv >= 0.30f && wallEdgeOv >= 0.38f);
						if (!wallVerified) continue;

						float candPx = mA.GridX + (playerScreenX - icA.ScreenX) * gridPerPx;
						float candPy = mA.GridY + (playerScreenY - icA.ScreenY) * gridPerPx;
						if (candPx < 4 || candPx >= slice.GridSize - 4 || candPy < 4 || candPy >= slice.GridSize - 4) continue;

						float sc = fitSum + MathF.Cos(angDiff * 2f) * 0.35f + (matchedKinds.Count >= 3 ? 0.8f : 0f) +
						           wallOrientOv * 0.6f + wallEdgeOv * 0.4f;
						if (sc > bestScore)
						{
							bestScore = sc;
							bestPx = candPx;
							bestPy = candPy;
							bestSc = svgUnitsPer1080Px;
							bestMatched = matchedKinds.Count;
						}
					}
				}
			}
		}

		if (bestScore < 2.0f) return false;

		SnapToWalkable(slice.WalkableMask, slice.GridSize, ref bestPx, ref bestPy, maxRadius: 4);
		playerGx = bestPx;
		playerGy = bestPy;
		matchedScale = bestSc;
		confidence = bestMatched >= 3 ? 95 : 85;
		return true;
	}

	/// <summary>
	/// Single-Entrance Walkable Footprint localizer for initial position acquisition on procedural maps when
	/// only 1 Orange Area Entrance icon is visible on WideTab (without requiring a 2nd nearby icon).
	/// </summary>
	private static bool TryLocalizeByEntranceFootprint(
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		OrientedTemplateSlice slice,
		int frameW, int frameH,
		float? calibratedTabScale,
		out float playerGx, out float playerGy, out float matchedScale, out int confidence)
	{
		playerGx = 0; playerGy = 0; matchedScale = calibratedTabScale ?? 1.18f; confidence = 0;
		if (wf.ActiveEdgePixels < 120) return false;
		var entrances = wf.Icons.Where(i => i.Kind == DetectedIconKind.Entrance).ToList();
		if (entrances.Count == 0 || entrances.Count > 3) return false;
		var tplEntrances = slice.Markers.Where(m => m.IsEntrance).ToList();
		if (tplEntrances.Count == 0) return false;

		int stride = wf.ActiveEdgePixels > 500 ? (int)MathF.Ceiling(MathF.Sqrt(wf.ActiveEdgePixels / 500f)) : 1;
		var samples = new List<(float sx, float sy, float e)>(512);
		for (int y = 0; y < wf.Height; y += stride)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x += stride)
			{
				float e = wf.Edge[row + x];
				if (e > 0f) samples.Add((wf.Roi.X + x * wf.SourcePixelsPerCell, sy, e));
			}
		}
		if (samples.Count < 45) return false;

		float heightNorm = 1080f / Math.Max(480, frameH);
		float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.X + wf.Roi.Width * 0.50f
			: frameW * 0.50f;
		float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.Y + wf.Roi.Height * 0.50f
			: frameH * 0.48f;
		int n = slice.GridSize;
		float[] scales = calibratedTabScale is >= 0.72f and <= 1.95f
			? new[] { calibratedTabScale.Value * 0.90f, calibratedTabScale.Value, calibratedTabScale.Value * 1.12f }
			: new[] { 0.95f, 1.12f, 1.28f, 1.46f };

		float bestScore = 0f, bestPx = 0f, bestPy = 0f, bestSc = scales[0];
		foreach (var icEnt in entrances)
		{
			foreach (var mEnt in tplEntrances)
			{
				foreach (float sc in scales)
				{
					float gridPerPx = (sc * heightNorm) / template.SvgUnitsPerGridPixel;
					float rawPx = mEnt.GridX + (playerScreenX - icEnt.ScreenX) * gridPerPx;
					float rawPy = mEnt.GridY + (playerScreenY - icEnt.ScreenY) * gridPerPx;
					int pxI = (int)MathF.Round(rawPx), pyI = (int)MathF.Round(rawPy);
					if ((uint)pxI >= (uint)n || (uint)pyI >= (uint)n) continue;
					if (slice.DilatedWalkableMask[pyI * n + pxI] == 0) continue;

					float sumW = 0f, inWalkW = 0f, edgeW = 0f;
					for (int k = 0; k < samples.Count; k++)
					{
						var (sx, sy, e) = samples[k];
						sumW += e;
						int gx = (int)MathF.Round(mEnt.GridX + (sx - icEnt.ScreenX) * gridPerPx);
						int gy = (int)MathF.Round(mEnt.GridY + (sy - icEnt.ScreenY) * gridPerPx);
						if ((uint)gx < (uint)n && (uint)gy < (uint)n)
						{
							int ti = gy * n + gx;
							if (slice.DilatedWalkableMask[ti] != 0) inWalkW += e;
							edgeW += e * slice.BlurredEdge[ti];
						}
					}
					if (sumW < 1e-4f) continue;
					float inRatio = inWalkW / sumW;
					float edgeOv = edgeW / sumW;
					if (inRatio < 0.78f) continue;

					float score = inRatio * 0.75f + edgeOv * 0.35f - MathF.Abs(MathF.Log(sc / 1.18f)) * 0.12f;
					if (score > bestScore)
					{
						bestScore = score;
						bestPx = rawPx;
						bestPy = rawPy;
						bestSc = sc;
					}
				}
			}
		}

		if (bestScore < 0.72f) return false;
		SnapToWalkable(slice.WalkableMask, n, ref bestPx, ref bestPy, maxRadius: 4);
		playerGx = bestPx;
		playerGy = bestPy;
		matchedScale = bestSc;
		confidence = Math.Clamp((int)(bestScore * 78f), 55, 82);
		return true;
	}

	private static List<LocalWallSample> CollectWallsNearIcons(ExtractedWireframe wf, float radiusScreenPx)
	{
		var samples = new List<LocalWallSample>(384);
		if (wf.ActiveEdgePixels == 0 || wf.Icons.Count == 0) return samples;
		float r2 = radiusScreenPx * radiusScreenPx;
		int stride = wf.ActiveEdgePixels > 800 ? 2 : 1;
		for (int y = 0; y < wf.Height; y += stride)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x += stride)
			{
				float e = wf.Edge[row + x];
				if (e <= 0f) continue;
				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				for (int k = 0; k < wf.Icons.Count; k++)
				{
					float dx = sx - wf.Icons[k].ScreenX, dy = sy - wf.Icons[k].ScreenY;
					if (dx * dx + dy * dy <= r2)
					{
						samples.Add(new LocalWallSample(sx, sy, e, wf.OrientU[row + x], wf.OrientV[row + x]));
						break;
					}
				}
			}
		}
		return samples;
	}

	private static void VerifyLocalWalls(
		List<LocalWallSample> walls, OrientedTemplateSlice slice,
		float anchorSx, float anchorSy, float anchorGx, float anchorGy, float gridPerPx,
		out float edgeOv, out float orientOv, out int validCount)
	{
		int n = slice.GridSize;
		float sumW = 0f, sumE = 0f, sumO = 0f;
		validCount = 0;
		for (int i = 0; i < walls.Count; i++)
		{
			var ws = walls[i];
			int gx = (int)MathF.Round(anchorGx + (ws.ScreenX - anchorSx) * gridPerPx);
			int gy = (int)MathF.Round(anchorGy + (ws.ScreenY - anchorSy) * gridPerPx);
			if ((uint)gx >= (uint)n || (uint)gy >= (uint)n) continue;
			int idx = gy * n + gx;
			sumW += ws.Edge;
			sumE += ws.Edge * slice.BlurredEdge[idx];
			sumO += ws.U * slice.ChamferU[idx] + ws.V * slice.ChamferV[idx];
			validCount++;
		}
		edgeOv = sumW > 1e-4f ? sumE / sumW : 0f;
		orientOv = sumW > 1e-4f ? sumO / sumW : 0f;
	}

	private PlayerLocationSnapshot? TryCommitIconAnchor(
		PreparedSvgTemplate template, OrientedTemplateSlice slice,
		float iconGx, float iconGy, float iconScale, int conf, MapCaptureSource src, long elapsedMs)
	{
		lock (_sync)
		{
			_pendingJumpHits = 0;
			if (!_hasPosition)
			{
				_activeTabScale = iconScale;
				_hasTabScale = true;
				_smoothGridX = iconGx;
				_smoothGridY = iconGy;
				_hasPosition = true;
				_pendingIconHits = 0;
			}
			else
			{
				float d = MathF.Sqrt((iconGx - _smoothGridX) * (iconGx - _smoothGridX) + (iconGy - _smoothGridY) * (iconGy - _smoothGridY));
				if (d > 10f)
				{
					// Distant icon jump (>10 grid cells): require 2 consecutive agreeing frames so 1-frame noise can NEVER teleport!
					float pdx = iconGx - _pendingIconGx, pdy = iconGy - _pendingIconGy;
					if (_pendingIconHits > 0 && pdx * pdx + pdy * pdy <= 25f)
					{
						_pendingIconHits++;
					}
					else
					{
						_pendingIconGx = iconGx;
						_pendingIconGy = iconGy;
						_pendingIconHits = 1;
					}
					if (_pendingIconHits < 2)
					{
						return null;
					}
					_pendingIconHits = 0;
					_activeTabScale = iconScale;
					_hasTabScale = true;
					_smoothGridX = iconGx;
					_smoothGridY = iconGy;
					if (d > 14f) _trail.Clear();
				}
				else
				{
					_pendingIconHits = 0;
					_activeTabScale = iconScale;
					_hasTabScale = true;
					if (d >= 0.45f)
					{
						const float alpha = 0.48f;
						_smoothGridX = _smoothGridX * (1f - alpha) + iconGx * alpha;
						_smoothGridY = _smoothGridY * (1f - alpha) + iconGy * alpha;
					}
				}
			}
			SvgPoint svgPt = SliceGridToSvg(template, slice.Orientation, _smoothGridX, _smoothGridY);
			_lastSvgX = svgPt.X; _lastSvgY = svgPt.Y;
			_lastConfidence = conf;
			_lastSource = src;
			_lastUpdateUtc = DateTime.UtcNow;
			AppendTrailLocked(svgPt, template.SvgUnitsPerGridPixel);
			return BuildSnapshotLocked(elapsedMs);
		}
	}

	private PlayerLocationSnapshot CommitInitialPosition(
		PreparedSvgTemplate template, OrientedTemplateSlice slice,
		float gx, float gy, int conf, MapCaptureSource src, long elapsedMs)
	{
		SnapToWalkable(slice.WalkableMask, slice.GridSize, ref gx, ref gy, maxRadius: 4);
		lock (_sync)
		{
			_hasPosition = true;
			_isMoving = false;
			_stillTicks = 0;
			_smoothGridX = gx;
			_smoothGridY = gy;
			SvgPoint svgPt = SliceGridToSvg(template, slice.Orientation, gx, gy);
			_lastSvgX = svgPt.X; _lastSvgY = svgPt.Y;
			_lastConfidence = conf;
			_lastSource = src;
			_lastUpdateUtc = DateTime.UtcNow;
			_trail.Clear();
			_trail.Add(svgPt);
			return BuildSnapshotLocked(elapsedMs);
		}
	}

	private void AppendTrailLocked(SvgPoint svgPt, float svgUnitsPerGridPx)
	{
		if (_trail.Count == 0)
		{
			_trail.Add(svgPt);
			return;
		}
		SvgPoint prev = _trail[^1];
		float dSvg = MathF.Sqrt((svgPt.X - prev.X) * (svgPt.X - prev.X) + (svgPt.Y - prev.Y) * (svgPt.Y - prev.Y));
		if (dSvg >= svgUnitsPerGridPx * 1.8f)
		{
			_trail.Add(svgPt);
			if (_trail.Count > MaxTrailPoints) _trail.RemoveAt(0);
		}
	}

	private static int ComputeConf(float score, float psr)
	{
		float sPart = Math.Clamp((score - 0.18f) / 0.50f, 0f, 1f) * 58f;
		float pPart = Math.Clamp((psr - 1.5f) / 3.5f, 0f, 1f) * 38f;
		return Math.Clamp((int)MathF.Round(sPart + pPart), 20, 96);
	}

	private PlayerLocationSnapshot BuildSnapshotLocked(long elapsedMs) => new()
	{
		SvgX = _lastSvgX,
		SvgY = _lastSvgY,
		GridX = _smoothGridX,
		GridY = _smoothGridY,
		ConfidencePercent = _lastConfidence,
		Source = _lastSource,
		UpdatedAtUtc = _lastUpdateUtc,
		Trail = new List<SvgPoint>(_trail),
		ElapsedMs = elapsedMs,
	};

	public static SvgPoint SliceGridToSvg(PreparedSvgTemplate template, MapOrientation orient, float gx, float gy)
	{
		int n = template.GridSize;
		float half = (n - 1) * 0.5f;
		double rad = orient.RotationDegrees * Math.PI / 180.0;
		float cosA = (float)Math.Cos(rad);
		float sinA = (float)Math.Sin(rad);
		float flipSign = orient.FlipHorizontal ? -1f : 1f;

		float du = gx - half;
		float dv = gy - half;
		float u = du * cosA + dv * sinA;
		float v = -du * sinA + dv * cosA;
		float bx = flipSign * u + half;
		float by = v + half;

		float centerGrid = n * 0.5f;
		float cxSvg = template.ContentMinX + template.ContentWidth * 0.5f;
		float cySvg = template.ContentMinY + template.ContentHeight * 0.5f;

		float svgX = (bx - centerGrid) * template.SvgUnitsPerGridPixel + cxSvg;
		float svgY = (by - centerGrid) * template.SvgUnitsPerGridPixel + cySvg;
		return new SvgPoint(svgX, svgY);
	}

	private static OrientedTemplateSlice FindSlice(PreparedSvgTemplate template, MapOrientation target)
	{
		OrientedTemplateSlice best = template.Slices[0];
		double bestDiff = double.MaxValue;
		foreach (var sl in template.Slices)
		{
			if (sl.Orientation.FlipHorizontal != target.FlipHorizontal) continue;
			double diff = Math.Abs(((sl.Orientation.SliderDegrees - target.SliderDegrees + 540.0) % 360.0) - 180.0);
			if (diff < bestDiff) { bestDiff = diff; best = sl; }
		}
		return best;
	}

	private static byte[] DilateMask(byte[] src, int n, int x0, int y0, int x1, int y1, int rad)
	{
		byte[] tmp = new byte[n * n];
		byte[] dst = new byte[n * n];
		int ex0 = Math.Max(0, x0 - rad), ex1 = Math.Min(n - 1, x1 + rad);
		int ey0 = Math.Max(0, y0 - rad), ey1 = Math.Min(n - 1, y1 + rad);
		for (int y = ey0; y <= ey1; y++)
		{
			int row = y * n, cnt = 0;
			for (int x = ex0; x <= Math.Min(ex1, ex0 + rad); x++) cnt += src[row + x];
			for (int x = ex0; x <= ex1; x++)
			{
				if (cnt > 0) tmp[row + x] = 1;
				int ox = x - rad; if (ox >= ex0) cnt -= src[row + ox];
				int ix = x + rad + 1; if (ix <= ex1) cnt += src[row + ix];
			}
		}
		for (int x = x0; x <= x1; x++)
		{
			int cnt = 0;
			for (int y = ey0; y <= Math.Min(ey1, ey0 + rad); y++) cnt += tmp[y * n + x];
			for (int y = ey0; y <= ey1; y++)
			{
				if (y >= y0 && y <= y1 && cnt > 0) dst[y * n + x] = 1;
				int oy = y - rad; if (oy >= ey0) cnt -= tmp[oy * n + x];
				int iy = y + rad + 1; if (iy <= ey1) cnt += tmp[iy * n + x];
			}
		}
		return dst;
	}

	private static void ClampToDilatedEnvelope(byte[] dilatedMask, int n, ref float gx, ref float gy, int maxRadius)
	{
		int cx = Math.Clamp((int)MathF.Round(gx), 0, n - 1);
		int cy = Math.Clamp((int)MathF.Round(gy), 0, n - 1);
		// If inside the dilated outer envelope of the zone, preserve exact sub-pixel floating-point coordinates!
		if (dilatedMask[cy * n + cx] != 0) return;
		SnapToWalkable(dilatedMask, n, ref gx, ref gy, maxRadius);
	}

	private static void SnapToWalkable(byte[] mask, int n, ref float gx, ref float gy, int maxRadius)
	{
		int cx = Math.Clamp((int)MathF.Round(gx), 0, n - 1);
		int cy = Math.Clamp((int)MathF.Round(gy), 0, n - 1);
		if (mask[cy * n + cx] != 0) return;
		int bestX = cx, bestY = cy, bestD2 = int.MaxValue;
		for (int dy = -maxRadius; dy <= maxRadius; dy++)
		{
			int ny = cy + dy; if ((uint)ny >= (uint)n) continue;
			int row = ny * n;
			for (int dx = -maxRadius; dx <= maxRadius; dx++)
			{
				int nx = cx + dx; if ((uint)nx >= (uint)n) continue;
				if (mask[row + nx] != 0)
				{
					int d2 = dx * dx + dy * dy;
					if (d2 < bestD2) { bestD2 = d2; bestX = nx; bestY = ny; }
				}
			}
		}
		if (bestD2 < int.MaxValue) { gx = bestX; gy = bestY; }
	}

	private static bool IsWalkableNear(byte[] mask, int n, int x, int y)
	{
		if (mask[y * n + x] != 0) return true;
		for (int dy = -2; dy <= 2; dy++)
		{
			int ny = y + dy; if ((uint)ny >= (uint)n) continue;
			int row = ny * n;
			for (int dx = -2; dx <= 2; dx++)
			{
				int nx = x + dx;
				if ((uint)nx < (uint)n && mask[row + nx] != 0) return true;
			}
		}
		return false;
	}

	private static bool Compatible(DetectedIconKind k, TemplateMarker m) => k switch
	{
		DetectedIconKind.Entrance => m.IsEntrance,
		DetectedIconKind.Waypoint => m.IsWaypoint,
		DetectedIconKind.Checkpoint => m.IsCheckpoint || m.IsWaypoint,
		_ => false,
	};

	private static float NormalizeAngle(float a)
	{
		while (a > MathF.PI) a -= 2f * MathF.PI;
		while (a < -MathF.PI) a += 2f * MathF.PI;
		return a;
	}
}
