using System;
using System.Collections.Generic;
using System.Linq;

namespace AtlasDesktop.AutoAlign;

internal enum MapCaptureSource
{
	None,
	TabOverlay,
	CornerMinimap
}

internal enum DetectedIconKind
{
	Entrance,
	Waypoint,
	Checkpoint
}

internal readonly record struct DetectedMinimapIcon(
	DetectedIconKind Kind,
	float ScreenX,
	float ScreenY,
	int PixelCount);

internal readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
	public int Right => X + Width;
	public int Bottom => Y + Height;
	public bool IsEmpty => Width <= 0 || Height <= 0;
}

internal sealed class ExtractedWireframe
{
	public required MapCaptureSource Source { get; init; }
	public required PixelRect Roi { get; init; }
	public required int Width { get; init; }
	public required int Height { get; init; }
	public required float SourcePixelsPerCell { get; init; }
	public required int GameFrameWidth { get; init; }
	public required int GameFrameHeight { get; init; }
	public required float[] Edge { get; init; }
	public byte[]? EdgeKind { get; init; }
	public required float[] OrientU { get; init; }
	public required float[] OrientV { get; init; }
	public required int ActiveEdgePixels { get; init; }
	public required int ConnectedComponentCount { get; init; }
	public required float CentroidX { get; init; }
	public required float CentroidY { get; init; }
	public required float QualityScore { get; init; }
	public required List<DetectedMinimapIcon> Icons { get; init; }
}

internal sealed class ExtractedFrameBundle
{
	public required ExtractedWireframe CenterTab { get; init; }
	public required ExtractedWireframe WideTab { get; init; }
	public required ExtractedWireframe Corner { get; init; }
	/// <summary>
	/// True when the top-right Corner Minimap box is genuinely active (Tab overlay is closed).
	/// Verified via crisp Corner wireframe + absence of Tab-only gold zone-header text inside the Corner box.
	/// </summary>
	public required bool CornerMinimapExclusive { get; init; }
}

internal static class MinimapExtractor
{
	/// <summary>
	/// In Path of Exile 2, the top-right Corner Minimap and full-screen Tab Overlay are 100% mutually exclusive:
	/// whenever Corner Minimap displays crisp connected walls AND the top-right box does NOT contain Tab-only
	/// gold/orange zone header text ("怪物等级:" / "短期分配"), Tab Overlay is guaranteed CLOSED.
	/// </summary>
	public static bool IsCornerMinimapClearlyActive(ExtractedWireframe corner)
	{
		if (corner.ActiveEdgePixels < 90 || corner.ConnectedComponentCount < 1 || corner.ConnectedComponentCount > 45)
		{
			return false;
		}
		float avgPxPerComp = (float)corner.ActiveEdgePixels / corner.ConnectedComponentCount;
		return avgPxPerComp >= 18f;
	}

	private static bool HasTabOnlyZoneHeaderText(byte[] bgra, int frameW, int frameH, PixelRect cornerRoi)
	{
		// When full-screen Tab overlay is open in PoE2, 5 stacked lines of copper/amber zone-info text
		// ("阴森网道 / 怪物等级:6 / 瓦尔克拉斯征服者 区 / 短期分配 / 中国 分流") appear in the right half of the top-right box.
		// When Corner Minimap is open, those 5 lines are hidden (quest tracker sits BELOW cornerRoi!).
		int x0 = cornerRoi.X + (int)(cornerRoi.Width * 0.54f);
		int x1 = Math.Min(frameW - 1, cornerRoi.Right - 2);
		int y0 = cornerRoi.Y + (int)(cornerRoi.Height * 0.08f);
		int y1 = Math.Min(frameH - 1, cornerRoi.Y + (int)(cornerRoi.Height * 0.68f));
		if (x1 <= x0 || y1 <= y0) return false;

		int goldPx = 0;
		int goldRows = 0;
		int minGoldY = int.MaxValue, maxGoldY = -1;
		for (int y = y0; y <= y1; y += 2)
		{
			int rowGold = 0;
			int fRow = y * frameW;
			for (int x = x0; x <= x1; x += 2)
			{
				int p = (fRow + x) * 4;
				int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2];
				// PoE2 copper-gold / amber zone info text (works across both bright & dim themes like Grim Tangle!)
				if (r >= 98 && g >= 58 && g <= 195 && b <= 74 && (r - b) >= 42 && (g - b) >= 15)
				{
					goldPx++;
					rowGold++;
				}
			}
			if (rowGold >= 4)
			{
				goldRows++;
				if (y < minGoldY) minGoldY = y;
				if (y > maxGoldY) maxGoldY = y;
			}
		}

		float areaScale = (frameH / 1080f) * (frameH / 1080f);
		int minGoldPx = Math.Max(18, (int)(32 * areaScale));
		int minVerticalSpan = Math.Max(22, (int)(cornerRoi.Height * 0.18f));
		return goldPx >= minGoldPx && goldRows >= 5 && (maxGoldY - minGoldY) >= minVerticalSpan;
	}

	public static (ExtractedWireframe Tab, ExtractedWireframe Corner) ExtractBoth(
		byte[] bgra,
		int frameW,
		int frameH,
		IReadOnlyList<PixelRect>? exclusionRects = null)
	{
		var bundle = ExtractAll(bgra, frameW, frameH, exclusionRects);
		var bestTab = bundle.CenterTab.Icons.Count >= 2 || bundle.CenterTab.ActiveEdgePixels >= 50
			? bundle.CenterTab
			: bundle.WideTab;
		return (bestTab, bundle.Corner);
	}

	/// <summary>
	/// Extracts:
	/// 1) CenterTab: High-resolution (~1:1 to 1.4x) central focus around detected minimap icons / player center
	///    (preserves razor-thin 1px newly revealed Tab walls at spawn!)
	/// 2) WideTab: Broad central Tab region for largely explored maps
	/// 3) Corner: Top-right Corner Minimap (strictly blue-steel wireframe, immune to white/gold quest tracker text!)
	/// </summary>
	public static ExtractedFrameBundle ExtractAll(
		byte[] bgra,
		int frameW,
		int frameH,
		IReadOnlyList<PixelRect>? exclusionRects = null)
	{
		// Pixel-exact PoE2 top-right Corner Minimap square (empirically calibrated to 1px on 2560x1440 live capture!):
		// Size = 25.4% of frameH, right margin = 0.4% of frameW, top margin = 0.7% of frameH, player exact center = (50%, 50%)!
		int cornerSize = Math.Clamp((int)MathF.Round(frameH * 0.254f), 140, Math.Min(frameW / 3, frameH / 2));
		int cornerRightMargin = Math.Max(4, (int)MathF.Round(frameW * 0.004f));
		int cornerTopMargin = Math.Max(4, (int)MathF.Round(frameH * 0.007f));
		PixelRect cornerRoi = ClampRect(
			new PixelRect(frameW - cornerRightMargin - cornerSize, cornerTopMargin, cornerSize, cornerSize),
			frameW, frameH);
		var cornerIcons = DetectMinimapIcons(bgra, frameW, frameH, cornerRoi, exclusionRects, isCorner: true);
		var corner = ExtractRegion(bgra, frameW, frameH, cornerRoi, MapCaptureSource.CornerMinimap, targetMaxDim: 280, exclusionRects, cornerIcons);

		bool tabZoneHeaderVisible = HasTabOnlyZoneHeaderText(bgra, frameW, frameH, cornerRoi);
		bool cornerExclusive = !tabZoneHeaderVisible && IsCornerMinimapClearlyActive(corner);

		// Wide Tab ROI: when Corner Minimap is NOT active (Tab overlay is open, which hides Corner in PoE2!),
		// expand to 96% width (white/gold quest text is already rejected by blue-steel ridge filter!) so explored
		// right-side dungeon corridors are NEVER chopped off! When Corner IS visible, stop at 80% to avoid leaking Corner lines into Tab.
		bool cornerActive = !tabZoneHeaderVisible && corner.ActiveEdgePixels >= 35 && corner.ConnectedComponentCount >= 1;
		PixelRect wideTabRoi = cornerActive
			? ClampRect(new PixelRect((int)(frameW * 0.12), (int)(frameH * 0.10), (int)(frameW * 0.68), (int)(frameH * 0.68)), frameW, frameH)
			: ClampRect(new PixelRect((int)(frameW * 0.05), (int)(frameH * 0.01), (int)(frameW * 0.89), (int)(frameH * 0.78)), frameW, frameH);

		// Skip expensive Tab extraction completely when Corner Minimap is cleanly active & exclusive!
		if (cornerExclusive)
		{
			var emptyCenter = Empty(MapCaptureSource.TabOverlay, wideTabRoi, frameW, frameH);
			return new ExtractedFrameBundle
			{
				CenterTab = emptyCenter,
				WideTab = emptyCenter,
				Corner = corner,
				CornerMinimapExclusive = true,
			};
		}

		// Detect crisp compact minimap icons inside the Tab area at full 1:1 resolution!
		var tabIcons = DetectMinimapIcons(bgra, frameW, frameH, wideTabRoi, exclusionRects, isCorner: false);

		// Build high-res focused CenterTab ROI: centered on real icon cluster near screen center if present, otherwise screen center!
		int focusCx = frameW / 2;
		int focusCy = (int)(frameH * 0.48);
		if (tabIcons.Count > 0)
		{
			var centralIcons = tabIcons
				.Where(ic => MathF.Abs(ic.ScreenX - frameW * 0.5f) < frameW * 0.24f &&
				             MathF.Abs(ic.ScreenY - frameH * 0.49f) < frameH * 0.24f)
				.ToList();
			if (centralIcons.Count > 0)
			{
				focusCx = (int)MathF.Round(centralIcons.Average(i => i.ScreenX));
				focusCy = (int)MathF.Round(centralIcons.Average(i => i.ScreenY));
			}
		}

		int focusW = Math.Clamp((int)(frameH * 0.54), 320, (int)(frameW * 0.52));
		int focusH = Math.Clamp((int)(frameH * 0.44), 260, (int)(frameH * 0.52));
		PixelRect centerTabRoi = ClampRect(
			new PixelRect(focusCx - focusW / 2, focusCy - focusH / 2, focusW, focusH),
			frameW, frameH);

		var centerTab = ExtractRegion(bgra, frameW, frameH, centerTabRoi, MapCaptureSource.TabOverlay, targetMaxDim: 480, exclusionRects, tabIcons);
		var wideTab = ExtractRegion(bgra, frameW, frameH, wideTabRoi, MapCaptureSource.TabOverlay, targetMaxDim: 440, exclusionRects, tabIcons);

		return new ExtractedFrameBundle
		{
			CenterTab = centerTab,
			WideTab = wideTab,
			Corner = corner,
			CornerMinimapExclusive = false,
		};
	}

	/// <summary>
	/// Detects compact PoE2 minimap icons at full 1:1 resolution:
	/// - Orange area doorway (Entrance): saturated orange-red archway (R>180, G in 55..160, B<65, R-B>120)
	/// - Cyan checkpoint obelisk (Checkpoint): bright crisp cyan-blue compact pillar (B>150, G>125, R<135, B-R>45)
	/// - Waypoint circle (Waypoint): compact bright pale-blue/white circular symbol (B>155, G>148, R>120, B-R in 10..55)
	/// Rejects large 3D ground waypoint circles / 3D checkpoint beams by strict pixel area & bounding-box size caps!
	/// </summary>
	private static List<DetectedMinimapIcon> DetectMinimapIcons(
		byte[] bgra, int frameW, int frameH, PixelRect roi, IReadOnlyList<PixelRect>? exclusionRects, bool isCorner = false)
	{
		var icons = new List<DetectedMinimapIcon>();
		if (roi.Width < 32 || roi.Height < 32) return icons;

		float scaleFactor = frameH / 1080f;
		float areaScale = scaleFactor * scaleFactor;

		// Max bounding box for a PoE2 minimap icon at 1080p is ~24x28 px (3D world waypoints are 180x180+ px!)
		int maxIconDim = Math.Max(18, (int)MathF.Round(30f * scaleFactor));
		int minDoorPx = Math.Max(12, (int)(22 * areaScale));
		int maxDoorPx = Math.Max(80, (int)(260 * areaScale));
		int minCpPx = Math.Max(8, (int)(14 * areaScale));
		int maxCpPx = Math.Max(60, (int)(180 * areaScale));
		int minWpPx = Math.Max(12, (int)(20 * areaScale));
		int maxWpPx = Math.Max(70, (int)(220 * areaScale));

		int minCpDimW = Math.Max(3, (int)MathF.Round(4f * scaleFactor));
		int minCpDimH = Math.Max(4, (int)MathF.Round(5f * scaleFactor));

		// 1. Orange Area Entrance Doorway (highest SNR icon in PoE2, RGB ~ (211, 97, 38)!)
		CollectCompactBlobs(bgra, frameW, frameH, roi, exclusionRects, DetectedIconKind.Entrance,
			static (r, g, b) => r >= 182 && g >= 55 && g <= 152 && b <= 62 && (r - b) >= 125,
			minDoorPx, maxDoorPx, maxIconDim, minCpDimW, minCpDimH, icons);

		// 2. Cyan Checkpoint Obelisk / Bright-Blue Waypoint (hollow icons with vivid peak B>=205; must NOT sit inside huge 3D blue glow!)
		CollectCompactBlobs(bgra, frameW, frameH, roi, exclusionRects, DetectedIconKind.Checkpoint,
			static (r, g, b) => b >= 158 && g >= 126 && r <= 155 && (b - r) >= 44 && (g - r) >= 18,
			minCpPx, maxCpPx, maxIconDim, minCpDimW, minCpDimH, icons);

		// 3. Pale Blue-White Waypoint Ring (compact bright periwinkle-white icon near center or near other icons)
		CollectCompactBlobs(bgra, frameW, frameH, roi, exclusionRects, DetectedIconKind.Waypoint,
			static (r, g, b) => b >= 162 && g >= 152 && r >= 128 && (b - r) >= 12 && (b - r) <= 55,
			minWpPx, maxWpPx, maxIconDim, minCpDimW, minCpDimH, icons);

		// Reject vertical stacks of >=3 blue/cyan blobs (classic PoE2 3D glowing checkpoint pillar/runes on the ground!)
		// AND inside Corner Minimap, exclude the player's own tiny orange 'X' cross at dead-center (50%, 50%) from Entrance detection!
		float cornerCenterX = roi.X + roi.Width * 0.50f;
		float cornerCenterY = roi.Y + roi.Height * 0.50f;
		float playerCrossExclRad = 14f * scaleFactor;
		var filteredIcons = new List<DetectedMinimapIcon>(icons.Count);
		foreach (var ic in icons)
		{
			if (!isCorner && ic.ScreenX >= frameW * 0.78f && ic.ScreenY <= frameH * 0.28f)
			{
				continue; // Top-right PoE2 zone info header (e.g. "【Lv.2 • 傳送點】")
			}
			if (isCorner && ic.Kind == DetectedIconKind.Entrance &&
			    MathF.Abs(ic.ScreenX - cornerCenterX) <= playerCrossExclRad &&
			    MathF.Abs(ic.ScreenY - cornerCenterY) <= playerCrossExclRad)
			{
				continue;
			}
			if (ic.Kind == DetectedIconKind.Waypoint)
			{
				// PoE2 zones have at most 1 Waypoint; >=2 pale-blue blobs aligned horizontally are 3D Chinese nameplate letters!
				int horizontalPeers = icons.Count(other =>
					other.Kind == DetectedIconKind.Waypoint &&
					MathF.Abs(other.ScreenY - ic.ScreenY) <= 16f * scaleFactor &&
					MathF.Abs(other.ScreenX - ic.ScreenX) <= 160f * scaleFactor);
				if (horizontalPeers >= 2) continue;
			}
			if (ic.Kind != DetectedIconKind.Entrance)
			{
				int verticalPeers = icons.Count(other =>
					other.Kind != DetectedIconKind.Entrance &&
					MathF.Abs(other.ScreenX - ic.ScreenX) <= 22f * scaleFactor &&
					MathF.Abs(other.ScreenY - ic.ScreenY) <= 130f * scaleFactor);
				if (verticalPeers >= 3) continue;
			}
			filteredIcons.Add(ic);
		}
		icons = filteredIcons;

		// Deduplicate overlapping detections of different kinds within 10px (prefer Entrance > Checkpoint > Waypoint)
		var dedup = new List<DetectedMinimapIcon>();
		foreach (var ic in icons.OrderBy(i => (int)i.Kind))
		{
			bool dup = dedup.Any(other =>
			{
				float dx = ic.ScreenX - other.ScreenX;
				float dy = ic.ScreenY - other.ScreenY;
				return dx * dx + dy * dy < 100f;
			});
			if (!dup) dedup.Add(ic);
		}

		// Cap total icons keeping those closest to orange entrances / screen center
		if (dedup.Count > 10)
		{
			float cx = roi.X + roi.Width * 0.5f;
			float cy = roi.Y + roi.Height * 0.5f;
			dedup = dedup
				.OrderBy(i => i.Kind == DetectedIconKind.Entrance ? 0 : 1)
				.ThenBy(i => (i.ScreenX - cx) * (i.ScreenX - cx) + (i.ScreenY - cy) * (i.ScreenY - cy))
				.Take(10)
				.ToList();
		}
		return dedup;
	}

	private static void CollectCompactBlobs(
		byte[] bgra, int frameW, int frameH, PixelRect roi,
		IReadOnlyList<PixelRect>? exclusionRects,
		DetectedIconKind kind,
		Func<int, int, int, bool> pred,
		int minPx, int maxPx, int maxDim, int minHollowW, int minHollowH,
		List<DetectedMinimapIcon> output)
	{
		int cw = roi.Width, ch = roi.Height;
		byte[] vis = new byte[cw * ch];
		var q = new Queue<int>(64);

		for (int ly = 0; ly < ch; ly++)
		{
			int sy = roi.Y + ly;
			int lRow = ly * cw;
			int fRow = sy * frameW;
			for (int lx = 0; lx < cw; lx++)
			{
				int li = lRow + lx;
				if (vis[li] != 0) continue;
				int sx = roi.X + lx;
				if (exclusionRects != null && IsExcluded(sx, sy, exclusionRects)) continue;
				int p = (fRow + sx) * 4;
				if (!pred(bgra[p + 2], bgra[p + 1], bgra[p])) continue;

				vis[li] = 1;
				q.Clear();
				q.Enqueue(li);

				int cnt = 0;
				double sumX = 0, sumY = 0;
				int minX = sx, maxX = sx, minY = sy, maxY = sy;
				int peakB = 0, brightCyanPx = 0;
				bool overflow = false;

				while (q.Count > 0)
				{
					int cur = q.Dequeue();
					int clx = cur % cw;
					int cly = cur / cw;
					int csx = roi.X + clx;
					int csy = roi.Y + cly;
					int cp = (csy * frameW + csx) * 4;
					int cb = bgra[cp], cr = bgra[cp + 2];
					if (cb > peakB) peakB = cb;
					if (cb >= 195 && (cb - cr) >= 46) brightCyanPx++;
					cnt++;
					sumX += csx;
					sumY += csy;
					if (csx < minX) minX = csx;
					if (csx > maxX) maxX = csx;
					if (csy < minY) minY = csy;
					if (csy > maxY) maxY = csy;

					if (cnt > maxPx * 2 || (maxX - minX) > maxDim * 2 || (maxY - minY) > maxDim * 2)
					{
						overflow = true;
						// Continue flooding up to a small cap just to mark this 3D blob visited
						if (cnt > maxPx * 4) break;
					}

					for (int dy = -1; dy <= 1; dy++)
					{
						int nly = cly + dy;
						if ((uint)nly >= (uint)ch) continue;
						int nRow = nly * cw;
						int nfRow = (roi.Y + nly) * frameW;
						for (int dx = -1; dx <= 1; dx++)
						{
							if (dx == 0 && dy == 0) continue;
							int nlx = clx + dx;
							if ((uint)nlx >= (uint)cw) continue;
							int nli = nRow + nlx;
							if (vis[nli] != 0) continue;
							int nsx = roi.X + nlx;
							int np = (nfRow + nsx) * 4;
							if (pred(bgra[np + 2], bgra[np + 1], bgra[np]))
							{
								vis[nli] = 1;
								q.Enqueue(nli);
							}
						}
					}
				}

				if (overflow || cnt < minPx || cnt > maxPx) continue;
				int bw = maxX - minX + 1;
				int bh = maxY - minY + 1;
				if (bw > maxDim || bh > maxDim) continue;

				// Reject thin horizontal text lines or elongated 3D highlights: minimap icons are compact (aspect 0.45..2.3, fill >= 0.22)
				float aspect = (float)bw / Math.Max(1, bh);
				float fill = (float)cnt / Math.Max(1, bw * bh);
				if (aspect < 0.42f || aspect > 2.35f || fill < 0.22f) continue;

				// Reject thin 1-2px minimap wall lines masquerading as icons:
				// - Entrance & Checkpoint are solid filled icons (must survive 3x3 morphological core check).
				// - Waypoint is a hollow circular ring (must be compact & roughly square: 6..22px wide/tall, aspect 0.65..1.55).
				if (kind == DetectedIconKind.Waypoint)
				{
					if (bw < 6 || bh < 6 || aspect < 0.62f || aspect > 1.60f) continue;
				}
				else
				{
					int solidCorePixels = 0;
					for (int ey = minY + 1; ey <= maxY - 1; ey++)
					{
						int fRow0 = (ey - 1) * frameW;
						int fRow1 = ey * frameW;
						int fRow2 = (ey + 1) * frameW;
						for (int ex = minX + 1; ex <= maxX - 1; ex++)
						{
							int pC = (fRow1 + ex) * 4;
							if (!pred(bgra[pC + 2], bgra[pC + 1], bgra[pC])) continue;
							int pL = (fRow1 + ex - 1) * 4, pR = (fRow1 + ex + 1) * 4;
							int pU = (fRow0 + ex) * 4, pD = (fRow2 + ex) * 4;
							if (pred(bgra[pL + 2], bgra[pL + 1], bgra[pL]) &&
							    pred(bgra[pR + 2], bgra[pR + 1], bgra[pR]) &&
							    pred(bgra[pU + 2], bgra[pU + 1], bgra[pU]) &&
							    pred(bgra[pD + 2], bgra[pD + 1], bgra[pD]))
							{
								solidCorePixels++;
							}
						}
					}
					int minCore = kind == DetectedIconKind.Entrance ? 4 : 2;
					bool vividHollowBlueIcon = kind == DetectedIconKind.Checkpoint &&
					                           peakB >= 215 && brightCyanPx >= 5 && bw >= minHollowW && bh >= minHollowH;
					if (solidCorePixels < minCore && !vividHollowBlueIcon) continue;
				}

				// For blue/cyan icons (Checkpoint / Waypoint), verify local ring 14px outside isn't a huge bright-blue 3D waypoint pad!
				float cx = (float)(sumX / cnt);
				float cy = (float)(sumY / cnt);
				if (kind != DetectedIconKind.Entrance && IsInsideLargeBlue3DGlow(bgra, frameW, frameH, (int)cx, (int)cy, maxDim))
				{
					continue;
				}

				output.Add(new DetectedMinimapIcon(kind, cx, cy, cnt));
			}
		}
	}

	private static bool IsInsideLargeBlue3DGlow(byte[] bgra, int w, int h, int cx, int cy, int rad)
	{
		int r = Math.Max(16, rad);
		int blueRingSamples = 0;
		int totalSamples = 0;
		for (int a = 0; a < 12; a++)
		{
			double ang = a * Math.PI / 6.0;
			int sx = cx + (int)MathF.Round(MathF.Cos((float)ang) * r);
			int sy = cy + (int)MathF.Round(MathF.Sin((float)ang) * r);
			if ((uint)sx >= (uint)w || (uint)sy >= (uint)h) continue;
			totalSamples++;
			int p = (sy * w + sx) * 4;
			int b = bgra[p], g = bgra[p + 1], red = bgra[p + 2];
			if (b > 115 && (b - red) > 40) blueRingSamples++;
		}
		return totalSamples > 0 && blueRingSamples >= totalSamples / 2;
	}

	private static ExtractedWireframe ExtractRegion(
		byte[] bgra,
		int frameW,
		int frameH,
		PixelRect roi,
		MapCaptureSource source,
		int targetMaxDim,
		IReadOnlyList<PixelRect>? exclusionRects,
		List<DetectedMinimapIcon> roiIcons)
	{
		if (roi.Width < 32 || roi.Height < 32)
		{
			return Empty(source, roi, frameW, frameH);
		}

		int maxRoiDim = Math.Max(roi.Width, roi.Height);
		float step = maxRoiDim > targetMaxDim ? (float)maxRoiDim / targetMaxDim : 1f;
		int w = Math.Max(16, (int)MathF.Floor(roi.Width / step));
		int h = Math.Max(16, (int)MathF.Floor(roi.Height / step));
		int total = w * h;

		float[] chR = new float[total];
		float[] chG = new float[total];
		float[] chB = new float[total];
		float[] chL = new float[total];
		float[] chCool = new float[total];
		byte[] excluded = new byte[total];

		bool boxSample = step >= 1.45f;
		for (int y = 0; y < h; y++)
		{
			int sy0 = roi.Y + (int)(y * step);
			int sy1 = boxSample ? Math.Min(frameH - 1, sy0 + 1) : sy0;
			int row = y * w;

			for (int x = 0; x < w; x++)
			{
				int sx0 = roi.X + (int)(x * step);
				int idx = row + x;

				if (exclusionRects != null && IsExcluded(sx0, sy0, exclusionRects))
				{
					excluded[idx] = 1;
					continue;
				}

				float r, g, b;
				if (boxSample)
				{
					int sx1 = Math.Min(frameW - 1, sx0 + 1);
					int p00 = (sy0 * frameW + sx0) * 4;
					int p10 = (sy0 * frameW + sx1) * 4;
					int p01 = (sy1 * frameW + sx0) * 4;
					int p11 = (sy1 * frameW + sx1) * 4;
					// Pick the pixel with strongest cool-blue peak in 2x2 cell so razor-thin 1px Tab lines survive downsampling!
					int bestP = p00;
					int bestV = bgra[p00] * 2 - bgra[p00 + 2];
					int v10 = bgra[p10] * 2 - bgra[p10 + 2]; if (v10 > bestV) { bestV = v10; bestP = p10; }
					int v01 = bgra[p01] * 2 - bgra[p01 + 2]; if (v01 > bestV) { bestV = v01; bestP = p01; }
					int v11 = bgra[p11] * 2 - bgra[p11 + 2]; if (v11 > bestV) { bestP = p11; }
					b = bgra[bestP];
					g = bgra[bestP + 1];
					r = bgra[bestP + 2];
				}
				else
				{
					int p = (sy0 * frameW + sx0) * 4;
					b = bgra[p];
					g = bgra[p + 1];
					r = bgra[p + 2];
				}

				chR[idx] = r;
				chG[idx] = g;
				chB[idx] = b;
				chL[idx] = 0.299f * r + 0.587f * g + 0.114f * b;
				chCool[idx] = b - 0.65f * r - 0.20f * g;
			}
		}

		// Local 9x9 background via integral image to separate thin 1-2px minimap walls from 3D terrain & blue 3D glows!
		int bgRad = 4;
		float[] bgL = BoxMean(chL, w, h, bgRad);
		float[] bgR = BoxMean(chR, w, h, bgRad);
		float[] bgB = BoxMean(chB, w, h, bgRad);
		float[] bgCool = BoxMean(chCool, w, h, bgRad);

		float[] ridge = new float[total];
		byte[] ridgeKind = new byte[total];
		float maxRidge = 0f;
		int borderPad = 3;
		for (int y = borderPad; y < h - borderPad; y++)
		{
			int row = y * w;
			for (int x = borderPad; x < w - borderPad; x++)
			{
				int idx = row + x;
				if (excluded[idx] != 0) continue;
				if (source == MapCaptureSource.CornerMinimap && y < (int)(h * 0.04)) continue;

				float r = chR[idx], g = chG[idx], b = chB[idx];
				float l = chL[idx];
				float hpL = l - bgL[idx];
				float hpB = b - bgB[idx];
				float hpCool = chCool[idx] - bgCool[idx];
				float bMinusR = b - r;
				float bMinusG = b - g;
				float bgBMinusR = bgB[idx] - bgR[idx];

				// 1. Suppress bright solid UI / 3D bright blue waypoint ground pads & blue light beams!
				if (bgL[idx] > 195f) continue;
				if (bgB[idx] > 98f && bgBMinusR > 38f) continue;

				// 2. Reject warm/neutral text (Chinese quest tracker text is pure white/gold/orange with B-R <= 6!)
				if (r > b + 6f) continue;

				// 3. Real PoE2 minimap border signature (empirically calibrated from real PoE2 screenshots!):
				//    (a) Pale steel-blue / dimmed fog-revealed blue-gray thin wall line (kind=1): B > G >= R, B - R in [6..78], crisp positive local ridge!
				//    (b) Crisp vivid cyan river/water shoreline (kind=2): R<=95, G in [115..160], B in [145..208], sharp ridge!
				float score = 0f;
				byte kind = 0;
				if (b >= 68f && bMinusR >= 9f && bMinusR <= 78f && bMinusG >= 4f && hpB >= 10f && hpL >= 8f)
				{
					// Favor subtle steel-blue map lines (B-R ~ 12..52) over harsh neon blue 3D lighting
					float hueFit = bMinusR <= 52f ? 1.0f : 0.72f;
					score = (hpB * 0.65f + MathF.Max(0f, hpCool) * 0.90f + MathF.Min(32f, bMinusR) * 0.45f) * hueFit;
					kind = 1;
				}
				else if (b >= 145f && b <= 208f && g >= 115f && g <= 160f && r <= 95f &&
				         bMinusR > 78f && bMinusR <= 182f && bMinusG >= 18f && bMinusG <= 68f && hpB >= 22f && hpL >= 16f)
				{
					score = (hpB * 0.55f + MathF.Max(0f, hpCool) * 0.62f + 14f) * 0.85f;
					kind = 2;
				}

				if (score <= 13f) continue;
				ridge[idx] = score;
				ridgeKind[idx] = kind;
				if (score > maxRidge) maxRidge = score;
			}
		}

		if (maxRidge < 15f)
		{
			bool goldOnly = source == MapCaptureSource.CornerMinimap;
			var customFallback = TryExtractCustomColorThinLines(bgra, frameW, frameH, roi, step, w, h, excluded, source, roiIcons, goldOnly);
			if (customFallback != null) return customFallback;
			return Empty(source, roi, frameW, frameH, roiIcons);
		}

		float adaptiveThresh = Math.Clamp(maxRidge * 0.22f, 13f, 36f);
		float[] gx = new float[total];
		float[] gy = new float[total];
		float[] gradMag = new float[total];
		byte[] binary = new byte[total];

		for (int y = 2; y < h - 2; y++)
		{
			int row = y * w;
			for (int x = 2; x < w - 2; x++)
			{
				int idx = row + x;
				if (ridge[idx] < adaptiveThresh) continue;

				float c = ridge[idx];
				bool peakH = c >= ridge[idx - 1] && c >= ridge[idx + 1] && (c > ridge[idx - 2] + 2.5f || c > ridge[idx + 2] + 2.5f);
				bool peakV = c >= ridge[idx - w] && c >= ridge[idx + w] && (c > ridge[idx - 2 * w] + 2.5f || c > ridge[idx + 2 * w] + 2.5f);
				bool peakD1 = c >= ridge[idx - w - 1] && c >= ridge[idx + w + 1];
				bool peakD2 = c >= ridge[idx - w + 1] && c >= ridge[idx + w - 1];
				if (!(peakH || peakV || peakD1 || peakD2)) continue;

				float sX =
					-chB[idx - w - 1] + chB[idx - w + 1]
					- 2f * chB[idx - 1] + 2f * chB[idx + 1]
					- chB[idx + w - 1] + chB[idx + w + 1];
				float sY =
					-chB[idx - w - 1] - 2f * chB[idx - w] - chB[idx - w + 1]
					+ chB[idx + w - 1] + 2f * chB[idx + w] + chB[idx + w + 1];

				gx[idx] = sX;
				gy[idx] = sY;
				gradMag[idx] = MathF.Sqrt(sX * sX + sY * sY);
				binary[idx] = 1;
			}
		}

		int minComponentPixels = source == MapCaptureSource.CornerMinimap ? 7 : 8;
		int[] visited = new int[total];
		var queue = new Queue<int>(256);
		var compPixels = new List<int>(256);

		float[] finalEdge = new float[total];
		byte[] finalKind = new byte[total];
		float[] finalU = new float[total];
		float[] finalV = new float[total];

		int activeCount = 0;
		int keptComponents = 0;
		double sumX = 0, sumY = 0, sumW = 0;

		for (int i = 0; i < total; i++)
		{
			if (binary[i] == 0 || visited[i] != 0) continue;

			compPixels.Clear();
			queue.Clear();
			queue.Enqueue(i);
			visited[i] = 1;

			int minCx = w, maxCx = 0, minCy = h, maxCy = 0;
			while (queue.Count > 0)
			{
				int cur = queue.Dequeue();
				compPixels.Add(cur);
				int cx = cur % w;
				int cy = cur / w;
				if (cx < minCx) minCx = cx;
				if (cx > maxCx) maxCx = cx;
				if (cy < minCy) minCy = cy;
				if (cy > maxCy) maxCy = cy;

				for (int dy = -2; dy <= 2; dy++)
				{
					int ny = cy + dy;
					if ((uint)ny >= (uint)h) continue;
					int nrow = ny * w;
					for (int dx = -2; dx <= 2; dx++)
					{
						if (dx == 0 && dy == 0) continue;
						int nx = cx + dx;
						if ((uint)nx >= (uint)w) continue;
						int nIdx = nrow + nx;
						if (binary[nIdx] != 0 && visited[nIdx] == 0)
						{
							visited[nIdx] = 1;
							queue.Enqueue(nIdx);
						}
					}
				}
			}

			int bw = maxCx - minCx + 1;
			int bh = maxCy - minCy + 1;
			int span = Math.Max(bw, bh);
			if (compPixels.Count < minComponentPixels || span < 6) continue;

			// Reject horizontal text-line rows (e.g. Chinese UI strings: very wide and short with dense strokes!)
			int bboxArea = Math.Max(1, bw * bh);
			float fill = (float)compPixels.Count / bboxArea;
			if (bh <= 18 && bw >= bh * 3 && fill > 0.16f) continue;
			if (compPixels.Count > 110 && fill > 0.48f) continue;

			keptComponents++;
			foreach (int p in compPixels)
			{
				float strength = Math.Clamp(ridge[p] / Math.Max(26f, maxRidge * 0.65f), 0.35f, 1.0f);
				finalEdge[p] = strength;
				finalKind[p] = ridgeKind[p] != 0 ? ridgeKind[p] : (byte)1;

				ComputeLocalTangent(binary, w, h, p % w, p / w, gx[p], gy[p], gradMag[p], out float u, out float v);
				finalU[p] = u * strength;
				finalV[p] = v * strength;

				activeCount++;
				sumX += (p % w) * strength;
				sumY += (p / w) * strength;
				sumW += strength;
			}
		}

		// Filter icons to those inside this ROI; reject orange 3D campfires/torches that have zero minimap walls nearby!
		var insideIcons = roiIcons
			.Where(ic => ic.ScreenX >= roi.X && ic.ScreenX < roi.Right && ic.ScreenY >= roi.Y && ic.ScreenY < roi.Bottom)
			.ToList();

		if (activeCount >= 40 && insideIcons.Any(i => i.Kind == DetectedIconKind.Entrance))
		{
			float wallCheckRadCells = (36f * (frameH / 1080f)) / MathF.Max(0.5f, step);
			int rCell = Math.Max(4, (int)MathF.Ceiling(wallCheckRadCells));
			float rCellSq = wallCheckRadCells * wallCheckRadCells;
			insideIcons = insideIcons.Where(ic =>
			{
				if (ic.Kind != DetectedIconKind.Entrance) return true;
				float lx = (ic.ScreenX - roi.X) / step;
				float ly = (ic.ScreenY - roi.Y) / step;
				int x0 = Math.Max(0, (int)lx - rCell), x1 = Math.Min(w - 1, (int)lx + rCell);
				int y0 = Math.Max(0, (int)ly - rCell), y1 = Math.Min(h - 1, (int)ly + rCell);
				int nearWalls = 0;
				for (int yy = y0; yy <= y1; yy++)
				{
					float dy = yy - ly;
					int row = yy * w;
					for (int xx = x0; xx <= x1; xx++)
					{
						if (finalEdge[row + xx] <= 0f) continue;
						float dx = xx - lx;
						if (dx * dx + dy * dy <= rCellSq)
						{
							nearWalls++;
							if (nearWalls >= 2) return true;
						}
					}
				}
				return false;
			}).ToList();
		}

		int customTriggerCap = source == MapCaptureSource.TabOverlay ? 460 : 140;
		if (activeCount < customTriggerCap)
		{
			bool goldOnly = source == MapCaptureSource.CornerMinimap;
			var customFallback = TryExtractCustomColorThinLines(bgra, frameW, frameH, roi, step, w, h, excluded, source, insideIcons, goldOnly);
			int minOverride = goldOnly ? Math.Max((int)(activeCount * 1.50f) + 70, 110) : Math.Max((int)(activeCount * 1.40f) + 80, 140);
			if (customFallback != null && customFallback.ActiveEdgePixels > minOverride)
			{
				return customFallback;
			}
		}

		if (activeCount < 20 && insideIcons.Count < 2)
		{
			return Empty(source, roi, frameW, frameH, insideIcons);
		}

		float centroidX = sumW > 1e-6 ? (float)(sumX / sumW) : w * 0.5f;
		float centroidY = sumW > 1e-6 ? (float)(sumY / sumW) : h * 0.5f;
		float quality = Math.Clamp(activeCount / (source == MapCaptureSource.TabOverlay ? 400f : 140f), 0f, 1.5f);

		return new ExtractedWireframe
		{
			Source = source,
			Roi = roi,
			Width = w,
			Height = h,
			SourcePixelsPerCell = step,
			GameFrameWidth = frameW,
			GameFrameHeight = frameH,
			Edge = finalEdge,
			EdgeKind = finalKind,
			OrientU = finalU,
			OrientV = finalV,
			ActiveEdgePixels = activeCount,
			ConnectedComponentCount = keptComponents,
			CentroidX = centroidX,
			CentroidY = centroidY,
			QualityScore = quality,
			Icons = insideIcons,
		};
	}

	/// <summary>
	/// Adaptive color-agnostic thin-line extractor for custom-colored or gold/olive-yellow/white/green revealed map outlines
	/// (empirically calibrated against live PoE2 gold-border map-reveal screenshots!).
	/// Requires razor-sharp 1-2px raw brightness cross-section drops on BOTH sides + low-fill connected curves.
	/// </summary>
	private static ExtractedWireframe? TryExtractCustomColorThinLines(
		byte[] bgra, int frameW, int frameH, PixelRect roi, float step, int w, int h,
		byte[] excluded, MapCaptureSource source, List<DetectedMinimapIcon> roiIcons, bool goldOnly = false)
	{
		if (w < 16 || h < 16) return null;

		int total = w * h;
		float[] chR = new float[total];
		float[] chG = new float[total];
		float[] chB = new float[total];
		float[] chL = new float[total];
		float[] chMax = new float[total];
		float[] chYel = new float[total];

		bool boxSample3 = step >= 2.2f;
		bool boxSample2 = !boxSample3 && step >= 1.45f;
		int rightQuestCutSx = source == MapCaptureSource.TabOverlay ? (int)(frameW * 0.79f) : frameW;
		int bottomHudCutSy = source == MapCaptureSource.TabOverlay ? (int)(frameH * 0.80f) : frameH;

		for (int y = 0; y < h; y++)
		{
			int sy0 = roi.Y + (int)(y * step);
			int row = y * w;
			for (int x = 0; x < w; x++)
			{
				int sx0 = roi.X + (int)(x * step);
				int idx = row + x;
				if (excluded[idx] != 0 || sx0 >= rightQuestCutSx || sy0 >= bottomHudCutSy)
				{
					continue;
				}
				float r, g, b;
				if (boxSample3 || boxSample2)
				{
					int kMax = boxSample3 ? 2 : 1;
					int bestP = (sy0 * frameW + sx0) * 4;
					int bestV = -9999;
					for (int ky = 0; ky <= kMax; ky++)
					{
						int sy = Math.Min(frameH - 1, sy0 + ky);
						int fRow = sy * frameW;
						for (int kx = 0; kx <= kMax; kx++)
						{
							int sx = Math.Min(frameW - 1, sx0 + kx);
							int p = (fRow + sx) * 4;
							int bb = bgra[p], gg = bgra[p + 1], rr = bgra[p + 2];
							int maxC = Math.Max(bb, Math.Max(gg, rr));
							int minRG = Math.Min(rr, gg);
							int goldBoost = minRG + Math.Max(0, minRG - bb) * 3 - Math.Abs(rr - gg);
							int v = goldOnly ? goldBoost : Math.Max(maxC, goldBoost);
							if (v > bestV) { bestV = v; bestP = p; }
						}
					}
					b = bgra[bestP]; g = bgra[bestP + 1]; r = bgra[bestP + 2];
				}
				else
				{
					int p = (sy0 * frameW + sx0) * 4;
					b = bgra[p]; g = bgra[p + 1]; r = bgra[p + 2];
				}
				chR[idx] = r; chG[idx] = g; chB[idx] = b;
				chL[idx] = 0.299f * r + 0.587f * g + 0.114f * b;
				chMax[idx] = MathF.Max(r, MathF.Max(g, b));
				chYel[idx] = MathF.Min(r, g) - b;
			}
		}

		float[] bgR = BoxMean(chR, w, h, 4);
		float[] bgG = BoxMean(chG, w, h, 4);
		float[] bgB = BoxMean(chB, w, h, 4);
		float[] bgL = BoxMean(chL, w, h, 4);
		float[] bgYel = BoxMean(chYel, w, h, 4);

		// Quantize sharp positive color-contrast ridges into non-blue custom outline buckets
		// (default steel-blue & dim blue-gray are already handled cleanly by Pass 1!):
		// 0=White/Gray, 1=Green, 2=Cyan, 3=Purple/Magenta, 4=Gold/Olive-Yellow (live map-reveal outline!)
		float[] impulse = new float[total];
		byte[] bucket = new byte[total];
		int[] bucketCounts = new int[5];

		for (int y = 4; y < h - 4; y++)
		{
			if (source == MapCaptureSource.CornerMinimap && y < (int)(h * 0.04)) continue;
			int row = y * w;
			for (int x = 4; x < w - 4; x++)
			{
				int idx = row + x;
				if (excluded[idx] != 0 || bgL[idx] > 165f) continue;

				float r = chR[idx], g = chG[idx], b = chB[idx], l = chL[idx];
				float dr = r - bgR[idx], dg = g - bgG[idx], db = b - bgB[idx], dl = l - bgL[idx];
				float maxCh = chMax[idx];
				float minCh = MathF.Min(r, MathF.Min(g, b));
				float satSpan = maxCh - minCh;
				float yel = chYel[idx];
				float dy = yel - bgYel[idx];

				// Bucket 4: Gold / Olive-Yellow map outline (RGB ~ (93..135, 91..130, 52..85) over dark terrain!)
				if (r >= 82f && g >= 78f && MathF.Abs(r - g) <= 24f && yel >= 18f && dl >= 20f && dy >= 10f && bgL[idx] <= 145f)
				{
					impulse[idx] = dl * 0.65f + dy * 0.85f;
					bucket[idx] = 5; // bk=4 + 1
					bucketCounts[4]++;
					continue;
				}
				if (goldOnly) continue;

				float peakDelta = MathF.Max(dl, MathF.Max(dr, MathF.Max(dg, db)));
				if (maxCh < 115f || peakDelta < 26f) continue;

				byte bk;
				if (satSpan <= 18f)
				{
					if (l < 135f || dl < 26f) continue;
					bk = 0; // Neutral bright white/gray contour
				}
				else if (g >= r + 24f && g >= b + 18f) bk = 1; // Green
				else if (b >= r + 24f && g >= r + 20f && MathF.Abs(b - g) <= 32f) bk = 2; // Cyan
				else if (r >= g + 26f && b >= g + 26f) bk = 3; // Purple / Magenta
				else continue;

				impulse[idx] = peakDelta;
				bucket[idx] = (byte)(bk + 1);
				bucketCounts[bk]++;
			}
		}

		// Pick the single strongest color bucket that has enough candidate pixels to form a real map outline
		int bestBk = -1, bestBkCnt = goldOnly ? 85 : 100;
		for (int b = 0; b < 5; b++)
		{
			if (bucketCounts[b] > bestBkCnt) { bestBkCnt = bucketCounts[b]; bestBk = b; }
		}
		if (bestBk < 0) return null;

		bool isGold = bestBk == 4;
		byte targetBk = (byte)(bestBk + 1);
		byte[] binary = new byte[total];
		float[] gx = new float[total];
		float[] gy = new float[total];
		float[] gradMag = new float[total];
		float maxImp = 0f;
		float[] rawRef = isGold ? chL : chMax;
		float minDrop = isGold ? 20f : 26f;
		float minImp = isGold ? 24f : 26f;

		for (int y = 4; y < h - 4; y++)
		{
			int row = y * w;
			for (int x = 4; x < w - 4; x++)
			{
				int idx = row + x;
				if (bucket[idx] != targetBk) continue;
				float c = impulse[idx];
				if (c < minImp) continue;
				float m = rawRef[idx];
				// Strict 1-2px thin-line cross-section check on RAW brightness:
				// peak must drop cleanly on BOTH sides within 2-3px (100% rejects puddle/cliff step edges & 3D noise!)
				bool thinH = c >= impulse[idx - 1] && c >= impulse[idx + 1] &&
				             m > MathF.Min(rawRef[idx - 2], rawRef[idx - 3]) + minDrop &&
				             m > MathF.Min(rawRef[idx + 2], rawRef[idx + 3]) + minDrop;
				bool thinV = c >= impulse[idx - w] && c >= impulse[idx + w] &&
				             m > MathF.Min(rawRef[idx - 2 * w], rawRef[idx - 3 * w]) + minDrop &&
				             m > MathF.Min(rawRef[idx + 2 * w], rawRef[idx + 3 * w]) + minDrop;
				bool thinD1 = c >= impulse[idx - w - 1] && c >= impulse[idx + w + 1] &&
				              m > MathF.Min(rawRef[idx - 2 * w - 2], rawRef[idx - 3 * w - 3]) + minDrop &&
				              m > MathF.Min(rawRef[idx + 2 * w + 2], rawRef[idx + 3 * w + 3]) + minDrop;
				bool thinD2 = c >= impulse[idx - w + 1] && c >= impulse[idx + w - 1] &&
				              m > MathF.Min(rawRef[idx - 2 * w + 2], rawRef[idx - 3 * w + 3]) + minDrop &&
				              m > MathF.Min(rawRef[idx + 2 * w - 2], rawRef[idx + 3 * w - 3]) + minDrop;
				if (!(thinH || thinV || thinD1 || thinD2)) continue;

				binary[idx] = 1;
				if (c > maxImp) maxImp = c;
				float sX = -chL[idx - w - 1] + chL[idx - w + 1] - 2f * chL[idx - 1] + 2f * chL[idx + 1] - chL[idx + w - 1] + chL[idx + w + 1];
				float sY = -chL[idx - w - 1] - 2f * chL[idx - w] - chL[idx - w + 1] + chL[idx + w - 1] + 2f * chL[idx + w] + chL[idx + w + 1];
				gx[idx] = sX; gy[idx] = sY; gradMag[idx] = MathF.Sqrt(sX * sX + sY * sY);
			}
		}

		if (maxImp < minImp) return null;

		int[] visited = new int[total];
		var queue = new Queue<int>(256);
		var compPixels = new List<int>(256);
		float[] finalEdge = new float[total];
		byte[] finalKind = new byte[total];
		float[] finalU = new float[total];
		float[] finalV = new float[total];
		int activeCount = 0, keptComponents = 0, maxSpan = 0;
		double sumX = 0, sumY = 0, sumW = 0;
		int minCompPx = isGold ? 14 : 22;
		int minCompSpan = isGold ? 12 : 20;
		float maxCompFill = isGold ? 0.25f : 0.22f;

		for (int i = 0; i < total; i++)
		{
			if (binary[i] == 0 || visited[i] != 0) continue;
			compPixels.Clear(); queue.Clear();
			queue.Enqueue(i); visited[i] = 1;
			int minCx = w, maxCx = 0, minCy = h, maxCy = 0;
			while (queue.Count > 0)
			{
				int cur = queue.Dequeue();
				compPixels.Add(cur);
				int cx = cur % w, cy = cur / w;
				if (cx < minCx) minCx = cx; if (cx > maxCx) maxCx = cx;
				if (cy < minCy) minCy = cy; if (cy > maxCy) maxCy = cy;
				for (int dy = -2; dy <= 2; dy++)
				{
					int ny = cy + dy; if ((uint)ny >= (uint)h) continue;
					int nrow = ny * w;
					for (int dx = -2; dx <= 2; dx++)
					{
						if (dx == 0 && dy == 0) continue;
						int nx = cx + dx; if ((uint)nx >= (uint)w) continue;
						int nIdx = nrow + nx;
						if (binary[nIdx] != 0 && visited[nIdx] == 0) { visited[nIdx] = 1; queue.Enqueue(nIdx); }
					}
				}
			}

			int bw = maxCx - minCx + 1, bh = maxCy - minCy + 1;
			int span = Math.Max(bw, bh);
			float fill = (float)compPixels.Count / Math.Max(1, bw * bh);
			if (compPixels.Count < minCompPx || span < minCompSpan) continue;
			if (bh <= 24 && bw >= bh * 2.2f && fill > 0.12f) continue;
			if (fill > maxCompFill) continue;

			keptComponents++;
			if (span > maxSpan) maxSpan = span;
			foreach (int p in compPixels)
			{
				float strength = Math.Clamp(impulse[p] / MathF.Max(32f, maxImp * 0.65f), 0.40f, 1.0f);
				finalEdge[p] = strength;
				finalKind[p] = 1;
				ComputeLocalTangent(binary, w, h, p % w, p / w, gx[p], gy[p], gradMag[p], out float u, out float v);
				finalU[p] = u * strength;
				finalV[p] = v * strength;
				activeCount++;
				sumX += (p % w) * strength;
				sumY += (p / w) * strength;
				sumW += strength;
			}
		}

		int minTotalPx = goldOnly ? 105 : 130;
		int minMaxSpan = goldOnly ? 22 : 34;
		if (activeCount < minTotalPx || keptComponents < 1 || maxSpan < minMaxSpan) return null;

		return new ExtractedWireframe
		{
			Source = source,
			Roi = roi,
			Width = w,
			Height = h,
			SourcePixelsPerCell = step,
			GameFrameWidth = frameW,
			GameFrameHeight = frameH,
			Edge = finalEdge,
			EdgeKind = finalKind,
			OrientU = finalU,
			OrientV = finalV,
			ActiveEdgePixels = activeCount,
			ConnectedComponentCount = keptComponents,
			CentroidX = sumW > 1e-6 ? (float)(sumX / sumW) : w * 0.5f,
			CentroidY = sumW > 1e-6 ? (float)(sumY / sumW) : h * 0.5f,
			QualityScore = Math.Clamp(activeCount / 360f, 0f, 1.5f),
			Icons = roiIcons,
		};
	}

	private static void ComputeLocalTangent(
		byte[] binary, int w, int h, int cx, int cy,
		float sobelGx, float sobelGy, float sobelMag,
		out float cos2, out float sin2)
	{
		float sxx = 0f, syy = 0f, sxy = 0f;
		int count = 0;
		for (int dy = -2; dy <= 2; dy++)
		{
			int ny = cy + dy;
			if ((uint)ny >= (uint)h) continue;
			int row = ny * w;
			for (int dx = -2; dx <= 2; dx++)
			{
				int nx = cx + dx;
				if ((uint)nx >= (uint)w) continue;
				if (binary[row + nx] != 0)
				{
					sxx += dx * dx;
					syy += dy * dy;
					sxy += dx * dy;
					count++;
				}
			}
		}

		if (count >= 3)
		{
			float diff = sxx - syy;
			float twoSxy = 2f * sxy;
			float r = MathF.Sqrt(diff * diff + twoSxy * twoSxy);
			if (r > 0.5f)
			{
				cos2 = diff / r;
				sin2 = twoSxy / r;
				return;
			}
		}

		if (sobelMag > 1e-3f)
		{
			float tx = -sobelGy / sobelMag;
			float ty = sobelGx / sobelMag;
			cos2 = tx * tx - ty * ty;
			sin2 = 2f * tx * ty;
			return;
		}

		cos2 = 0f;
		sin2 = 0f;
	}

	private static float[] BoxMean(float[] src, int w, int h, int rad)
	{
		int stride = w + 1;
		double[] sat = new double[(w + 1) * (h + 1)];
		for (int y = 0; y < h; y++)
		{
			double rowSum = 0;
			int sRow = y * w;
			int iRow = (y + 1) * stride;
			int pRow = y * stride;
			for (int x = 0; x < w; x++)
			{
				rowSum += src[sRow + x];
				sat[iRow + x + 1] = sat[pRow + x + 1] + rowSum;
			}
		}

		float[] dst = new float[w * h];
		for (int y = 0; y < h; y++)
		{
			int y0 = Math.Max(0, y - rad);
			int y1 = Math.Min(h - 1, y + rad);
			int r0 = y0 * stride;
			int r1 = (y1 + 1) * stride;
			int dRow = y * w;
			for (int x = 0; x < w; x++)
			{
				int x0 = Math.Max(0, x - rad);
				int x1 = Math.Min(w - 1, x + rad);
				double sum = sat[r1 + x1 + 1] - sat[r0 + x1 + 1] - sat[r1 + x0] + sat[r0 + x0];
				int area = (x1 - x0 + 1) * (y1 - y0 + 1);
				dst[dRow + x] = (float)(sum / area);
			}
		}
		return dst;
	}

	private static bool IsExcluded(int x, int y, IReadOnlyList<PixelRect> rects)
	{
		for (int i = 0; i < rects.Count; i++)
		{
			var r = rects[i];
			if (x >= r.X && x < r.Right && y >= r.Y && y < r.Bottom) return true;
		}
		return false;
	}

	private static PixelRect ClampRect(PixelRect r, int maxW, int maxH)
	{
		int x0 = Math.Clamp(r.X, 0, maxW);
		int y0 = Math.Clamp(r.Y, 0, maxH);
		int x1 = Math.Clamp(r.Right, x0, maxW);
		int y1 = Math.Clamp(r.Bottom, y0, maxH);
		return new PixelRect(x0, y0, x1 - x0, y1 - y0);
	}

	private static ExtractedWireframe Empty(MapCaptureSource source, PixelRect roi, int frameW, int frameH, List<DetectedMinimapIcon>? icons = null) => new()
	{
		Source = source,
		Roi = roi,
		Width = 0,
		Height = 0,
		SourcePixelsPerCell = 1f,
		GameFrameWidth = frameW,
		GameFrameHeight = frameH,
		Edge = Array.Empty<float>(),
		EdgeKind = Array.Empty<byte>(),
		OrientU = Array.Empty<float>(),
		OrientV = Array.Empty<float>(),
		ActiveEdgePixels = 0,
		ConnectedComponentCount = 0,
		CentroidX = 0,
		CentroidY = 0,
		QualityScore = 0,
		Icons = icons ?? new List<DetectedMinimapIcon>(),
	};
}
