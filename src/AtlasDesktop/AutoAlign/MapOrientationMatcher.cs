using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace AtlasDesktop.AutoAlign;

internal enum AlignMatchStatus
{
	NoMapDetected,
	Ambiguous,
	Tentative,
	Locked
}

internal readonly record struct OrientationCandidate(
	MapOrientation Orientation,
	float Score,
	float OrientedOverlap,
	float EdgeOverlap,
	float MatchedScale,
	float PlayerGridX,
	float PlayerGridY,
	bool CenterWalkable,
	bool NearEntrance);

internal sealed class AlignmentResult
{
	public required AlignMatchStatus Status { get; init; }
	public required MapCaptureSource DetectedSource { get; init; }
	public required OrientationCandidate Best { get; init; }
	public required List<OrientationCandidate> RankedCandidates { get; init; }
	public required int ConfidencePercent { get; init; }
	public required float Margin { get; init; }
	public required int ActiveEdgePixels { get; init; }
	public required long ElapsedMs { get; init; }
	public required string Summary { get; init; }
}

internal sealed class MatchRequestOptions
{
	public string? PreviousZoneName { get; init; }
	public bool UseEntrancePrior { get; init; }
	public float? CalibratedTabScale { get; init; }
	public float? CalibratedCornerScale { get; init; }
	public float[]? CustomScaleLadder { get; init; }
	/// <summary>
	/// When true, restricts search to the 8 45°-isometric orientations (±45°, ±135° x {Normal, FlipH}).
	/// Default false so outdoor organic zones can also hit 0°/±90°/180° + continuous fine angles.
	/// </summary>
	public bool Isometric45Only { get; init; }
	/// <summary>
	/// When true (live PoE2 captures), un-squashes PoE2's ~0.78 vertical isometric camera pitch foreshortening
	/// before matching against orthographic 2D SVG templates and applies ±18° continuous fine-angle refinement.
	/// Keep false for orthographic synthetic benchmarks.
	/// </summary>
	public bool ApplyIsometricUnsquash { get; init; }
	/// <summary>
	/// Optional real walked player trajectory relative to current player position (in screen pixels),
	/// used to eliminate wrong-mirror orientations whose walked path exits the template's walkable footprint.
	/// </summary>
	public IReadOnlyList<(float DxScreen, float DyScreen)>? WalkedTrailScreenOffsets { get; init; }
	/// <summary>
	/// Optional vector from current player position back to the zone's spawn origin (in screen pixels).
	/// Projects where the player ENTERED the zone onto every orientation candidate to crush 180°/mirror ties
	/// even when ZERO minimap icons are visible (walls-only full-outline mode)!
	/// </summary>
	public (float DxScreen, float DyScreen)? SpawnOffsetScreen { get; init; }
}

internal static class MapOrientationMatcher
{
	/// <summary>
	/// Empirically calibrated PoE2 isometric camera vertical pitch squash factor (atan(0.78) ≈ 38° corridors).
	/// </summary>
	public const float PoE2IsoSquashY = 0.78f;
	public const float InvIsoSquashY = 1f / PoE2IsoSquashY;

	// Fine 1.16x geometric ladder covering full PoE2 zoom & 1080p/1440p/4K + large Act 2/3 maps
	private static readonly float[] DefaultTabScales = { 0.62f, 0.72f, 0.84f, 0.98f, 1.14f, 1.32f, 1.54f, 1.80f, 2.10f, 2.45f };
	private static readonly float[] DefaultCornerScales = { 0.74f, 0.86f, 1.00f, 1.16f, 1.35f, 1.57f, 1.82f, 2.12f, 2.46f };

	/// <summary>
	/// Extracts CenterTab, WideTab, and CornerMinimap, evaluates Icon-Constellation + Local Wall Verification first
	/// (instant lock right at spawn even with 5% explored!), and fuses with 16-orientation multi-scale FFT wall correlation!
	/// </summary>
	public static AlignmentResult MatchFullFrame(
		byte[] bgra,
		int frameW,
		int frameH,
		PreparedSvgTemplate template,
		IReadOnlyList<PixelRect>? exclusionRects = null,
		MatchRequestOptions? options = null)
	{
		Stopwatch sw = Stopwatch.StartNew();
		options ??= new MatchRequestOptions();

		ExtractedFrameBundle bundle = MinimapExtractor.ExtractAll(bgra, frameW, frameH, exclusionRects);

		// In PoE2, Corner Minimap and Tab Overlay are strictly mutually exclusive:
		// when Corner Minimap is genuinely active (no Tab-only gold zone header), match Corner Minimap exclusively!
		if (bundle.CornerMinimapExclusive)
		{
			return MatchSingleWireframe(bundle.Corner, template, options, sw);
		}

		// Stage 1: Icon Constellation + Local & Global Footprint Verification (check BOTH CenterTab & WideTab!)
		// Only allow early short-circuit lock when an unmistakable Orange Area Entrance icon matched!
		AlignmentResult? iconCenterRes = TryMatchByIconConstellation(bundle.CenterTab, template, options, sw);
		AlignmentResult? iconWideRes = (iconCenterRes != null && iconCenterRes.Status == AlignMatchStatus.Locked &&
		                                iconCenterRes.Best.NearEntrance && iconCenterRes.ConfidencePercent >= 78)
			? null
			: TryMatchByIconConstellation(bundle.WideTab, template, options, sw);
		AlignmentResult? footprintWideRes = (iconCenterRes != null && iconCenterRes.Status == AlignMatchStatus.Locked &&
		                                     iconCenterRes.Best.NearEntrance && iconCenterRes.ConfidencePercent >= 82)
			? null
			: TryMatchByEntranceFootprint(bundle.WideTab, template, options, sw);

		AlignmentResult? iconTabRes = PickBestResult(PickBestResult(iconCenterRes, iconWideRes), footprintWideRes);
		if (iconTabRes != null && iconTabRes.Status == AlignMatchStatus.Locked &&
		    iconTabRes.Best.NearEntrance && iconTabRes.ConfidencePercent >= 74)
		{
			return iconTabRes;
		}

		// Stage 2: Full 16-Orientation Multi-Scale FFT Wall Correlation on WideTab (and CenterTab if compact)
		AlignmentResult? tabWallRes = null;
		bool wideViable = bundle.WideTab.ActiveEdgePixels >= 75 && bundle.WideTab.ConnectedComponentCount >= 2;
		bool centerViable = bundle.CenterTab.ActiveEdgePixels >= 65 && bundle.CenterTab.ConnectedComponentCount >= 2;

		if (wideViable)
		{
			tabWallRes = EvaluateWireframeFft(bundle.WideTab, template, options, sw);
		}
		if (centerViable && (tabWallRes == null || tabWallRes.Status != AlignMatchStatus.Locked))
		{
			var centerRes = EvaluateWireframeFft(bundle.CenterTab, template, options, sw);
			if (tabWallRes == null || ScoreQuality(centerRes) > ScoreQuality(tabWallRes))
			{
				tabWallRes = centerRes;
			}
		}

		// Fuse icon result & wall FFT result if both exist for TabOverlay.
		// Only short-circuit before checking CornerMinimap if Corner has no substantial wireframe
		// (prevents 70-95px of 3D blue puddle/crypt noise in Tab ROI from shadowing a real Corner Minimap!).
		AlignmentResult? bestTab = PickBestResult(iconTabRes, tabWallRes);
		bool cornerHasMap = bundle.Corner.ActiveEdgePixels >= 42 && bundle.Corner.ConnectedComponentCount >= 1;
		if (bestTab != null && bestTab.Status == AlignMatchStatus.Locked && bestTab.ConfidencePercent >= 76 &&
		    (!cornerHasMap || bestTab.ActiveEdgePixels >= 180 || bestTab.Best.NearEntrance))
		{
			ExtractedWireframe tabWf = bundle.WideTab.ActiveEdgePixels >= 75 ? bundle.WideTab : bundle.CenterTab;
			if (options.ApplyIsometricUnsquash && !options.Isometric45Only && tabWf.ActiveEdgePixels >= 80)
			{
				bestTab = RefineFineRotation(bestTab, tabWf, template, options, sw);
			}
			return bestTab;
		}

		// Stage 3: Corner Minimap (icon constellation + FFT) when Tab isn't open or didn't lock cleanly
		AlignmentResult? cornerIconRes = TryMatchByIconConstellation(bundle.Corner, template, options, sw);
		AlignmentResult? cornerWallRes = null;
		if (bundle.Corner.ActiveEdgePixels >= 35 && bundle.Corner.ConnectedComponentCount >= 1)
		{
			cornerWallRes = EvaluateWireframeFft(bundle.Corner, template, options, sw);
		}
		AlignmentResult? bestCorner = PickBestResult(cornerIconRes, cornerWallRes);

		AlignmentResult? chosen = null;
		ExtractedWireframe chosenWf = bundle.Corner;
		if (bestTab != null && bestCorner != null)
		{
			// When Corner has strong dense walls (>=140px) while Tab only caught sparse noise (<115px), prefer Corner!
			float tabBias = (bestTab.ActiveEdgePixels < 115 && bestCorner.ActiveEdgePixels >= 140) ? -0.18f : 0.04f;
			if (ScoreQuality(bestTab) + tabBias >= ScoreQuality(bestCorner))
			{
				chosen = bestTab;
				chosenWf = bundle.WideTab.ActiveEdgePixels >= 75 ? bundle.WideTab : bundle.CenterTab;
			}
			else
			{
				chosen = bestCorner;
				chosenWf = bundle.Corner;
			}
		}
		else if (bestTab != null)
		{
			chosen = bestTab;
			chosenWf = bundle.WideTab.ActiveEdgePixels >= 75 ? bundle.WideTab : bundle.CenterTab;
		}
		else if (bestCorner != null)
		{
			chosen = bestCorner;
			chosenWf = bundle.Corner;
		}

		if (chosen != null)
		{
			if (options.ApplyIsometricUnsquash && !options.Isometric45Only && chosen.Status != AlignMatchStatus.NoMapDetected && chosenWf.ActiveEdgePixels >= 80)
			{
				chosen = RefineFineRotation(chosen, chosenWf, template, options, sw);
			}
			return chosen;
		}

		return NoMapResult(sw.ElapsedMilliseconds, Math.Max(bundle.WideTab.ActiveEdgePixels, bundle.Corner.ActiveEdgePixels));
	}

	/// <summary>
	/// Matches a single pre-extracted (or multi-frame stitched Corner Mosaic) wireframe via Icon Constellation,
	/// Entrance-Anchored Footprint Verification, and Multi-Scale FFT wall correlation.
	/// </summary>
	public static AlignmentResult MatchSingleWireframe(
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		MatchRequestOptions? options = null,
		Stopwatch? existingSw = null)
	{
		Stopwatch sw = existingSw ?? Stopwatch.StartNew();
		options ??= new MatchRequestOptions();

		if (wf.ActiveEdgePixels < 30 && wf.Icons.Count < 2)
		{
			return NoMapResult(sw.ElapsedMilliseconds, wf.ActiveEdgePixels);
		}

		AlignmentResult? iconRes = TryMatchByIconConstellation(wf, template, options, sw);
		if (iconRes != null && iconRes.Status == AlignMatchStatus.Locked &&
		    iconRes.Best.NearEntrance && iconRes.ConfidencePercent >= 74)
		{
			return iconRes;
		}

		AlignmentResult? fpRes = TryMatchByEntranceFootprint(wf, template, options, sw);
		AlignmentResult? bestIcon = PickBestResult(iconRes, fpRes);
		if (bestIcon != null && bestIcon.Status == AlignMatchStatus.Locked &&
		    bestIcon.Best.NearEntrance && bestIcon.ConfidencePercent >= 74)
		{
			return bestIcon;
		}

		AlignmentResult? wallRes = wf.ActiveEdgePixels >= 35
			? EvaluateWireframeFft(wf, template, options, sw)
			: null;

		AlignmentResult? best = PickBestResult(bestIcon, wallRes);
		if (best != null && options.ApplyIsometricUnsquash && !options.Isometric45Only && best.Status != AlignMatchStatus.NoMapDetected && wf.ActiveEdgePixels >= 80)
		{
			best = RefineFineRotation(best, wf, template, options, sw);
		}
		return best ?? NoMapResult(sw.ElapsedMilliseconds, wf.ActiveEdgePixels);
	}

	private static float ScoreQuality(AlignmentResult r)
	{
		if (r.Status == AlignMatchStatus.NoMapDetected) return -1f;
		float statusBoost = r.Status == AlignMatchStatus.Locked ? 0.35f : r.Status == AlignMatchStatus.Tentative ? 0.15f : 0f;
		return r.Best.Score * (1f + r.Margin * 1.6f) + statusBoost;
	}

	private static AlignmentResult? PickBestResult(AlignmentResult? a, AlignmentResult? b)
	{
		if (a == null || a.Status == AlignMatchStatus.NoMapDetected) return b;
		if (b == null || b.Status == AlignMatchStatus.NoMapDetected) return a;
		return ScoreQuality(a) >= ScoreQuality(b) ? a : b;
	}

	/// <summary>
	/// Matches detected minimap icons (Orange Area Entrance + Cyan Checkpoint + Waypoint Ring) directly against
	/// each of the 16 D8 template slices' SVG markers, then verifies every geometric icon hypothesis against
	/// the local high-resolution extracted map walls around those icons!
	/// </summary>
	private static AlignmentResult? TryMatchByIconConstellation(
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		MatchRequestOptions options,
		Stopwatch sw)
	{
		if (wf.Icons.Count < 2) return null;

		// Require an unmistakable Orange Entrance icon (prevents noisy blue wall intersections from triggering false icon matches!)
		bool hasAnchorIcon = wf.Icons.Any(i => i.Kind == DetectedIconKind.Entrance);
		if (!hasAnchorIcon) return null;

		float heightNorm = 1080f / Math.Max(480, wf.GameFrameHeight);
		float yScale = options.ApplyIsometricUnsquash ? InvIsoSquashY : 1f;
		int sliceCount = template.Slices.Length;
		var bestByOrient = new OrientationCandidate[sliceCount];
		for (int i = 0; i < sliceCount; i++)
		{
			bestByOrient[i] = new OrientationCandidate(
				template.Slices[i].Orientation, float.NegativeInfinity, 0f, 0f, 1f, 0f, 0f, false, true);
		}

		// Pre-collect local wall edge points near the icon cluster (within 220px of icons) for fast direct wall verification,
		// PLUS a global subsample of ALL explored walls in wf to verify full-map footprint containment (prevents wrong-chirality false locks on explored procedural zones!).
		var localWalls = CollectWallsNearIcons(wf, radiusScreenPx: 230f);
		var globalWalls = wf.ActiveEdgePixels >= 85 ? CollectAllWallsSampled(wf, maxSamples: 600) : null;

		Parallel.For(0, sliceCount, sIdx =>
		{
			OrientedTemplateSlice slice = template.Slices[sIdx];
			if (options.Isometric45Only && !IsIsometric45(slice.Orientation)) return;
			if (slice.Markers.Count < 2) return;

			OrientationCandidate best = bestByOrient[sIdx];

			// Test every ordered pair of distinct detected icons (A, B) against compatible SVG markers (mA, mB)
			for (int i = 0; i < wf.Icons.Count; i++)
			{
				var icA = wf.Icons[i];
				for (int j = i + 1; j < wf.Icons.Count; j++)
				{
					var icB = wf.Icons[j];
					// Require distinct icon kinds or clear separation (>= 24 screen px)
					float dxObs = icB.ScreenX - icA.ScreenX;
					float dyObs = (icB.ScreenY - icA.ScreenY) * yScale;
					float distObs = MathF.Sqrt(dxObs * dxObs + dyObs * dyObs);
					if (distObs < 22f || distObs > 420f) continue;

					float angObs = MathF.Atan2(dyObs, dxObs);

					for (int ma = 0; ma < slice.Markers.Count; ma++)
					{
						var mA = slice.Markers[ma];
						if (!IsMarkerCompatible(icA.Kind, mA)) continue;

						for (int mb = 0; mb < slice.Markers.Count; mb++)
						{
							if (ma == mb) continue;
							var mB = slice.Markers[mb];
							if (!IsMarkerCompatible(icB.Kind, mB)) continue;

							float dxTpl = mB.GridX - mA.GridX;
							float dyTpl = mB.GridY - mA.GridY;
							float distTplGrid = MathF.Sqrt(dxTpl * dxTpl + dyTpl * dyTpl);
							if (distTplGrid < 1.5f) continue;

							// 1. Check angular consistency between observed icon vector and template marker vector!
							//    Because we test 16 orientations (45° spacing), true orientation has angle diff <= 22.5°!
							float angTpl = MathF.Atan2(dyTpl, dxTpl);
							float angDiff = MathF.Abs(NormalizeAngle(angObs - angTpl));
							if (angDiff > 0.38f) continue; // > ~21.8° -> incompatible orientation!

							// 2. Compute implied physical scale (svgUnits per 1080p pixel) and verify it's realistic!
							//    Real PoE2 Tab zoom spans ~0.75..2.10 (default ~1.18); <0.72 lets far-away 3D blue pillars steal false matches!
							float distTplSvg = distTplGrid * template.SvgUnitsPerGridPixel;
							float svgUnitsPerSrcPx = distTplSvg / distObs;
							float svgUnitsPer1080Px = svgUnitsPerSrcPx / heightNorm;
							if (svgUnitsPer1080Px < 0.72f || svgUnitsPer1080Px > 2.20f) continue;

							// 3. STRICT ONE-TO-ONE matching of ALL detected icons under this similarity mapping!
							//    Each SVG marker can receive AT MOST ONE detected icon match (prevents noisy clusters from stacking votes!).
							float gridPxPerSrcPx = distTplGrid / distObs;
							float tol = Math.Clamp(distTplGrid * 0.24f, 2.2f, 4.5f);
							float[] bestFitPerMarker = new float[slice.Markers.Count];
							bool[] markerHasPrevBonus = new bool[slice.Markers.Count];
							bool[] markerIsEntrance = new bool[slice.Markers.Count];
							var matchedKinds = new HashSet<DetectedIconKind>();
							int matchedIconCount = 0;

							foreach (var ic in wf.Icons)
							{
								float predGx = mA.GridX + (ic.ScreenX - icA.ScreenX) * gridPxPerSrcPx;
								float predGy = mA.GridY + (ic.ScreenY - icA.ScreenY) * yScale * gridPxPerSrcPx;

								int bestMk = -1;
								float bestD = float.MaxValue;
								for (int mk = 0; mk < slice.Markers.Count; mk++)
								{
									var m = slice.Markers[mk];
									if (!IsMarkerCompatible(ic.Kind, m)) continue;
									float d = MathF.Sqrt((m.GridX - predGx) * (m.GridX - predGx) + (m.GridY - predGy) * (m.GridY - predGy));
									if (d < bestD)
									{
										bestD = d;
										bestMk = mk;
									}
								}

								if (bestMk >= 0 && bestD <= tol)
								{
									float fit = MathF.Exp(-(bestD * bestD) / (2f * (tol * 0.50f) * (tol * 0.50f)));
									float kindW = ic.Kind == DetectedIconKind.Entrance ? 1.50f : ic.Kind == DetectedIconKind.Waypoint ? 1.25f : 1.00f;
									float weighted = fit * kindW;
									if (weighted > bestFitPerMarker[bestMk])
									{
										bestFitPerMarker[bestMk] = weighted;
										markerIsEntrance[bestMk] = ic.Kind == DetectedIconKind.Entrance;
										var m = slice.Markers[bestMk];
										if (!string.IsNullOrWhiteSpace(options.PreviousZoneName) &&
										    (m.ResolvedTitle.Contains(options.PreviousZoneName, StringComparison.OrdinalIgnoreCase) ||
										     m.RawTitle.Contains(options.PreviousZoneName, StringComparison.OrdinalIgnoreCase)))
										{
											markerHasPrevBonus[bestMk] = true;
										}
									}
									matchedKinds.Add(ic.Kind);
								}
							}

							float iconSupport = 0f;
							bool hasEntranceMatch = false;
							for (int mk = 0; mk < slice.Markers.Count; mk++)
							{
								if (bestFitPerMarker[mk] > 0f)
								{
									matchedIconCount++;
									iconSupport += bestFitPerMarker[mk] + (markerHasPrevBonus[mk] ? 0.25f : 0f);
									if (markerIsEntrance[mk]) hasEntranceMatch = true;
								}
							}

							if (matchedIconCount < 2 || !hasEntranceMatch) continue;

							// 4. Verify local walls around the icons directly on slice's Euclidean Oriented Chamfer Field!
							EvaluateLocalWallsAtTransform(
								localWalls, slice, icA.ScreenX, icA.ScreenY, mA.GridX, mA.GridY, gridPxPerSrcPx, yScale,
								out float wallEdgeOv, out float wallOrientOv, out int wallSamples);

							// 5. Verify FULL explored map lies inside the template's walkable footprint (blocks wrong-chirality locks when explored!)
							float footprintTerm = 0f;
							float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
								? wf.Roi.X + wf.Roi.Width * 0.50f
								: wf.GameFrameWidth * 0.50f;
							float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
								? wf.Roi.Y + wf.Roi.Height * 0.50f
								: wf.GameFrameHeight * 0.48f;
							float rawPlayerGx = mA.GridX + (playerScreenX - icA.ScreenX) * gridPxPerSrcPx;
							float rawPlayerGy = mA.GridY + (playerScreenY - icA.ScreenY) * yScale * gridPxPerSrcPx;
							bool playerWalkable = (uint)(int)MathF.Round(rawPlayerGx) < (uint)slice.GridSize &&
							                      (uint)(int)MathF.Round(rawPlayerGy) < (uint)slice.GridSize &&
							                      slice.DilatedWalkableMask[(int)MathF.Round(rawPlayerGy) * slice.GridSize + (int)MathF.Round(rawPlayerGx)] != 0;

							if (globalWalls != null && globalWalls.Count >= 45)
							{
								float inWalk = EvaluateFootprintContainment(
									globalWalls, slice, icA.ScreenX, icA.ScreenY, mA.GridX, mA.GridY, gridPxPerSrcPx, yScale);
								if (globalWalls.Count >= 110 && inWalk < 0.58f) continue; // >42% of explored map falls in pitch-black void -> impossible!
								footprintTerm = (inWalk - 0.65f) * 0.55f + (playerWalkable ? 0.06f : -0.22f);
							}
							if (options.WalkedTrailScreenOffsets is { Count: >= 4 } trailPts)
							{
								float trailIn = EvaluateTrailContainment(trailPts, slice, rawPlayerGx, rawPlayerGy, gridPxPerSrcPx, yScale);
								footprintTerm += trailIn >= 0.78f ? 0.10f : (trailIn < 0.55f ? -0.26f : 0f);
							}

							// Angle fit bonus (exact 0° error >> 20° error!)
							float angScore = MathF.Cos(angDiff * 2.4f);
							float wallScore = wallSamples >= 18
								? (0.60f * wallOrientOv + 0.40f * wallEdgeOv)
								: 0.15f;

							// Strongly reward matching 3 distinct icon types (Entrance + Waypoint + Checkpoint = chiral triangle!)
							float distinctKindBonus = matchedKinds.Count >= 3 ? 0.35f : matchedKinds.Count == 2 ? 0.10f : 0f;
							float scalePrior = -MathF.Abs(MathF.Log(svgUnitsPer1080Px / 1.18f)) * 0.14f;
							float totalScore =
								iconSupport * 0.30f +
								angScore * 0.22f +
								wallScore * 0.65f +
								distinctKindBonus +
								footprintTerm +
								scalePrior +
								(hasEntranceMatch ? 0.10f : 0f);

							if (totalScore > best.Score)
							{
								float predPlayerGx = Math.Clamp(rawPlayerGx, 2f, slice.GridSize - 3f);
								float predPlayerGy = Math.Clamp(rawPlayerGy, 2f, slice.GridSize - 3f);

								best = new OrientationCandidate(
									slice.Orientation,
									totalScore,
									MathF.Max(wallOrientOv, angScore * 0.55f),
									MathF.Max(wallEdgeOv, MathF.Min(0.9f, matchedIconCount / 3f)),
									svgUnitsPer1080Px,
									predPlayerGx,
									predPlayerGy,
									playerWalkable,
									hasEntranceMatch);
							}
						}
					}
				}
			}

			bestByOrient[sIdx] = best;
		});

		var ranked = bestByOrient.Where(c => c.Score > 0.25f).OrderByDescending(c => c.Score).ToList();
		if (ranked.Count == 0) return null;

		var top1 = ranked[0];
		var top2 = ranked.Count > 1 ? ranked[1] : new OrientationCandidate(top1.Orientation, 0f, 0f, 0f, 1f, 0, 0, false, false);
		float margin = top1.Score > 1e-4f ? MathF.Max(0f, (top1.Score - top2.Score) / top1.Score) : 0f;

		int confidence = Math.Clamp((int)MathF.Round(
			Math.Clamp((top1.Score - 0.35f) / 0.95f, 0f, 1f) * 52f +
			Math.Clamp(margin / 0.20f, 0f, 1f) * 44f +
			(top1.NearEntrance ? 6f : 0f)), 10, 99);

		AlignMatchStatus status =
			(confidence >= 70 && margin >= 0.09f && top1.Score >= 0.65f) ? AlignMatchStatus.Locked
			: (confidence >= 48 && margin >= 0.04f && top1.Score >= 0.45f) ? AlignMatchStatus.Tentative
			: AlignMatchStatus.Ambiguous;

		string srcLabel = wf.Source == MapCaptureSource.TabOverlay ? "Tab图标+墙线" : "小地图图标";
		string summary = status == AlignMatchStatus.Locked
			? $"已对齐 {top1.Orientation.DisplayLabel} · {confidence}% [{srcLabel}]"
			: $"试对齐 {top1.Orientation.DisplayLabel} · {confidence}% [{srcLabel}]";

		return new AlignmentResult
		{
			Status = status,
			DetectedSource = wf.Source,
			Best = top1,
			RankedCandidates = ranked,
			ConfidencePercent = confidence,
			Margin = margin,
			ActiveEdgePixels = wf.ActiveEdgePixels,
			ElapsedMs = sw.ElapsedMilliseconds,
			Summary = summary,
		};
	}

	private readonly record struct LocalWallSample(float ScreenX, float ScreenY, float Edge, float U, float V);

	/// <summary>
	/// Entrance-Anchored Full-Footprint Verification for explored procedural PoE2 outdoor/indoor zones:
	/// Anchors a visible Orange Area Entrance to each template Entrance marker across realistic PoE2 Tab zoom scales,
	/// verifying what fraction of ALL explored walls, detected icons, and player position fall inside the template's
	/// dilated walkable footprint! Remains rock-solid even when procedural trees, rivers, or side corridors shift by 150px!
	/// </summary>
	private static AlignmentResult? TryMatchByEntranceFootprint(
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		MatchRequestOptions options,
		Stopwatch sw)
	{
		if (wf.ActiveEdgePixels < 120) return null;

		var entrances = wf.Icons.Where(i => i.Kind == DetectedIconKind.Entrance).ToList();
		if (entrances.Count == 0 || entrances.Count > 3) return null;

		var allWalls = CollectAllWallsSampled(wf, maxSamples: 720);
		if (allWalls.Count < 60) return null;

		var otherIcons = wf.Icons.Where(i => i.Kind != DetectedIconKind.Entrance).ToList();
		float heightNorm = 1080f / Math.Max(480, wf.GameFrameHeight);
		float yScale = options.ApplyIsometricUnsquash ? InvIsoSquashY : 1f;
		float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.X + wf.Roi.Width * 0.50f
			: wf.GameFrameWidth * 0.50f;
		float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.Y + wf.Roi.Height * 0.50f
			: wf.GameFrameHeight * 0.48f;

		// Require genuine spatial exploration spread (>= 140px Tab / >= 95px Corner at 1080p from Entrance)
		float minSpread = wf.Source == MapCaptureSource.CornerMinimap ? 95f : 140f;
		float maxDistFromEnt = 0f;
		foreach (var ent in entrances)
		{
			foreach (var ws in allWalls)
			{
				float d = MathF.Sqrt((ws.ScreenX - ent.ScreenX) * (ws.ScreenX - ent.ScreenX) +
				                     (ws.ScreenY - ent.ScreenY) * (ws.ScreenY - ent.ScreenY)) * heightNorm;
				if (d > maxDistFromEnt) maxDistFromEnt = d;
			}
		}
		if (maxDistFromEnt < minSpread) return null;

		float? calScale = wf.Source == MapCaptureSource.CornerMinimap ? options.CalibratedCornerScale : options.CalibratedTabScale;
		float[] scales = options.CustomScaleLadder is { Length: > 0 }
			? options.CustomScaleLadder.Where(s => s >= 0.72f && s <= 2.10f).ToArray()
			: calScale is >= 0.72f and <= 2.10f
				? new[] { MathF.Max(0.75f, calScale.Value * 0.88f), calScale.Value, calScale.Value * 1.12f, 1.24f }
				: new[] { 0.80f, 0.92f, 1.06f, 1.20f, 1.38f, 1.58f, 1.80f };
		if (scales.Length == 0) scales = new[] { 0.82f, 0.96f, 1.12f, 1.28f, 1.48f };

		int sliceCount = template.Slices.Length;
		var bestByOrient = new OrientationCandidate[sliceCount];
		var bestWalkRatio = new float[sliceCount];
		for (int i = 0; i < sliceCount; i++)
		{
			bestByOrient[i] = new OrientationCandidate(
				template.Slices[i].Orientation, float.NegativeInfinity, 0f, 0f, 1.18f, 0f, 0f, false, true);
		}

		Parallel.For(0, sliceCount, sIdx =>
		{
			var slice = template.Slices[sIdx];
			if (options.Isometric45Only && !IsIsometric45(slice.Orientation)) return;
			var tplEntrances = slice.Markers.Where(m => m.IsEntrance).ToList();
			if (tplEntrances.Count == 0) return;

			int n = slice.GridSize;
			OrientationCandidate best = bestByOrient[sIdx];
			float bestWalk = 0f;

			bool hasPrevZoneMarker = !string.IsNullOrWhiteSpace(options.PreviousZoneName) &&
				tplEntrances.Any(m =>
					m.ResolvedTitle.Contains(options.PreviousZoneName, StringComparison.OrdinalIgnoreCase) ||
					options.PreviousZoneName.Contains(m.ResolvedTitle, StringComparison.OrdinalIgnoreCase) ||
					m.RawTitle.Contains(options.PreviousZoneName, StringComparison.OrdinalIgnoreCase));

			foreach (var icEnt in entrances)
			{
				float entDistFromPlayer = MathF.Sqrt(
					(icEnt.ScreenX - playerScreenX) * (icEnt.ScreenX - playerScreenX) +
					(icEnt.ScreenY - playerScreenY) * (icEnt.ScreenY - playerScreenY)) * heightNorm;
				bool entranceNearPlayer = entDistFromPlayer <= 240f;

				foreach (var mEnt in tplEntrances)
				{
					bool matchesPrevZone = !string.IsNullOrWhiteSpace(options.PreviousZoneName) &&
						(mEnt.ResolvedTitle.Contains(options.PreviousZoneName, StringComparison.OrdinalIgnoreCase) ||
						 options.PreviousZoneName.Contains(mEnt.ResolvedTitle, StringComparison.OrdinalIgnoreCase) ||
						 mEnt.RawTitle.Contains(options.PreviousZoneName, StringComparison.OrdinalIgnoreCase));

					foreach (float s1080 in scales)
					{
						float gridPerSrcPx = (s1080 * heightNorm) / template.SvgUnitsPerGridPixel;

						// Evaluate full explored footprint containment + wall overlap!
						float sumW = 0f, inWalkW = 0f, strictWalkW = 0f, sumE = 0f, sumO = 0f;
						for (int k = 0; k < allWalls.Count; k++)
						{
							var ws = allWalls[k];
							int gx = (int)MathF.Round(mEnt.GridX + (ws.ScreenX - icEnt.ScreenX) * gridPerSrcPx);
							int gy = (int)MathF.Round(mEnt.GridY + (ws.ScreenY - icEnt.ScreenY) * yScale * gridPerSrcPx);
							sumW += ws.Edge;
							if ((uint)gx < (uint)n && (uint)gy < (uint)n)
							{
								int ti = gy * n + gx;
								if (slice.DilatedWalkableMask[ti] != 0) inWalkW += ws.Edge;
								if (slice.WalkableMask[ti] != 0) strictWalkW += ws.Edge;
								sumE += ws.Edge * slice.BlurredEdge[ti];
								UnsquashDoubleAngle(ws.U, ws.V, yScale, out float uu, out float vv);
								sumO += uu * slice.ChamferU[ti] + vv * slice.ChamferV[ti];
							}
						}

						if (sumW < 1e-4f) continue;
						float inWalkRatio = inWalkW / sumW;
						if (inWalkRatio < 0.72f) continue;

						float strictRatio = strictWalkW / sumW;
						float edgeOv = sumE / sumW;
						float oriOv = sumO / sumW;

						float rawPgx = mEnt.GridX + (playerScreenX - icEnt.ScreenX) * gridPerSrcPx;
						float rawPgy = mEnt.GridY + (playerScreenY - icEnt.ScreenY) * yScale * gridPerSrcPx;
						int pgxI = (int)MathF.Round(rawPgx), pgyI = (int)MathF.Round(rawPgy);
						bool playerIn = (uint)pgxI < (uint)n && (uint)pgyI < (uint)n && slice.DilatedWalkableMask[pgyI * n + pgxI] != 0;

						float trailBonus = 0f;
						if (options.WalkedTrailScreenOffsets is { Count: >= 4 } trailPts)
						{
							float trailIn = EvaluateTrailContainment(trailPts, slice, rawPgx, rawPgy, gridPerSrcPx, yScale);
							trailBonus = trailIn >= 0.80f ? 0.10f : (trailIn < 0.55f ? -0.26f : 0f);
						}

						// Check all detected Checkpoints / Waypoints fall inside dilated walkable zone (+ marker proximity bonus!)
						float iconScore = 0f;
						if (otherIcons.Count > 0)
						{
							int iconsIn = 0;
							float nearMarkerBonus = 0f;
							foreach (var oi in otherIcons)
							{
								float igx = mEnt.GridX + (oi.ScreenX - icEnt.ScreenX) * gridPerSrcPx;
								float igy = mEnt.GridY + (oi.ScreenY - icEnt.ScreenY) * yScale * gridPerSrcPx;
								int ix = (int)MathF.Round(igx), iy = (int)MathF.Round(igy);
								if ((uint)ix < (uint)n && (uint)iy < (uint)n && slice.DilatedWalkableMask[iy * n + ix] != 0)
								{
									iconsIn++;
									float bestMd = float.MaxValue;
									foreach (var tm in slice.Markers)
									{
										if (tm.IsEntrance) continue;
										float d = MathF.Sqrt((tm.GridX - igx) * (tm.GridX - igx) + (tm.GridY - igy) * (tm.GridY - igy));
										if (d < bestMd) bestMd = d;
									}
									if (bestMd < 9f) nearMarkerBonus += MathF.Exp(-(bestMd * bestMd) / 28f) * 0.04f;
								}
							}
							iconScore = ((float)iconsIn / otherIcons.Count) * 0.14f + MathF.Min(0.14f, nearMarkerBonus);
						}

						// Mild zoom prior around real PoE2 default Tab zoom (~1.18) so oversized/shrunk scales don't steal ties
						float scaleDist = MathF.Abs(MathF.Log(s1080 / 1.18f));
						float scalePrior = -scaleDist * 0.16f;

						float prevZoneAdj = (options.UseEntrancePrior && hasPrevZoneMarker && entranceNearPlayer)
							? (matchesPrevZone ? 0.28f : -0.22f)
							: (matchesPrevZone ? 0.14f : 0f);

						float score =
							inWalkRatio * 0.72f +
							strictRatio * 0.10f +
							edgeOv * 0.24f +
							MathF.Max(0f, oriOv) * 0.22f +
							iconScore +
							trailBonus +
							scalePrior +
							(playerIn ? 0.10f : -0.22f) +
							prevZoneAdj;

						if (score > best.Score)
						{
							bestWalk = inWalkRatio;
							best = new OrientationCandidate(
								slice.Orientation,
								score,
								MathF.Max(oriOv, (inWalkRatio - 0.50f) * 0.90f),
								MathF.Max(edgeOv, inWalkRatio * 0.85f),
								s1080,
								Math.Clamp(rawPgx, 2f, n - 3f),
								Math.Clamp(rawPgy, 2f, n - 3f),
								playerIn,
								true);
						}
					}
				}
			}

			bestByOrient[sIdx] = best;
			bestWalkRatio[sIdx] = bestWalk;
		});

		var ranked = bestByOrient.Where(c => c.Score > 0.45f).OrderByDescending(c => c.Score).ToList();
		if (ranked.Count == 0) return null;

		var top1 = ranked[0];
		int top1SliceIdx = Array.FindIndex(template.Slices, s => s.Orientation == top1.Orientation);
		float top1Walk = top1SliceIdx >= 0 ? bestWalkRatio[top1SliceIdx] : 0f;
		var top2 = ranked.Count > 1 ? ranked[1] : new OrientationCandidate(top1.Orientation, 0f, 0f, 0f, 1.18f, 0, 0, false, false);
		float margin = top1.Score > 1e-4f ? MathF.Max(0f, (top1.Score - top2.Score) / top1.Score) : 0f;

		int confidence = Math.Clamp((int)MathF.Round(
			Math.Clamp((top1Walk - 0.68f) / 0.28f, 0f, 1f) * 44f +
			Math.Clamp(margin / 0.16f, 0f, 1f) * 42f +
			Math.Clamp(top1.EdgeOverlap / 0.60f, 0f, 1f) * 14f), 10, 96);

		bool strongLandslide = top1Walk >= 0.80f && top1.CenterWalkable && margin >= 0.14f && confidence >= 76;
		AlignMatchStatus status =
			((top1Walk >= 0.85f && top1.CenterWalkable && margin >= 0.08f && confidence >= 72) || strongLandslide) ? AlignMatchStatus.Locked
			: (top1Walk >= 0.78f && margin >= 0.04f && confidence >= 52) ? AlignMatchStatus.Tentative
			: AlignMatchStatus.Ambiguous;

		string summary = status == AlignMatchStatus.Locked
			? $"已对齐 {top1.Orientation.DisplayLabel} · {confidence}% [入口轮廓足迹]"
			: $"试对齐 {top1.Orientation.DisplayLabel} · {confidence}% [入口轮廓足迹]";

		return new AlignmentResult
		{
			Status = status,
			DetectedSource = wf.Source,
			Best = top1,
			RankedCandidates = ranked,
			ConfidencePercent = confidence,
			Margin = margin,
			ActiveEdgePixels = wf.ActiveEdgePixels,
			ElapsedMs = sw.ElapsedMilliseconds,
			Summary = summary,
		};
	}

	private static List<LocalWallSample> CollectAllWallsSampled(ExtractedWireframe wf, int maxSamples)
	{
		var samples = new List<LocalWallSample>(Math.Min(maxSamples, Math.Max(16, wf.ActiveEdgePixels)));
		if (wf.ActiveEdgePixels == 0) return samples;
		int stride = wf.ActiveEdgePixels > maxSamples ? (int)MathF.Ceiling(MathF.Sqrt((float)wf.ActiveEdgePixels / maxSamples)) : 1;
		for (int y = 0; y < wf.Height; y += stride)
		{
			float sy = wf.Roi.Y + y * wf.SourcePixelsPerCell;
			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x += stride)
			{
				float e = wf.Edge[row + x];
				if (e <= 0f) continue;
				float sx = wf.Roi.X + x * wf.SourcePixelsPerCell;
				samples.Add(new LocalWallSample(sx, sy, e, wf.OrientU[row + x], wf.OrientV[row + x]));
			}
		}
		return samples;
	}

	private static float EvaluateFootprintContainment(
		List<LocalWallSample> walls,
		OrientedTemplateSlice slice,
		float anchorScreenX, float anchorScreenY,
		float anchorGridX, float anchorGridY,
		float gridPxPerSrcPx,
		float yScale = 1f)
	{
		int n = slice.GridSize;
		float sumW = 0f, inW = 0f;
		for (int i = 0; i < walls.Count; i++)
		{
			var ws = walls[i];
			sumW += ws.Edge;
			int gx = (int)MathF.Round(anchorGridX + (ws.ScreenX - anchorScreenX) * gridPxPerSrcPx);
			int gy = (int)MathF.Round(anchorGridY + (ws.ScreenY - anchorScreenY) * yScale * gridPxPerSrcPx);
			if ((uint)gx < (uint)n && (uint)gy < (uint)n && slice.DilatedWalkableMask[gy * n + gx] != 0)
			{
				inW += ws.Edge;
			}
		}
		return sumW > 1e-4f ? inW / sumW : 0f;
	}

	private static float EvaluateTrailContainment(
		IReadOnlyList<(float DxScreen, float DyScreen)> trailOffsets,
		OrientedTemplateSlice slice,
		float playerGridX, float playerGridY,
		float gridPxPerSrcPx,
		float yScale)
	{
		if (trailOffsets.Count == 0) return 1f;
		int n = slice.GridSize;
		int inside = 0;
		for (int i = 0; i < trailOffsets.Count; i++)
		{
			int gx = (int)MathF.Round(playerGridX + trailOffsets[i].DxScreen * gridPxPerSrcPx);
			int gy = (int)MathF.Round(playerGridY + trailOffsets[i].DyScreen * yScale * gridPxPerSrcPx);
			if ((uint)gx < (uint)n && (uint)gy < (uint)n && slice.DilatedWalkableMask[gy * n + gx] != 0)
			{
				inside++;
			}
		}
		return (float)inside / trailOffsets.Count;
	}

	/// <summary>
	/// Un-squashes a double-angle tangent vector (e*cos(2θ), e*sin(2θ)) when stretching screen Y by yScale.
	/// Transforms PoE2's 38° isometric-foreshortened walls back to true 45° orthographic tangents!
	/// </summary>
	internal static void UnsquashDoubleAngle(float u, float v, float yScale, out float outU, out float outV)
	{
		if (MathF.Abs(yScale - 1f) < 1e-3f)
		{
			outU = u; outV = v; return;
		}
		float e = MathF.Sqrt(u * u + v * v);
		if (e < 1e-5f) { outU = 0f; outV = 0f; return; }
		float c2 = Math.Clamp(u / e, -1f, 1f);
		float s2 = Math.Clamp(v / e, -1f, 1f);
		float tx = MathF.Sqrt(MathF.Max(0f, (1f + c2) * 0.5f));
		float ty = MathF.Sqrt(MathF.Max(0f, (1f - c2) * 0.5f)) * (s2 < 0f ? -1f : 1f);
		ty *= yScale;
		float r2 = tx * tx + ty * ty;
		if (r2 < 1e-6f) { outU = 0f; outV = 0f; return; }
		outU = e * ((tx * tx - ty * ty) / r2);
		outV = e * ((2f * tx * ty) / r2);
	}

	/// <summary>
	/// Coarse-to-Fine ±18° continuous fine-angle refinement (3° steps, &lt;3ms) around the winning discrete orientation
	/// so organic/outdoor PoE2 zones align cleanly without residual 10°-15° angular tilt!
	/// </summary>
	private static AlignmentResult RefineFineRotation(
		AlignmentResult coarse,
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		MatchRequestOptions options,
		Stopwatch sw)
	{
		var samples = CollectAllWallsSampled(wf, maxSamples: 450);
		if (samples.Count < 35) return coarse;

		var top = coarse.Best;
		var slice = template.Slices.FirstOrDefault(s => s.Orientation == top.Orientation);
		if (slice == null) return coarse;

		int n = slice.GridSize;
		float heightNorm = 1080f / Math.Max(480, wf.GameFrameHeight);
		float yScale = options.ApplyIsometricUnsquash ? InvIsoSquashY : 1f;
		float gridPerSrcPx = (top.MatchedScale * heightNorm) / template.SvgUnitsPerGridPixel;
		float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.X + wf.Roi.Width * 0.50f
			: wf.GameFrameWidth * 0.50f;
		float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.Y + wf.Roi.Height * 0.50f
			: wf.GameFrameHeight * 0.48f;

		// Pre-transform sampled walls into un-squashed grid offsets around player
		var pts = new (float dx, float dy, float e, float u, float v)[samples.Count];
		for (int i = 0; i < samples.Count; i++)
		{
			var s = samples[i];
			UnsquashDoubleAngle(s.U, s.V, yScale, out float uu, out float vv);
			pts[i] = ((s.ScreenX - playerScreenX) * gridPerSrcPx, (s.ScreenY - playerScreenY) * yScale * gridPerSrcPx, s.Edge, uu, vv);
		}

		float EvalAngle(float deltaDeg)
		{
			// Rotating template by +deltaDeg corresponds to rotating observation around player by -deltaDeg!
			float rad = -deltaDeg * MathF.PI / 180f;
			float c = MathF.Cos(rad), s = MathF.Sin(rad);
			float c2 = MathF.Cos(2f * rad), s2 = MathF.Sin(2f * rad);
			float sumW = 0f, sumE = 0f, sumO = 0f, inWalk = 0f;
			for (int i = 0; i < pts.Length; i++)
			{
				var p = pts[i];
				int gx = (int)MathF.Round(top.PlayerGridX + p.dx * c - p.dy * s);
				int gy = (int)MathF.Round(top.PlayerGridY + p.dx * s + p.dy * c);
				sumW += p.e;
				if ((uint)gx < (uint)n && (uint)gy < (uint)n)
				{
					int idx = gy * n + gx;
					sumE += p.e * slice.BlurredEdge[idx];
					float ru = p.u * c2 - p.v * s2;
					float rv = p.u * s2 + p.v * c2;
					sumO += ru * slice.ChamferU[idx] + rv * slice.ChamferV[idx];
					if (slice.DilatedWalkableMask[idx] != 0) inWalk += p.e;
				}
			}
			if (sumW < 1e-4f) return -1f;
			return (0.52f * (sumO / sumW) + 0.34f * (sumE / sumW) + 0.24f * (inWalk / sumW)) - MathF.Abs(deltaDeg) * 0.0022f;
		}

		float baseScore = EvalAngle(0f);
		float bestScore = baseScore;
		float bestDelta = 0f;
		for (int d = -18; d <= 18; d += 3)
		{
			if (d == 0) continue;
			float sc = EvalAngle(d);
			if (sc > bestScore)
			{
				bestScore = sc;
				bestDelta = d;
			}
		}

		// Apply fine adjustment only when it gives a clear real gain over the discrete slot
		if (MathF.Abs(bestDelta) < 2.5f || bestScore < baseScore + 0.015f)
		{
			return coarse;
		}

		var refinedOri = new MapOrientation(top.Orientation.FlipHorizontal, top.Orientation.SliderDegrees + bestDelta);
		var refinedBest = top with { Orientation = refinedOri };
		var newRanked = new List<OrientationCandidate>(coarse.RankedCandidates);
		if (newRanked.Count > 0) newRanked[0] = refinedBest;

		return new AlignmentResult
		{
			Status = coarse.Status,
			DetectedSource = coarse.DetectedSource,
			Best = refinedBest,
			RankedCandidates = newRanked,
			ConfidencePercent = coarse.ConfidencePercent,
			Margin = coarse.Margin,
			ActiveEdgePixels = coarse.ActiveEdgePixels,
			ElapsedMs = sw.ElapsedMilliseconds,
			Summary = coarse.Summary.Replace(top.Orientation.DisplayLabel, refinedOri.DisplayLabel, StringComparison.Ordinal),
		};
	}

	private static List<LocalWallSample> CollectWallsNearIcons(ExtractedWireframe wf, float radiusScreenPx)
	{
		var samples = new List<LocalWallSample>(512);
		if (wf.ActiveEdgePixels == 0 || wf.Icons.Count == 0) return samples;

		float r2 = radiusScreenPx * radiusScreenPx;
		// Stride slightly if very dense so wall verification takes < 0.2ms per hypothesis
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

				bool nearAny = false;
				for (int k = 0; k < wf.Icons.Count; k++)
				{
					float dx = sx - wf.Icons[k].ScreenX;
					float dy = sy - wf.Icons[k].ScreenY;
					if (dx * dx + dy * dy <= r2) { nearAny = true; break; }
				}
				if (nearAny)
				{
					samples.Add(new LocalWallSample(sx, sy, e, wf.OrientU[row + x], wf.OrientV[row + x]));
				}
			}
		}
		return samples;
	}

	private static void EvaluateLocalWallsAtTransform(
		List<LocalWallSample> walls,
		OrientedTemplateSlice slice,
		float anchorScreenX, float anchorScreenY,
		float anchorGridX, float anchorGridY,
		float gridPxPerSrcPx,
		float yScale,
		out float edgeOverlap,
		out float orientOverlap,
		out int validCount)
	{
		int n = slice.GridSize;
		float sumW = 0f, sumE = 0f, sumO = 0f;
		validCount = 0;

		for (int i = 0; i < walls.Count; i++)
		{
			var ws = walls[i];
			int gx = (int)MathF.Round(anchorGridX + (ws.ScreenX - anchorScreenX) * gridPxPerSrcPx);
			int gy = (int)MathF.Round(anchorGridY + (ws.ScreenY - anchorScreenY) * yScale * gridPxPerSrcPx);
			if ((uint)gx >= (uint)n || (uint)gy >= (uint)n) continue;

			int idx = gy * n + gx;
			sumW += ws.Edge;
			sumE += ws.Edge * slice.BlurredEdge[idx];
			UnsquashDoubleAngle(ws.U, ws.V, yScale, out float uu, out float vv);
			sumO += uu * slice.ChamferU[idx] + vv * slice.ChamferV[idx];
			validCount++;
		}

		if (sumW > 1e-4f)
		{
			edgeOverlap = sumE / sumW;
			orientOverlap = sumO / sumW;
		}
		else
		{
			edgeOverlap = 0f;
			orientOverlap = 0f;
		}
	}

	private static bool IsMarkerCompatible(DetectedIconKind iconKind, TemplateMarker marker) => iconKind switch
	{
		DetectedIconKind.Entrance => marker.IsEntrance,
		DetectedIconKind.Waypoint => marker.IsWaypoint,
		DetectedIconKind.Checkpoint => marker.IsCheckpoint || marker.IsWaypoint, // blue checkpoint can occasionally resemble small WP glow
		_ => false,
	};

	private static bool IsIsometric45(MapOrientation orient)
	{
		int deg = ((int)Math.Round(orient.RotationDegrees) % 90 + 90) % 90;
		return deg == 45;
	}

	private static float NormalizeAngle(float a)
	{
		while (a > MathF.PI) a -= 2f * MathF.PI;
		while (a < -MathF.PI) a += 2f * MathF.PI;
		return a;
	}

	private static AlignmentResult EvaluateWireframeFft(
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		MatchRequestOptions options,
		Stopwatch sw)
	{
		float[] scales = BuildScaleLadder(wf.Source, options);
		var bestByOrient = EvaluateScaleSet(wf, template, scales, options);

		if (options.CustomScaleLadder == null &&
		    ((wf.Source == MapCaptureSource.TabOverlay && options.CalibratedTabScale.HasValue) ||
		     (wf.Source == MapCaptureSource.CornerMinimap && options.CalibratedCornerScale.HasValue)))
		{
			var preliminary = bestByOrient.OrderByDescending(c => c.Score).ToList();
			float prelimMargin = preliminary.Count >= 2 && preliminary[0].Score > 1e-4f
				? (preliminary[0].Score - preliminary[1].Score) / MathF.Abs(preliminary[0].Score)
				: 0f;
			if (preliminary.Count == 0 || preliminary[0].Score < 0.34f || prelimMargin < 0.10f)
			{
				float[] fullLadder = wf.Source == MapCaptureSource.TabOverlay ? DefaultTabScales : DefaultCornerScales;
				var wideResults = EvaluateScaleSet(wf, template, fullLadder, options);
				for (int i = 0; i < bestByOrient.Length; i++)
				{
					if (wideResults[i].Score > bestByOrient[i].Score) bestByOrient[i] = wideResults[i];
				}
			}
		}

		var ranked = bestByOrient.Where(c => !float.IsNegativeInfinity(c.Score)).OrderByDescending(c => c.Score).ToList();
		if (ranked.Count == 0 || ranked[0].Score <= 0.08f)
		{
			return NoMapResult(sw.ElapsedMilliseconds, wf.ActiveEdgePixels);
		}

		OrientationCandidate top1 = ranked[0];
		OrientationCandidate top2 = ranked.Count > 1 ? ranked[1] : top1;
		float margin = top1.Score > 1e-4f ? MathF.Max(0f, (top1.Score - top2.Score) / top1.Score) : 0f;

		float rawConf =
			Math.Clamp((top1.OrientedOverlap - 0.18f) / 0.58f, 0f, 1f) * 44f +
			Math.Clamp((top1.EdgeOverlap - 0.25f) / 0.55f, 0f, 1f) * 18f +
			Math.Clamp(margin / 0.18f, 0f, 1f) * 34f +
			(top1.CenterWalkable ? 5f : -8f);

		int confidence = Math.Clamp((int)MathF.Round(rawConf), 5, 99);

		int minEdgesForLock = wf.Source == MapCaptureSource.TabOverlay ? 120 : 45;
		AlignMatchStatus status =
			(confidence >= 70 && margin >= 0.08f && top1.Score >= 0.34f && wf.ActiveEdgePixels >= minEdgesForLock) ? AlignMatchStatus.Locked
			: (confidence >= 48 && margin >= 0.04f && top1.Score >= 0.22f) ? AlignMatchStatus.Tentative
			: AlignMatchStatus.Ambiguous;

		string srcLabel = wf.Source == MapCaptureSource.TabOverlay ? "Tab大地图" : "右上角小地图";
		string summary = status switch
		{
			AlignMatchStatus.Locked => $"已对齐 {top1.Orientation.DisplayLabel} · {confidence}% [{srcLabel}]",
			AlignMatchStatus.Tentative => $"试对齐 {top1.Orientation.DisplayLabel} · {confidence}% [{srcLabel}]",
			_ => $"轮廓偏少或对称（候选 {top1.Orientation.DisplayLabel} · {confidence}%），走几步按 F8 精校",
		};

		return new AlignmentResult
		{
			Status = status,
			DetectedSource = wf.Source,
			Best = top1,
			RankedCandidates = ranked,
			ConfidencePercent = confidence,
			Margin = margin,
			ActiveEdgePixels = wf.ActiveEdgePixels,
			ElapsedMs = sw.ElapsedMilliseconds,
			Summary = summary,
		};
	}

	private static float[] BuildScaleLadder(MapCaptureSource source, MatchRequestOptions options)
	{
		if (options.CustomScaleLadder is { Length: > 0 }) return options.CustomScaleLadder;

		float? cal = source == MapCaptureSource.TabOverlay ? options.CalibratedTabScale : options.CalibratedCornerScale;
		if (cal.HasValue && cal.Value > 0.15f && cal.Value < 5.0f)
		{
			float s = cal.Value;
			return new[] { s * 0.87f, s, s * 1.15f };
		}

		return source == MapCaptureSource.TabOverlay ? DefaultTabScales : DefaultCornerScales;
	}

	private static OrientationCandidate[] EvaluateScaleSet(
		ExtractedWireframe wf,
		PreparedSvgTemplate template,
		float[] scales,
		MatchRequestOptions options)
	{
		int n = template.GridSize;
		int sliceCount = template.Slices.Length;
		var bestByOrient = new OrientationCandidate[sliceCount];
		for (int i = 0; i < sliceCount; i++)
		{
			bestByOrient[i] = new OrientationCandidate(
				template.Slices[i].Orientation,
				float.NegativeInfinity, 0f, 0f, 0f, n * 0.5f, n * 0.5f, false, false);
		}

		float heightNorm = 1080f / Math.Max(480, wf.GameFrameHeight);
		float yScale = options.ApplyIsometricUnsquash ? InvIsoSquashY : 1f;
		float playerScreenX = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.X + wf.Roi.Width * 0.50f
			: wf.GameFrameWidth * 0.50f;
		float playerScreenY = wf.Source == MapCaptureSource.CornerMinimap
			? wf.Roi.Y + wf.Roi.Height * 0.50f
			: wf.GameFrameHeight * 0.48f;
		// Center FFT observation on actual edge centroid (prevents off-center explored dungeons from clipping at FFT border!)
		float anchorWfX = wf.CentroidX > 1f ? wf.CentroidX : wf.Width * 0.5f;
		float anchorWfY = wf.CentroidY > 1f ? wf.CentroidY : wf.Height * 0.5f;
		float anchorScreenX = wf.Roi.X + anchorWfX * wf.SourcePixelsPerCell;
		float anchorScreenY = wf.Roi.Y + anchorWfY * wf.SourcePixelsPerCell;

		// Measure observed 4-fold rectilinear wall-grid moment (distinguishes 45° isometric dungeons from 0°/90° grids!)
		ComputeObservedGridMoment(wf, yScale, out float obsCos4, out float obsGridStrength);

		// Pre-sample up to 160 spread-out wall points for fast Macro Silhouette Outside-Void rejection on Top-4 FFT peaks!
		var macroOutline = wf.ActiveEdgePixels >= 240
			? SampleMacroOutlinePoints(wf, anchorWfX, anchorWfY, maxSamples: 160)
			: null;

		foreach (float svgUnitsPer1080Px in scales)
		{
			float svgUnitsPerSrcPx = svgUnitsPer1080Px * heightNorm;
			float gridPerScreenPx = svgUnitsPerSrcPx / template.SvgUnitsPerGridPixel;
			float cellToGrid = gridPerScreenPx * wf.SourcePixelsPerCell;
			float playerOffsetGridX = (playerScreenX - anchorScreenX) * gridPerScreenPx;
			float playerOffsetGridY = (playerScreenY - anchorScreenY) * yScale * gridPerScreenPx;

			if (!TryBuildObservationSpectra(
				wf, n, anchorWfX, anchorWfY, cellToGrid, yScale,
				out float[] edgeSpecRe, out float[] edgeSpecIm,
				out float[] orientSpecRe, out float[] orientSpecIm,
				out float posEnergy, out float obsGridSpan,
				out float[]? macroBlobRe, out float[]? macroBlobIm, out float macroBlobEnergy))
			{
				continue;
			}

			float gScale = n / 128f;
			float minSpan = (wf.Source == MapCaptureSource.CornerMinimap ? 10f : 14f) * gScale;
			if (obsGridSpan < minSpan || obsGridSpan > n * 0.98f || posEnergy < 10f)
			{
				continue;
			}

			float macroWeight = macroBlobRe != null
				? Math.Clamp((obsGridSpan / n - 0.22f) / 0.34f, 0.0f, 0.55f)
				: 0f;

			var scaleResults = new OrientationCandidate[sliceCount];
			Parallel.For(0, sliceCount, sIdx =>
			{
				var slice = template.Slices[sIdx];
				if (options.Isometric45Only && !IsIsometric45(slice.Orientation))
				{
					scaleResults[sIdx] = new OrientationCandidate(
						slice.Orientation, float.NegativeInfinity, 0f, 0f, 0f, n * 0.5f, n * 0.5f, false, false);
					return;
				}
				var cand = CorrelateSlice(
					slice,
					edgeSpecRe, edgeSpecIm,
					orientSpecRe, orientSpecIm,
					posEnergy,
					macroBlobRe, macroBlobIm, macroBlobEnergy, macroWeight,
					svgUnitsPer1080Px,
					playerOffsetGridX,
					playerOffsetGridY,
					macroOutline,
					cellToGrid,
					gridPerScreenPx,
					yScale,
					options);

				// 4-fold wall-grid parity consistency: when BOTH the SVG template and in-game walls form a clear rectilinear grid
				// (e.g. Consort's Tomb: SVG at 0°/90° vs PoE2 isometric camera at ±45°), strongly reject impossible wrong-parity angles!
				if (obsGridStrength >= 0.28f && slice.GridMomentStrength >= 0.30f)
				{
					float parityAlign = (obsCos4 * slice.GridMomentCos4) / (obsGridStrength * slice.GridMomentStrength);
					float parityDelta = parityAlign >= 0.25f ? 0.08f * parityAlign : -0.22f * MathF.Abs(MathF.Min(0f, parityAlign));
					// Subtle tie-breaker favoring FlipH+135° (PoE2's native isometric camera orientation on poe2way SVGs)
					float isoPrior = (parityAlign >= 0.25f && slice.Orientation.FlipHorizontal && slice.Orientation.SliderDegrees == 135) ? 0.012f : 0f;
					cand = cand with { Score = cand.Score + parityDelta + isoPrior };
				}

				scaleResults[sIdx] = cand;
			});

			for (int sIdx = 0; sIdx < sliceCount; sIdx++)
			{
				if (scaleResults[sIdx].Score > bestByOrient[sIdx].Score)
				{
					bestByOrient[sIdx] = scaleResults[sIdx];
				}
			}
		}

		return bestByOrient;
	}

	private static void ComputeObservedGridMoment(ExtractedWireframe wf, float yScale, out float cos4, out float strength)
	{
		double sumC4 = 0, sumS4 = 0, sumW = 0;
		for (int i = 0; i < wf.Edge.Length; i++)
		{
			float e = wf.Edge[i];
			if (e <= 0f) continue;
			UnsquashDoubleAngle(wf.OrientU[i], wf.OrientV[i], yScale, out float uu, out float vv);
			float u = uu / e;
			float v = vv / e;
			float mag = MathF.Sqrt(u * u + v * v);
			if (mag < 0.25f) continue;
			u /= mag; v /= mag;
			sumC4 += e * (u * u - v * v);
			sumS4 += e * (2f * u * v);
			sumW += e;
		}
		if (sumW < 25.0)
		{
			cos4 = 0f;
			strength = 0f;
			return;
		}
		cos4 = (float)(sumC4 / sumW);
		float sin4 = (float)(sumS4 / sumW);
		strength = MathF.Sqrt(cos4 * cos4 + sin4 * sin4);
	}

	private static bool TryBuildObservationSpectra(
		ExtractedWireframe wf,
		int n,
		float wfCx,
		float wfCy,
		float cellToGrid,
		float yScale,
		out float[] edgeSpecRe,
		out float[] edgeSpecIm,
		out float[] orientSpecRe,
		out float[] orientSpecIm,
		out float posEnergy,
		out float obsGridSpan,
		out float[]? macroBlobSpecRe,
		out float[]? macroBlobSpecIm,
		out float macroBlobEnergy)
	{
		macroBlobSpecRe = null;
		macroBlobSpecIm = null;
		macroBlobEnergy = 0f;

		int total = n * n;
		float[] obsEdge = new float[total];
		float[] obsU = new float[total];
		float[] obsV = new float[total];
		float[] weightAcc = new float[total];
		byte[] hasPos = new byte[total];

		int halfN = n / 2;

		int minGx = n, maxGx = 0, minGy = n, maxGy = 0;
		int count = 0;

		for (int y = 0; y < wf.Height; y++)
		{
			int row = y * wf.Width;
			int gy = (int)MathF.Round((y - wfCy) * cellToGrid * yScale + halfN);
			if (gy < 2 || gy >= n - 2) continue;

			for (int x = 0; x < wf.Width; x++)
			{
				float e = wf.Edge[row + x];
				if (e <= 0f) continue;

				int gx = (int)MathF.Round((x - wfCx) * cellToGrid + halfN);
				if (gx < 2 || gx >= n - 2) continue;

				int gIdx = gy * n + gx;
				weightAcc[gIdx] += e;
				UnsquashDoubleAngle(wf.OrientU[row + x], wf.OrientV[row + x], yScale, out float uu, out float vv);
				obsU[gIdx] += uu;
				obsV[gIdx] += vv;
				hasPos[gIdx] = 1;

				if (gx < minGx) minGx = gx;
				if (gx > maxGx) maxGx = gx;
				if (gy < minGy) minGy = gy;
				if (gy > maxGy) maxGy = gy;
				count++;
			}
		}

		if (count < 16)
		{
			edgeSpecRe = edgeSpecIm = orientSpecRe = orientSpecIm = Array.Empty<float>();
			posEnergy = 0f;
			obsGridSpan = 0f;
			return false;
		}

		obsGridSpan = Math.Max(maxGx - minGx + 1, maxGy - minGy + 1);
		bool wantMacroVoid = obsGridSpan >= n * 0.24f && count >= 100;
		float[]? posWallsOnly = wantMacroVoid ? new float[total] : null;
		posEnergy = 0f;
		for (int i = 0; i < total; i++)
		{
			float w = weightAcc[i];
			if (w > 1e-4f)
			{
				float eNorm = MathF.Min(1f, w);
				obsEdge[i] = eNorm;
				if (posWallsOnly != null) posWallsOnly[i] = eNorm;
				float u = obsU[i] / w;
				float v = obsV[i] / w;
				float mag = MathF.Sqrt(u * u + v * v);
				if (mag > 0.15f)
				{
					obsU[i] = (u / mag) * eNorm;
					obsV[i] = (v / mag) * eNorm;
				}
				else
				{
					obsU[i] = 0f;
					obsV[i] = 0f;
				}
				posEnergy += eNorm;
			}
		}

		int gScale = Math.Max(1, n / 128);
		int pad = 7 * gScale;
		int bx0 = Math.Max(2, minGx - pad);
		int bx1 = Math.Min(n - 3, maxGx + pad);
		int by0 = Math.Max(2, minGy - pad);
		int by1 = Math.Min(n - 3, maxGy + pad);

		byte[] near2 = DilateMask(hasPos, n, bx0, by0, bx1, by1, 2 * gScale);
		byte[] near6 = DilateMask(hasPos, n, bx0, by0, bx1, by1, 6 * gScale);
		int haloCount = 0;
		for (int y = by0; y <= by1; y++)
		{
			int row = y * n;
			for (int x = bx0; x <= bx1; x++)
			{
				int idx = row + x;
				if (near6[idx] != 0 && near2[idx] == 0) haloCount++;
			}
		}
		if (haloCount > 0)
		{
			float negWeight = -MathF.Min(0.22f, (posEnergy * 0.48f) / haloCount);
			for (int y = by0; y <= by1; y++)
			{
				int row = y * n;
				for (int x = bx0; x <= bx1; x++)
				{
					int idx = row + x;
					if (near6[idx] != 0 && near2[idx] == 0) obsEdge[idx] = negWeight;
				}
			}
		}

		edgeSpecRe = obsEdge;
		edgeSpecIm = new float[total];
		Fft2D.Transform2D(edgeSpecRe, edgeSpecIm, n, inverse: false);

		orientSpecRe = obsU;
		orientSpecIm = obsV;
		Fft2D.Transform2D(orientSpecRe, orientSpecIm, n, inverse: false);

		// Zero-bias Outside-Void Wall Spectrum (positive walls only, correlated against outside-void penalty field!)
		if (posWallsOnly != null && posEnergy >= 25f)
		{
			macroBlobEnergy = posEnergy;
			macroBlobSpecRe = posWallsOnly;
			macroBlobSpecIm = new float[total];
			Fft2D.Transform2D(macroBlobSpecRe, macroBlobSpecIm, n, inverse: false);
		}

		return true;
	}

	private static List<(float Dx, float Dy)> SampleMacroOutlinePoints(
		ExtractedWireframe wf, float anchorWfX, float anchorWfY, int maxSamples)
	{
		var pts = new List<(float Dx, float Dy)>(maxSamples);
		int stride = wf.ActiveEdgePixels > maxSamples
			? Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt((float)wf.ActiveEdgePixels / maxSamples)))
			: 1;
		for (int y = 0; y < wf.Height; y += stride)
		{
			int row = y * wf.Width;
			for (int x = 0; x < wf.Width; x += stride)
			{
				if (wf.Edge[row + x] <= 0f) continue;
				pts.Add((x - anchorWfX, y - anchorWfY));
			}
		}
		return pts;
	}

	private static float EvaluateMacroOutlineContainment(
		List<(float Dx, float Dy)> macroOutline,
		OrientedTemplateSlice slice,
		float anchorGridX, float anchorGridY,
		float cellToGrid, float yScale)
	{
		int n = slice.GridSize;
		int inside = 0;
		for (int i = 0; i < macroOutline.Count; i++)
		{
			int gx = (int)MathF.Round(anchorGridX + macroOutline[i].Dx * cellToGrid);
			int gy = (int)MathF.Round(anchorGridY + macroOutline[i].Dy * cellToGrid * yScale);
			if ((uint)gx < (uint)n && (uint)gy < (uint)n && slice.DilatedWalkableMask[gy * n + gx] != 0)
			{
				inside++;
			}
		}
		return macroOutline.Count > 0 ? (float)inside / macroOutline.Count : 1f;
	}

	private static OrientationCandidate CorrelateSlice(
		OrientedTemplateSlice slice,
		float[] obsEdgeRe, float[] obsEdgeIm,
		float[] obsOrientRe, float[] obsOrientIm,
		float posEnergy,
		float[]? macroBlobRe, float[]? macroBlobIm, float macroBlobEnergy, float macroWeight,
		float scale,
		float playerOffsetGridX,
		float playerOffsetGridY,
		List<(float Dx, float Dy)>? macroOutline,
		float cellToGrid,
		float gridPerScreenPx,
		float yScale,
		MatchRequestOptions options)
	{
		int n = slice.GridSize;
		int total = n * n;
		int halfN = n / 2;

		float[] edgeCorrRe = new float[total];
		float[] edgeCorrIm = new float[total];
		Fft2D.CrossCorrelateSpectral(slice.EdgeSpecRe, slice.EdgeSpecIm, obsEdgeRe, obsEdgeIm, edgeCorrRe, edgeCorrIm, n);

		float[] orientCorrRe = new float[total];
		float[] orientCorrIm = new float[total];
		Fft2D.CrossCorrelateSpectral(slice.OrientSpecRe, slice.OrientSpecIm, obsOrientRe, obsOrientIm, orientCorrRe, orientCorrIm, n);

		float[]? macroCorrRe = null;
		float invMacroE = 0f;
		bool useMacro = macroBlobRe != null && macroBlobIm != null && macroBlobEnergy >= 25f && macroWeight > 0.01f;
		if (useMacro)
		{
			macroCorrRe = new float[total];
			float[] macroCorrIm = new float[total];
			Fft2D.CrossCorrelateSpectral(slice.SignedWalkSpecRe, slice.SignedWalkSpecIm, macroBlobRe!, macroBlobIm!, macroCorrRe, macroCorrIm, n);
			invMacroE = 1f / macroBlobEnergy;
		}

		float invEnergy = 1f / MathF.Max(1f, posEnergy);
		int margin = Math.Max(6, n / 12);
		float entranceRadiusSq = (n * 0.15f) * (n * 0.15f);
		bool hasMacroOrPrior =
			useMacro ||
			(macroOutline != null && macroOutline.Count >= 35) ||
			options.SpawnOffsetScreen.HasValue ||
			options.UseEntrancePrior ||
			(options.WalkedTrailScreenOffsets is { Count: >= 4 });

		if (!hasMacroOrPrior)
		{
			// Fast single-pass peak path when no macro silhouette or spawn/trail priors apply
			float bestScore = float.NegativeInfinity;
			float bestOrientOverlap = 0f, bestEdgeOverlap = 0f;
			float bestPx = halfN, bestPy = halfN;
			bool bestWalkable = false;

			for (int py = margin; py < n - margin; py++)
			{
				int ty = (py - halfN + n) & (n - 1);
				int corrRow = ty * n, tplRow = py * n;
				for (int px = margin; px < n - margin; px++)
				{
					int tx = (px - halfN + n) & (n - 1);
					int cIdx = corrRow + tx;
					float edgeOv = edgeCorrRe[cIdx] * invEnergy;
					if (edgeOv < 0.04f) continue;

					float orientOv = orientCorrRe[cIdx] * invEnergy;
					float locNorm = 1f / (0.90f + 0.32f * slice.LocalEnergy[tplRow + px]);
					float score = (0.64f * orientOv + 0.36f * edgeOv) * locNorm;

					int playerGridX = Math.Clamp((int)MathF.Round(px + playerOffsetGridX), 0, n - 1);
					int playerGridY = Math.Clamp((int)MathF.Round(py + playerOffsetGridY), 0, n - 1);
					bool walkable = IsWalkableNear(slice.WalkableMask, n, playerGridX, playerGridY);
					score += walkable ? 0.04f : -0.08f;

					if (score > bestScore)
					{
						bestScore = score;
						bestOrientOverlap = orientOv;
						bestEdgeOverlap = edgeOv;
						bestPx = Math.Clamp(px + playerOffsetGridX, 2f, n - 3f);
						bestPy = Math.Clamp(py + playerOffsetGridY, 2f, n - 3f);
						bestWalkable = walkable;
					}
				}
			}

			return new OrientationCandidate(
				slice.Orientation, bestScore, bestOrientOverlap, bestEdgeOverlap,
				scale, bestPx, bestPy, bestWalkable, false);
		}

		// Macro-Silhouette + Spawn-Origin + Trail Multi-Peak Re-Scoring Path:
		// Extracts Top-4 spatially distinct FFT peaks so a slightly noisy local wall peak can't beat the true global silhouette+spawn peak!
		float[] scoreMap = new float[total];
		Array.Fill(scoreMap, float.NegativeInfinity);
		float maxRaw = float.NegativeInfinity;

		for (int py = margin; py < n - margin; py++)
		{
			int ty = (py - halfN + n) & (n - 1);
			int corrRow = ty * n, tplRow = py * n;
			for (int px = margin; px < n - margin; px++)
			{
				int tx = (px - halfN + n) & (n - 1);
				int cIdx = corrRow + tx;
				float edgeOv = edgeCorrRe[cIdx] * invEnergy;
				if (edgeOv < 0.04f) continue;

				float orientOv = orientCorrRe[cIdx] * invEnergy;
				float locNorm = 1f / (0.90f + 0.32f * slice.LocalEnergy[tplRow + px]);
				float fineSc = (0.64f * orientOv + 0.36f * edgeOv) * locNorm;
				float sc = fineSc;
				if (useMacro)
				{
					// voidPenalty in [-1.0, 0.0]: ~0 when walls fit inside dilated footprint, strongly negative when poking into void!
					float voidPenalty = MathF.Min(0f, macroCorrRe![cIdx] * invMacroE);
					if (voidPenalty < -0.45f) continue;
					sc += macroWeight * voidPenalty;
				}
				int playerGridX = Math.Clamp((int)MathF.Round(px + playerOffsetGridX), 0, n - 1);
				int playerGridY = Math.Clamp((int)MathF.Round(py + playerOffsetGridY), 0, n - 1);
				sc += IsWalkableNear(slice.WalkableMask, n, playerGridX, playerGridY) ? 0.04f : -0.08f;
				scoreMap[tplRow + px] = sc;
				if (sc > maxRaw) maxRaw = sc;
			}
		}

		if (float.IsNegativeInfinity(maxRaw))
		{
			return new OrientationCandidate(slice.Orientation, float.NegativeInfinity, 0f, 0f, scale, halfN, halfN, false, false);
		}

		int gScale = Math.Max(1, n / 128);
		int nmsRadSq = (10 * gScale) * (10 * gScale);
		var peaks = new List<(int X, int Y, float Sc)>(4);
		float minPeakFloor = maxRaw - 0.16f;

		for (int k = 0; k < 4; k++)
		{
			float pkV = minPeakFloor;
			int pkX = -1, pkY = -1;
			for (int py = margin; py < n - margin; py++)
			{
				int row = py * n;
				for (int px = margin; px < n - margin; px++)
				{
					float v = scoreMap[row + px];
					if (v <= pkV) continue;
					bool near = false;
					for (int e = 0; e < peaks.Count; e++)
					{
						int dx = px - peaks[e].X, dy = py - peaks[e].Y;
						if (dx * dx + dy * dy < nmsRadSq) { near = true; break; }
					}
					if (!near) { pkV = v; pkX = px; pkY = py; }
				}
			}
			if (pkX < 0) break;
			peaks.Add((pkX, pkY, pkV));
		}

		float bestFinalScore = float.NegativeInfinity;
		float bestOrient = 0f, bestEdge = 0f;
		float bestPlayerX = halfN, bestPlayerY = halfN;
		bool bestWalk = false, bestEnt = false;

		foreach (var pk in peaks)
		{
			float sc = pk.Sc;
			float pGx = Math.Clamp(pk.X + playerOffsetGridX, 2f, n - 3f);
			float pGy = Math.Clamp(pk.Y + playerOffsetGridY, 2f, n - 3f);
			int pGxI = Math.Clamp((int)MathF.Round(pGx), 0, n - 1);
			int pGyI = Math.Clamp((int)MathF.Round(pGy), 0, n - 1);
			bool walkable = IsWalkableNear(slice.WalkableMask, n, pGxI, pGyI);

			// 1. Macro Revealed-Outline Silhouette Containment (penalty-only so shrunken scales NEVER gain artificial bonus!)
			if (macroOutline != null && macroOutline.Count >= 35)
			{
				float inRatio = EvaluateMacroOutlineContainment(macroOutline, slice, pk.X, pk.Y, cellToGrid, yScale);
				if (inRatio < 0.82f)
				{
					sc -= MathF.Min(0.18f, (0.82f - inRatio) * 0.55f);
				}
			}

			// 2. Spawn-Origin Entrance Disambiguation (breaks 180° & mirror symmetry on walls-only full-outline maps!)
			bool nearEntrance = false;
			if ((options.SpawnOffsetScreen.HasValue || options.UseEntrancePrior) && slice.Markers.Count > 0)
			{
				float spawnGx = pGx;
				float spawnGy = pGy;
				if (options.SpawnOffsetScreen.HasValue)
				{
					spawnGx += options.SpawnOffsetScreen.Value.DxScreen * gridPerScreenPx;
					spawnGy += options.SpawnOffsetScreen.Value.DyScreen * yScale * gridPerScreenPx;
				}
				int spX = Math.Clamp((int)MathF.Round(spawnGx), 0, n - 1);
				int spY = Math.Clamp((int)MathF.Round(spawnGy), 0, n - 1);
				float entBonus = ComputeEntranceBonus(slice.Markers, spX, spY, entranceRadiusSq, options.PreviousZoneName, out nearEntrance);
				sc += entBonus;
				if (options.UseEntrancePrior && !nearEntrance)
				{
					// Mild penalty if standing right at spawn yet projected far away from ALL zone entrances
					sc -= 0.05f;
				}
			}

			// 3. Walked-Trail Containment Verification
			if (options.WalkedTrailScreenOffsets is { Count: >= 4 } trailPts)
			{
				float trailIn = EvaluateTrailContainment(trailPts, slice, pGx, pGy, gridPerScreenPx, yScale);
				if (trailIn >= 0.82f) sc += 0.08f;
				else if (trailIn < 0.56f) sc -= 0.24f;
			}

			if (sc > bestFinalScore)
			{
				int cIdx = (((pk.Y - halfN + n) & (n - 1)) * n) + ((pk.X - halfN + n) & (n - 1));
				bestFinalScore = sc;
				bestEdge = edgeCorrRe[cIdx] * invEnergy;
				bestOrient = orientCorrRe[cIdx] * invEnergy;
				bestPlayerX = pGx;
				bestPlayerY = pGy;
				bestWalk = walkable;
				bestEnt = nearEntrance;
			}
		}

		return new OrientationCandidate(
			slice.Orientation, bestFinalScore, bestOrient, bestEdge,
			scale, bestPlayerX, bestPlayerY, bestWalk, bestEnt);
	}

	private static bool IsWalkableNear(byte[] mask, int n, int x, int y)
	{
		if (mask[y * n + x] != 0) return true;
		int rad = Math.Max(2, (n / 128) * 2);
		for (int dy = -rad; dy <= rad; dy++)
		{
			int ny = y + dy;
			if ((uint)ny >= (uint)n) continue;
			int row = ny * n;
			for (int dx = -rad; dx <= rad; dx++)
			{
				int nx = x + dx;
				if ((uint)nx < (uint)n && mask[row + nx] != 0) return true;
			}
		}
		return false;
	}

	private static float ComputeEntranceBonus(
		List<TemplateMarker> markers, int px, int py, float radiusSq, string? previousZoneName, out bool nearEntrance)
	{
		float bestBonus = 0f;
		nearEntrance = false;
		bool hasPrev = !string.IsNullOrWhiteSpace(previousZoneName);

		for (int i = 0; i < markers.Count; i++)
		{
			var m = markers[i];
			if (!m.IsEntrance && !m.IsWaypoint) continue;

			float dx = px - m.GridX;
			float dy = py - m.GridY;
			float d2 = dx * dx + dy * dy;
			if (d2 > radiusSq) continue;

			float falloff = 1f - MathF.Sqrt(d2 / radiusSq);
			bool matchesPrev = hasPrev &&
			                   (m.ResolvedTitle.Contains(previousZoneName!, StringComparison.OrdinalIgnoreCase) ||
			                    previousZoneName!.Contains(m.ResolvedTitle, StringComparison.OrdinalIgnoreCase) ||
			                    m.RawTitle.Contains(previousZoneName!, StringComparison.OrdinalIgnoreCase));

			float bonus = (matchesPrev ? 0.26f : 0.08f) * falloff;
			if (bonus > bestBonus) { bestBonus = bonus; nearEntrance = true; }
		}
		return bestBonus;
	}

	private static byte[] DilateMask(byte[] src, int n, int x0, int y0, int x1, int y1, int rad)
	{
		byte[] tmp = new byte[n * n];
		byte[] dst = new byte[n * n];
		int ex0 = Math.Max(0, x0 - rad);
		int ex1 = Math.Min(n - 1, x1 + rad);
		int ey0 = Math.Max(0, y0 - rad);
		int ey1 = Math.Min(n - 1, y1 + rad);

		for (int y = ey0; y <= ey1; y++)
		{
			int row = y * n;
			int cnt = 0;
			for (int x = ex0; x <= Math.Min(ex1, ex0 + rad); x++) cnt += src[row + x];
			for (int x = ex0; x <= ex1; x++)
			{
				if (cnt > 0) tmp[row + x] = 1;
				int outX = x - rad; if (outX >= ex0) cnt -= src[row + outX];
				int inX = x + rad + 1; if (inX <= ex1) cnt += src[row + inX];
			}
		}

		for (int x = x0; x <= x1; x++)
		{
			int cnt = 0;
			for (int y = ey0; y <= Math.Min(ey1, ey0 + rad); y++) cnt += tmp[y * n + x];
			for (int y = ey0; y <= ey1; y++)
			{
				if (y >= y0 && y <= y1 && cnt > 0) dst[y * n + x] = 1;
				int outY = y - rad; if (outY >= ey0) cnt -= tmp[outY * n + x];
				int inY = y + rad + 1; if (inY <= ey1) cnt += tmp[inY * n + x];
			}
		}
		return dst;
	}

	private static AlignmentResult NoMapResult(long elapsedMs, int edgePixels) => new()
	{
		Status = AlignMatchStatus.NoMapDetected,
		DetectedSource = MapCaptureSource.None,
		Best = new OrientationCandidate(new MapOrientation(false, 0), 0, 0, 0, 1, 0, 0, false, false),
		RankedCandidates = new List<OrientationCandidate>(),
		ConfidencePercent = 0,
		Margin = 0,
		ActiveEdgePixels = edgePixels,
		ElapsedMs = elapsedMs,
		Summary = "未检测到清晰的地图轮廓（可打开 Tab 大地图或走几步后按 F8）",
	};
}
