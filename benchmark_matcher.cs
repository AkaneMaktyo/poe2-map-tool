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

internal static class BenchmarkProgram
{
	private readonly record struct Vec2(float X, float Y);

	static int Main(string[] args)
	{
		Console.OutputEncoding = Encoding.UTF8;
		string mapRoot = args.Length > 0
			? args[0]
			: (Environment.GetEnvironmentVariable("POE2_MAP_ROOT")
			   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "新建文件夹", "data", "task-maps"));
		string[] sampleMaps =
		{
			@"1\01.svg", @"1\02.svg", @"1\03.svg", @"1\04.svg", @"1\06.svg", @"1\10.svg", @"1\12.svg", @"1\15.svg",
			@"2\01.svg", @"2\03.svg", @"2\06.svg", @"2\11.svg", @"2\13.svg",
			@"3\01.svg", @"3\04.svg", @"3\08.svg", @"3\12.svg",
			@"4\02.svg", @"4\06.svg", @"4\10.svg",
			@"5\01.svg", @"5\05.svg", @"5\14.svg",
			@"6\02.svg", @"6\06.svg",
		};

		var rng = new Random(20261225);

		Console.WriteLine("=== SUITE 1: Exact All-16 D8 Transform Sign & 45-Deg Reflection Check (1/03.svg 红谷) ===");
		TestAll16Orientations(Path.Combine(mapRoot, @"1\03.svg"), rng);

		Console.WriteLine("\n=== SUITE 2: Realistic PoE2 Tab Overlay (Partial 35% Fog-of-War + Noisy 3D BG + Procedural Jitter + Random Zoom) ===");
		RunSuite(mapRoot, sampleMaps, mode: "tab_partial", rng);

		Console.WriteLine("\n=== SUITE 3: Realistic PoE2 Corner Minimap (Top-Right 27% Crop + Noisy 3D BG + Jitter) ===");
		RunSuite(mapRoot, sampleMaps.Take(16).ToArray(), mode: "corner", rng);

		Console.WriteLine("\n=== SUITE 4: Negative / Non-Map False-Positive Rejection (3D Noise / Fire / Inventory UI) ===");
		RunNegativeSuite(Path.Combine(mapRoot, @"1\03.svg"), rng);

		return 0;
	}

	private static void TestAll16Orientations(string svgPath, Random rng)
	{
		PreparedSvgTemplate tpl = SvgTemplateBuilder.LoadOrGet(svgPath);
		var polys = LoadPolygons(svgPath, out float cx, out float cy, out float span);
		int pass = 0;
		foreach (MapOrientation gt in MapOrientation.Dihedral16)
		{
			byte[] frame = RenderSyntheticPoeFrame(
				polys, cx, cy, span, gt,
				frameW: 1920, frameH: 1080,
				svgUnitsPerPx: 1.05f,
				isCorner: false,
				revealRadiusFrac: 0.48f,
				offsetFracX: 0.12f, offsetFracY: -0.08f,
				jitterPx: 1.5f,
				lineOpacity: 0.65f,
				rng: rng);

			AlignmentResult res = MapOrientationMatcher.MatchFullFrame(frame, 1920, 1080, tpl);
			bool ok = res.Best.Orientation == gt && res.DetectedSource == MapCaptureSource.TabOverlay;
			if (ok) pass++;
			Console.WriteLine($"  GT={gt.DisplayLabel,-16} -> Pred={res.Best.Orientation.DisplayLabel,-16} | {(ok ? "PASS" : "FAIL")} | conf={res.ConfidencePercent,2}% | margin={res.Margin:F2} | {res.ElapsedMs}ms");
		}
		Console.WriteLine($"  => Suite 1: {pass}/16 passed");
	}

	private static void RunSuite(string mapRoot, string[] maps, string mode, Random rng)
	{
		int total = 0, top1Pass = 0, top2Pass = 0, lockedTotal = 0, lockedCorrect = 0;
		long totalMs = 0;
		var failures = new List<string>();

		foreach (string rel in maps)
		{
			string svgPath = Path.Combine(mapRoot, rel);
			PreparedSvgTemplate tpl = SvgTemplateBuilder.LoadOrGet(svgPath);
			var polys = LoadPolygons(svgPath, out float cx, out float cy, out float span);

			// Test 2 random orientations & scales per map
			for (int trial = 0; trial < 2; trial++)
			{
				total++;
				MapOrientation gt = MapOrientation.Dihedral16[rng.Next(MapOrientation.Dihedral16.Length)];
				bool isCorner = mode == "corner";
				float scale = isCorner
					? (float)(0.85 + rng.NextDouble() * 0.75)  // 0.85..1.60
					: (float)(0.65 + rng.NextDouble() * 0.90); // 0.65..1.55
				float reveal = isCorner ? 0.34f : (float)(0.30 + rng.NextDouble() * 0.25);
				float offX = (float)((rng.NextDouble() - 0.5) * 0.30);
				float offY = (float)((rng.NextDouble() - 0.5) * 0.30);
				float jitter = (float)(1.0 + rng.NextDouble() * 2.5);
				float opacity = (float)(0.48 + rng.NextDouble() * 0.35);

				byte[] frame = RenderSyntheticPoeFrame(
					polys, cx, cy, span, gt,
					frameW: 1920, frameH: 1080,
					svgUnitsPerPx: scale,
					isCorner: isCorner,
					revealRadiusFrac: reveal,
					offsetFracX: offX, offsetFracY: offY,
					jitterPx: jitter,
					lineOpacity: opacity,
					rng: rng);

				AlignmentResult res = MapOrientationMatcher.MatchFullFrame(frame, 1920, 1080, tpl);
				totalMs += res.ElapsedMs;

				bool isTop1 = res.RankedCandidates.Count > 0 && res.Best.Orientation == gt;
				bool isTop2 = res.RankedCandidates.Take(2).Any(c => c.Orientation == gt);
				if (isTop1) top1Pass++;
				if (isTop2) top2Pass++;
				if (res.Status == AlignMatchStatus.Locked)
				{
					lockedTotal++;
					if (isTop1) lockedCorrect++;
				}

				if (!isTop1)
				{
					failures.Add($"  MISS {rel} GT={gt.DisplayLabel} Pred={res.Best.Orientation.DisplayLabel} status={res.Status} conf={res.ConfidencePercent}% scale={scale:F2}->m={res.Best.MatchedScale:F2} src={res.DetectedSource} edges={res.ActiveEdgePixels}");
				}
			}
		}

		Console.WriteLine($"  Top-1 Accuracy : {top1Pass}/{total} ({100.0 * top1Pass / total:F1}%)");
		Console.WriteLine($"  Top-2 Accuracy : {top2Pass}/{total} ({100.0 * top2Pass / total:F1}%)");
		Console.WriteLine($"  Locked Precision: {lockedCorrect}/{lockedTotal} ({(lockedTotal > 0 ? 100.0 * lockedCorrect / lockedTotal : 100.0):F1}%)");
		Console.WriteLine($"  Avg Match Time : {(double)totalMs / total:F1} ms");
		foreach (string f in failures.Take(8))
		{
			Console.WriteLine(f);
		}
	}

	private static void RunNegativeSuite(string svgPath, Random rng)
	{
		PreparedSvgTemplate tpl = SvgTemplateBuilder.LoadOrGet(svgPath);
		int w = 1920, h = 1080;
		int falseLocks = 0;

		string[] cases = { "dark_scene", "noisy_forest_3d", "bright_fire_spells" };
		foreach (string c in cases)
		{
			byte[] bgra = new byte[w * h * 4];
			FillNoisy3DBackground(bgra, w, h, c, rng);
			AlignmentResult res = MapOrientationMatcher.MatchFullFrame(bgra, w, h, tpl);
			bool bad = res.Status == AlignMatchStatus.Locked;
			if (bad) falseLocks++;
			Console.WriteLine($"  Negative[{c,-18}] -> status={res.Status,-14} conf={res.ConfidencePercent,2}% edges={res.ActiveEdgePixels,4} | {(bad ? "FALSE_LOCK!" : "OK")}");
		}
		Console.WriteLine($"  => False Locks: {falseLocks}/{cases.Length}");
	}

	private static byte[] RenderSyntheticPoeFrame(
		List<List<Vec2>> polys,
		float cxSvg, float cySvg, float spanSvg,
		MapOrientation gt,
		int frameW, int frameH,
		float svgUnitsPerPx,
		bool isCorner,
		float revealRadiusFrac,
		float offsetFracX, float offsetFracY,
		float jitterPx,
		float lineOpacity,
		Random rng)
	{
		byte[] bgra = new byte[frameW * frameH * 4];
		FillNoisy3DBackground(bgra, frameW, frameH, "noisy_forest_3d", rng);

		// Determine ROI target center & clip bounds on screen
		int clipX0, clipY0, clipX1, clipY1;
		float screenCx, screenCy;
		if (isCorner)
		{
			int size = (int)MathF.Round(frameH * 0.254f);
			int rMargin = Math.Max(4, (int)MathF.Round(frameW * 0.004f));
			int tMargin = Math.Max(4, (int)MathF.Round(frameH * 0.007f));
			clipX0 = frameW - rMargin - size;
			clipY0 = tMargin + (int)(size * 0.05);
			clipX1 = frameW - rMargin;
			clipY1 = tMargin + size;
			screenCx = clipX0 + size * 0.50f;
			screenCy = tMargin + size * 0.50f;
		}
		else
		{
			clipX0 = (int)(frameW * 0.15);
			clipY0 = (int)(frameH * 0.11);
			clipX1 = (int)(frameW * 0.83);
			clipY1 = (int)(frameH * 0.79);
			screenCx = frameW * 0.50f;
			screenCy = frameH * 0.45f;
		}

		// Apply exact forward orientation gt to polygons (matching ChapterMapControl.CreateViewTransform!)
		double rad = gt.RotationDegrees * Math.PI / 180.0;
		float cosA = (float)Math.Cos(rad);
		float sinA = (float)Math.Sin(rad);
		float flipSign = gt.FlipHorizontal ? -1f : 1f;

		// Pick a realistic player position near an actual polygon vertex (so synthetic player always stands in the map, not empty outer void!)
		var mainPoly = polys.OrderByDescending(p => p.Count).First();
		Vec2 anchor = mainPoly[(int)(Math.Abs(offsetFracX * 13.7f + offsetFracY * 29.3f) * mainPoly.Count) % mainPoly.Count];
		float au = (anchor.X - cxSvg) * flipSign;
		float av = anchor.Y - cySvg;
		float playerOffX = au * cosA - av * sinA;
		float playerOffY = au * sinA + av * cosA;
		float revealRadPx = (isCorner ? 125f : Math.Min(frameW, frameH) * revealRadiusFrac * 0.65f);
		float revealRadSq = revealRadPx * revealRadPx;

		// Smooth sinusoidal procedural distortion (simulates PoE2 per-instance wall variation!)
		float phase1 = (float)(rng.NextDouble() * Math.PI * 2);
		float phase2 = (float)(rng.NextDouble() * Math.PI * 2);

		// PoE2 minimap wireframe pale steel-blue color
		const float lineR = 138f, lineG = 178f, lineB = 228f;

		foreach (var poly in polys)
		{
			int count = poly.Count;
			for (int i = 0; i < count; i++)
			{
				Vec2 a = TransformToScreen(poly[i], cxSvg, cySvg, flipSign, cosA, sinA, playerOffX, playerOffY, svgUnitsPerPx, screenCx, screenCy, jitterPx, phase1, phase2);
				Vec2 b = TransformToScreen(poly[(i + 1) % count], cxSvg, cySvg, flipSign, cosA, sinA, playerOffX, playerOffY, svgUnitsPerPx, screenCx, screenCy, jitterPx, phase1, phase2);

				float dx = b.X - a.X, dy = b.Y - a.Y;
				float len = MathF.Sqrt(dx * dx + dy * dy);
				int steps = Math.Max(1, (int)MathF.Ceiling(len));
				for (int s = 0; s <= steps; s++)
				{
					float t = (float)s / steps;
					int px = (int)MathF.Round(a.X + dx * t);
					int py = (int)MathF.Round(a.Y + dy * t);
					if (px < clipX0 || px >= clipX1 || py < clipY0 || py >= clipY1) continue;

					// Fog of war mask (only revealed within irregular distance around player)
					float rx = px - screenCx;
					float ry = py - screenCy;
					if (rx * rx + ry * ry > revealRadSq) continue;

					// Blend 1-2px bright steel-blue minimap line over the 3D background
					BlendPixel(bgra, frameW, frameH, px, py, lineR, lineG, lineB, lineOpacity);
					if (px + 1 < clipX1) BlendPixel(bgra, frameW, frameH, px + 1, py, lineR, lineG, lineB, lineOpacity * 0.55f);
					if (py + 1 < clipY1) BlendPixel(bgra, frameW, frameH, px, py + 1, lineR, lineG, lineB, lineOpacity * 0.55f);
				}
			}
		}

		return bgra;
	}

	private static Vec2 TransformToScreen(
		Vec2 p, float cx, float cy,
		float flipSign, float cosA, float sinA,
		float playerOffX, float playerOffY,
		float svgUnitsPerPx, float screenCx, float screenCy,
		float jitterPx, float ph1, float ph2)
	{
		float u = (p.X - cx) * flipSign;
		float v = p.Y - cy;
		float rx = u * cosA - v * sinA;
		float ry = u * sinA + v * cosA;
		float sx = (rx - playerOffX) / svgUnitsPerPx + screenCx;
		float sy = (ry - playerOffY) / svgUnitsPerPx + screenCy;
		// Smooth low-frequency procedural jitter
		sx += jitterPx * MathF.Sin(sy * 0.035f + ph1);
		sy += jitterPx * MathF.Cos(sx * 0.035f + ph2);
		return new Vec2(sx, sy);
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

	private static void FillNoisy3DBackground(byte[] bgra, int w, int h, string style, Random rng)
	{
		// Low-frequency mottled 3D ground + patches of dark terrain, water/blue glow, and foliage noise
		for (int y = 0; y < h; y++)
		{
			float ny = y * 0.015f;
			int row = y * w;
			for (int x = 0; x < w; x++)
			{
				float nx = x * 0.015f;
				float wave = 0.5f + 0.5f * MathF.Sin(nx * 1.7f + MathF.Cos(ny * 1.3f));
				int noise = (rng.Next(19) - 9);
				int r, g, b;
				if (style == "dark_scene")
				{
					r = 18 + (int)(wave * 15) + noise / 2;
					g = 20 + (int)(wave * 16) + noise / 2;
					b = 24 + (int)(wave * 20) + noise / 2;
				}
				else if (style == "bright_fire_spells")
				{
					r = 120 + (int)(wave * 110) + noise;
					g = 55 + (int)(wave * 65) + noise;
					b = 25 + (int)(wave * 25) + noise;
				}
				else
				{
					// Realistic moody PoE2 forest/ruins + occasional broad blue-ish puddle
					bool puddle = MathF.Sin(nx * 0.6f) * MathF.Cos(ny * 0.7f) > 0.65f;
					r = (puddle ? 32 : 42) + (int)(wave * 38) + noise;
					g = (puddle ? 52 : 48) + (int)(wave * 40) + noise;
					b = (puddle ? 95 : 44) + (int)(wave * 36) + noise;
				}
				int idx = (row + x) * 4;
				bgra[idx] = (byte)Math.Clamp(b, 0, 255);
				bgra[idx + 1] = (byte)Math.Clamp(g, 0, 255);
				bgra[idx + 2] = (byte)Math.Clamp(r, 0, 255);
				bgra[idx + 3] = 255;
			}
		}
	}

	private static List<List<Vec2>> LoadPolygons(string svgPath, out float cx, out float cy, out float span)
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
			if (cmd == 'Z')
			{
				if (cur != null && cur.Count >= 3) polys.Add(cur);
				cur = null;
			}
			else
			{
				float x = float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
				float y = float.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
				if (cmd == 'M')
				{
					if (cur != null && cur.Count >= 3) polys.Add(cur);
					cur = new List<Vec2> { new(x, y) };
				}
				else
				{
					cur ??= new List<Vec2>();
					cur.Add(new Vec2(x, y));
				}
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
		span = Math.Max(maxX - minX, maxY - minY);
		return polys;
	}
}
