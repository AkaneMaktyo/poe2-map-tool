using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AtlasDesktop.AutoAlign;

internal readonly record struct MapOrientation(bool FlipHorizontal, double RotationDegrees)
{
	/// <summary>
	/// Normalized angle in [-180, 180] compatible with MapRotationSlider.
	/// </summary>
	public double SliderDegrees
	{
		get
		{
			double d = ((RotationDegrees % 360.0) + 360.0) % 360.0;
			return d > 180.0 ? d - 360.0 : d;
		}
	}

	public string DisplayLabel
	{
		get
		{
			double d = SliderDegrees;
			string rot = $"{Math.Round(d):0}°";
			return FlipHorizontal ? $"水平镜像 + {rot}" : rot;
		}
	}

	/// <summary>
	/// Full 16-element D8 dihedral group (45-degree increments x {Normal, FlipHorizontal}).
	/// Verified empirically on live PoE2 screenshots (which use 45-degree isometric rotations + mirror!).
	/// </summary>
	public static readonly MapOrientation[] Dihedral16 =
	{
		new(false, 0),
		new(false, 45),
		new(false, 90),
		new(false, 135),
		new(false, 180),
		new(false, -135),
		new(false, -90),
		new(false, -45),
		new(true, 0),
		new(true, 45),
		new(true, 90),
		new(true, 135),
		new(true, 180),
		new(true, -135),
		new(true, -90),
		new(true, -45),
	};

	public static readonly MapOrientation[] Dihedral8 =
	{
		new(false, 0),
		new(false, 90),
		new(false, 180),
		new(false, -90),
		new(true, 0),
		new(true, 90),
		new(true, 180),
		new(true, -90),
	};
}

internal readonly record struct TemplateMarker(
	float GridX,
	float GridY,
	string RawTitle,
	string ResolvedTitle,
	bool IsWaypoint,
	bool IsCheckpoint,
	bool IsEntrance);

internal sealed class OrientedTemplateSlice
{
	public required MapOrientation Orientation { get; init; }
	public required int GridSize { get; init; }
	public required byte[] WalkableMask { get; init; }
	public required byte[] DilatedWalkableMask { get; init; }
	public required float[] BlurredEdge { get; init; }
	public required float[] ChamferU { get; init; }
	public required float[] ChamferV { get; init; }
	public required float[] EdgeSpecRe { get; init; }
	public required float[] EdgeSpecIm { get; init; }
	public required float[] OrientSpecRe { get; init; }
	public required float[] OrientSpecIm { get; init; }
	public required float[] SignedWalkSpecRe { get; init; }
	public required float[] SignedWalkSpecIm { get; init; }
	public required float[] LocalEnergy { get; init; }
	public required List<TemplateMarker> Markers { get; init; }
	/// <summary>
	/// 4-fold wall-grid orientation moment cos(4*theta) averaged over raw walls:
	/// +1.0 = strictly horizontal/vertical (0°/90°) corridors; -1.0 = strictly diagonal (±45°) corridors; ~0 = organic/irregular.
	/// </summary>
	public required float GridMomentCos4 { get; init; }
	public required float GridMomentStrength { get; init; }
}

internal sealed class PreparedSvgTemplate
{
	public required string SvgPath { get; init; }
	public required int GridSize { get; init; }
	/// <summary>
	/// How many SVG units correspond to 1 pixel in the template grid.
	/// </summary>
	public required float SvgUnitsPerGridPixel { get; init; }
	public required float ContentMinX { get; init; }
	public required float ContentMinY { get; init; }
	public required float ContentWidth { get; init; }
	public required float ContentHeight { get; init; }
	public required OrientedTemplateSlice[] Slices { get; init; }
}

internal static class SvgTemplateBuilder
{
	private readonly record struct Vec2(float X, float Y);

	private static readonly ConcurrentDictionary<string, PreparedSvgTemplate> Cache = new(StringComparer.OrdinalIgnoreCase);

	public static void ClearCache() => Cache.Clear();

	public static PreparedSvgTemplate LoadOrGet(string svgPath, Func<string, string>? nameResolver = null)
	{
		string fullPath = Path.GetFullPath(svgPath);
		if (Cache.TryGetValue(fullPath, out var existing))
		{
			return existing;
		}

		PreparedSvgTemplate built = Build(fullPath, nameResolver);
		if (Cache.Count > 16)
		{
			Cache.Clear();
		}
		Cache[fullPath] = built;
		return built;
	}

	private static PreparedSvgTemplate Build(string svgPath, Func<string, string>? nameResolver)
	{
		XDocument outerDoc = XDocument.Load(svgPath, LoadOptions.None);
		XElement root = outerDoc.Root ?? throw new InvalidDataException("SVG root missing");

		XElement? imgEl = root.Descendants()
			.FirstOrDefault(e => e.Name.LocalName == "image" &&
			                     (Attr(e, "href") ?? "").StartsWith("data:image/svg+xml;base64,", StringComparison.Ordinal));
		string? href = imgEl != null ? Attr(imgEl, "href") : null;
		if (string.IsNullOrEmpty(href))
		{
			throw new InvalidDataException("Inner base64 SVG missing");
		}

		string innerXml = Encoding.UTF8.GetString(Convert.FromBase64String(href.Split(',', 2)[1]));
		XDocument innerDoc = XDocument.Parse(innerXml);
		XElement pathEl = innerDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "path")
			?? throw new InvalidDataException("Inner SVG path missing");
		string d = Attr(pathEl, "d") ?? throw new InvalidDataException("SVG path d attribute missing");

		List<List<Vec2>> polygons = ParseSvgPathPolygons(d);
		if (polygons.Count == 0)
		{
			throw new InvalidDataException("SVG path has no polygons");
		}

		float minX = float.MaxValue, minY = float.MaxValue;
		float maxX = float.MinValue, maxY = float.MinValue;
		foreach (var poly in polygons)
		{
			foreach (var p in poly)
			{
				if (p.X < minX) minX = p.X;
				if (p.Y < minY) minY = p.Y;
				if (p.X > maxX) maxX = p.X;
				if (p.Y > maxY) maxY = p.Y;
			}
		}

		float contentW = Math.Max(1f, maxX - minX);
		float contentH = Math.Max(1f, maxY - minY);
		// Use bounding diagonal so 45-degree rotations NEVER clip any corner of the map inside the FFT grid!
		float diagDim = MathF.Sqrt(contentW * contentW + contentH * contentH);
		float maxDim = Math.Max(contentW, contentH);

		// Use crisp 256x256 template for all medium/large Act 2-3 maps (>1450 SVG units) so multi-tower
		// dungeons like Spire of Deshar retain hollow towers and sharp narrow bridges instead of solid blobs!
		int gridSize = maxDim > 1450f ? 256 : 128;
		float usableSpan = gridSize * 0.78f;
		float svgUnitsPerPx = Math.Max(maxDim / (gridSize * 0.72f), diagDim / usableSpan);
		float cxSvg = (minX + maxX) * 0.5f;
		float cySvg = (minY + maxY) * 0.5f;
		float centerGrid = gridSize * 0.5f;

		var baseMarkers = ParseMarkers(root, cxSvg, cySvg, svgUnitsPerPx, centerGrid, nameResolver);

		// Rasterize canonical base maps at 0 deg unflipped
		byte[] baseWalkable = new byte[gridSize * gridSize];
		float[] baseEdge = new float[gridSize * gridSize];
		float[] baseU = new float[gridSize * gridSize];
		float[] baseV = new float[gridSize * gridSize];

		RasterizeWalkableEvenOdd(polygons, cxSvg, cySvg, svgUnitsPerPx, centerGrid, gridSize, baseWalkable);
		RasterizeOrientedEdges(polygons, cxSvg, cySvg, svgUnitsPerPx, centerGrid, gridSize, baseEdge, baseU, baseV);
		byte[] baseDilatedWalk = DilateWalkable(baseWalkable, gridSize, gridSize == 256 ? 7 : 4);

		// Crisp Euclidean Chamfer: preserves hollow interiors of narrow 4px corridors (prevents solid-blob washout on dungeons like Consort's Tomb!)
		float sigmaNarrow = gridSize == 256 ? 1.65f : 1.25f;
		float sigmaWide = gridSize == 256 ? 3.5f : 2.6f;
		BuildEuclideanChamferFields(
			baseEdge, baseU, baseV, gridSize,
			sigmaNarrow, 0.78f, sigmaWide, 0.22f,
			out float[] chamferEdgeBase, out float[] chamferUBase, out float[] chamferVBase);

		// Compute 4-fold rectilinear grid moment on base unrotated walls (cos(4*theta) = u^2 - v^2, sin(4*theta) = 2*u*v)
		double sumC4 = 0, sumS4 = 0, sumW4 = 0;
		for (int i = 0; i < baseEdge.Length; i++)
		{
			float w = baseEdge[i];
			if (w <= 0f) continue;
			float u = baseU[i], v = baseV[i];
			sumC4 += w * (u * u - v * v);
			sumS4 += w * (2f * u * v);
			sumW4 += w;
		}
		float baseCos4 = sumW4 > 10 ? (float)(sumC4 / sumW4) : 0f;
		float baseSin4 = sumW4 > 10 ? (float)(sumS4 / sumW4) : 0f;

		float[] localEnergyBase = GaussianBlur2D(baseEdge, gridSize, gridSize == 256 ? 12f : 9f);

		// Build all 16 D8 slices in parallel (takes ~12ms total!)
		OrientedTemplateSlice[] slices = new OrientedTemplateSlice[MapOrientation.Dihedral16.Length];
		System.Threading.Tasks.Parallel.For(0, MapOrientation.Dihedral16.Length, idx =>
		{
			slices[idx] = BuildOrientedSlice(
				MapOrientation.Dihedral16[idx], gridSize,
				baseWalkable, baseDilatedWalk, chamferEdgeBase, chamferUBase, chamferVBase, localEnergyBase,
				baseMarkers, baseCos4, baseSin4);
		});

		return new PreparedSvgTemplate
		{
			SvgPath = svgPath,
			GridSize = gridSize,
			SvgUnitsPerGridPixel = svgUnitsPerPx,
			ContentMinX = minX,
			ContentMinY = minY,
			ContentWidth = contentW,
			ContentHeight = contentH,
			Slices = slices,
		};
	}

	private static OrientedTemplateSlice BuildOrientedSlice(
		MapOrientation orient,
		int n,
		byte[] baseWalk,
		byte[] baseDilatedWalk,
		float[] baseEdge,
		float[] baseU,
		float[] baseV,
		float[] baseEnergy,
		List<TemplateMarker> baseMarkers,
		float baseCos4,
		float baseSin4)
	{
		int total = n * n;
		byte[] walk = new byte[total];
		byte[] dilatedWalk = new byte[total];
		float[] edge = new float[total];
		float[] uField = new float[total];
		float[] vField = new float[total];
		float[] energy = new float[total];

		bool flipH = orient.FlipHorizontal;
		double rad = orient.RotationDegrees * Math.PI / 180.0;
		float cosA = (float)Math.Cos(rad);
		float sinA = (float)Math.Sin(rad);
		// Exact double-angle rotation matrix (rotates (U, V) by 2*theta after FlipH negates V)
		float cos2A = (float)Math.Cos(2.0 * rad);
		float sin2A = (float)Math.Sin(2.0 * rad);
		float flipSign = flipH ? -1f : 1f;
		float half = (n - 1) * 0.5f;

		// Inverse-map every destination pixel (dx, dy) cleanly via bilinear interpolation (zero holes at 45°!)
		// Forward transform: (sx, sy) -> u = flipSign*(sx-half), v = sy-half -> dx-half = u*cosA - v*sinA, dy-half = u*sinA + v*cosA
		// Inverse transform: du = dx-half, dv = dy-half -> u = du*cosA + dv*sinA, v = -du*sinA + dv*cosA -> sx = flipSign*u + half, sy = v + half
		for (int dy = 0; dy < n; dy++)
		{
			float dv = dy - half;
			int dRow = dy * n;
			for (int dx = 0; dx < n; dx++)
			{
				float du = dx - half;
				float u = du * cosA + dv * sinA;
				float v = -du * sinA + dv * cosA;
				float sxF = flipSign * u + half;
				float syF = v + half;

				if (sxF < 0f || sxF > n - 1.001f || syF < 0f || syF > n - 1.001f)
				{
					continue;
				}

				int x0 = (int)sxF;
				int y0 = (int)syF;
				int x1 = Math.Min(n - 1, x0 + 1);
				int y1 = Math.Min(n - 1, y0 + 1);
				float fx = sxF - x0;
				float fy = syF - y0;
				float w00 = (1f - fx) * (1f - fy);
				float w10 = fx * (1f - fy);
				float w01 = (1f - fx) * fy;
				float w11 = fx * fy;

				int i00 = y0 * n + x0;
				int i10 = y0 * n + x1;
				int i01 = y1 * n + x0;
				int i11 = y1 * n + x1;

				int dIdx = dRow + dx;
				int nrX = (int)MathF.Round(sxF);
				int nrY = (int)MathF.Round(syF);
				int nrIdx = nrY * n + nrX;
				walk[dIdx] = baseWalk[nrIdx];
				dilatedWalk[dIdx] = baseDilatedWalk[nrIdx];

				edge[dIdx] = baseEdge[i00] * w00 + baseEdge[i10] * w10 + baseEdge[i01] * w01 + baseEdge[i11] * w11;
				energy[dIdx] = baseEnergy[i00] * w00 + baseEnergy[i10] * w10 + baseEnergy[i01] * w01 + baseEnergy[i11] * w11;

				float bu = baseU[i00] * w00 + baseU[i10] * w10 + baseU[i01] * w01 + baseU[i11] * w11;
				float bv = baseV[i00] * w00 + baseV[i10] * w10 + baseV[i01] * w01 + baseV[i11] * w11;
				if (flipH) bv = -bv;

				uField[dIdx] = bu * cos2A - bv * sin2A;
				vField[dIdx] = bu * sin2A + bv * cos2A;
			}
		}

		// Transform markers using exact same forward transform
		var markers = new List<TemplateMarker>(baseMarkers.Count);
		foreach (var m in baseMarkers)
		{
			float u = (m.GridX - half) * flipSign;
			float v = m.GridY - half;
			float mx = u * cosA - v * sinA + half;
			float my = u * sinA + v * cosA + half;
			markers.Add(m with { GridX = mx, GridY = my });
		}

		float[] edgeSpecRe = new float[total];
		float[] edgeSpecIm = new float[total];
		Array.Copy(edge, edgeSpecRe, total);
		Fft2D.Transform2D(edgeSpecRe, edgeSpecIm, n, inverse: false);

		float[] orientSpecRe = new float[total];
		float[] orientSpecIm = new float[total];
		Array.Copy(uField, orientSpecRe, total);
		Array.Copy(vField, orientSpecIm, total);
		Fft2D.Transform2D(orientSpecRe, orientSpecIm, n, inverse: false);

		// Zero-bias Outside-Void Macro-Silhouette Penalty Field (0 inside dilated walkable footprint, -1 in outside void).
		// Crushes wrong orientations/mirrors whose revealed corridors poke into void WITHOUT rewarding shrunken scales!
		float[] outsideVoid = new float[total];
		for (int i = 0; i < total; i++)
		{
			outsideVoid[i] = dilatedWalk[i] != 0 ? 0.0f : -1.0f;
		}
		float[] signedWalkSpecRe = GaussianBlur2D(outsideVoid, n, n == 256 ? 1.8f : 1.1f);
		float[] signedWalkSpecIm = new float[total];
		Fft2D.Transform2D(signedWalkSpecRe, signedWalkSpecIm, n, inverse: false);

		float s4 = flipH ? -baseSin4 : baseSin4;
		float cos4A = (float)Math.Cos(4.0 * rad);
		float sin4A = (float)Math.Sin(4.0 * rad);
		float rotCos4 = baseCos4 * cos4A - s4 * sin4A;
		float rotSin4 = baseCos4 * sin4A + s4 * cos4A;
		float gridStrength = MathF.Sqrt(rotCos4 * rotCos4 + rotSin4 * rotSin4);

		return new OrientedTemplateSlice
		{
			Orientation = orient,
			GridSize = n,
			WalkableMask = walk,
			DilatedWalkableMask = dilatedWalk,
			BlurredEdge = edge,
			ChamferU = uField,
			ChamferV = vField,
			EdgeSpecRe = edgeSpecRe,
			EdgeSpecIm = edgeSpecIm,
			OrientSpecRe = orientSpecRe,
			OrientSpecIm = orientSpecIm,
			SignedWalkSpecRe = signedWalkSpecRe,
			SignedWalkSpecIm = signedWalkSpecIm,
			LocalEnergy = energy,
			Markers = markers,
			GridMomentCos4 = rotCos4,
			GridMomentStrength = gridStrength,
		};
	}

	private static List<TemplateMarker> ParseMarkers(
		XElement root,
		float cxSvg,
		float cySvg,
		float svgUnitsPerPx,
		float centerGrid,
		Func<string, string>? nameResolver)
	{
		var result = new List<TemplateMarker>();
		foreach (XElement g in root.Descendants().Where(e => e.Name.LocalName == "g"))
		{
			string? aria = Attr(g, "aria-label");
			string? title = g.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value ?? aria;
			if (string.IsNullOrWhiteSpace(title)) continue;
			string? tr = Attr(g, "transform");
			if (string.IsNullOrWhiteSpace(tr)) continue;
			Match m = Regex.Match(tr, @"translate\(\s*([0-9.\-]+)[,\s]+([0-9.\-]+)\s*\)", RegexOptions.IgnoreCase);
			if (!m.Success) continue;
			if (!float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float mx)) continue;
			if (!float.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float my)) continue;

			float gx = (mx - cxSvg) / svgUnitsPerPx + centerGrid;
			float gy = (my - cySvg) / svgUnitsPerPx + centerGrid;
			string resolved = nameResolver != null ? nameResolver(title) : title;

			bool isCheckpoint = title.Contains("記錄點", StringComparison.Ordinal) || title.Contains("记录点", StringComparison.Ordinal) || title.Contains("检查点", StringComparison.Ordinal);
			bool isWaypoint = title.Contains("傳送點", StringComparison.Ordinal) || title.Contains("传送点", StringComparison.Ordinal);
			bool isBoss = title.Contains("祭祀", StringComparison.Ordinal) || title.Contains("首領", StringComparison.Ordinal) || title.Contains("首领", StringComparison.Ordinal) || title.Contains("Boss", StringComparison.OrdinalIgnoreCase);
			bool isEntrance = !isCheckpoint && !isWaypoint && !isBoss;

			result.Add(new TemplateMarker(gx, gy, title, resolved, isWaypoint, isCheckpoint, isEntrance));
		}
		return result;
	}

	private static List<List<Vec2>> ParseSvgPathPolygons(string d)
	{
		var polygons = new List<List<Vec2>>();
		List<Vec2>? current = null;
		int i = 0;
		int len = d.Length;
		char cmd = ' ';
		while (i < len)
		{
			while (i < len && (d[i] == ' ' || d[i] == ',' || d[i] == '\t' || d[i] == '\r' || d[i] == '\n')) i++;
			if (i >= len) break;

			char c = d[i];
			if (c == 'M' || c == 'm' || c == 'L' || c == 'l' || c == 'Z' || c == 'z' || c == 'H' || c == 'V')
			{
				cmd = c;
				i++;
				if (cmd == 'Z' || cmd == 'z')
				{
					if (current != null && current.Count >= 3) polygons.Add(current);
					current = null;
					continue;
				}
			}

			if (cmd == 'M' || cmd == 'L')
			{
				if (!TryReadFloat(d, ref i, out float x)) break;
				if (!TryReadFloat(d, ref i, out float y)) break;
				if (cmd == 'M')
				{
					if (current != null && current.Count >= 3) polygons.Add(current);
					current = new List<Vec2>(128) { new(x, y) };
					cmd = 'L';
				}
				else
				{
					current ??= new List<Vec2>(128);
					current.Add(new Vec2(x, y));
				}
			}
			else if (cmd == 'H' && current != null && current.Count > 0)
			{
				if (!TryReadFloat(d, ref i, out float x)) break;
				current.Add(new Vec2(x, current[^1].Y));
			}
			else if (cmd == 'V' && current != null && current.Count > 0)
			{
				if (!TryReadFloat(d, ref i, out float y)) break;
				current.Add(new Vec2(current[^1].X, y));
			}
			else
			{
				i++;
			}
		}

		if (current != null && current.Count >= 3) polygons.Add(current);
		return polygons;
	}

	private static bool TryReadFloat(string s, ref int i, out float value)
	{
		int len = s.Length;
		while (i < len && (s[i] == ' ' || s[i] == ',' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
		int start = i;
		if (i < len && (s[i] == '-' || s[i] == '+')) i++;
		while (i < len && ((s[i] >= '0' && s[i] <= '9') || s[i] == '.')) i++;
		if (i < len && (s[i] == 'e' || s[i] == 'E'))
		{
			i++;
			if (i < len && (s[i] == '-' || s[i] == '+')) i++;
			while (i < len && s[i] >= '0' && s[i] <= '9') i++;
		}
		if (i <= start)
		{
			value = 0f;
			return false;
		}
		return float.TryParse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
	}

	private static void RasterizeWalkableEvenOdd(
		List<List<Vec2>> polygons,
		float cxSvg, float cySvg, float scale, float centerGrid,
		int n, byte[] mask)
	{
		var gridPolys = new List<Vec2[]>(polygons.Count);
		foreach (var poly in polygons)
		{
			var arr = new Vec2[poly.Count];
			for (int i = 0; i < poly.Count; i++)
			{
				arr[i] = new Vec2((poly[i].X - cxSvg) / scale + centerGrid, (poly[i].Y - cySvg) / scale + centerGrid);
			}
			gridPolys.Add(arr);
		}

		var intersections = new List<float>(64);
		for (int y = 0; y < n; y++)
		{
			float scanY = y + 0.5f;
			intersections.Clear();
			foreach (var poly in gridPolys)
			{
				int count = poly.Length;
				Vec2 prev = poly[count - 1];
				for (int i = 0; i < count; i++)
				{
					Vec2 cur = poly[i];
					if ((prev.Y <= scanY && cur.Y > scanY) || (cur.Y <= scanY && prev.Y > scanY))
					{
						float t = (scanY - prev.Y) / (cur.Y - prev.Y);
						intersections.Add(prev.X + t * (cur.X - prev.X));
					}
					prev = cur;
				}
			}
			if (intersections.Count < 2) continue;
			intersections.Sort();
			int row = y * n;
			for (int k = 0; k + 1 < intersections.Count; k += 2)
			{
				int x0 = Math.Clamp((int)Math.Ceiling(intersections[k] - 0.5f), 0, n - 1);
				int x1 = Math.Clamp((int)Math.Floor(intersections[k + 1] - 0.5f), 0, n - 1);
				for (int x = x0; x <= x1; x++) mask[row + x] = 1;
			}
		}
	}

	private static void RasterizeOrientedEdges(
		List<List<Vec2>> polygons,
		float cxSvg, float cySvg, float scale, float centerGrid,
		int n, float[] edge, float[] uField, float[] vField)
	{
		// Compute each polygon's perimeter so we can weight the consistent outer zone boundary (1.0)
		// higher than tiny seed-randomized interior rock/tree islands (0.45)!
		float[] polyPerims = new float[polygons.Count];
		float maxPerim = 1f;
		for (int p = 0; p < polygons.Count; p++)
		{
			var poly = polygons[p];
			float perim = 0f;
			for (int i = 0; i < poly.Count; i++)
			{
				Vec2 a = poly[i], b = poly[(i + 1) % poly.Count];
				float dx = b.X - a.X, dy = b.Y - a.Y;
				perim += MathF.Sqrt(dx * dx + dy * dy);
			}
			polyPerims[p] = perim;
			if (perim > maxPerim) maxPerim = perim;
		}

		float[] weightSum = new float[n * n];
		float[] maxPolyW = new float[n * n];
		for (int p = 0; p < polygons.Count; p++)
		{
			var poly = polygons[p];
			int count = poly.Count;
			if (count < 2) continue;
			float ratio = polyPerims[p] / maxPerim;
			float polyImportance = ratio >= 0.12f ? 1.0f : ratio <= 0.05f ? 0.78f : 0.78f + (ratio - 0.05f) / 0.07f * 0.22f;

			for (int i = 0; i < count; i++)
			{
				Vec2 a = poly[i];
				Vec2 b = poly[(i + 1) % count];
				float x0 = (a.X - cxSvg) / scale + centerGrid;
				float y0 = (a.Y - cySvg) / scale + centerGrid;
				float x1 = (b.X - cxSvg) / scale + centerGrid;
				float y1 = (b.Y - cySvg) / scale + centerGrid;

				float dx = x1 - x0;
				float dy = y1 - y0;
				float segLen = MathF.Sqrt(dx * dx + dy * dy);
				if (segLen < 1e-4f) continue;

				float nx = dx / segLen;
				float ny = dy / segLen;
				float cos2 = nx * nx - ny * ny;
				float sin2 = 2f * nx * ny;

				int steps = Math.Max(1, (int)MathF.Ceiling(segLen * 2f));
				float stepWeight = (segLen / steps) * polyImportance;
				for (int s = 0; s <= steps; s++)
				{
					float t = (float)s / steps;
					int px = (int)MathF.Round(x0 + dx * t);
					int py = (int)MathF.Round(y0 + dy * t);
					if ((uint)px < (uint)n && (uint)py < (uint)n)
					{
						int idx = py * n + px;
						weightSum[idx] += stepWeight;
						if (polyImportance > maxPolyW[idx]) maxPolyW[idx] = polyImportance;
						uField[idx] += cos2 * stepWeight;
						vField[idx] += sin2 * stepWeight;
					}
				}
			}
		}

		for (int i = 0; i < weightSum.Length; i++)
		{
			float w = weightSum[i];
			if (w > 1e-4f)
			{
				edge[i] = maxPolyW[i];
				float u = uField[i] / w;
				float v = vField[i] / w;
				float mag = MathF.Sqrt(u * u + v * v);
				if (mag > 0.15f)
				{
					uField[i] = u / mag;
					vField[i] = v / mag;
				}
				else
				{
					uField[i] = 0f;
					vField[i] = 0f;
				}
			}
		}
	}

	private static void BuildEuclideanChamferFields(
		float[] baseEdge,
		float[] baseU,
		float[] baseV,
		int n,
		float sigma1,
		float w1,
		float sigma2,
		float w2,
		out float[] chamferEdge,
		out float[] chamferU,
		out float[] chamferV)
	{
		int total = n * n;
		int[] nearX = new int[total];
		int[] nearY = new int[total];
		float[] distSq = new float[total];
		const float Inf = 1e12f;

		for (int y = 0; y < n; y++)
		{
			int row = y * n;
			for (int x = 0; x < n; x++)
			{
				int idx = row + x;
				if (baseEdge[idx] > 0.15f)
				{
					nearX[idx] = x;
					nearY[idx] = y;
					distSq[idx] = 0f;
				}
				else
				{
					nearX[idx] = -1;
					nearY[idx] = -1;
					distSq[idx] = Inf;
				}
			}
		}

		static void Relax(int x, int y, int nx, int ny, int n, int[] nearX, int[] nearY, float[] distSq)
		{
			if ((uint)nx >= (uint)n || (uint)ny >= (uint)n) return;
			int nIdx = ny * n + nx;
			int sx = nearX[nIdx];
			if (sx < 0) return;
			int sy = nearY[nIdx];
			float dx = x - sx;
			float dy = y - sy;
			float d2 = dx * dx + dy * dy;
			int idx = y * n + x;
			if (d2 < distSq[idx])
			{
				distSq[idx] = d2;
				nearX[idx] = sx;
				nearY[idx] = sy;
			}
		}

		for (int y = 0; y < n; y++)
		{
			for (int x = 0; x < n; x++)
			{
				Relax(x, y, x - 1, y, n, nearX, nearY, distSq);
				Relax(x, y, x, y - 1, n, nearX, nearY, distSq);
				Relax(x, y, x - 1, y - 1, n, nearX, nearY, distSq);
				Relax(x, y, x + 1, y - 1, n, nearX, nearY, distSq);
			}
			for (int x = n - 1; x >= 0; x--) Relax(x, y, x + 1, y, n, nearX, nearY, distSq);
		}

		for (int y = n - 1; y >= 0; y--)
		{
			for (int x = n - 1; x >= 0; x--)
			{
				Relax(x, y, x + 1, y, n, nearX, nearY, distSq);
				Relax(x, y, x, y + 1, n, nearX, nearY, distSq);
				Relax(x, y, x + 1, y + 1, n, nearX, nearY, distSq);
				Relax(x, y, x - 1, y + 1, n, nearX, nearY, distSq);
			}
			for (int x = 0; x < n; x++) Relax(x, y, x - 1, y, n, nearX, nearY, distSq);
		}

		chamferEdge = new float[total];
		chamferU = new float[total];
		chamferV = new float[total];
		float inv2s1 = 1f / (2f * sigma1 * sigma1);
		float inv2s2 = 1f / (2f * sigma2 * sigma2);
		float maxD2 = (sigma2 * 3.5f) * (sigma2 * 3.5f);

		for (int i = 0; i < total; i++)
		{
			float d2 = distSq[i];
			if (d2 > maxD2) continue;
			int sx = nearX[i];
			int sy = nearY[i];
			if (sx < 0) continue;
			int sIdx = sy * n + sx;
			float imp = Math.Clamp(baseEdge[sIdx], 0.78f, 1.0f);
			float val = (w1 * MathF.Exp(-d2 * inv2s1) + w2 * MathF.Exp(-d2 * inv2s2)) * imp;
			chamferEdge[i] = val;
			chamferU[i] = baseU[sIdx] * val;
			chamferV[i] = baseV[sIdx] * val;
		}
	}

	internal static float[] GaussianBlur2D(float[] src, int n, float sigma)
	{
		int radius = Math.Max(1, (int)MathF.Ceiling(sigma * 2.5f));
		float[] kernel = new float[radius * 2 + 1];
		float sum = 0f;
		float inv2s2 = 1f / (2f * sigma * sigma);
		for (int k = -radius; k <= radius; k++)
		{
			float val = MathF.Exp(-k * k * inv2s2);
			kernel[k + radius] = val;
			sum += val;
		}
		for (int k = 0; k < kernel.Length; k++) kernel[k] /= sum;

		float[] tmp = new float[n * n];
		float[] dst = new float[n * n];

		for (int y = 0; y < n; y++)
		{
			int row = y * n;
			for (int x = 0; x < n; x++)
			{
				float acc = 0f;
				for (int k = -radius; k <= radius; k++)
				{
					int sx = Math.Clamp(x + k, 0, n - 1);
					acc += src[row + sx] * kernel[k + radius];
				}
				tmp[row + x] = acc;
			}
		}

		for (int y = 0; y < n; y++)
		{
			int row = y * n;
			for (int x = 0; x < n; x++)
			{
				float acc = 0f;
				for (int k = -radius; k <= radius; k++)
				{
					int sy = Math.Clamp(y + k, 0, n - 1);
					acc += tmp[sy * n + x] * kernel[k + radius];
				}
				dst[row + x] = acc;
			}
		}
		return dst;
	}

	private static byte[] DilateWalkable(byte[] src, int n, int radius)
	{
		byte[] tmp = new byte[n * n];
		byte[] dst = new byte[n * n];
		for (int y = 0; y < n; y++)
		{
			int row = y * n;
			int run = 0;
			for (int x = 0; x < Math.Min(n, radius + 1); x++) run += src[row + x];
			for (int x = 0; x < n; x++)
			{
				if (run > 0) tmp[row + x] = 1;
				int outX = x - radius;
				int inX = x + radius + 1;
				if (outX >= 0) run -= src[row + outX];
				if (inX < n) run += src[row + inX];
			}
		}
		for (int x = 0; x < n; x++)
		{
			int run = 0;
			for (int y = 0; y < Math.Min(n, radius + 1); y++) run += tmp[y * n + x];
			for (int y = 0; y < n; y++)
			{
				if (run > 0) dst[y * n + x] = 1;
				int outY = y - radius;
				int inY = y + radius + 1;
				if (outY >= 0) run -= tmp[outY * n + x];
				if (inY < n) run += tmp[inY * n + x];
			}
		}
		return dst;
	}

	private static string? Attr(XElement el, string name) =>
		el.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
}
