using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AtlasDesktop.AutoAlign;

internal static class TrackingBenchmark
{
	private readonly record struct Vec2(float X, float Y);

	static int Main(string[] args)
	{
		Console.OutputEncoding = Encoding.UTF8;
		string mapRoot = args.Length > 0
			? args[0]
			: (Environment.GetEnvironmentVariable("POE2_MAP_ROOT")
			   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "新建文件夹", "data", "task-maps"));
		string map08 = Path.Combine(mapRoot, "1", "08.svg");
		string map04 = Path.Combine(mapRoot, "1", "04.svg");
		string realImg = Environment.GetEnvironmentVariable("POE2_REAL_IMG") ?? "";

		var rng = new Random(20261225);
		PreparedSvgTemplate tpl08 = SvgTemplateBuilder.LoadOrGet(map08);
		var polys08 = LoadPolygons(map08, out float cx08, out float cy08);
		MapOrientation gt08 = new MapOrientation(FlipHorizontal: true, RotationDegrees: 135);
		OrientedTemplateSlice slice08 = tpl08.Slices.First(s => s.Orientation == gt08);

		// Build a realistic 24-step walkable corridor path through 伴侣寝宫!
		var walkPath = BuildWalkablePath(slice08, startMinDistFromCenter: 8, steps: 24, stepLenGrid: 2.2f);
		Console.WriteLine($"Loaded 1/08.svg (伴侣寝宫): {tpl08.ContentWidth:F0}x{tpl08.ContentHeight:F0}, svgPerGrid={tpl08.SvgUnitsPerGridPixel:F2}, pathLen={walkPath.Count}");

		// === TEST 1: Stationary under heavy changing 3D noise + blue spell bursts ===
		Console.WriteLine("\n=== TEST 1: Stationary Drift under Changing 3D Blue Crypt Noise (1/08.svg, 15 frames) ===");
		{
			var tracker = new PlayerPositionTracker();
			var startPt = walkPath[4];
			byte[] f0 = RenderFrame(polys08, cx08, cy08, tpl08, gt08, startPt.X, startPt.Y, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 290f, jitterPx: 1.4f, blueNoiseBursts: 8, rng);
			var align0 = MapOrientationMatcher.MatchFullFrame(f0, 1920, 1080, tpl08);
			Console.WriteLine($"  Seed Align: {align0.Status} {align0.Best.Orientation.DisplayLabel} conf={align0.ConfidencePercent}% seedGrid=({align0.Best.PlayerGridX:F1},{align0.Best.PlayerGridY:F1}) vs GT=({startPt.X:F1},{startPt.Y:F1})");
			var seeded = tracker.SeedFromAlignment(tpl08, align0);
			float initGx = seeded.GridX, initGy = seeded.GridY;
			float maxDrift = 0f;
			long totalMs = 0;

			for (int t = 0; t < 15; t++)
			{
				byte[] ft = RenderFrame(polys08, cx08, cy08, tpl08, gt08, startPt.X, startPt.Y, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 290f + t * 2f, jitterPx: 1.4f, blueNoiseBursts: 14, rng);
				var snap = tracker.TrackFrame(ft, 1920, 1080, tpl08, gt08, 1.09f, null);
				if (snap != null)
				{
					totalMs += snap.ElapsedMs;
					float drift = MathF.Sqrt((snap.GridX - initGx) * (snap.GridX - initGx) + (snap.GridY - initGy) * (snap.GridY - initGy));
					if (drift > maxDrift) maxDrift = drift;
				}
			}
			Console.WriteLine($"  => Stationary Max Drift = {maxDrift:F3} grid cells ({maxDrift * tpl08.SvgUnitsPerGridPixel:F1} SVG units) | avg {totalMs / 15.0:F1} ms | {(maxDrift < 0.8f ? "PASS" : "FAIL")}");
		}

		// === TEST 2: Smooth 20-step walking trajectory + 4-frame mid-walk pause (Tab overlay) ===
		Console.WriteLine("\n=== TEST 2: 20-Step Corridor Walk + Mid-Walk Pause on 1/08.svg (Tab Overlay + Jitter + Noise) ===");
		{
			var tracker = new PlayerPositionTracker();
			var schedule = new List<Vec2>();
			for (int i = 0; i < 10 && i < walkPath.Count; i++) schedule.Add(walkPath[i]);
			for (int p = 0; p < 4; p++) schedule.Add(walkPath[9]); // stand still fighting for 4 ticks!
			for (int i = 10; i < 20 && i < walkPath.Count; i++) schedule.Add(walkPath[i]);

			byte[] f0 = RenderFrame(polys08, cx08, cy08, tpl08, gt08, schedule[0].X, schedule[0].Y, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 280f, jitterPx: 1.4f, blueNoiseBursts: 8, rng);
			var align0 = MapOrientationMatcher.MatchFullFrame(f0, 1920, 1080, tpl08);
			tracker.SeedFromAlignment(tpl08, align0);

			float sumErr = 0f, maxErr = 0f;
			int jumps = 0, valid = 0;
			float prevGx = align0.Best.PlayerGridX, prevGy = align0.Best.PlayerGridY;
			long totalMs = 0;
			float pauseDrift = 0f;
			float pauseStartGx = 0f, pauseStartGy = 0f;

			for (int t = 1; t < schedule.Count; t++)
			{
				var gt = schedule[t];
				byte[] ft = RenderFrame(polys08, cx08, cy08, tpl08, gt08, gt.X, gt.Y, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 280f + t * 5f, jitterPx: 1.4f, blueNoiseBursts: 10, rng);
				var snap = tracker.TrackFrame(ft, 1920, 1080, tpl08, gt08, 1.09f, null);
				if (snap == null) continue;
				valid++;
				totalMs += snap.ElapsedMs;
				float err = MathF.Sqrt((snap.GridX - gt.X) * (snap.GridX - gt.X) + (snap.GridY - gt.Y) * (snap.GridY - gt.Y));
				float step = MathF.Sqrt((snap.GridX - prevGx) * (snap.GridX - prevGx) + (snap.GridY - prevGy) * (snap.GridY - prevGy));
				if (step > 6.5f) jumps++;
				prevGx = snap.GridX; prevGy = snap.GridY;
				sumErr += err;
				if (err > maxErr) maxErr = err;
				if (t == 10) { pauseStartGx = snap.GridX; pauseStartGy = snap.GridY; }
				if (t >= 11 && t <= 13)
				{
					float pd = MathF.Sqrt((snap.GridX - pauseStartGx) * (snap.GridX - pauseStartGx) + (snap.GridY - pauseStartGy) * (snap.GridY - pauseStartGy));
					if (pd > pauseDrift) pauseDrift = pd;
				}
				Console.WriteLine($"    t={t,2} GT=({gt.X,5:F1},{gt.Y,5:F1}) -> Est=({snap.GridX,5:F1},{snap.GridY,5:F1}) err={err:F2} step={step:F2} conf={snap.ConfidencePercent,2}% src={snap.Source} {snap.ElapsedMs}ms");
			}
			float meanErr = valid > 0 ? sumErr / valid : 99f;
			Console.WriteLine($"  => Mean Err={meanErr:F2} | Max Err={maxErr:F2} | Pause Drift={pauseDrift:F3} | Jumps={jumps} | avg {totalMs / Math.Max(1.0, valid):F1} ms | {(meanErr < 2.5f && maxErr < 4.5f && jumps == 0 ? "PASS" : "FAIL")}");
		}

		// === TEST 3: Slow Walk Accumulation (0.35 grid cells / ~4 screen px per tick for 14 ticks) ===
		Console.WriteLine("\n=== TEST 3: Slow Walk Accumulation (No Deadband Swallowing, 0.35 grid/tick x 14) ===");
		{
			var tracker = new PlayerPositionTracker();
			var pA = walkPath[2];
			var pB = walkPath[7];
			float dirX = pB.X - pA.X, dirY = pB.Y - pA.Y;
			float len = MathF.Sqrt(dirX * dirX + dirY * dirY);
			dirX /= len; dirY /= len;

			byte[] f0 = RenderFrame(polys08, cx08, cy08, tpl08, gt08, pA.X, pA.Y, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 300f, jitterPx: 1.0f, blueNoiseBursts: 6, rng);
			var align0 = MapOrientationMatcher.MatchFullFrame(f0, 1920, 1080, tpl08);
			tracker.SeedFromAlignment(tpl08, align0);

			float finalErr = 99f, movedTotal = 0f;
			float startEstX = align0.Best.PlayerGridX, startEstY = align0.Best.PlayerGridY;
			for (int t = 1; t <= 14; t++)
			{
				float gx = pA.X + dirX * (0.38f * t);
				float gy = pA.Y + dirY * (0.38f * t);
				byte[] ft = RenderFrame(polys08, cx08, cy08, tpl08, gt08, gx, gy, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 300f, jitterPx: 1.0f, blueNoiseBursts: 6, rng);
				var snap = tracker.TrackFrame(ft, 1920, 1080, tpl08, gt08, 1.09f, null);
				if (snap != null)
				{
					finalErr = MathF.Sqrt((snap.GridX - gx) * (snap.GridX - gx) + (snap.GridY - gy) * (snap.GridY - gy));
					movedTotal = MathF.Sqrt((snap.GridX - startEstX) * (snap.GridX - startEstX) + (snap.GridY - startEstY) * (snap.GridY - startEstY));
				}
			}
			float expectedMove = 0.38f * 14;
			Console.WriteLine($"  => Expected Move={expectedMove:F2} | Tracked Move={movedTotal:F2} | Final Err={finalErr:F2} | {(movedTotal >= expectedMove * 0.65f && finalErr < 2.2f ? "PASS" : "FAIL")}");
		}

		// === TEST 4: Corner Minimap Walking WITH Heavy Blue 3D Crypt Noise in Center (Tab CLOSED!) ===
		Console.WriteLine("\n=== TEST 4: Corner Minimap Walking + Intense Blue 3D Crypt Noise in Center (Tab CLOSED!) ===");
		{
			var tracker = new PlayerPositionTracker();
			// Notice: calibratedCornerScale is NULL (tests auto-learning Corner scale independently of Tab!)
			byte[] f0 = RenderFrame(polys08, cx08, cy08, tpl08, gt08, walkPath[0].X, walkPath[0].Y, 1920, 1080, 1.28f, isCorner: true, revealRadPx: 135f, jitterPx: 1.2f, blueNoiseBursts: 28, rng);
			var align0 = MapOrientationMatcher.MatchFullFrame(f0, 1920, 1080, tpl08);
			Console.WriteLine($"  Init Corner Align: {align0.Status} src={align0.DetectedSource} orient={align0.Best.Orientation.DisplayLabel} conf={align0.ConfidencePercent}% scale={align0.Best.MatchedScale:F2}");
			tracker.SeedFromAlignment(tpl08, align0);

			float sumErr = 0f, maxErr = 0f;
			int cornerPicks = 0, total = 0, jumps = 0;
			float prevGx = align0.Best.PlayerGridX, prevGy = align0.Best.PlayerGridY;

			for (int t = 1; t <= 14 && t < walkPath.Count; t++)
			{
				var gt = walkPath[t];
				byte[] ft = RenderFrame(polys08, cx08, cy08, tpl08, gt08, gt.X, gt.Y, 1920, 1080, 1.28f, isCorner: true, revealRadPx: 135f, jitterPx: 1.2f, blueNoiseBursts: 28, rng);
				var snap = tracker.TrackFrame(ft, 1920, 1080, tpl08, gt08, calibratedTabScale: 1.09f, calibratedCornerScale: null);
				if (snap == null) continue;
				total++;
				if (snap.Source == MapCaptureSource.CornerMinimap) cornerPicks++;
				float err = MathF.Sqrt((snap.GridX - gt.X) * (snap.GridX - gt.X) + (snap.GridY - gt.Y) * (snap.GridY - gt.Y));
				float step = MathF.Sqrt((snap.GridX - prevGx) * (snap.GridX - prevGx) + (snap.GridY - prevGy) * (snap.GridY - prevGy));
				if (step > 6.5f) jumps++;
				prevGx = snap.GridX; prevGy = snap.GridY;
				sumErr += err;
				if (err > maxErr) maxErr = err;
			}
			float meanErr = total > 0 ? sumErr / total : 99f;
			Console.WriteLine($"  => Corner Picks={cornerPicks}/{total} | Mean Err={meanErr:F2} | Max Err={maxErr:F2} | Jumps={jumps} | {(cornerPicks >= total - 1 && meanErr < 3.0f && jumps == 0 ? "PASS" : "FAIL")}");
		}

		// === TEST 5: Real PoE2 Screenshot (1/04.svg 阴森网道) ===
		Console.WriteLine("\n=== TEST 5: Real PoE2 Screenshot Regression (1/04.svg 阴森网道) ===");
		{
			PreparedSvgTemplate tpl04 = SvgTemplateBuilder.LoadOrGet(map04);
			var (bgra, w, h) = GameScreenCapture.LoadImageFileAsBgra(realImg);
			var align = MapOrientationMatcher.MatchFullFrame(bgra, w, h, tpl04);
			var tracker = new PlayerPositionTracker();
			var seed = tracker.SeedFromAlignment(tpl04, align);
			var track1 = tracker.TrackFrame(bgra, w, h, tpl04, align.Best.Orientation, align.Best.MatchedScale, null);
			var track2 = tracker.TrackFrame(bgra, w, h, tpl04, align.Best.Orientation, align.Best.MatchedScale, null);
			float drift = track1 != null && track2 != null
				? MathF.Sqrt((track2.GridX - track1.GridX) * (track2.GridX - track1.GridX) + (track2.GridY - track1.GridY) * (track2.GridY - track1.GridY))
				: 99f;
			Console.WriteLine($"  Align : {align.Status} | {align.Best.Orientation.DisplayLabel} | conf={align.ConfidencePercent}% | margin={align.Margin:F3} | {align.ElapsedMs}ms");
			Console.WriteLine($"  Seed  : Svg=({seed.SvgX:F1},{seed.SvgY:F1}) Grid=({seed.GridX:F1},{seed.GridY:F1})");
			Console.WriteLine($"  Track1: Svg=({track1?.SvgX:F1},{track1?.SvgY:F1}) Grid=({track1?.GridX:F1},{track1?.GridY:F1}) conf={track1?.ConfidencePercent}% {track1?.ElapsedMs}ms");
			Console.WriteLine($"  Track2: Svg=({track2?.SvgX:F1},{track2?.SvgY:F1}) drift={drift:F4} | {(align.Status == AlignMatchStatus.Locked && align.Best.Orientation == new MapOrientation(true, 135) && drift < 0.05f ? "PASS" : "FAIL")}");
		}

		// === TEST 6: Snowy Clearfell (1/01.svg) Stationary + Fake Orange Fire Sparks & Blue Ice Crystals (reproduces live /api/state bug!) ===
		Console.WriteLine("\n=== TEST 6: Snowy Clearfell (1/01.svg) Stationary + Fake Orange Fire & Blue Ice Sparks (15 frames) ===");
		{
			string map01 = Path.Combine(mapRoot, "1", "01.svg");
			PreparedSvgTemplate tpl01 = SvgTemplateBuilder.LoadOrGet(map01);
			var polys01 = LoadPolygons(map01, out float cx01, out float cy01);
			MapOrientation gt01 = new MapOrientation(true, 135);
			OrientedTemplateSlice slice01 = tpl01.Slices.First(s => s.Orientation == gt01);
			var path01 = BuildWalkablePath(slice01, startMinDistFromCenter: 8, steps: 6, stepLenGrid: 2.0f);
			var pt = path01[2];

			var trackerOk = new PlayerPositionTracker();
			var trackerWrong = new PlayerPositionTracker();
			byte[] f0 = RenderFrame(polys01, cx01, cy01, tpl01, gt01, pt.X, pt.Y, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 270f, jitterPx: 1.2f, blueNoiseBursts: 10, rng);
			var align0 = MapOrientationMatcher.MatchFullFrame(f0, 1920, 1080, tpl01);
			var seedOk = trackerOk.SeedFromAlignment(tpl01, align0);
			var wrongOri = new MapOrientation(true, 0);
			var wrongAlign = new AlignmentResult {
				Status = AlignMatchStatus.Ambiguous, DetectedSource = MapCaptureSource.TabOverlay,
				Best = new OrientationCandidate(wrongOri, 0.3f, 0.2f, 0.3f, 1.09f, pt.X, pt.Y, true, false),
				RankedCandidates = new List<OrientationCandidate>(), ConfidencePercent = 39, Margin = 0.02f, ActiveEdgePixels = 200, ElapsedMs = 10, Summary = ""
			};
			var seedWrong = trackerWrong.SeedFromAlignment(tpl01, wrongAlign);

			float maxDriftOk = 0f, maxDriftWrong = 0f;
			int tpOk = 0, tpWrong = 0;

			for (int t = 0; t < 15; t++)
			{
				byte[] ft = RenderFrame(polys01, cx01, cy01, tpl01, gt01, pt.X, pt.Y, 1920, 1080, 1.09f, isCorner: false, revealRadPx: 270f, jitterPx: 1.2f, blueNoiseBursts: 22, rng);
				for (int k = 0; k < 4; k++)
				{
					int fx = rng.Next(750, 1220), fy = rng.Next(320, 720);
					for (int dy = -5; dy <= 5; dy++)
						for (int dx = -4; dx <= 4; dx++)
							BlendPixel(ft, 1920, 1080, fx + dx, fy + dy, 235f, 115f, 25f, 0.95f);
					int ix = rng.Next(750, 1220), iy = rng.Next(320, 720);
					for (int dy = -4; dy <= 4; dy++)
						for (int dx = -3; dx <= 3; dx++)
							BlendPixel(ft, 1920, 1080, ix + dx, iy + dy, 70f, 195f, 235f, 0.95f);
				}

				var sOk = trackerOk.TrackFrame(ft, 1920, 1080, tpl01, gt01, 1.09f, null);
				if (sOk != null)
				{
					float d = MathF.Sqrt((sOk.GridX - seedOk.GridX) * (sOk.GridX - seedOk.GridX) + (sOk.GridY - seedOk.GridY) * (sOk.GridY - seedOk.GridY));
					if (d > maxDriftOk) maxDriftOk = d;
					if (d > 6f) tpOk++;
				}
				var sWr = trackerWrong.TrackFrame(ft, 1920, 1080, tpl01, wrongOri, 1.09f, null);
				if (sWr != null)
				{
					float d = MathF.Sqrt((sWr.GridX - seedWrong.GridX) * (sWr.GridX - seedWrong.GridX) + (sWr.GridY - seedWrong.GridY) * (sWr.GridY - seedWrong.GridY));
					if (d > maxDriftWrong) maxDriftWrong = d;
					if (d > 6f) tpWrong++;
				}
			}
			Console.WriteLine($"  => Clearfell Correct-Ori Fake-Icon Stress: Max Drift={maxDriftOk:F3} | Teleports={tpOk} | {(maxDriftOk < 0.5f && tpOk == 0 ? "PASS" : "FAIL")}");
			Console.WriteLine($"  => Clearfell Wrong-Ori   Fake-Icon Stress: Max Drift={maxDriftWrong:F3} | Teleports={tpWrong} | {(maxDriftWrong < 0.5f && tpWrong == 0 ? "PASS" : "FAIL")}");
		}

		return 0;
	}

	private static List<Vec2> BuildWalkablePath(OrientedTemplateSlice slice, int startMinDistFromCenter, int steps, float stepLenGrid)
	{
		int n = slice.GridSize;
		int half = n / 2;
		// Find a walkable pixel well inside the map near center
		int sx = half, sy = half;
		for (int r = startMinDistFromCenter; r < n / 3; r++)
		{
			bool found = false;
			for (int a = 0; a < 36; a++)
			{
				int x = half + (int)(MathF.Cos(a * 0.174f) * r);
				int y = half + (int)(MathF.Sin(a * 0.174f) * r);
				if (x > 16 && x < n - 16 && y > 16 && y < n - 16 && slice.WalkableMask[y * n + x] != 0)
				{
					sx = x; sy = y; found = true; break;
				}
			}
			if (found) break;
		}

		// BFS to get a long winding corridor path on WalkableMask
		int[] parent = new int[n * n];
		Array.Fill(parent, -1);
		int[] dist = new int[n * n];
		Array.Fill(dist, -1);
		var q = new Queue<int>();
		int startIdx = sy * n + sx;
		dist[startIdx] = 0;
		q.Enqueue(startIdx);
		int farthest = startIdx;

		int[] dx4 = { 1, -1, 0, 0 };
		int[] dy4 = { 0, 0, 1, -1 };
		while (q.Count > 0)
		{
			int cur = q.Dequeue();
			if (dist[cur] > dist[farthest]) farthest = cur;
			if (dist[cur] >= 90) continue;
			int cx = cur % n, cy = cur / n;
			for (int k = 0; k < 4; k++)
			{
				int nx = cx + dx4[k], ny = cy + dy4[k];
				if (nx < 10 || nx >= n - 10 || ny < 10 || ny >= n - 10) continue;
				int ni = ny * n + nx;
				if (dist[ni] == -1 && slice.WalkableMask[ni] != 0)
				{
					dist[ni] = dist[cur] + 1;
					parent[ni] = cur;
					q.Enqueue(ni);
				}
			}
		}

		var raw = new List<Vec2>();
		for (int cur = farthest; cur != -1; cur = parent[cur])
			raw.Add(new Vec2(cur % n, cur / n));
		raw.Reverse();

		// Resample along raw path with exact stepLenGrid spacing
		var sampled = new List<Vec2> { raw[0] };
		float accum = 0f;
		for (int i = 1; i < raw.Count && sampled.Count < steps; i++)
		{
			float d = MathF.Sqrt((raw[i].X - raw[i - 1].X) * (raw[i].X - raw[i - 1].X) + (raw[i].Y - raw[i - 1].Y) * (raw[i].Y - raw[i - 1].Y));
			accum += d;
			if (accum >= stepLenGrid)
			{
				sampled.Add(raw[i]);
				accum = 0f;
			}
		}
		return sampled;
	}

	private static byte[] RenderFrame(
		List<List<Vec2>> polys,
		float cxSvg, float cySvg,
		PreparedSvgTemplate tpl,
		MapOrientation gt,
		float playerGridX, float playerGridY,
		int frameW, int frameH,
		float svgUnitsPer1080Px,
		bool isCorner,
		float revealRadPx,
		float jitterPx,
		int blueNoiseBursts,
		Random rng)
	{
		byte[] bgra = new byte[frameW * frameH * 4];
		// Moody dark blue-gray tomb background + noisy blue spell/stone streaks!
		for (int y = 0; y < frameH; y++)
		{
			float ny = y * 0.018f;
			int row = y * frameW;
			for (int x = 0; x < frameW; x++)
			{
				float nx = x * 0.018f;
				float wave = 0.5f + 0.5f * MathF.Sin(nx * 1.6f + MathF.Cos(ny * 1.4f));
				int noise = rng.Next(17) - 8;
				int idx = (row + x) * 4;
				bgra[idx] = (byte)Math.Clamp(34 + (int)(wave * 34) + noise, 0, 255);     // B
				bgra[idx + 1] = (byte)Math.Clamp(30 + (int)(wave * 28) + noise, 0, 255); // G
				bgra[idx + 2] = (byte)Math.Clamp(26 + (int)(wave * 24) + noise, 0, 255); // R
				bgra[idx + 3] = 255;
			}
		}

		// Inject random moving blue 3D crypt stone edges & frost spells across center screen!
		for (int b = 0; b < blueNoiseBursts; b++)
		{
			int bx = rng.Next((int)(frameW * 0.18), (int)(frameW * 0.78));
			int by = rng.Next((int)(frameH * 0.14), (int)(frameH * 0.74));
			int len = rng.Next(25, 75);
			double ang = rng.NextDouble() * Math.PI * 2;
			float dx = (float)Math.Cos(ang), dy = (float)Math.Sin(ang);
			for (int s = 0; s < len; s++)
			{
				int px = bx + (int)(dx * s);
				int py = by + (int)(dy * s);
				BlendPixel(bgra, frameW, frameH, px, py, 105f, 138f, 178f, 0.70f);
			}
		}

		// Exact player screen center matching PoE2!
		int clipX0, clipY0, clipX1, clipY1;
		float playerScreenX, playerScreenY;
		if (isCorner)
		{
			int size = Math.Clamp((int)MathF.Round(frameH * 0.254f), 140, Math.Min(frameW / 3, frameH / 2));
			int rMargin = Math.Max(4, (int)MathF.Round(frameW * 0.004f));
			int tMargin = Math.Max(4, (int)MathF.Round(frameH * 0.007f));
			clipX0 = frameW - rMargin - size;
			clipY0 = tMargin + (int)(size * 0.05);
			clipX1 = frameW - rMargin;
			clipY1 = tMargin + size;
			playerScreenX = clipX0 + size * 0.50f;
			playerScreenY = tMargin + size * 0.50f;
		}
		else
		{
			clipX0 = (int)(frameW * 0.14);
			clipY0 = (int)(frameH * 0.10);
			clipX1 = (int)(frameW * 0.80);
			clipY1 = (int)(frameH * 0.78);
			playerScreenX = frameW * 0.50f;
			playerScreenY = frameH * 0.48f;
		}

		// Convert exact GT player grid -> rotated SVG offset
		float half = (tpl.GridSize - 1) * 0.5f;
		float playerOffX = (playerGridX - half) * tpl.SvgUnitsPerGridPixel;
		float playerOffY = (playerGridY - half) * tpl.SvgUnitsPerGridPixel;
		float svgUnitsPerPx = svgUnitsPer1080Px * (1080f / frameH);

		double rad = gt.RotationDegrees * Math.PI / 180.0;
		float cosA = (float)Math.Cos(rad);
		float sinA = (float)Math.Sin(rad);
		float flipSign = gt.FlipHorizontal ? -1f : 1f;
		float revealRadSq = revealRadPx * revealRadPx;

		const float lineR = 136f, lineG = 176f, lineB = 226f;
		foreach (var poly in polys)
		{
			for (int i = 0; i < poly.Count; i++)
			{
				Vec2 a = ToScreen(poly[i], cxSvg, cySvg, flipSign, cosA, sinA, playerOffX, playerOffY, svgUnitsPerPx, playerScreenX, playerScreenY, jitterPx);
				Vec2 b = ToScreen(poly[(i + 1) % poly.Count], cxSvg, cySvg, flipSign, cosA, sinA, playerOffX, playerOffY, svgUnitsPerPx, playerScreenX, playerScreenY, jitterPx);
				float dx = b.X - a.X, dy = b.Y - a.Y;
				int steps = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy)));
				for (int s = 0; s <= steps; s++)
				{
					float t = (float)s / steps;
					int px = (int)MathF.Round(a.X + dx * t);
					int py = (int)MathF.Round(a.Y + dy * t);
					if (px < clipX0 || px >= clipX1 || py < clipY0 || py >= clipY1) continue;
					float rx = px - playerScreenX, ry = py - playerScreenY;
					if (rx * rx + ry * ry > revealRadSq) continue;
					BlendPixel(bgra, frameW, frameH, px, py, lineR, lineG, lineB, 0.72f);
					if (px + 1 < clipX1) BlendPixel(bgra, frameW, frameH, px + 1, py, lineR, lineG, lineB, 0.45f);
					if (py + 1 < clipY1) BlendPixel(bgra, frameW, frameH, px, py + 1, lineR, lineG, lineB, 0.45f);
				}
			}
		}

		return bgra;
	}

	private static Vec2 ToScreen(
		Vec2 p, float cx, float cy, float flipSign, float cosA, float sinA,
		float playerOffX, float playerOffY, float svgUnitsPerPx,
		float playerScreenX, float playerScreenY, float jitterPx)
	{
		float u = (p.X - cx) * flipSign;
		float v = p.Y - cy;
		float rx = u * cosA - v * sinA;
		float ry = u * sinA + v * cosA;
		// Deterministic world-locked procedural jitter (same wall keeps its shape as player walks!)
		float jx = jitterPx * MathF.Sin(rx * 0.03f + 1.1f);
		float jy = jitterPx * MathF.Cos(ry * 0.03f + 2.3f);
		return new Vec2((rx - playerOffX) / svgUnitsPerPx + playerScreenX + jx,
		                (ry - playerOffY) / svgUnitsPerPx + playerScreenY + jy);
	}

	private static void BlendPixel(byte[] bgra, int w, int h, int x, int y, float r, float g, float b, float alpha)
	{
		if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
		int idx = (y * w + x) * 4;
		float inv = 1f - alpha;
		bgra[idx] = (byte)Math.Clamp((int)(bgra[idx] * inv + b * alpha), 0, 255);
		bgra[idx + 1] = (byte)Math.Clamp((int)(bgra[idx + 1] * inv + g * alpha), 0, 255);
		bgra[idx + 2] = (byte)Math.Clamp((int)(bgra[idx + 2] * inv + r * alpha), 0, 255);
		bgra[idx + 3] = 255;
	}

	private static List<List<Vec2>> LoadPolygons(string svgPath, out float cx, out float cy)
	{
		XElement root = XDocument.Load(svgPath).Root!;
		string href = root.Descendants()
			.First(e => e.Name.LocalName == "image" && (e.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value ?? "").StartsWith("data:image/svg+xml;base64,"))
			.Attributes().First(a => a.Name.LocalName == "href").Value;
		string inner = Encoding.UTF8.GetString(Convert.FromBase64String(href.Split(',', 2)[1]));
		string d = XDocument.Parse(inner).Descendants().First(e => e.Name.LocalName == "path").Attribute("d")!.Value;

		var polys = new List<List<Vec2>>();
		List<Vec2>? cur = null;
		foreach (Match m in Regex.Matches(d, @"([MLZ])(?:([0-9.\-]+),([0-9.\-]+))?"))
		{
			char cmd = m.Groups[1].Value[0];
			if (cmd == 'Z') { if (cur != null && cur.Count >= 3) polys.Add(cur); cur = null; }
			else
			{
				float x = float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
				float y = float.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
				if (cmd == 'M') { if (cur != null && cur.Count >= 3) polys.Add(cur); cur = new List<Vec2> { new(x, y) }; }
				else { cur ??= new List<Vec2>(); cur.Add(new Vec2(x, y)); }
			}
		}
		if (cur != null && cur.Count >= 3) polys.Add(cur);

		float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
		foreach (var poly in polys)
			foreach (var p in poly)
			{
				if (p.X < minX) minX = p.X;
				if (p.Y < minY) minY = p.Y;
				if (p.X > maxX) maxX = p.X;
				if (p.Y > maxY) maxY = p.Y;
			}
		cx = (minX + maxX) * 0.5f;
		cy = (minY + maxY) * 0.5f;
		return polys;
	}
}
