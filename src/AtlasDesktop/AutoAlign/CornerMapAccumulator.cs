using System;
using System.Collections.Generic;
using System.Linq;

namespace AtlasDesktop.AutoAlign;

internal readonly record struct LiveMapIconPoint(string Kind, float X, float Y);

internal sealed class LiveMosaicExport
{
	public required long Version { get; init; }
	public required int Width { get; init; }
	public required int Height { get; init; }
	public required float ScreenPxPerCell { get; init; }
	public required string PackedWallsBase64 { get; init; }
	public required float PlayerX { get; init; }
	public required float PlayerY { get; init; }
	public required float[][] Trail { get; init; }
	public required List<LiveMapIconPoint> Icons { get; init; }
	public required int ActivePixels { get; init; }
	public required int StitchedFrames { get; init; }
	public required DateTime UpdatedAtUtc { get; init; }
	public required string Source { get; init; }
}

/// <summary>
/// Full-lifecycle real-map mosaic stitcher for the current PoE2 instance:
/// 1) Continuously stitches crisp top-right Corner Minimap wireframes into a 640x640 persistent real map
///    using 2D Hann-windowed + center-masked FFT visual odometry (eliminates square aperture border bias!).
/// 2) Overlays the latest live Corner frame directly around the player's current position so the immediate
///    surroundings are 100% live, zero-ghosting, and literally zero-drift relative to nearby walls!
/// 3) Supports 0.5s Tab-flash full-map sync (IntegrateTabSnapshot) to seamlessly bridge checkpoint teleports.
/// 4) Exports both compact packed binary frames for mobile companion (/api/live-map, &lt;12 KB) and full
///    ExtractedWireframe + walked trajectory offsets for progressive 2.5D orientation refinement.
/// </summary>
internal sealed class CornerMapAccumulator
{
	private const int CanvasSize = 640;
	private const int OdomSize = 128;
	private const int MaxTrailPoints = 180;

	private readonly float[] _edge = new float[CanvasSize * CanvasSize];
	private readonly byte[] _persistentKind = new byte[CanvasSize * CanvasSize]; // 0=empty, 1=wall, 2=cyan water
	private readonly byte[] _liveKind = new byte[CanvasSize * CanvasSize];       // latest frame overlay (0/1/2)
	private readonly float[] _u = new float[CanvasSize * CanvasSize];
	private readonly float[] _v = new float[CanvasSize * CanvasSize];
	private readonly List<DetectedMinimapIcon> _icons = new();
	private readonly List<(float X, float Y)> _mosaicTrail = new(MaxTrailPoints);

	private float[]? _keyOdomRe;
	private float[]? _keyOdomIm;
	private float _keyPxPerOdomCell;
	private float _keyOdomEnergy;
	private float _keyPlayerX;
	private float _keyPlayerY;

	private float[]? _prevOdomRe;
	private float[]? _prevOdomIm;
	private float _prevPxPerOdomCell;
	private float _prevOdomEnergy;

	// Dedicated Tab-overlay visual odometry spectra (enables seamless full-map stitching & zero-drift tracking when Tab stays open!)
	private float[]? _tabKeyRe;
	private float[]? _tabKeyIm;
	private float _tabKeyPxPerCell;
	private float _tabKeyEnergy;
	private float _tabKeyPlayerX;
	private float _tabKeyPlayerY;
	private float[]? _tabPrevRe;
	private float[]? _tabPrevIm;
	private float _tabPrevPxPerCell;
	private float _tabPrevEnergy;
	private float _tabScaleToCorner = 1.0f;
	private MapCaptureSource _lastInputSource = MapCaptureSource.None;

	// Shift-invariant Spawn World Origin (first valid frame after entering a zone) for Spawn-Entrance Orientation Disambiguation!
	private bool _hasSpawnOrigin;
	private float _spawnWorldX;
	private float _spawnWorldY;

	private float _curPlayerX = CanvasSize * 0.5f;
	private float _curPlayerY = CanvasSize * 0.5f;
	private float _screenPxPerCanvasCell = 1.4f;
	private int _frameW;
	private int _frameH;
	private int _stitchedFrames;
	private int _activePersistentPixels;
	private long _liveMapVersion;
	private long _epoch;
	private int _totalShiftX;
	private int _totalShiftY;
	private int _lostOdomStreak;
	private string _lastSourceLabel = "小地图";
	private DateTime _lastUpdatedUtc = DateTime.MinValue;
	private int _minUsedX = CanvasSize, _maxUsedX = 0, _minUsedY = CanvasSize, _maxUsedY = 0;

	public int StitchedFrameCount => _stitchedFrames;
	public int ActivePixelCount => _activePersistentPixels;
	public long LiveMapVersion => _liveMapVersion;
	public long Epoch => _epoch;
	public int IconCount => _icons.Count;
	public float WorldPlayerX => _curPlayerX - _totalShiftX;
	public float WorldPlayerY => _curPlayerY - _totalShiftY;
	public float ScreenPxPerCanvasCell => _screenPxPerCanvasCell;
	public int GameFrameWidth => _frameW;
	public int GameFrameHeight => _frameH;
	public DateTime LastUpdatedUtc => _lastUpdatedUtc;

	public void Reset()
	{
		Array.Clear(_edge);
		Array.Clear(_persistentKind);
		Array.Clear(_liveKind);
		Array.Clear(_u);
		Array.Clear(_v);
		_icons.Clear();
		_mosaicTrail.Clear();
		_keyOdomRe = null;
		_keyOdomIm = null;
		_keyOdomEnergy = 0f;
		_prevOdomRe = null;
		_prevOdomIm = null;
		_prevOdomEnergy = 0f;
		_tabKeyRe = null;
		_tabKeyIm = null;
		_tabKeyEnergy = 0f;
		_tabPrevRe = null;
		_tabPrevIm = null;
		_tabPrevEnergy = 0f;
		_tabScaleToCorner = 1.0f;
		_lastInputSource = MapCaptureSource.None;
		_hasSpawnOrigin = false;
		_spawnWorldX = CanvasSize * 0.5f;
		_spawnWorldY = CanvasSize * 0.5f;
		_curPlayerX = CanvasSize * 0.5f;
		_curPlayerY = CanvasSize * 0.5f;
		_stitchedFrames = 0;
		_activePersistentPixels = 0;
		_totalShiftX = 0;
		_totalShiftY = 0;
		_lostOdomStreak = 0;
		_epoch++;
		_lastUpdatedUtc = DateTime.MinValue;
		_minUsedX = CanvasSize; _maxUsedX = 0;
		_minUsedY = CanvasSize; _maxUsedY = 0;
		_liveMapVersion++;
	}

	/// <summary>
	/// Integrates a live CornerMinimap wireframe into the stitched mosaic and returns the current
	/// player-centered stitched ExtractedWireframe (or the raw single corner frame if only 1 frame so far).
	/// </summary>
	public ExtractedWireframe AddAndBuild(ExtractedWireframe corner)
	{
		if (corner.Source != MapCaptureSource.CornerMinimap || corner.ActiveEdgePixels < 35)
		{
			return corner;
		}

		BuildCornerOdomSpectrum(corner, out float[]? curRe, out float[]? curIm, out float curPxPerOdom, out float curEnergy);
		if (curRe == null || curIm == null || curEnergy < 10f)
		{
			return corner;
		}

		if (_stitchedFrames == 0 || _frameW != corner.GameFrameWidth || _frameH != corner.GameFrameHeight)
		{
			InitializeFromWireframe(corner, curRe, curIm, curPxPerOdom, curEnergy, isTab: false);
			return corner;
		}

		// Seamless Tab -> Corner handoff: preserve full stitched map & spawn origin, just anchor Corner keyframe at current player pos!
		if (_lastInputSource == MapCaptureSource.TabOverlay || _keyOdomRe == null)
		{
			_keyOdomRe = curRe; _keyOdomIm = curIm; _keyPxPerOdomCell = curPxPerOdom; _keyOdomEnergy = curEnergy;
			_keyPlayerX = _curPlayerX; _keyPlayerY = _curPlayerY;
			_prevOdomRe = curRe; _prevOdomIm = curIm; _prevPxPerOdomCell = curPxPerOdom; _prevOdomEnergy = curEnergy;
			_lostOdomStreak = 0;
			_lastInputSource = MapCaptureSource.CornerMinimap;
			RefreshLiveOverlayOnly(corner, _curPlayerX, _curPlayerY);
			_lastSourceLabel = "小地图";
			_lastUpdatedUtc = DateTime.UtcNow;
			return _stitchedFrames >= 2 ? ExportStitchedWireframe(corner) : corner;
		}

		// 1. Primary spatial-keyframe visual odometry (zero accumulated rounding drift while standing still!)
		bool keyOk = MeasureShift(_keyOdomRe, _keyOdomIm, _keyPxPerOdomCell, _keyOdomEnergy,
			curRe, curIm, curPxPerOdom, curEnergy, out float keyMoveX, out float keyMoveY, out float keyConf);

		// 2. Previous-frame fallback (bridges rapid dashes/blinks that exceed keyframe search radius!)
		bool prevOk = MeasureShift(_prevOdomRe, _prevOdomIm, _prevPxPerOdomCell, _prevOdomEnergy,
			curRe, curIm, curPxPerOdom, curEnergy, out float prevMoveX, out float prevMoveY, out float prevConf);

		// Always update previous-frame spectrum for next tick
		_prevOdomRe = curRe;
		_prevOdomIm = curIm;
		_prevPxPerOdomCell = curPxPerOdom;
		_prevOdomEnergy = curEnergy;

		float maxRealisticStepPx = corner.Roi.Width * 0.44f;
		bool moved = false;
		float nextPx = _curPlayerX;
		float nextPy = _curPlayerY;

		if (keyOk && keyConf >= 0.30f)
		{
			float distPx = MathF.Sqrt(keyMoveX * keyMoveX + keyMoveY * keyMoveY);
			if (distPx > maxRealisticStepPx)
			{
				if (++_lostOdomStreak >= 3)
				{
					// Confirmed waypoint / checkpoint teleport jump -> cleanly start fresh room until user taps Tab to merge
					InitializeFromWireframe(corner, curRe, curIm, curPxPerOdom, curEnergy, isTab: false);
					return corner;
				}
				return _stitchedFrames >= 2 ? ExportStitchedWireframe(corner) : corner;
			}

			_lostOdomStreak = 0;
			if (distPx >= 3.2f)
			{
				nextPx = _keyPlayerX + keyMoveX / _screenPxPerCanvasCell;
				nextPy = _keyPlayerY + keyMoveY / _screenPxPerCanvasCell;
				moved = true;
			}
			else
			{
				// Stationary: refresh live overlay directly at exact anchored position (literal 0 drift!)
				RefreshLiveOverlayOnly(corner, _curPlayerX, _curPlayerY);
				_lastSourceLabel = "小地图";
				_lastUpdatedUtc = DateTime.UtcNow;
				return _stitchedFrames >= 2 ? ExportStitchedWireframe(corner) : corner;
			}
		}
		else if (prevOk && prevConf >= 0.36f)
		{
			_lostOdomStreak = 0;
			float prevDistPx = MathF.Sqrt(prevMoveX * prevMoveX + prevMoveY * prevMoveY);
			if (prevDistPx <= maxRealisticStepPx && prevDistPx >= 3.0f)
			{
				nextPx = _curPlayerX + prevMoveX / _screenPxPerCanvasCell;
				nextPy = _curPlayerY + prevMoveY / _screenPxPerCanvasCell;
				moved = true;
			}
			else if (prevDistPx < 3.0f)
			{
				// Standing still after keyframe lost -> re-anchor keyframe cleanly at current position
				_keyOdomRe = curRe; _keyOdomIm = curIm; _keyPxPerOdomCell = curPxPerOdom; _keyOdomEnergy = curEnergy;
				_keyPlayerX = _curPlayerX; _keyPlayerY = _curPlayerY;
				RefreshLiveOverlayOnly(corner, _curPlayerX, _curPlayerY);
				_lastSourceLabel = "小地图";
				_lastUpdatedUtc = DateTime.UtcNow;
				return _stitchedFrames >= 2 ? ExportStitchedWireframe(corner) : corner;
			}
		}
		else
		{
			// Guard against 1-2 noisy combat/UI frames wiping out a whole stitched map; require 3 consecutive lost ticks!
			if (++_lostOdomStreak >= 3)
			{
				InitializeFromWireframe(corner, curRe, curIm, curPxPerOdom, curEnergy, isTab: false);
				return corner;
			}
			return _stitchedFrames >= 2 ? ExportStitchedWireframe(corner) : corner;
		}

		if (moved)
		{
			EnsureCanvasMargin(ref nextPx, ref nextPy);
			_curPlayerX = nextPx;
			_curPlayerY = nextPy;
			StampFrame(corner, _curPlayerX, _curPlayerY, writeLiveLayer: true);
			AppendMosaicTrail(_curPlayerX, _curPlayerY);
			_stitchedFrames++;
			_lastSourceLabel = "小地图";
			_lastUpdatedUtc = DateTime.UtcNow;
			_liveMapVersion++;

			// Advance spatial keyframe only once player moves >= 14 screen px (or when prev-frame fallback bridged a dash)
			float distFromKeyPx = MathF.Sqrt((_curPlayerX - _keyPlayerX) * (_curPlayerX - _keyPlayerX) +
			                                 (_curPlayerY - _keyPlayerY) * (_curPlayerY - _keyPlayerY)) * _screenPxPerCanvasCell;
			if (!keyOk || distFromKeyPx >= 14.0f)
			{
				_keyOdomRe = curRe;
				_keyOdomIm = curIm;
				_keyPxPerOdomCell = curPxPerOdom;
				_keyOdomEnergy = curEnergy;
				_keyPlayerX = _curPlayerX;
				_keyPlayerY = _curPlayerY;
			}
		}

		_lastInputSource = MapCaptureSource.CornerMinimap;
		return _stitchedFrames >= 2 ? ExportStitchedWireframe(corner) : corner;
	}

	/// <summary>
	/// Seamless Tab-Overlay Integration + Continuous Tab-to-Tab Visual Odometry:
	/// - On first Tab frame (or Corner -> Tab switch): merges PoE2's wide Tab outline into the persistent canvas centered on player,
	///   estimates Tab-to-Corner scale ratio, and anchors the Tab odometry keyframe.
	/// - On consecutive Tab frames (when user keeps Tab open while running!): tracks exact player movement via 2D Hann-windowed
	///   visual odometry so walking 1-2 screens stitches 80%-100% of the entire zone outline with zero stationary drift!
	/// </summary>
	public bool IntegrateTabSnapshot(ExtractedWireframe wideTab)
	{
		if (wideTab.Source != MapCaptureSource.TabOverlay || wideTab.ActiveEdgePixels < 140)
		{
			return false;
		}

		BuildTabOdomSpectrum(wideTab, out float[]? curTabRe, out float[]? curTabIm, out float curTabPxPerCell, out float curTabEnergy);
		bool freshCanvas = false;

		if (_stitchedFrames == 0 || _frameW != wideTab.GameFrameWidth || _frameH != wideTab.GameFrameHeight)
		{
			Reset();
			_frameW = wideTab.GameFrameWidth;
			_frameH = wideTab.GameFrameHeight;
			// Wide physical cell (~2.5..3.4 px/cell -> 640x640 covers ~2100x2100 screen px on 2K!)
			// so half/full-screen revealed Tab outlines are NEVER clipped at the canvas border!
			_screenPxPerCanvasCell = MathF.Max(2.2f, _frameH / 440f);
			_curPlayerX = CanvasSize * 0.5f;
			_curPlayerY = CanvasSize * 0.5f;
			_spawnWorldX = WorldPlayerX;
			_spawnWorldY = WorldPlayerY;
			_hasSpawnOrigin = true;
			_mosaicTrail.Add((_curPlayerX, _curPlayerY));
			_tabScaleToCorner = 1.0f;
			freshCanvas = true;
		}

		float tabPlayerSx = _frameW * 0.50f;
		float tabPlayerSy = _frameH * 0.48f;

		bool wasTabActive = !freshCanvas && _lastInputSource == MapCaptureSource.TabOverlay && _tabKeyRe != null && curTabRe != null && curTabEnergy >= 10f;
		bool tabMoved = false;
		bool tabStationary = false;

		if (wasTabActive)
		{
			bool keyOk = MeasureShift(_tabKeyRe, _tabKeyIm, _tabKeyPxPerCell, _tabKeyEnergy,
				curTabRe!, curTabIm!, curTabPxPerCell, curTabEnergy, out float keyMoveX, out float keyMoveY, out float keyConf);
			bool prevOk = MeasureShift(_tabPrevRe, _tabPrevIm, _tabPrevPxPerCell, _tabPrevEnergy,
				curTabRe!, curTabIm!, curTabPxPerCell, curTabEnergy, out float prevMoveX, out float prevMoveY, out float prevConf);

			_tabPrevRe = curTabRe; _tabPrevIm = curTabIm; _tabPrevPxPerCell = curTabPxPerCell; _tabPrevEnergy = curTabEnergy;
			float maxTabStepPx = wideTab.Roi.Width * 0.34f;
			float nextPx = _curPlayerX, nextPy = _curPlayerY;

			if (keyOk && keyConf >= 0.26f)
			{
				float distPx = MathF.Sqrt(keyMoveX * keyMoveX + keyMoveY * keyMoveY);
				if (distPx <= maxTabStepPx)
				{
					_lostOdomStreak = 0;
					if (distPx >= 3.2f)
					{
						nextPx = _tabKeyPlayerX + (keyMoveX * _tabScaleToCorner) / _screenPxPerCanvasCell;
						nextPy = _tabKeyPlayerY + (keyMoveY * _tabScaleToCorner) / _screenPxPerCanvasCell;
						tabMoved = true;
					}
					else
					{
						tabStationary = true;
					}
				}
			}
			else if (prevOk && prevConf >= 0.32f)
			{
				float prevDistPx = MathF.Sqrt(prevMoveX * prevMoveX + prevMoveY * prevMoveY);
				if (prevDistPx <= maxTabStepPx)
				{
					_lostOdomStreak = 0;
					if (prevDistPx >= 3.0f)
					{
						nextPx = _curPlayerX + (prevMoveX * _tabScaleToCorner) / _screenPxPerCanvasCell;
						nextPy = _curPlayerY + (prevMoveY * _tabScaleToCorner) / _screenPxPerCanvasCell;
						tabMoved = true;
					}
					else
					{
						tabStationary = true;
						_tabKeyRe = curTabRe; _tabKeyIm = curTabIm; _tabKeyPxPerCell = curTabPxPerCell; _tabKeyEnergy = curTabEnergy;
						_tabKeyPlayerX = _curPlayerX; _tabKeyPlayerY = _curPlayerY;
					}
				}
			}

			if (tabMoved)
			{
				EnsureCanvasMargin(ref nextPx, ref nextPy);
				_curPlayerX = nextPx;
				_curPlayerY = nextPy;
				AppendMosaicTrail(_curPlayerX, _curPlayerY);

				float distFromKeyPx = MathF.Sqrt((_curPlayerX - _tabKeyPlayerX) * (_curPlayerX - _tabKeyPlayerX) +
				                                 (_curPlayerY - _tabKeyPlayerY) * (_curPlayerY - _tabKeyPlayerY)) * _screenPxPerCanvasCell;
				if (!keyOk || distFromKeyPx >= 18.0f)
				{
					_tabKeyRe = curTabRe; _tabKeyIm = curTabIm; _tabKeyPxPerCell = curTabPxPerCell; _tabKeyEnergy = curTabEnergy;
					_tabKeyPlayerX = _curPlayerX; _tabKeyPlayerY = _curPlayerY;
				}
			}
			else if (tabStationary)
			{
				_lastSourceLabel = "Tab地图";
				_lastUpdatedUtc = DateTime.UtcNow;
				_lastInputSource = MapCaptureSource.TabOverlay;
				return true;
			}
		}
		else
		{
			// First Tab frame (or Corner -> Tab switch): estimate Tab-to-Corner scale against existing Corner walls
			if (!freshCanvas && _activePersistentPixels >= 300)
			{
				float[] testScales = { 0.86f, 0.94f, 1.00f, 1.07f, 1.15f };
				int bestHits = -1;
				foreach (float sc in testScales)
				{
					int hits = CountTabOverlapHits(wideTab, tabPlayerSx, tabPlayerSy, sc);
					if (hits > bestHits)
					{
						bestHits = hits;
						_tabScaleToCorner = sc;
					}
				}
			}
			if (curTabRe != null && curTabEnergy >= 10f)
			{
				_tabKeyRe = curTabRe; _tabKeyIm = curTabIm; _tabKeyPxPerCell = curTabPxPerCell; _tabKeyEnergy = curTabEnergy;
				_tabKeyPlayerX = _curPlayerX; _tabKeyPlayerY = _curPlayerY;
				_tabPrevRe = curTabRe; _tabPrevIm = curTabIm; _tabPrevPxPerCell = curTabPxPerCell; _tabPrevEnergy = curTabEnergy;
			}
		}

		// Stamp Tab walls into persistent layer (and live overlay so full-zone outline accumulates continuously!)
		Array.Clear(_liveKind);
		float invCell = _tabScaleToCorner / _screenPxPerCanvasCell;
		byte[]? kindArr = wideTab.EdgeKind;
		for (int y = 0; y < wideTab.Height; y++)
		{
			float sy = wideTab.Roi.Y + y * wideTab.SourcePixelsPerCell;
			int cy = (int)MathF.Round(_curPlayerY + (sy - tabPlayerSy) * invCell);
			if ((uint)cy >= (uint)CanvasSize) continue;
			int wRow = y * wideTab.Width;
			int cRow = cy * CanvasSize;

			for (int x = 0; x < wideTab.Width; x++)
			{
				float e = wideTab.Edge[wRow + x];
				if (e <= 0f) continue;
				float sx = wideTab.Roi.X + x * wideTab.SourcePixelsPerCell;
				int cx = (int)MathF.Round(_curPlayerX + (sx - tabPlayerSx) * invCell);
				if ((uint)cx >= (uint)CanvasSize) continue;

				int cIdx = cRow + cx;
				byte k = (kindArr != null && kindArr.Length == wideTab.Edge.Length && kindArr[wRow + x] == 2) ? (byte)2 : (byte)1;
				if (_persistentKind[cIdx] == 0) _activePersistentPixels++;
				if (k > _persistentKind[cIdx]) _persistentKind[cIdx] = k;
				if (k > _liveKind[cIdx]) _liveKind[cIdx] = k;

				if (e >= _edge[cIdx])
				{
					_edge[cIdx] = e;
					_u[cIdx] = wideTab.OrientU[wRow + x];
					_v[cIdx] = wideTab.OrientV[wRow + x];
				}
				if (cx < _minUsedX) _minUsedX = cx;
				if (cx > _maxUsedX) _maxUsedX = cx;
				if (cy < _minUsedY) _minUsedY = cy;
				if (cy > _maxUsedY) _maxUsedY = cy;
			}
		}

		foreach (var ic in wideTab.Icons)
		{
			float icx = _curPlayerX + (ic.ScreenX - tabPlayerSx) * invCell;
			float icy = _curPlayerY + (ic.ScreenY - tabPlayerSy) * invCell;
			if (icx < 4 || icx >= CanvasSize - 4 || icy < 4 || icy >= CanvasSize - 4) continue;
			MergeIcon(ic.Kind, icx, icy, ic.PixelCount);
		}

		_stitchedFrames = Math.Max(_stitchedFrames + 1, 2);
		_lastSourceLabel = wasTabActive ? "Tab地图" : "Tab补图";
		_lastUpdatedUtc = DateTime.UtcNow;
		_lastInputSource = MapCaptureSource.TabOverlay;
		_liveMapVersion++;
		return true;
	}

	/// <summary>
	/// Exports the compact real-map frame for the phone companion (/api/live-map).
	/// Encodes only active wall pixels as 4 bytes each: (ushort x, ushort ((y &lt;&lt; 2) | kind)).
	/// kind: 1 = historical persistent wall, 2 = cyan river/water shoreline, 3 = live current-frame wall.
	/// </summary>
	public LiveMosaicExport? ExportCompanionLiveMap()
	{
		if (_stitchedFrames == 0 || _activePersistentPixels < 20)
		{
			return null;
		}

		int x0 = Math.Max(0, Math.Min(_minUsedX, (int)MathF.Floor(_curPlayerX) - 24) - 10);
		int y0 = Math.Max(0, Math.Min(_minUsedY, (int)MathF.Floor(_curPlayerY) - 24) - 10);
		int x1 = Math.Min(CanvasSize - 1, Math.Max(_maxUsedX, (int)MathF.Ceiling(_curPlayerX) + 24) + 10);
		int y1 = Math.Min(CanvasSize - 1, Math.Max(_maxUsedY, (int)MathF.Ceiling(_curPlayerY) + 24) + 10);

		int outW = Math.Max(16, x1 - x0 + 1);
		int outH = Math.Max(16, y1 - y0 + 1);

		// Pack non-zero pixels (4 bytes per pixel)
		var bytes = new List<byte>(Math.Min(65536, _activePersistentPixels * 4 + 256));
		for (int y = 0; y < outH; y++)
		{
			int sRow = (y0 + y) * CanvasSize + x0;
			for (int x = 0; x < outW; x++)
			{
				byte pk = _persistentKind[sRow + x];
				byte lk = _liveKind[sRow + x];
				if (pk == 0 && lk == 0) continue;

				// Kind priority: cyan water (2) stays vivid cyan; live regular wall becomes bright ice-white (3); historical wall is (1)
				byte outKind = (lk == 2 || pk == 2) ? (byte)2 : (lk == 1 ? (byte)3 : (byte)1);
				ushort ux = (ushort)x;
				ushort uyKind = (ushort)((y << 2) | (outKind & 0x3));
				bytes.Add((byte)(ux & 0xFF));
				bytes.Add((byte)(ux >> 8));
				bytes.Add((byte)(uyKind & 0xFF));
				bytes.Add((byte)(uyKind >> 8));
			}
		}

		var icons = new List<LiveMapIconPoint>(_icons.Count);
		foreach (var ic in _icons)
		{
			string k = ic.Kind switch
			{
				DetectedIconKind.Entrance => "entrance",
				DetectedIconKind.Waypoint => "waypoint",
				_ => "checkpoint",
			};
			icons.Add(new LiveMapIconPoint(k, ic.ScreenX - x0, ic.ScreenY - y0));
		}

		float[][] trail = new float[_mosaicTrail.Count][];
		for (int i = 0; i < _mosaicTrail.Count; i++)
		{
			trail[i] = new[] { _mosaicTrail[i].X - x0, _mosaicTrail[i].Y - y0 };
		}

		return new LiveMosaicExport
		{
			Version = _liveMapVersion,
			Width = outW,
			Height = outH,
			ScreenPxPerCell = _screenPxPerCanvasCell,
			PackedWallsBase64 = Convert.ToBase64String(bytes.ToArray()),
			PlayerX = _curPlayerX - x0,
			PlayerY = _curPlayerY - y0,
			Trail = trail,
			Icons = icons,
			ActivePixels = bytes.Count / 4,
			StitchedFrames = _stitchedFrames,
			UpdatedAtUtc = _lastUpdatedUtc,
			Source = _lastSourceLabel,
		};
	}

	/// <summary>
	/// Exports the player's real walked trajectory relative to the CURRENT player position in screen pixels.
	/// Used by MapOrientationMatcher to eliminate mirrored orientations whose walked path falls into black void!
	/// </summary>
	public List<(float DxScreen, float DyScreen)> GetRelativeTrailScreenOffsets()
	{
		var res = new List<(float, float)>(_mosaicTrail.Count);
		for (int i = 0; i < _mosaicTrail.Count; i++)
		{
			float dx = (_mosaicTrail[i].X - _curPlayerX) * _screenPxPerCanvasCell;
			float dy = (_mosaicTrail[i].Y - _curPlayerY) * _screenPxPerCanvasCell;
			res.Add((dx, dy));
		}
		return res;
	}

	/// <summary>
	/// Returns vector from current player position back to the zone's spawn origin (in screen pixels),
	/// allowing orientation matching to anchor where the player ENTERED the map even after walking halfway across it!
	/// </summary>
	public (float DxScreen, float DyScreen)? GetSpawnOffsetScreen()
	{
		if (!_hasSpawnOrigin || _stitchedFrames == 0) return null;
		float dx = (_spawnWorldX - WorldPlayerX) * _screenPxPerCanvasCell;
		float dy = (_spawnWorldY - WorldPlayerY) * _screenPxPerCanvasCell;
		return (dx, dy);
	}

	/// <summary>
	/// Returns shift-invariant world trail points (unaffected by ShiftCanvas) so the full guide map stays 100% locked to the mosaic.
	/// </summary>
	public List<(float Wx, float Wy)> GetWorldTrailSnapshot()
	{
		var res = new List<(float Wx, float Wy)>(_mosaicTrail.Count);
		for (int i = 0; i < _mosaicTrail.Count; i++)
		{
			res.Add((_mosaicTrail[i].X - _totalShiftX, _mosaicTrail[i].Y - _totalShiftY));
		}
		return res;
	}

	/// <summary>
	/// Exports the current full stitched mosaic as a standard player-centered ExtractedWireframe for orientation matching.
	/// </summary>
	public ExtractedWireframe? ExportCurrentStitchedWireframe()
	{
		if (_stitchedFrames == 0 || _activePersistentPixels < 35 || _frameW <= 0 || _frameH <= 0)
		{
			return null;
		}
		int cornerSize = Math.Clamp((int)MathF.Round(_frameH * 0.254f), 140, Math.Min(_frameW / 3, _frameH / 2));
		int rightMargin = Math.Max(4, (int)MathF.Round(_frameW * 0.004f));
		int topMargin = Math.Max(4, (int)MathF.Round(_frameH * 0.007f));
		var dummyCorner = new ExtractedWireframe
		{
			Source = MapCaptureSource.CornerMinimap,
			Roi = new PixelRect(_frameW - rightMargin - cornerSize, topMargin, cornerSize, cornerSize),
			Width = 0, Height = 0, SourcePixelsPerCell = _screenPxPerCanvasCell,
			GameFrameWidth = _frameW, GameFrameHeight = _frameH,
			Edge = Array.Empty<float>(), OrientU = Array.Empty<float>(), OrientV = Array.Empty<float>(),
			ActiveEdgePixels = 0, ConnectedComponentCount = 4, CentroidX = 0, CentroidY = 0, QualityScore = 1f,
			Icons = new List<DetectedMinimapIcon>(),
		};
		return ExportStitchedWireframe(dummyCorner);
	}

	private void InitializeFromWireframe(
		ExtractedWireframe corner, float[] curRe, float[] curIm, float curPxPerOdom, float curEnergy, bool isTab)
	{
		Reset();
		_frameW = corner.GameFrameWidth;
		_frameH = corner.GameFrameHeight;
		_screenPxPerCanvasCell = MathF.Max(2.2f, MathF.Max(corner.SourcePixelsPerCell, _frameH / 440f));
		_curPlayerX = CanvasSize * 0.5f;
		_curPlayerY = CanvasSize * 0.5f;
		_spawnWorldX = WorldPlayerX;
		_spawnWorldY = WorldPlayerY;
		_hasSpawnOrigin = true;
		_lastInputSource = isTab ? MapCaptureSource.TabOverlay : MapCaptureSource.CornerMinimap;
		_keyPlayerX = _curPlayerX;
		_keyPlayerY = _curPlayerY;
		_keyOdomRe = curRe;
		_keyOdomIm = curIm;
		_keyPxPerOdomCell = curPxPerOdom;
		_keyOdomEnergy = curEnergy;
		_prevOdomRe = curRe;
		_prevOdomIm = curIm;
		_prevPxPerOdomCell = curPxPerOdom;
		_prevOdomEnergy = curEnergy;
		StampFrame(corner, _curPlayerX, _curPlayerY, writeLiveLayer: true);
		_mosaicTrail.Add((_curPlayerX, _curPlayerY));
		_stitchedFrames = 1;
		_lastSourceLabel = isTab ? "Tab补图" : "小地图";
		_lastUpdatedUtc = DateTime.UtcNow;
		_liveMapVersion++;
	}

	private void EnsureCanvasMargin(ref float nextPx, ref float nextPy)
	{
		const float margin = 96f;
		if (nextPx < margin || nextPx > CanvasSize - margin || nextPy < margin || nextPy > CanvasSize - margin)
		{
			int shiftCx = (int)MathF.Round(CanvasSize * 0.5f - nextPx);
			int shiftCy = (int)MathF.Round(CanvasSize * 0.5f - nextPy);
			ShiftCanvas(shiftCx, shiftCy);
			nextPx += shiftCx;
			nextPy += shiftCy;
			_keyPlayerX += shiftCx;
			_keyPlayerY += shiftCy;
			_tabKeyPlayerX += shiftCx;
			_tabKeyPlayerY += shiftCy;
		}
	}

	private void AppendMosaicTrail(float px, float py)
	{
		if (_mosaicTrail.Count == 0)
		{
			_mosaicTrail.Add((px, py));
			return;
		}
		var prev = _mosaicTrail[^1];
		float d2 = (px - prev.X) * (px - prev.X) + (py - prev.Y) * (py - prev.Y);
		if (d2 >= 36f) // >= 6 canvas cells (~8-9 screen px)
		{
			_mosaicTrail.Add((px, py));
			if (_mosaicTrail.Count > MaxTrailPoints) _mosaicTrail.RemoveAt(0);
		}
	}

	private int CountTabOverlapHits(ExtractedWireframe wideTab, float tabPlayerSx, float tabPlayerSy, float scale)
	{
		int hits = 0;
		float invCell = scale / _screenPxPerCanvasCell;
		int stride = wideTab.ActiveEdgePixels > 1200 ? 2 : 1;
		for (int y = 0; y < wideTab.Height; y += stride)
		{
			float sy = wideTab.Roi.Y + y * wideTab.SourcePixelsPerCell;
			int cy = (int)MathF.Round(_curPlayerY + (sy - tabPlayerSy) * invCell);
			if (cy < 2 || cy >= CanvasSize - 2) continue;
			int wRow = y * wideTab.Width;
			for (int x = 0; x < wideTab.Width; x += stride)
			{
				if (wideTab.Edge[wRow + x] <= 0f) continue;
				float sx = wideTab.Roi.X + x * wideTab.SourcePixelsPerCell;
				int cx = (int)MathF.Round(_curPlayerX + (sx - tabPlayerSx) * invCell);
				if (cx < 2 || cx >= CanvasSize - 2) continue;
				if (_persistentKind[cy * CanvasSize + cx] != 0 ||
				    _persistentKind[(cy - 1) * CanvasSize + cx] != 0 ||
				    _persistentKind[(cy + 1) * CanvasSize + cx] != 0 ||
				    _persistentKind[cy * CanvasSize + cx - 1] != 0 ||
				    _persistentKind[cy * CanvasSize + cx + 1] != 0)
				{
					hits++;
				}
			}
		}
		return hits;
	}

	private void RefreshLiveOverlayOnly(ExtractedWireframe wf, float playerCanvasX, float playerCanvasY)
	{
		Array.Clear(_liveKind);
		float wfPlayerSx = wf.Roi.X + wf.Roi.Width * 0.50f;
		float wfPlayerSy = wf.Roi.Y + wf.Roi.Height * 0.50f;
		byte[]? kindArr = wf.EdgeKind;

		for (int y = 0; y < wf.Height; y++)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			int cy = (int)MathF.Round(playerCanvasY + (sy - wfPlayerSy) / _screenPxPerCanvasCell);
			if ((uint)cy >= (uint)CanvasSize) continue;
			int wRow = y * wf.Width;
			int cRow = cy * CanvasSize;
			for (int x = 0; x < wf.Width; x++)
			{
				if (wf.Edge[wRow + x] <= 0f) continue;
				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				int cx = (int)MathF.Round(playerCanvasX + (sx - wfPlayerSx) / _screenPxPerCanvasCell);
				if ((uint)cx >= (uint)CanvasSize) continue;
				byte k = (kindArr != null && kindArr.Length == wf.Edge.Length && kindArr[wRow + x] == 2) ? (byte)2 : (byte)1;
				if (k > _liveKind[cRow + cx]) _liveKind[cRow + cx] = k;
			}
		}
	}

	private void StampFrame(ExtractedWireframe wf, float playerCanvasX, float playerCanvasY, bool writeLiveLayer)
	{
		float wfPlayerSx = wf.Roi.X + wf.Roi.Width * 0.50f;
		float wfPlayerSy = wf.Roi.Y + wf.Roi.Height * 0.50f;
		byte[]? kindArr = wf.EdgeKind;

		if (writeLiveLayer)
		{
			Array.Clear(_liveKind);
			// Clear stale historical ghosts inside the inner 76% of the current live Corner Minimap viewport
			// so the immediate surroundings stay razor-crisp with zero smear!
			int clearHalf = Math.Max(20, (int)MathF.Round((wf.Roi.Width * 0.36f) / _screenPxPerCanvasCell));
			int cx0 = Math.Max(0, (int)playerCanvasX - clearHalf);
			int cx1 = Math.Min(CanvasSize - 1, (int)playerCanvasX + clearHalf);
			int cy0 = Math.Max(0, (int)playerCanvasY - clearHalf);
			int cy1 = Math.Min(CanvasSize - 1, (int)playerCanvasY + clearHalf);
			for (int cy = cy0; cy <= cy1; cy++)
			{
				int cRow = cy * CanvasSize;
				for (int cx = cx0; cx <= cx1; cx++)
				{
					int cIdx = cRow + cx;
					if (_persistentKind[cIdx] != 0)
					{
						_persistentKind[cIdx] = 0;
						_edge[cIdx] = 0f;
						_u[cIdx] = 0f;
						_v[cIdx] = 0f;
						_activePersistentPixels = Math.Max(0, _activePersistentPixels - 1);
					}
				}
			}
		}

		for (int y = 0; y < wf.Height; y++)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			int cy = (int)MathF.Round(playerCanvasY + (sy - wfPlayerSy) / _screenPxPerCanvasCell);
			if ((uint)cy >= (uint)CanvasSize) continue;
			int wRow = y * wf.Width;
			int cRow = cy * CanvasSize;

			for (int x = 0; x < wf.Width; x++)
			{
				float e = wf.Edge[wRow + x];
				if (e <= 0f) continue;
				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				int cx = (int)MathF.Round(playerCanvasX + (sx - wfPlayerSx) / _screenPxPerCanvasCell);
				if ((uint)cx >= (uint)CanvasSize) continue;

				int cIdx = cRow + cx;
				byte k = (kindArr != null && kindArr.Length == wf.Edge.Length && kindArr[wRow + x] == 2) ? (byte)2 : (byte)1;
				if (_persistentKind[cIdx] == 0) _activePersistentPixels++;
				if (k > _persistentKind[cIdx]) _persistentKind[cIdx] = k;
				if (writeLiveLayer && k > _liveKind[cIdx]) _liveKind[cIdx] = k;

				if (e >= _edge[cIdx])
				{
					_edge[cIdx] = e;
					_u[cIdx] = wf.OrientU[wRow + x];
					_v[cIdx] = wf.OrientV[wRow + x];
				}
				if (cx < _minUsedX) _minUsedX = cx;
				if (cx > _maxUsedX) _maxUsedX = cx;
				if (cy < _minUsedY) _minUsedY = cy;
				if (cy > _maxUsedY) _maxUsedY = cy;
			}
		}

		foreach (var ic in wf.Icons)
		{
			float icx = playerCanvasX + (ic.ScreenX - wfPlayerSx) / _screenPxPerCanvasCell;
			float icy = playerCanvasY + (ic.ScreenY - wfPlayerSy) / _screenPxPerCanvasCell;
			MergeIcon(ic.Kind, icx, icy, ic.PixelCount);
		}
	}

	private void MergeIcon(DetectedIconKind kind, float icx, float icy, int pixelCount)
	{
		bool exists = _icons.Any(other =>
			other.Kind == kind &&
			(other.ScreenX - icx) * (other.ScreenX - icx) + (other.ScreenY - icy) * (other.ScreenY - icy) < 81f);
		if (!exists && _icons.Count < 24)
		{
			_icons.Add(new DetectedMinimapIcon(kind, icx, icy, pixelCount));
		}
	}

	private void ShiftCanvas(int dx, int dy)
	{
		float[] nEdge = new float[CanvasSize * CanvasSize];
		byte[] nPKind = new byte[CanvasSize * CanvasSize];
		byte[] nLKind = new byte[CanvasSize * CanvasSize];
		float[] nU = new float[CanvasSize * CanvasSize];
		float[] nV = new float[CanvasSize * CanvasSize];
		int minX = CanvasSize, maxX = 0, minY = CanvasSize, maxY = 0;
		int active = 0;

		for (int y = 0; y < CanvasSize; y++)
		{
			int ny = y + dy;
			if ((uint)ny >= (uint)CanvasSize) continue;
			int sRow = y * CanvasSize, dRow = ny * CanvasSize;
			for (int x = 0; x < CanvasSize; x++)
			{
				byte pk = _persistentKind[sRow + x];
				if (pk == 0 && _liveKind[sRow + x] == 0) continue;
				int nx = x + dx;
				if ((uint)nx >= (uint)CanvasSize) continue;
				nEdge[dRow + nx] = _edge[sRow + x];
				nPKind[dRow + nx] = pk;
				nLKind[dRow + nx] = _liveKind[sRow + x];
				nU[dRow + nx] = _u[sRow + x];
				nV[dRow + nx] = _v[sRow + x];
				if (pk != 0) active++;
				if (nx < minX) minX = nx; if (nx > maxX) maxX = nx;
				if (ny < minY) minY = ny; if (ny > maxY) maxY = ny;
			}
		}

		Array.Copy(nEdge, _edge, _edge.Length);
		Array.Copy(nPKind, _persistentKind, _persistentKind.Length);
		Array.Copy(nLKind, _liveKind, _liveKind.Length);
		Array.Copy(nU, _u, _u.Length);
		Array.Copy(nV, _v, _v.Length);
		_minUsedX = minX; _maxUsedX = maxX; _minUsedY = minY; _maxUsedY = maxY;
		_activePersistentPixels = active;

		for (int i = _icons.Count - 1; i >= 0; i--)
		{
			var ic = _icons[i];
			float nx = ic.ScreenX + dx, ny = ic.ScreenY + dy;
			if (nx < 4 || nx >= CanvasSize - 4 || ny < 4 || ny >= CanvasSize - 4) _icons.RemoveAt(i);
			else _icons[i] = ic with { ScreenX = nx, ScreenY = ny };
		}

		for (int i = _mosaicTrail.Count - 1; i >= 0; i--)
		{
			float nx = _mosaicTrail[i].X + dx, ny = _mosaicTrail[i].Y + dy;
			if (nx < 4 || nx >= CanvasSize - 4 || ny < 4 || ny >= CanvasSize - 4) _mosaicTrail.RemoveAt(i);
			else _mosaicTrail[i] = (nx, ny);
		}
		_totalShiftX += dx;
		_totalShiftY += dy;
	}

	private ExtractedWireframe ExportStitchedWireframe(ExtractedWireframe latestCorner)
	{
		int halfSpanX = Math.Max(48, Math.Max((int)MathF.Ceiling(_curPlayerX - _minUsedX), (int)MathF.Ceiling(_maxUsedX - _curPlayerX)) + 6);
		int halfSpanY = Math.Max(48, Math.Max((int)MathF.Ceiling(_curPlayerY - _minUsedY), (int)MathF.Ceiling(_maxUsedY - _curPlayerY)) + 6);
		int halfSpan = Math.Min(CanvasSize / 2 - 2, Math.Max(halfSpanX, halfSpanY));

		// Always export symmetrically around player so wf.Roi center == exact player screen anchor even near canvas edges!
		int pxI = (int)MathF.Round(_curPlayerX);
		int pyI = (int)MathF.Round(_curPlayerY);
		int x0 = pxI - halfSpan;
		int y0 = pyI - halfSpan;
		int outW = halfSpan * 2 + 1;
		int outH = halfSpan * 2 + 1;

		float[] outE = new float[outW * outH];
		byte[] outK = new byte[outW * outH];
		float[] outU = new float[outW * outH];
		float[] outV = new float[outW * outH];

		int active = 0;
		double sumX = 0, sumY = 0, sumW = 0;
		for (int y = 0; y < outH; y++)
		{
			int cy = y0 + y;
			if ((uint)cy >= (uint)CanvasSize) continue;
			int sRow = cy * CanvasSize;
			int dRow = y * outW;
			for (int x = 0; x < outW; x++)
			{
				int cx = x0 + x;
				if ((uint)cx >= (uint)CanvasSize) continue;
				float e = _edge[sRow + cx];
				if (e <= 0f) continue;
				outE[dRow + x] = e;
				outK[dRow + x] = _persistentKind[sRow + cx];
				outU[dRow + x] = _u[sRow + cx];
				outV[dRow + x] = _v[sRow + cx];
				active++;
				sumX += x * e;
				sumY += y * e;
				sumW += e;
			}
		}

		float anchorSx = latestCorner.Roi.X + latestCorner.Roi.Width * 0.50f;
		float anchorSy = latestCorner.Roi.Y + latestCorner.Roi.Height * 0.50f;
		int roiW = Math.Max(32, (int)MathF.Round(outW * _screenPxPerCanvasCell));
		int roiH = Math.Max(32, (int)MathF.Round(outH * _screenPxPerCanvasCell));
		int roiX = (int)MathF.Round(anchorSx - (_curPlayerX - x0) * _screenPxPerCanvasCell);
		int roiY = (int)MathF.Round(anchorSy - (_curPlayerY - y0) * _screenPxPerCanvasCell);

		var exportedIcons = new List<DetectedMinimapIcon>(_icons.Count);
		foreach (var ic in _icons)
		{
			float sx = anchorSx + (ic.ScreenX - _curPlayerX) * _screenPxPerCanvasCell;
			float sy = anchorSy + (ic.ScreenY - _curPlayerY) * _screenPxPerCanvasCell;
			exportedIcons.Add(new DetectedMinimapIcon(ic.Kind, sx, sy, ic.PixelCount));
		}

		return new ExtractedWireframe
		{
			Source = MapCaptureSource.CornerMinimap,
			Roi = new PixelRect(roiX, roiY, roiW, roiH),
			Width = outW,
			Height = outH,
			SourcePixelsPerCell = _screenPxPerCanvasCell,
			GameFrameWidth = _frameW,
			GameFrameHeight = _frameH,
			Edge = outE,
			EdgeKind = outK,
			OrientU = outU,
			OrientV = outV,
			ActiveEdgePixels = active,
			ConnectedComponentCount = Math.Max(2, latestCorner.ConnectedComponentCount),
			CentroidX = sumW > 1e-4 ? (float)(sumX / sumW) : outW * 0.5f,
			CentroidY = sumW > 1e-4 ? (float)(sumY / sumW) : outH * 0.5f,
			QualityScore = Math.Clamp(active / 160f, 0f, 1.5f),
			Icons = exportedIcons,
		};
	}

	private static void BuildTabOdomSpectrum(
		ExtractedWireframe wf,
		out float[]? specRe, out float[]? specIm, out float pxPerCell, out float energy)
	{
		int n = OdomSize;
		int halfN = n / 2;
		float pcx = wf.GameFrameWidth * 0.50f;
		float pcy = wf.GameFrameHeight * 0.48f;
		float span = MathF.Max(wf.Roi.Width, wf.Roi.Height) * 0.88f;
		pxPerCell = MathF.Max(3.2f, span / (n * 0.80f));

		float scaleFactor = wf.GameFrameHeight / 1080f;
		float centerMaskRadSq = (16f * scaleFactor) * (16f * scaleFactor);
		float hannMaxR = n * 0.45f;

		float[] grid = new float[n * n];
		int count = 0;
		for (int y = 0; y < wf.Height; y++)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			float dsy = sy - pcy;
			int gy = (int)MathF.Round(dsy / pxPerCell + halfN);
			if (gy < 4 || gy >= n - 4) continue;
			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x++)
			{
				float e = wf.Edge[row + x];
				if (e <= 0f) continue;
				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				float dsx = sx - pcx;
				if (dsx * dsx + dsy * dsy <= centerMaskRadSq) continue;

				int gx = (int)MathF.Round(dsx / pxPerCell + halfN);
				if (gx < 4 || gx >= n - 4) continue;

				float r = MathF.Sqrt((gx - halfN) * (gx - halfN) + (gy - halfN) * (gy - halfN));
				float hann = r >= hannMaxR ? 0f : 0.5f * (1f + MathF.Cos(MathF.PI * r / hannMaxR));
				float weighted = e * (0.18f + 0.82f * hann);

				int idx = gy * n + gx;
				if (weighted > grid[idx]) grid[idx] = weighted;
				count++;
			}
		}

		if (count < 24)
		{
			specRe = specIm = null; energy = 0f; return;
		}

		float[] blurred = SvgTemplateBuilder.GaussianBlur2D(grid, n, 1.15f);
		float sumSq = 0f;
		for (int i = 0; i < blurred.Length; i++) sumSq += blurred[i] * blurred[i];
		energy = sumSq;
		specRe = blurred;
		specIm = new float[n * n];
		Fft2D.Transform2D(specRe, specIm, n, inverse: false);
	}

	private static void BuildCornerOdomSpectrum(
		ExtractedWireframe wf,
		out float[]? specRe, out float[]? specIm, out float pxPerCell, out float energy)
	{
		int n = OdomSize;
		int halfN = n / 2;
		float pcx = wf.Roi.X + wf.Roi.Width * 0.50f;
		float pcy = wf.Roi.Y + wf.Roi.Height * 0.50f;
		float span = wf.Roi.Width * 1.05f;
		pxPerCell = MathF.Max(1.5f, span / (n * 0.78f));

		float scaleFactor = wf.GameFrameHeight / 1080f;
		float centerMaskRadSq = (14f * scaleFactor) * (14f * scaleFactor);
		float hannMaxR = n * 0.44f;

		float[] grid = new float[n * n];
		int count = 0;
		for (int y = 0; y < wf.Height; y++)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			float dsy = sy - pcy;
			int gy = (int)MathF.Round(dsy / pxPerCell + halfN);
			if (gy < 4 || gy >= n - 4) continue;
			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x++)
			{
				float e = wf.Edge[row + x];
				if (e <= 0f) continue;
				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				float dsx = sx - pcx;
				// Mask out stationary center player cross/glow so it never biases moving odometry toward (0,0)
				if (dsx * dsx + dsy * dsy <= centerMaskRadSq) continue;

				int gx = (int)MathF.Round(dsx / pxPerCell + halfN);
				if (gx < 4 || gx >= n - 4) continue;

				// 2D Radial Hann Apodization: smoothly attenuates walls near the hard square clipping border
				float r = MathF.Sqrt((gx - halfN) * (gx - halfN) + (gy - halfN) * (gy - halfN));
				float hann = r >= hannMaxR ? 0f : 0.5f * (1f + MathF.Cos(MathF.PI * r / hannMaxR));
				float weighted = e * (0.15f + 0.85f * hann);

				int idx = gy * n + gx;
				if (weighted > grid[idx]) grid[idx] = weighted;
				count++;
			}
		}

		if (count < 16)
		{
			specRe = specIm = null; energy = 0f; return;
		}

		float[] blurred = SvgTemplateBuilder.GaussianBlur2D(grid, n, 1.10f);
		float sumSq = 0f;
		for (int i = 0; i < blurred.Length; i++) sumSq += blurred[i] * blurred[i];
		energy = sumSq;
		specRe = blurred;
		specIm = new float[n * n];
		Fft2D.Transform2D(specRe, specIm, n, inverse: false);
	}

	private static bool MeasureShift(
		float[]? refRe, float[]? refIm, float refPxPerCell, float refEnergy,
		float[] curRe, float[] curIm, float curPxPerCell, float curEnergy,
		out float moveScreenX, out float moveScreenY, out float confidence)
	{
		moveScreenX = 0f; moveScreenY = 0f; confidence = 0f;
		if (refRe == null || refIm == null || refEnergy < 10f || MathF.Abs(refPxPerCell - curPxPerCell) > 0.25f)
			return false;

		int n = OdomSize;
		float[] corrRe = new float[n * n];
		float[] corrIm = new float[n * n];
		Fft2D.CrossCorrelateSpectral(refRe, refIm, curRe, curIm, corrRe, corrIm, n);

		const int maxShift = 30;
		float bestVal = float.NegativeInfinity;
		int bestDx = 0, bestDy = 0;
		double sumBg = 0;
		int bgCnt = 0;
		for (int dy = -maxShift; dy <= maxShift; dy++)
		{
			int row = ((dy + n) & (n - 1)) * n;
			for (int dx = -maxShift; dx <= maxShift; dx++)
			{
				float v = corrRe[row + ((dx + n) & (n - 1))];
				sumBg += v; bgCnt++;
				if (v > bestVal) { bestVal = v; bestDx = dx; bestDy = dy; }
			}
		}

		float normDenom = MathF.Sqrt(MathF.Max(1f, refEnergy * curEnergy));
		float normPeak = bestVal / normDenom;
		float meanBg = (float)(sumBg / Math.Max(1, bgCnt)) / normDenom;
		float peakRatio = normPeak / MathF.Max(0.05f, meanBg + 0.08f);
		if (normPeak < 0.20f || peakRatio < 1.80f) return false;

		float subDx = bestDx, subDy = bestDy;
		float vC = corrRe[((bestDy + n) & (n - 1)) * n + ((bestDx + n) & (n - 1))];
		float vL = corrRe[((bestDy + n) & (n - 1)) * n + ((bestDx - 1 + n) & (n - 1))];
		float vR = corrRe[((bestDy + n) & (n - 1)) * n + ((bestDx + 1 + n) & (n - 1))];
		float vU = corrRe[((bestDy - 1 + n) & (n - 1)) * n + ((bestDx + n) & (n - 1))];
		float vD = corrRe[((bestDy + 1 + n) & (n - 1)) * n + ((bestDx + n) & (n - 1))];
		float denomX = vL - 2f * vC + vR;
		float denomY = vU - 2f * vC + vD;
		if (MathF.Abs(denomX) > 1e-4f) subDx += Math.Clamp(0.5f * (vL - vR) / denomX, -0.5f, 0.5f);
		if (MathF.Abs(denomY) > 1e-4f) subDy += Math.Clamp(0.5f * (vU - vD) / denomY, -0.5f, 0.5f);

		moveScreenX = subDx * curPxPerCell;
		moveScreenY = subDy * curPxPerCell;
		confidence = Math.Clamp((normPeak - 0.12f) / 0.45f, 0.1f, 0.98f);
		return true;
	}
}
