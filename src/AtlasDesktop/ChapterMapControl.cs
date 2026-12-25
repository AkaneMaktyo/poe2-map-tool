using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using AtlasDesktop.AutoAlign;

namespace AtlasDesktop;

public sealed class ChapterMapControl : FrameworkElement
{
	private enum MarkerKind
	{
		Waypoint,
		Checkpoint,
		Boss,
		Task,
		Area
	}

	private sealed record MapMarker(BitmapImage Image, string IconDataUri, Rect Bounds, Matrix Transform, string Title)
	{
		[CompilerGenerated]
		private bool PrintMembers(StringBuilder builder)
		{
			RuntimeHelpers.EnsureSufficientExecutionStack();
			builder.Append("Image = ");
			builder.Append(Image);
			builder.Append(", Bounds = ");
			builder.Append(Bounds.ToString());
			builder.Append(", Transform = ");
			builder.Append(Transform.ToString());
			builder.Append(", Title = ");
			builder.Append((object?)Title);
			return true;
		}
	}

	private static readonly Pen FallbackPen = CreatePen(Color.FromRgb(182, 182, 174), 2.48);

	private static readonly Pen CurrentTaskRing = CreatePen(Color.FromRgb(byte.MaxValue, 209, 106), 7.0);

	private Rect _viewBox;

	private Geometry? _geometry;

	private string _rawPathData = "";

	private Point? _playerSvgPoint;

	private List<Point> _playerTrailSvg = new List<Point>();

	private static readonly Pen PlayerTrailPen = CreatePen(Color.FromArgb(145, 78, 232, 208), 3.0);

	private static readonly Pen PlayerOutlinePen = CreatePen(Color.FromRgb(7, 20, 24), 2.2);

	private static readonly Brush PlayerHaloBrush = CreateFrozenBrush(Color.FromArgb(72, 72, 245, 216));

	private static readonly Brush PlayerCoreBrush = CreateFrozenBrush(Color.FromRgb(82, 255, 226));

	private Brush _mapFill = new SolidColorBrush(Color.FromRgb(53, 54, 53));

	private Pen _mapStroke = FallbackPen;

	private List<MapMarker> _markers = new List<MapMarker>();

	private HashSet<string> _taskTitles = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);

	private Func<string, string> _markerNameResolver = (string source) => source;

	private string? _currentTaskTitle;

	private Point? _currentTaskPoint;

	private double _zoom = 1.0;

	private double _backgroundOpacity = 1.0;

	private double _mapFillBaseOpacity = 1.0;

	private double _rotationDegrees;

	private bool _flipHorizontal;

	private bool _flipVertical;

	private bool _showBossMarkers = true;

	private bool _showEntranceMarkers = true;

	private bool _showWaypointMarkers = true;

	private bool _showCheckpointMarkers = true;

	private bool _isDragging;

	private Point _dragStart;

	private double _dragStartPanX;

	private double _dragStartPanY;

	private double _panX;

	private double _panY;

	public double Zoom
	{
		get
		{
			return _zoom;
		}
		set
		{
			_zoom = Math.Clamp(value, 0.75, 2.5);
			InvalidateVisual();
		}
	}

	public bool HasMap => _geometry != null;

	public int MarkerCount => _markers.Count;

	public double BackgroundOpacity
	{
		get
		{
			return _backgroundOpacity;
		}
		set
		{
			_backgroundOpacity = Math.Clamp(value, 0.35, 1.0);
			ApplyLayerOpacity();
			InvalidateVisual();
		}
	}

	public bool HasCurrentTaskMarker
	{
		get
		{
			Point? currentTaskPoint = _currentTaskPoint;
			return currentTaskPoint.HasValue;
		}
	}

	public double RotationDegrees
	{
		get
		{
			return _rotationDegrees;
		}
		set
		{
			_rotationDegrees = (value % 360.0 + 360.0) % 360.0;
			InvalidateVisual();
		}
	}

	public bool FlipHorizontal
	{
		get
		{
			return _flipHorizontal;
		}
		set
		{
			_flipHorizontal = value;
			InvalidateVisual();
		}
	}

	public bool FlipVertical
	{
		get
		{
			return _flipVertical;
		}
		set
		{
			_flipVertical = value;
			InvalidateVisual();
		}
	}

	public bool ShowBossMarkers
	{
		get
		{
			return _showBossMarkers;
		}
		set
		{
			_showBossMarkers = value;
			InvalidateVisual();
		}
	}

	public bool ShowEntranceMarkers
	{
		get
		{
			return _showEntranceMarkers;
		}
		set
		{
			_showEntranceMarkers = value;
			InvalidateVisual();
		}
	}

	public bool ShowWaypointMarkers
	{
		get
		{
			return _showWaypointMarkers;
		}
		set
		{
			_showWaypointMarkers = value;
			InvalidateVisual();
		}
	}

	public bool ShowCheckpointMarkers
	{
		get
		{
			return _showCheckpointMarkers;
		}
		set
		{
			_showCheckpointMarkers = value;
			InvalidateVisual();
		}
	}

	public void ResetPan()
	{
		_panX = 0.0;
		_panY = 0.0;
		InvalidateVisual();
	}

	public void SetMarkerNameResolver(Func<string, string> resolver)
	{
		_markerNameResolver = resolver ?? ((Func<string, string>)((string source) => source));
		InvalidateVisual();
	}

	public void SetTaskTitles(IEnumerable<string> taskTitles)
	{
		_taskTitles = taskTitles.Where((string title) => !string.IsNullOrWhiteSpace(title)).ToHashSet<string>(StringComparer.CurrentCultureIgnoreCase);
		InvalidateVisual();
	}

	public void SetCurrentTaskTitle(string? taskTitle)
	{
		_currentTaskTitle = taskTitle;
		UpdateCurrentTaskPoint();
		InvalidateVisual();
	}

	public void Clear()
	{
		EndDrag();
		_geometry = null;
		_rawPathData = "";
		_markers = new List<MapMarker>();
		_taskTitles.Clear();
		_currentTaskTitle = null;
		_currentTaskPoint = null;
		_playerSvgPoint = null;
		_playerTrailSvg.Clear();
		_panX = 0.0;
		_panY = 0.0;
		base.Cursor = Cursors.Arrow;
		InvalidateVisual();
	}

	public void SetPlayerLocation(Point? svgPoint, IReadOnlyList<Point>? trail)
	{
		_playerSvgPoint = svgPoint;
		_playerTrailSvg = trail != null ? new List<Point>(trail) : new List<Point>();
		InvalidateVisual();
	}

	internal CompanionMapGeometryPayload? ExportCompanionGeometry(string mapFile)
	{
		if (_geometry == null || string.IsNullOrEmpty(_rawPathData))
		{
			return null;
		}
		var markers = new List<CompanionMarkerPayload>(_markers.Count);
		foreach (MapMarker marker in _markers)
		{
			MarkerKind kind = GetMarkerKind(marker.Title, _taskTitles);
			if (!IsMarkerVisible(kind)) continue;
			string displayTitle = _markerNameResolver(marker.Title);
			bool isCurrent = IsCurrentTaskMarker(marker);
			Point localCenter = new Point(marker.Bounds.X + marker.Bounds.Width / 2.0, marker.Bounds.Y + marker.Bounds.Height / 2.0);
			Point svgCenter = marker.Transform.Transform(localCenter);

			string label = "";
			if (!string.IsNullOrWhiteSpace(displayTitle) && kind != MarkerKind.Checkpoint)
			{
				label = isCurrent ? ("当前 · " + displayTitle) : kind switch
				{
					MarkerKind.Boss => "首领 · " + displayTitle,
					MarkerKind.Task => "任务入口 · " + displayTitle,
					MarkerKind.Waypoint => "传送点",
					_ => "区域入口 · " + displayTitle,
				};
			}

			markers.Add(new CompanionMarkerPayload
			{
				X = svgCenter.X,
				Y = svgCenter.Y,
				Label = label,
				Kind = kind.ToString().ToLowerInvariant(),
				IconDataUri = marker.IconDataUri,
				IsCurrent = isCurrent,
			});
		}

		return new CompanionMapGeometryPayload
		{
			MapFile = mapFile,
			ViewBox = new[] { _viewBox.X, _viewBox.Y, _viewBox.Width, _viewBox.Height },
			PathData = _rawPathData,
			Markers = markers,
		};
	}

	internal bool TryGetObjectiveBearing(double isoSquashY, Point? playerSvg, out double bearingRad, out string? label)
	{
		bearingRad = 0.0;
		label = null;
		if (_geometry == null || _markers.Count == 0)
		{
			return false;
		}

		Point? targetPt = null;
		string? targetTitle = null;
		int bestPriority = -1;

		foreach (MapMarker marker in _markers)
		{
			MarkerKind kind = GetMarkerKind(marker.Title, _taskTitles);
			if (kind == MarkerKind.Checkpoint || kind == MarkerKind.Waypoint) continue;
			string displayTitle = _markerNameResolver(marker.Title);
			bool isCurrent = IsCurrentTaskMarker(marker);
			int prio = kind switch
			{
				MarkerKind.Boss => 4,
				MarkerKind.Task => isCurrent ? 2 : 5,
				MarkerKind.Area => isCurrent ? 1 : 3,
				_ => 0,
			};
			if (prio <= bestPriority) continue;

			Point localCenter = new Point(marker.Bounds.X + marker.Bounds.Width * 0.5, marker.Bounds.Y + marker.Bounds.Height * 0.5);
			Point svgPt = marker.Transform.Transform(localCenter);
			if (playerSvg.HasValue)
			{
				double ddx = svgPt.X - playerSvg.Value.X;
				double ddy = svgPt.Y - playerSvg.Value.Y;
				if (Math.Sqrt(ddx * ddx + ddy * ddy) < 18.0) continue; // Already standing right on top of this marker
			}

			bestPriority = prio;
			targetPt = svgPt;
			targetTitle = kind == MarkerKind.Boss
				? (string.IsNullOrWhiteSpace(displayTitle) ? "首领" : "首领 · " + displayTitle)
				: (string.IsNullOrWhiteSpace(displayTitle) ? "目标入口" : "前往 · " + displayTitle);
		}

		if (!targetPt.HasValue)
		{
			return false;
		}

		double cx = _viewBox.X + _viewBox.Width * 0.5;
		double cy = _viewBox.Y + _viewBox.Height * 0.5;
		Point origin = playerSvg ?? new Point(cx, cy);

		double rad = _rotationDegrees * Math.PI / 180.0;
		double cos = Math.Cos(rad);
		double sin = Math.Sin(rad);
		double sxSign = _flipHorizontal ? -1.0 : 1.0;
		double sySign = _flipVertical ? -1.0 : 1.0;

		(double ox, double oy) = ProjectIsoPoint(origin.X, origin.Y, cx, cy, sxSign, sySign, cos, sin, isoSquashY);
		(double tx, double ty) = ProjectIsoPoint(targetPt.Value.X, targetPt.Value.Y, cx, cy, sxSign, sySign, cos, sin, isoSquashY);

		double dx = tx - ox;
		double dy = ty - oy;
		if (dx * dx + dy * dy < 1e-4)
		{
			return false;
		}

		bearingRad = Math.Atan2(dy, dx);
		label = targetTitle;
		return true;
	}

	private static (double X, double Y) ProjectIsoPoint(
		double x, double y, double cx, double cy,
		double sxSign, double sySign, double cos, double sin, double isoSquashY)
	{
		double u = (x - cx) * sxSign;
		double v = (y - cy) * sySign;
		double rx = u * cos - v * sin;
		double ry = (u * sin + v * cos) * isoSquashY;
		return (rx, ry);
	}

	public void LoadSvg(string path)
	{
		//IL_0037: Unknown result type (might be due to invalid IL or missing references)
		//IL_003c: Unknown result type (might be due to invalid IL or missing references)
		//IL_02cc: Unknown result type (might be due to invalid IL or missing references)
		//IL_02d1: Unknown result type (might be due to invalid IL or missing references)
		//IL_0315: Unknown result type (might be due to invalid IL or missing references)
		//IL_0323: Unknown result type (might be due to invalid IL or missing references)
		//IL_0328: Unknown result type (might be due to invalid IL or missing references)
		//IL_032d: Unknown result type (might be due to invalid IL or missing references)
		//IL_034e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0350: Unknown result type (might be due to invalid IL or missing references)
		XElement xElement = XDocument.Load(path, LoadOptions.None).Root ?? throw new InvalidDataException("SVG 根节点不存在");
		_viewBox = ParseViewBox(Attr(xElement, "viewbox") ?? Attr(xElement, "viewBox"));
		string s = (Attr(xElement.Descendants().FirstOrDefault((XElement element) => element.Name.LocalName == "image" && (Attr(element, "href") ?? "").StartsWith("data:image/svg+xml;base64,", StringComparison.Ordinal)) ?? throw new InvalidDataException("章节地图缺少底层 SVG"), "href") ?? "").Split(',', 2)[1];
		XElement element2 = XDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(s))).Descendants().FirstOrDefault((XElement element) => element.Name.LocalName == "path") ?? throw new InvalidDataException("章节地图缺少路径数据");
		string source = Attr(element2, "d") ?? throw new InvalidDataException("章节地图路径为空");
		_rawPathData = source;
		_geometry = Geometry.Parse(source);
		((Freezable)_geometry).Freeze();
		_playerSvgPoint = null;
		_playerTrailSvg.Clear();
		_mapFill = ParseBrush(Attr(element2, "fill"), Color.FromRgb(53, 54, 53));
		_mapFillBaseOpacity = _mapFill.Opacity;
		ApplyLayerOpacity();
		_mapStroke = CreatePen(ParseColor(Attr(element2, "stroke"), Color.FromRgb(182, 182, 174)), ParseDouble(Attr(element2, "stroke-width"), 2.48));
		_markers = new List<MapMarker>();
		Rect bounds = default(Rect);
		foreach (XElement item in from element in xElement.Descendants()
			where element.Name.LocalName == "image"
			select element)
		{
			string text = Attr(item, "href") ?? "";
			if (!text.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
			{
				continue;
			}
			BitmapImage bitmapImage = DecodeBitmap(text.Split(',', 2)[1]);
			if (bitmapImage == null)
			{
				continue;
			}
			XElement xElement2 = item.Parent?.Elements().FirstOrDefault((XElement element) => element.Name.LocalName == "title");
			bounds = new Rect(ParseDouble(Attr(item, "x"), 0.0), ParseDouble(Attr(item, "y"), 0.0), ParseDouble(Attr(item, "width"), bitmapImage.PixelWidth), ParseDouble(Attr(item, "height"), bitmapImage.PixelHeight));
			Matrix val = Matrix.Identity;
			foreach (XElement item2 in (from element in item.Ancestors()
				where element.Name.LocalName == "g"
				select element).Reverse())
			{
				val = Matrix.Multiply(val, ParseTransform(Attr(item2, "transform")));
			}
			_markers.Add(new MapMarker(bitmapImage, text, bounds, val, xElement2?.Value ?? ""));
		}
		UpdateCurrentTaskPoint();
		base.Cursor = Cursors.Hand;
		InvalidateVisual();
	}

	protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
	{
		//IL_0022: Unknown result type (might be due to invalid IL or missing references)
		//IL_0027: Unknown result type (might be due to invalid IL or missing references)
		base.OnMouseLeftButtonDown(e);
		if (_geometry != null && e.ChangedButton == MouseButton.Left)
		{
			_isDragging = true;
			_dragStart = e.GetPosition(this);
			_dragStartPanX = _panX;
			_dragStartPanY = _panY;
			base.Cursor = Cursors.SizeAll;
			CaptureMouse();
			e.Handled = true;
		}
	}

	protected override void OnMouseMove(MouseEventArgs e)
	{
		//IL_001b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0020: Unknown result type (might be due to invalid IL or missing references)
		base.OnMouseMove(e);
		if (_isDragging && e.LeftButton == MouseButtonState.Pressed)
		{
			Point position = e.GetPosition(this);
			_panX = _dragStartPanX + position.X - _dragStart.X;
			_panY = _dragStartPanY + position.Y - _dragStart.Y;
			InvalidateVisual();
			e.Handled = true;
		}
	}

	protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
	{
		base.OnMouseLeftButtonUp(e);
		if (_isDragging)
		{
			EndDrag();
			e.Handled = true;
		}
	}

	protected override void OnLostMouseCapture(MouseEventArgs e)
	{
		base.OnLostMouseCapture(e);
		_isDragging = false;
		base.Cursor = ((_geometry == null) ? Cursors.Arrow : Cursors.Hand);
	}

	private void EndDrag()
	{
		_isDragging = false;
		if (base.IsMouseCaptured)
		{
			ReleaseMouseCapture();
		}
		base.Cursor = ((_geometry == null) ? Cursors.Arrow : Cursors.Hand);
	}

	protected override void OnRender(DrawingContext drawingContext)
	{
		//IL_00ea: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ef: Unknown result type (might be due to invalid IL or missing references)
		//IL_0105: Unknown result type (might be due to invalid IL or missing references)
		//IL_010a: Unknown result type (might be due to invalid IL or missing references)
		//IL_011a: Unknown result type (might be due to invalid IL or missing references)
		base.OnRender(drawingContext);
		if (_geometry == null || _viewBox.Width <= 0.0 || _viewBox.Height <= 0.0)
		{
			return;
		}
		double num = Math.Max(1.0, base.ActualWidth);
		double num2 = Math.Max(1.0, base.ActualHeight);
		double num3 = Math.Min(num / _viewBox.Width, num2 / _viewBox.Height) * Zoom;
		double num4 = (num - _viewBox.Width * num3) / 2.0 - _viewBox.X * num3 + _panX;
		double num5 = (num2 - _viewBox.Height * num3) / 2.0 - _viewBox.Y * num3 + _panY;
		Matrix matrix = CreateViewTransform();
		matrix.Scale(num3, num3);
		matrix.Translate(num4, num5);
		drawingContext.PushClip(new RectangleGeometry(new Rect(base.RenderSize)));
		drawingContext.PushTransform(new MatrixTransform(matrix));
		drawingContext.DrawGeometry(_mapFill, _mapStroke, _geometry);
		drawingContext.Pop();
		List<(MapMarker, MarkerKind, string)> source = (from marker in _markers
			select (Marker: marker, Kind: GetMarkerKind(marker.Title, _taskTitles), DisplayTitle: _markerNameResolver(marker.Title)) into item
			where IsMarkerVisible(item.Kind)
			select item).ToList();
		foreach (var item5 in source.Where<(MapMarker, MarkerKind, string)>(((MapMarker Marker, MarkerKind Kind, string DisplayTitle) item) => !IsCurrentTaskMarker(item.Marker)))
		{
			MapMarker item2 = item5.Item1;
			MarkerKind item3 = item5.Item2;
			string item4 = item5.Item3;
			Point? currentTaskPoint = _currentTaskPoint;
			DrawMarker(drawingContext, item2, item3, item4, isCurrent: false, currentTaskPoint.HasValue, matrix, num3);
		}
		foreach (var item6 in source.Where<(MapMarker, MarkerKind, string)>(((MapMarker Marker, MarkerKind Kind, string DisplayTitle) item) => IsCurrentTaskMarker(item.Marker)))
		{
			DrawMarker(drawingContext, item6.Item1, item6.Item2, item6.Item3, isCurrent: true, dimmed: false, matrix, num3);
		}
		if (_playerTrailSvg.Count > 1)
		{
			Point prevPt = matrix.Transform(_playerTrailSvg[0]);
			for (int ti = 1; ti < _playerTrailSvg.Count; ti++)
			{
				Point nextPt = matrix.Transform(_playerTrailSvg[ti]);
				drawingContext.DrawLine(PlayerTrailPen, prevPt, nextPt);
				prevPt = nextPt;
			}
		}
		if (_playerSvgPoint.HasValue)
		{
			Point pScreen = matrix.Transform(_playerSvgPoint.Value);
			drawingContext.DrawEllipse(PlayerHaloBrush, null, pScreen, 12.0, 12.0);
			drawingContext.DrawEllipse(PlayerCoreBrush, PlayerOutlinePen, pScreen, 5.5, 5.5);
		}
		drawingContext.Pop();
	}

	private void ApplyLayerOpacity()
	{
		_mapFill.Opacity = _mapFillBaseOpacity * _backgroundOpacity * _backgroundOpacity;
	}

	private Matrix CreateViewTransform()
	{
		double num = _viewBox.X + _viewBox.Width / 2.0;
		double num2 = _viewBox.Y + _viewBox.Height / 2.0;
		Matrix identity = Matrix.Identity;
		identity.Translate(0.0 - num, 0.0 - num2);
		identity.Scale((double)((!_flipHorizontal) ? 1 : (-1)), (double)((!_flipVertical) ? 1 : (-1)));
		identity.Rotate(_rotationDegrees);
		identity.Translate(num, num2);
		return identity;
	}

	private bool IsMarkerVisible(MarkerKind kind)
	{
		switch (kind)
		{
		case MarkerKind.Boss:
			return ShowBossMarkers;
		case MarkerKind.Task:
		case MarkerKind.Area:
			return ShowEntranceMarkers;
		case MarkerKind.Waypoint:
			return ShowWaypointMarkers;
		case MarkerKind.Checkpoint:
			return ShowCheckpointMarkers;
		default:
			return true;
		}
	}

	private bool IsCurrentTaskMarker(MapMarker marker)
	{
		if (!string.IsNullOrWhiteSpace(_currentTaskTitle))
		{
			if (!marker.Title.Contains(_currentTaskTitle, StringComparison.CurrentCultureIgnoreCase))
			{
				return _currentTaskTitle.Contains(marker.Title, StringComparison.CurrentCultureIgnoreCase);
			}
			return true;
		}
		return false;
	}

	private void UpdateCurrentTaskPoint()
	{
		//IL_007f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0084: Unknown result type (might be due to invalid IL or missing references)
		//IL_008d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0092: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a6: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ab: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b4: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d3: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d8: Unknown result type (might be due to invalid IL or missing references)
		//IL_00db: Unknown result type (might be due to invalid IL or missing references)
		//IL_00dc: Unknown result type (might be due to invalid IL or missing references)
		if (string.IsNullOrWhiteSpace(_currentTaskTitle))
		{
			_currentTaskPoint = null;
			return;
		}
		MapMarker mapMarker = (from candidate in _markers.Where(IsCurrentTaskMarker)
			orderby string.Equals(candidate.Title, _currentTaskTitle, StringComparison.CurrentCultureIgnoreCase) descending, candidate.Title.Length
			select candidate).FirstOrDefault();
		if ((object)mapMarker == null)
		{
			_currentTaskPoint = null;
			return;
		}
		Rect bounds = mapMarker.Bounds;
		double num = bounds.X + bounds.Width / 2.0;
		double num2 = bounds.Y + bounds.Height / 2.0;
		Point val = new Point(num, num2);
		Matrix transform = mapMarker.Transform;
		_currentTaskPoint = transform.Transform(val);
	}

	private static void DrawMarker(DrawingContext drawingContext, MapMarker marker, MarkerKind markerKind, string displayTitle, bool isCurrent, bool dimmed, Matrix viewMatrix, double mapScale)
	{
		// Transform ONLY the marker anchor position with the rotated/flipped view matrix,
		// then draw the icon and text label completely upright (0 deg, unflipped) at that screen point!
		Point localCenter = new Point(marker.Bounds.X + marker.Bounds.Width / 2.0, marker.Bounds.Y + marker.Bounds.Height / 2.0);
		Point svgCenter = marker.Transform.Transform(localCenter);
		Point screenCenter = viewMatrix.Transform(svgCenter);

		double markerScale = Math.Clamp(mapScale, 0.28, 1.15);
		Matrix upright = Matrix.Identity;
		upright.Translate(0.0 - localCenter.X, 0.0 - localCenter.Y);
		upright.Scale(markerScale, markerScale);
		upright.Translate(screenCenter.X, screenCenter.Y);

		drawingContext.PushOpacity(dimmed ? 0.68 : 1.0);
		drawingContext.PushTransform(new MatrixTransform(upright));
		if (isCurrent)
		{
			drawingContext.DrawEllipse(null, CurrentTaskRing, localCenter, 24.0, 24.0);
		}
		SolidColorBrush solidColorBrush = new SolidColorBrush(MarkerGlow(markerKind));
		((Freezable)solidColorBrush).Freeze();
		drawingContext.DrawEllipse(solidColorBrush, null, localCenter, isCurrent ? 24 : 18, isCurrent ? 24 : 18);
		drawingContext.DrawImage(marker.Image, marker.Bounds);
		DrawMarkerLabel(drawingContext, marker, displayTitle, markerKind, isCurrent);
		drawingContext.Pop();
		drawingContext.Pop();
	}

	private static BitmapImage? DecodeBitmap(string base64)
	{
		try
		{
			using MemoryStream streamSource = new MemoryStream(Convert.FromBase64String(base64));
			BitmapImage bitmapImage = new BitmapImage();
			bitmapImage.BeginInit();
			bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
			bitmapImage.StreamSource = streamSource;
			bitmapImage.EndInit();
			((Freezable)bitmapImage).Freeze();
			return bitmapImage;
		}
		catch
		{
			return null;
		}
	}

	private static Rect ParseViewBox(string? value)
	{
		//IL_0090: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a2: Unknown result type (might be due to invalid IL or missing references)
		double[] array = (from part in (value ?? "").Split(new char[2] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
			select ParseDouble(part, 0.0)).ToArray();
		if (array.Length != 4 || !(array[2] > 0.0) || !(array[3] > 0.0))
		{
			return new Rect(0.0, 0.0, 1000.0, 1000.0);
		}
		return new Rect(array[0], array[1], array[2], array[3]);
	}

	private static Matrix ParseTransform(string? transform)
	{
		//IL_0000: Unknown result type (might be due to invalid IL or missing references)
		//IL_0005: Unknown result type (might be due to invalid IL or missing references)
		//IL_000e: Unknown result type (might be due to invalid IL or missing references)
		//IL_020d: Unknown result type (might be due to invalid IL or missing references)
		//IL_017c: Unknown result type (might be due to invalid IL or missing references)
		//IL_0181: Unknown result type (might be due to invalid IL or missing references)
		//IL_01e3: Unknown result type (might be due to invalid IL or missing references)
		//IL_01e4: Unknown result type (might be due to invalid IL or missing references)
		//IL_01e6: Unknown result type (might be due to invalid IL or missing references)
		//IL_01eb: Unknown result type (might be due to invalid IL or missing references)
		//IL_0195: Unknown result type (might be due to invalid IL or missing references)
		//IL_019a: Unknown result type (might be due to invalid IL or missing references)
		Matrix val = Matrix.Identity;
		if (string.IsNullOrWhiteSpace(transform))
		{
			return val;
		}
		Matrix identity = default(Matrix);
		foreach (Match item in Regex.Matches(transform, "(translate|scale|rotate|matrix)\\s*\\(([^)]*)\\)", RegexOptions.IgnoreCase))
		{
			string text = item.Groups[1].Value.ToLowerInvariant();
			double[] array = (from value in item.Groups[2].Value.Split(new char[2] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
				select ParseDouble(value, 0.0)).ToArray();
			switch (text)
			{
			case "translate":
				if (array.Length < 1)
				{
					continue;
				}
				identity = new Matrix(1.0, 0.0, 0.0, 1.0, array[0], (array.Length >= 2) ? array[1] : 0.0);
				break;
			case "scale":
				if (array.Length < 1)
				{
					continue;
				}
				identity = new Matrix(array[0], 0.0, 0.0, (array.Length >= 2) ? array[1] : array[0], 0.0, 0.0);
				break;
			case "rotate":
				if (array.Length == 1)
				{
					identity = Matrix.Identity;
					identity.Rotate(array[0]);
					break;
				}
				if (array.Length < 3)
				{
					continue;
				}
				identity = Matrix.Identity;
				identity.Translate(0.0 - array[1], 0.0 - array[2]);
				identity.Rotate(array[0]);
				identity.Translate(array[1], array[2]);
				break;
			case "matrix":
				if (array.Length < 6)
				{
					continue;
				}
				identity = new Matrix(array[0], array[1], array[2], array[3], array[4], array[5]);
				break;
			default:
				continue;
			}
			val = Matrix.Multiply(val, identity);
		}
		return val;
	}

	private static string? Attr(XElement element, string name)
	{
		string name2 = name;
		return element.Attributes().FirstOrDefault((XAttribute attribute) => string.Equals(attribute.Name.LocalName, name2, StringComparison.OrdinalIgnoreCase))?.Value;
	}

	private static double ParseDouble(string? value, double fallback)
	{
		if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
		{
			return fallback;
		}
		return result;
	}

	private static Color ParseColor(string? value, Color fallback)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return fallback;
		}
		try
		{
			return (Color)ColorConverter.ConvertFromString(value);
		}
		catch
		{
			return fallback;
		}
	}

	private static Brush ParseBrush(string? value, Color fallback)
	{
		return new SolidColorBrush(ParseColor(value, fallback));
	}

	private static Brush CreateFrozenBrush(Color color)
	{
		SolidColorBrush brush = new SolidColorBrush(color);
		brush.Freeze();
		return brush;
	}

	private static Pen CreatePen(Color color, double thickness)
	{
		Pen pen = new Pen(new SolidColorBrush(color), thickness);
		((Freezable)pen).Freeze();
		return pen;
	}

	private static MarkerKind GetMarkerKind(string title, IReadOnlySet<string> taskTitles)
	{
		string title2 = title;
		if (title2.Contains("传送点", StringComparison.Ordinal) || title2.Contains("傳送點", StringComparison.Ordinal))
		{
			return MarkerKind.Waypoint;
		}
		if (title2.Contains("记录点", StringComparison.Ordinal) || title2.Contains("記錄點", StringComparison.Ordinal) || title2.Contains("检查点", StringComparison.Ordinal))
		{
			return MarkerKind.Checkpoint;
		}
		if (title2.Contains("祭祀", StringComparison.Ordinal) || title2.Contains("首领", StringComparison.CurrentCultureIgnoreCase) || title2.Contains("首領", StringComparison.CurrentCultureIgnoreCase) || title2.Contains("Boss", StringComparison.CurrentCultureIgnoreCase) || title2.Contains("怪物", StringComparison.Ordinal))
		{
			return MarkerKind.Boss;
		}
		if (taskTitles.Any((string task) => title2.Contains(task, StringComparison.CurrentCultureIgnoreCase) || task.Contains(title2, StringComparison.CurrentCultureIgnoreCase)))
		{
			return MarkerKind.Task;
		}
		return MarkerKind.Area;
	}

	private static Color MarkerGlow(MarkerKind kind)
	{
		switch (kind)
		{
		case MarkerKind.Boss:
			return Color.FromArgb(120, 227, 90, 78);
		case MarkerKind.Task:
		case MarkerKind.Area:
			return Color.FromArgb(110, 229, 150, 69);
		default:
			return Color.FromArgb(95, 67, 203, 232);
		}
	}

	private static void DrawMarkerLabel(DrawingContext drawingContext, MapMarker marker, string displayTitle, MarkerKind kind, bool isCurrent)
	{
		//IL_00b4: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ce: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d3: Unknown result type (might be due to invalid IL or missing references)
		//IL_00dd: Unknown result type (might be due to invalid IL or missing references)
		//IL_00e2: Unknown result type (might be due to invalid IL or missing references)
		//IL_01c7: Unknown result type (might be due to invalid IL or missing references)
		//IL_01e7: Unknown result type (might be due to invalid IL or missing references)
		if (!string.IsNullOrWhiteSpace(displayTitle) && kind != MarkerKind.Checkpoint)
		{
			string textToFormat = ((!isCurrent) ? (kind switch
			{
				MarkerKind.Boss => "首领 · " + displayTitle, 
				MarkerKind.Task => "任务入口 · " + displayTitle, 
				MarkerKind.Waypoint => "传送点", 
				_ => "区域入口 · " + displayTitle, 
			}) : ("当前 · " + displayTitle));
			FormattedText formattedText = new FormattedText(textToFormat, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 29.0, new SolidColorBrush(Color.FromRgb(242, 233, 213)), 1.0);
			Rect bounds = marker.Bounds;
			double num = bounds.Right + 8.0;
			double num2 = bounds.Top + (bounds.Height - formattedText.Height) / 2.0;
			Color color = ((!isCurrent) ? (kind switch
			{
				MarkerKind.Boss => Color.FromArgb(225, 74, 30, 27), 
				MarkerKind.Task => Color.FromArgb(225, 63, 49, 22), 
				MarkerKind.Waypoint => Color.FromArgb(215, 19, 52, 61), 
				_ => Color.FromArgb(220, 50, 36, 22), 
			}) : Color.FromArgb(245, 106, 81, 23));
			SolidColorBrush solidColorBrush = new SolidColorBrush(color);
			((Freezable)solidColorBrush).Freeze();
			drawingContext.DrawRoundedRectangle(solidColorBrush, null, new Rect(num - 5.0, num2 - 3.0, formattedText.Width + 10.0, formattedText.Height + 6.0), 5.0, 5.0);
			drawingContext.DrawText(formattedText, new Point(num, num2));
		}
	}
}
