using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using AtlasDesktop.AutoAlign;
using Microsoft.Win32;

namespace AtlasDesktop;

public class CampaignWindow : Window, IComponentConnector, IStyleConnector
{
	private sealed record ChapterProgressControls(Grid Root, TextBlock Percent, ProgressBar Bar);

	private struct NativePoint
	{
		public int X;

		public int Y;
	}

	private struct NativeRect
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	private struct MinMaxInfo
	{
		public NativePoint Reserved;

		public NativePoint MaxSize;

		public NativePoint MaxPosition;

		public NativePoint MinTrackSize;

		public NativePoint MaxTrackSize;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
	private struct MonitorInfo
	{
		public int Size;

		public NativeRect MonitorArea;

		public NativeRect WorkArea;

		public uint Flags;
	}

	private sealed class UserState
	{
		public int DataVersion { get; set; }

		public int WindowOpacityPercent { get; set; } = 100;


		public bool UseNationalNames { get; set; } = true;


		public Dictionary<string, bool> Completed { get; set; } = new Dictionary<string, bool>();


		public Dictionary<string, string> Notes { get; set; } = new Dictionary<string, string>();


		public Dictionary<int, int> CurrentByChapter { get; set; } = new Dictionary<int, int>();


		public bool AutoAlignEnabled { get; set; } = true;


		public bool AutoSwitchZone { get; set; } = true;


		public string ClientLogPath { get; set; } = "";


		public float? CalibratedTabScale { get; set; }


		public float? CalibratedCornerScale { get; set; }


		public bool MapOnlyMode { get; set; } = true;


		public bool LivePositionTrackingEnabled { get; set; } = true;

	}

	private const int HotkeyId = 20547;

	private const int HotkeyAlignId = 20548;

	private const int WmHotkey = 786;

	private const int WmGetMinMaxInfo = 36;

	private const uint ModAlt = 1u;

	private const uint ModControl = 2u;

	private const uint ModShift = 4u;

	private const uint VirtualKeyM = 77u;

	private const uint VirtualKeyF8 = 119u;

	private const uint MonitorDefaultToNearest = 2u;

	private readonly ObservableCollection<GuideTask> _filteredTasks = new ObservableCollection<GuideTask>();

	private readonly Dictionary<int, ChapterProgressControls> _chapterProgress = new Dictionary<int, ChapterProgressControls>();

	private readonly Dictionary<Brush, double> _backgroundBrushOpacities = new Dictionary<Brush, double>();

	private readonly List<RadioButton> _chapterButtons = new List<RadioButton>();

	private List<ChapterData> _chapters = new List<ChapterData>();

	private NationalNameCatalog? _nameCatalog;

	private ChapterData? _currentChapter;

	private MainWindow? _atlasWindow;

	private UserState _userState = new UserState();

	private DispatcherTimer? _guideTimer;

	private TimeSpan _elapsed;

	private DateTime _timerStartedAt;

	private bool _timerRunning;

	private HwndSource? _source;
	private nint _cachedSelfHandle;

	private bool _hotkeyRegistered;

	private bool _alignHotkeyRegistered;

	private string _alignHotkeyLabel = "F8";

	private readonly AutoAlignController _autoAlign = new AutoAlignController();

	private Border? _autoAlignBar;

	private Ellipse? _autoAlignDot;

	private TextBlock? _autoAlignStatusText;

	private Button? _autoAlignToggleButton;

	private Button? _manualAlignButton;

	private Button? _cycleCandidateButton;

	private Button? _logConfigButton;

	private Button? _mapOnlyToggleButton;

	private Button? _phoneCastButton;

	private LanCompanionServer? _companionServer;

	private readonly object _companionSync = new object();

	private long _companionVersion;

	private CompanionStatePayload _cachedCompanionState = new CompanionStatePayload();

	private CompanionMapGeometryPayload? _cachedCompanionGeometry;

	private PlayerLocationSnapshot? _latestPlayerLocation;

	private LiveMosaicExport? _latestLiveMosaic;

	private string _latestAlignStatus = "等待连接";
	private string? _unmappedLiveZone;

	private double _expandedWindowWidth = 1180.0;

	private bool _suppressFilter;

	private bool _suppressOpacityPersistence;
	private bool _suppressManualTransformNotify;

	private int _backgroundOpacityPercent = 100;

	private bool _compactShowGuide = false;

	internal Grid HeaderGrid;

	internal Grid HeaderDragArea;

	internal StackPanel TitleDetailsStack;

	internal TextBlock CompactTitleText;

	internal StackPanel CompactViewSwitch;

	internal Button CompactMapButton;

	internal Button CompactGuideButton;

	internal Border TimerPanel;

	internal Ellipse TimerIndicator;

	internal TextBlock TimerText;

	internal Button TimerToggleButton;

	internal Button AtlasButton;

	internal Button PinButton;

	internal Button MaximizeButton;

	internal Grid ChapterBarGrid;

	internal TextBlock ChapterNavLabel;

	internal ScrollViewer ChapterNavScroll;

	internal StackPanel ChapterNav;

	internal StackPanel OverallProgressHost;

	internal TextBlock OverallProgressText;

	internal ProgressBar OverallProgressBar;

	internal Grid ContentGrid;

	internal ColumnDefinition MapColumn;

	internal ColumnDefinition PanelGapColumn;

	internal ColumnDefinition GuideColumn;

	internal Border MapPanel;

	internal Grid MapHeaderGrid;

	internal TextBlock ChapterNumberText;

	internal TextBlock ChapterTitleText;

	internal TextBlock ChapterSubtitleText;

	internal Border MapCanvasHost;

	internal ChapterMapControl ChapterMap;

	internal StackPanel MapPlaceholder;

	internal TextBlock MapPlaceholderTitleText;

	internal TextBlock MapPlaceholderHintText;

	internal TextBlock MapViewBadgeText;

	internal Button MapFilterButton;

	internal Border MapFilterPanel;

	internal CheckBox ShowBossMarkers;

	internal CheckBox ShowEntranceMarkers;

	internal CheckBox ShowWaypointMarkers;

	internal CheckBox ShowCheckpointMarkers;

	internal Button FlipHorizontalButton;

	internal Button FlipVerticalButton;

	internal Slider MapRotationSlider;

	internal TextBlock MapRotationText;

	internal Grid MapLegendRow;

	internal Border GuidePanel;

	internal TextBlock GuideProgressText;

	internal Button ResetChapterProgressButton;

	internal ProgressBar GuideProgressBar;

	internal TextBox TaskSearchBox;

	internal TextBlock TaskSearchPlaceholder;

	internal TextBlock TaskCountText;

	internal ScrollViewer TaskScrollViewer;

	internal ItemsControl TaskList;

	internal Grid StatusGrid;

	internal TextBlock StatusText;

	internal Button NameModeButton;

	internal StackPanel OpacityPanel;

	internal Slider WindowOpacitySlider;

	internal TextBlock WindowOpacityText;

	internal TextBlock ShortcutHint;

	private bool _contentLoaded;

	private NameDisplayMode CurrentNameMode
	{
		get
		{
			if (!_userState.UseNationalNames)
			{
				return NameDisplayMode.International;
			}
			return NameDisplayMode.National;
		}
	}

	private static string UserStatePath => System.IO.Path.Combine(AppContext.BaseDirectory, "data", "user-state.json");

	public CampaignWindow()
	{
		//IL_00b7: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bc: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d5: Expected O, but got Unknown
		InitializeComponent();
		TaskList.ItemsSource = _filteredTasks;
		base.Loaded += CampaignWindow_Loaded;
		base.LayoutUpdated += CampaignWindow_LayoutUpdated;
		base.SourceInitialized += CampaignWindow_SourceInitialized;
		base.Closed += CampaignWindow_Closed;
		_guideTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(250.0)
		};
		_guideTimer.Tick += GuideTimer_Tick;
	}

	public void SetInitialCompactView(bool showGuide)
	{
		_compactShowGuide = showGuide;
	}

	public void SaveSnapshot(string path)
	{
		UpdateLayout();
		int pixelWidth = Math.Max(1, (int)Math.Ceiling(base.ActualWidth));
		int pixelHeight = Math.Max(1, (int)Math.Ceiling(base.ActualHeight));
		DpiScale dpi = VisualTreeHelper.GetDpi(this);
		RenderTargetBitmap renderTargetBitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
		renderTargetBitmap.Render(this);
		PngBitmapEncoder pngBitmapEncoder = new PngBitmapEncoder();
		pngBitmapEncoder.Frames.Add(BitmapFrame.Create(renderTargetBitmap));
		using FileStream stream = File.Create(path);
		pngBitmapEncoder.Save(stream);
	}

	private void CampaignWindow_Loaded(object sender, RoutedEventArgs e)
	{
		base.MinWidth = 360.0;
		base.MinHeight = 380.0;
		InitializeMapOnlyHeaderButton();
		InitializeAutoAlignBar();
		LoadChapters();
		ApplyBackgroundOpacity(_userState.WindowOpacityPercent);
		RegisterHotkey();
		InitializeAutoAlignController();
		InitializeCompanionServer();
		UpdateMapOnlyToggleVisual();
		if (_userState.MapOnlyMode && base.WindowState == WindowState.Normal && base.Width > 760.0)
		{
			_expandedWindowWidth = base.Width;
			base.Width = 580.0;
		}
		ApplyResponsiveLayout();
	}

	private void WindowOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (!_suppressOpacityPersistence && base.IsInitialized)
		{
			int num = Math.Clamp((int)Math.Round(e.NewValue), 35, 100);
			ApplyBackgroundOpacityToVisualTree((DependencyObject)(object)this, num);
			if (WindowOpacityText != null)
			{
				WindowOpacityText.Text = $"{num}%";
			}
			_userState.WindowOpacityPercent = num;
			if (_chapters.Count > 0)
			{
				SaveUserState();
			}
		}
	}

	private void ApplyBackgroundOpacity(int requestedPercent)
	{
		int num = Math.Clamp(requestedPercent, 35, 100);
		_suppressOpacityPersistence = true;
		try
		{
			if (WindowOpacitySlider != null && Math.Abs(WindowOpacitySlider.Value - (double)num) > double.Epsilon)
			{
				WindowOpacitySlider.Value = num;
			}
		}
		finally
		{
			_suppressOpacityPersistence = false;
		}
		ApplyBackgroundOpacityToVisualTree((DependencyObject)(object)this, num);
		if (WindowOpacityText != null)
		{
			WindowOpacityText.Text = $"{num}%";
		}
	}

	private void CampaignWindow_LayoutUpdated(object? sender, EventArgs e)
	{
		if (_backgroundOpacityPercent < 100)
		{
			ApplyBackgroundOpacityToVisualTree((DependencyObject)(object)this, _backgroundOpacityPercent);
		}
	}

	private void ApplyBackgroundOpacityToVisualTree(DependencyObject root, int requestedPercent)
	{
		_backgroundOpacityPercent = Math.Clamp(requestedPercent, 35, 100);
		double factor = (double)_backgroundOpacityPercent / 100.0;
		ApplyBackgroundOpacity(root, factor);
		int childrenCount = VisualTreeHelper.GetChildrenCount(root);
		for (int i = 0; i < childrenCount; i++)
		{
			ApplyBackgroundOpacityToVisualTree(VisualTreeHelper.GetChild(root, i), _backgroundOpacityPercent);
		}
	}

	private void ApplyBackgroundOpacity(DependencyObject element, double factor)
	{
		if (element == ChapterMap)
		{
			ChapterMap.BackgroundOpacity = factor;
			return;
		}
		Brush brush = ((element is Control control) ? control.Background : ((element is Panel panel) ? panel.Background : ((element is Border border) ? border.Background : ((!(element is TextBlock textBlock)) ? null : textBlock.Background))));
		Brush brush2 = brush;
		if (brush2 != null)
		{
			if (((Freezable)brush2).IsFrozen)
			{
				Brush brush3 = brush2.CloneCurrentValue();
				SetElementBackground(element, brush3);
				_backgroundBrushOpacities[brush3] = brush3.Opacity;
				brush2 = brush3;
			}
			if (!_backgroundBrushOpacities.TryGetValue(brush2, out var value))
			{
				value = brush2.Opacity;
				_backgroundBrushOpacities[brush2] = value;
			}
			brush2.Opacity = Math.Clamp(value * factor, 0.0, 1.0);
		}
	}

	private static void SetElementBackground(DependencyObject element, Brush background)
	{
		if (!(element is Control control))
		{
			if (!(element is Panel panel))
			{
				if (!(element is Border border))
				{
					if (element is TextBlock textBlock)
					{
						((DependencyObject)textBlock).SetCurrentValue(TextBlock.BackgroundProperty, (object)background);
					}
				}
				else
				{
					((DependencyObject)border).SetCurrentValue(Border.BackgroundProperty, (object)background);
				}
			}
			else
			{
				((DependencyObject)panel).SetCurrentValue(Panel.BackgroundProperty, (object)background);
			}
		}
		else
		{
			((DependencyObject)control).SetCurrentValue(Control.BackgroundProperty, (object)background);
		}
	}

	private void CampaignWindow_SizeChanged(object sender, SizeChangedEventArgs e)
	{
		ApplyResponsiveLayout();
	}

	private void CampaignWindow_StateChanged(object? sender, EventArgs e)
	{
		if (MaximizeButton != null)
		{
			bool flag = base.WindowState == WindowState.Maximized;
			MaximizeButton.Content = (flag ? "❐" : "□");
			MaximizeButton.ToolTip = (flag ? "还原窗口" : "最大化");
		}
	}

	private void ApplyResponsiveLayout()
	{
		if (!base.IsInitialized || HeaderGrid == null)
		{
			return;
		}
		bool mapOnly = _userState.MapOnlyMode;
		double num = ((base.ActualWidth > 0.0) ? base.ActualWidth : base.Width);
		bool flag = num < 980.0;
		bool flag2 = num < 900.0;
		bool flag3 = num < 720.0;
		HeaderGrid.Margin = new Thickness(flag ? 10 : 18, 0.0, flag ? 10 : 18, 0.0);
		ChapterBarGrid.Margin = new Thickness(flag ? 10 : 18, 0.0, flag ? 10 : 18, 0.0);
		ContentGrid.Margin = new Thickness(flag ? 10 : 18, flag ? 8 : 14, flag ? 10 : 18, flag ? 8 : 14);
		StatusGrid.Margin = new Thickness(flag ? 10 : 18, 0.0, flag ? 10 : 18, 0.0);
		CompactViewSwitch.Visibility = ((!flag || mapOnly) ? Visibility.Collapsed : Visibility.Visible);
		TimerPanel.Visibility = ((flag2 || mapOnly) ? Visibility.Collapsed : Visibility.Visible);
		AtlasButton.Visibility = ((flag2 || mapOnly) ? Visibility.Collapsed : Visibility.Visible);
		TitleDetailsStack.Visibility = (flag3 ? Visibility.Collapsed : Visibility.Visible);
		CompactTitleText.Visibility = ((!flag3) ? Visibility.Collapsed : Visibility.Visible);
		ChapterSubtitleText.Visibility = (flag ? Visibility.Collapsed : Visibility.Visible);
		MapLegendRow.Visibility = (flag ? Visibility.Collapsed : Visibility.Visible);
		MapHeaderGrid.Margin = (flag ? new Thickness(12.0, 10.0, 12.0, 8.0) : new Thickness(20.0, 17.0, 20.0, 12.0));
		MapCanvasHost.Margin = (flag ? new Thickness(10.0, 0.0, 10.0, 10.0) : new Thickness(18.0, 0.0, 18.0, 12.0));
		ChapterTitleText.FontSize = (flag ? 20 : 25);
		ChapterNavLabel.Visibility = (flag ? Visibility.Collapsed : Visibility.Visible);
		OverallProgressHost.Visibility = (flag ? Visibility.Collapsed : Visibility.Visible);
		ShortcutHint.Visibility = (flag ? Visibility.Collapsed : Visibility.Visible);
		ChapterNavScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
		double num2 = ((flag && _chapterButtons.Count > 0) ? Math.Clamp((num - 32.0 - (double)((_chapterButtons.Count - 1) * 4)) / (double)_chapterButtons.Count, 50.0, 112.0) : double.NaN);
		foreach (RadioButton chapterButton in _chapterButtons)
		{
			if (flag)
			{
				chapterButton.Width = num2;
				chapterButton.MinWidth = 0.0;
				chapterButton.Margin = new Thickness(0.0, 0.0, 4.0, 0.0);
			}
			else
			{
				((DependencyObject)chapterButton).ClearValue(FrameworkElement.WidthProperty);
				((DependencyObject)chapterButton).ClearValue(FrameworkElement.MinWidthProperty);
				((DependencyObject)chapterButton).ClearValue(FrameworkElement.MarginProperty);
			}
			if (chapterButton.Tag is ChapterData chapterData && _chapterProgress.TryGetValue(chapterData.Number, out ChapterProgressControls value))
			{
				value.Root.Width = (flag ? Math.Max(34.0, num2 - 20.0) : 98.0);
			}
		}
		if (mapOnly)
		{
			MapPanel.Visibility = Visibility.Visible;
			GuidePanel.Visibility = Visibility.Collapsed;
			MapColumn.Width = new GridLength(1.0, GridUnitType.Star);
			GuideColumn.Width = new GridLength(0.0);
			PanelGapColumn.Width = new GridLength(0.0);
		}
		else if (flag)
		{
			MapPanel.Visibility = (_compactShowGuide ? Visibility.Collapsed : Visibility.Visible);
			GuidePanel.Visibility = ((!_compactShowGuide) ? Visibility.Collapsed : Visibility.Visible);
			MapColumn.Width = (_compactShowGuide ? new GridLength(0.0) : new GridLength(1.0, GridUnitType.Star));
			GuideColumn.Width = (_compactShowGuide ? new GridLength(1.0, GridUnitType.Star) : new GridLength(0.0));
			PanelGapColumn.Width = new GridLength(0.0);
		}
		else
		{
			MapPanel.Visibility = Visibility.Visible;
			GuidePanel.Visibility = Visibility.Visible;
			MapColumn.Width = new GridLength(0.9, GridUnitType.Star);
			GuideColumn.Width = new GridLength(1.1, GridUnitType.Star);
			PanelGapColumn.Width = new GridLength(14.0);
		}
		if (_autoAlignBar != null)
		{
			_autoAlignBar.Margin = (flag ? new Thickness(10.0, 0.0, 10.0, 8.0) : new Thickness(18.0, 0.0, 18.0, 8.0));
		}
		if (_autoAlignStatusText != null)
		{
			_autoAlignStatusText.Visibility = (num < 460.0 ? Visibility.Collapsed : Visibility.Visible);
		}
		if (_logConfigButton != null)
		{
			_logConfigButton.Visibility = (num < 500.0 ? Visibility.Collapsed : Visibility.Visible);
		}
		SolidColorBrush background = new SolidColorBrush(_compactShowGuide ? Color.FromRgb(25, 34, 42) : Color.FromRgb(43, 78, 72));
		SolidColorBrush background2 = new SolidColorBrush(_compactShowGuide ? Color.FromRgb(43, 78, 72) : Color.FromRgb(25, 34, 42));
		CompactMapButton.Background = background;
		CompactGuideButton.Background = background2;
	}

	private void CompactMapButton_Click(object sender, RoutedEventArgs e)
	{
		_compactShowGuide = false;
		ApplyResponsiveLayout();
	}

	private void CompactGuideButton_Click(object sender, RoutedEventArgs e)
	{
		_compactShowGuide = true;
		ApplyResponsiveLayout();
	}

	private void CampaignWindow_SourceInitialized(object? sender, EventArgs e)
	{
		_cachedSelfHandle = new WindowInteropHelper(this).Handle;
		_source = HwndSource.FromHwnd(_cachedSelfHandle);
		_source?.AddHook(WindowMessageHook);
	}

	private void RegisterHotkey()
	{
		nint handle = new WindowInteropHelper(this).Handle;
		_hotkeyRegistered = RegisterHotKey(handle, 20547, 3u, 77u);
		if (!_hotkeyRegistered)
		{
			_hotkeyRegistered = RegisterHotKey(handle, 20547, 6u, 77u);
			if (!_hotkeyRegistered)
			{
				StatusText.Text = "全局快捷键被占用，可用右上角按钮控制窗口";
			}
		}

		// Register global F8 (fallback Alt+F8) for instant in-game map orientation alignment
		_alignHotkeyRegistered = RegisterHotKey(handle, HotkeyAlignId, 0u, VirtualKeyF8);
		if (_alignHotkeyRegistered)
		{
			_alignHotkeyLabel = "F8";
		}
		else
		{
			_alignHotkeyRegistered = RegisterHotKey(handle, HotkeyAlignId, ModAlt, VirtualKeyF8);
			_alignHotkeyLabel = _alignHotkeyRegistered ? "Alt+F8" : "手动";
		}
		if (_manualAlignButton != null)
		{
			_manualAlignButton.Content = $"校准 {_alignHotkeyLabel}";
			_manualAlignButton.ToolTip = $"截取游戏内 Tab 大地图或右上角小地图并自动旋转对齐（全局快捷键：{_alignHotkeyLabel}）";
		}
	}

	private void LoadChapters()
	{
		string text = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "chapter-data.json");
		string path = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "cn-name-map.json");
		try
		{
			if (!File.Exists(text))
			{
				throw new FileNotFoundException("缺少章节任务数据", text);
			}
			string json = File.ReadAllText(text);
			_chapters = JsonSerializer.Deserialize<List<ChapterData>>(json, new JsonSerializerOptions
			{
				PropertyNameCaseInsensitive = true
			}) ?? new List<ChapterData>();
			if (_chapters.Count == 0)
			{
				throw new InvalidDataException("章节任务数据为空");
			}
			LoadUserState();
			_nameCatalog = NationalNameCatalog.Load(path);
			ApplyNameMode();
			ChapterNav.Children.Clear();
			_chapterButtons.Clear();
			foreach (ChapterData chapter in _chapters)
			{
				ChapterProgressControls chapterProgressControls = CreateChapterButtonContent(chapter);
				RadioButton radioButton = new RadioButton
				{
					Content = chapterProgressControls.Root,
					Tag = chapter,
					Style = (Style)FindResource("ChapterButton")
				};
				_chapterProgress[chapter.Number] = chapterProgressControls;
				_chapterButtons.Add(radioButton);
				radioButton.Checked += ChapterButton_Checked;
				ChapterNav.Children.Add(radioButton);
			}
			int index = Math.Clamp(App.StartupChapter - 1, 0, ChapterNav.Children.Count - 1);
			((RadioButton)ChapterNav.Children[index]).IsChecked = true;
			StatusText.Text = $"已加载 {_chapters.Count} 章 · {_chapters.Sum((ChapterData chapter) => chapter.Tasks.Count)} 个任务 · 完全离线";
			RefreshAllProgress();
			if (_currentChapter != null)
			{
				ApplyTaskFilter();
			}
		}
		catch (Exception ex)
		{
			StatusText.Text = "章节数据加载失败";
			MessageBox.Show(this, "剧情地图加载失败。\n\n" + ex.Message + "\n\n数据文件：" + text, "POE2WAY 剧情地图助手", MessageBoxButton.OK, MessageBoxImage.Hand);
		}
	}

	private void ChapterButton_Checked(object sender, RoutedEventArgs e)
	{
		if (sender is RadioButton { Tag: ChapterData tag })
		{
			_currentChapter = tag;
			ChapterNumberText.Text = $"第 {tag.Number:00} 章";
			ChapterTitleText.Text = $"第 {tag.Number} 章";
			ChapterSubtitleText.Text = tag.DisplaySubtitle;
			ResetChapterMap();
			SelectInitialTask(tag);
			_suppressFilter = true;
			TaskSearchBox.Text = "";
			_suppressFilter = false;
			ApplyTaskFilter();
			ChapterMap.Zoom = 1.0;
			ResetMapTransform();
			RefreshAllProgress();
		}
	}

	private void ResetChapterMap()
	{
		ChapterMap.Clear();
		ChapterMap.Zoom = 1.0;
		ResetMapTransform();
		MapPlaceholder.Visibility = Visibility.Collapsed;
		ChapterMap.Visibility = Visibility.Collapsed;
	}

	private bool LoadTaskMap(GuideTask task)
	{
		ChapterMap.Clear();
		ChapterMap.Visibility = Visibility.Collapsed;
		MapPlaceholder.Visibility = Visibility.Collapsed;
		if (string.IsNullOrWhiteSpace(task.MapFile))
		{
			ShowMapPlaceholder(task.DisplayTitle);
			return false;
		}
		string path = task.MapFile.Replace('/', System.IO.Path.DirectorySeparatorChar);
		string path2 = System.IO.Path.Combine(AppContext.BaseDirectory, "data", path);
		try
		{
			if (!File.Exists(path2))
			{
				ShowMapPlaceholder(task.DisplayTitle);
				return false;
			}
			ChapterMap.LoadSvg(path2);
			if (_currentChapter != null)
			{
				ChapterMap.SetTaskTitles(_currentChapter.Tasks.Select((GuideTask candidate) => candidate.Title));
			}
			ChapterMap.SetCurrentTaskTitle(task.Title);
			if (!ChapterMap.HasMap)
			{
				ShowMapPlaceholder(task.DisplayTitle);
				return false;
			}
			ChapterMap.Visibility = Visibility.Visible;
			return true;
		}
		catch
		{
			ShowMapPlaceholder(task.DisplayTitle);
			return false;
		}
	}

	private void ShowMapPlaceholder(string? taskTitle = null)
	{
		ChapterMap.Clear();
		ChapterMap.Visibility = Visibility.Collapsed;
		MapPlaceholderTitleText.Text = "地图待原站补齐";
		MapPlaceholderHintText.Text = (string.IsNullOrWhiteSpace(taskTitle) ? "任务目标、奖励与提示仍可查看" : ("当前小节：" + taskTitle + "\n任务目标、奖励与提示仍可查看"));
		MapPlaceholder.Visibility = Visibility.Visible;
	}

	private void ApplyTaskFilter()
	{
		if (_currentChapter == null)
		{
			return;
		}
		string query = TaskSearchBox.Text.Trim();
		IEnumerable<GuideTask> enumerable = _currentChapter.Tasks.AsEnumerable();
		if (query.Length > 0)
		{
			enumerable = enumerable.Where((GuideTask task) => MatchesSearch(task, query));
		}
		_filteredTasks.Clear();
		foreach (GuideTask item in enumerable)
		{
			_filteredTasks.Add(item);
		}
		TaskCountText.Text = $"显示 {_filteredTasks.Count} / {_currentChapter.Tasks.Count}";
		RefreshCurrentChapterProgress();
		if (_filteredTasks.Count == 0)
		{
			StatusText.Text = "本章没有匹配的任务";
		}
		else
		{
			int value = _currentChapter.Tasks.Count((GuideTask task) => task.IsComplete);
			StatusText.Text = $"第 {_currentChapter.Number} 章 · {_currentChapter.DisplaySubtitle} · 已完成 {value}/{_currentChapter.Tasks.Count} · {ChapterMap.MarkerCount} 个地图标记";
		}
		GuideTask guideTask = _filteredTasks.FirstOrDefault((GuideTask task) => task.IsCurrent);
		if (guideTask != null)
		{
			ScrollTaskIntoView(guideTask);
		}
	}

	private bool MatchesSearch(GuideTask task, string query)
	{
		string query2 = query;
		if (!ContainsAny(task.Title, query2) && !Contains(task.DisplayTitle, query2) && !ContainsAny(task.Objective, query2) && !Contains(task.DisplayObjective, query2) && !ContainsAny(task.Notice, query2) && !Contains(task.DisplayNotice, query2) && !task.Rewards.Any((GuideReward reward) => Contains(reward.Label, query2) || ContainsAny(reward.Text, query2) || Contains(reward.DisplayText, query2)) && !task.Tips.Any((string tip) => ContainsAny(tip, query2)) && !task.DisplayTips.Any((string tip) => Contains(tip, query2)))
		{
			return task.Bosses.Any((GuideBoss boss) => ContainsAny(boss.Name, query2) || Contains(boss.DisplayName, query2));
		}
		return true;
		static bool Contains(string? value, string term)
		{
			if (!string.IsNullOrWhiteSpace(value))
			{
				return value.Contains(term, StringComparison.CurrentCultureIgnoreCase);
			}
			return false;
		}
		bool ContainsAny(string? source, string term)
		{
			if (!Contains(source, term) && !Contains(_nameCatalog?.ResolveText(source ?? "", NameDisplayMode.National), term))
			{
				return Contains(_nameCatalog?.ResolveText(source ?? "", NameDisplayMode.International), term);
			}
			return true;
		}
	}

	private void ApplyNameMode()
	{
		if (_nameCatalog != null)
		{
			_nameCatalog.Apply(_chapters, CurrentNameMode);
			ChapterMap.SetMarkerNameResolver(GetMarkerTextForCurrentMode);
			TaskList.Items.Refresh();
			NameModeButton.Content = ((CurrentNameMode == NameDisplayMode.National) ? "名称：国服" : "名称：国际服");
			NameModeButton.ToolTip = ((CurrentNameMode == NameDisplayMode.National) ? "当前显示国服名称，点击切换为国际服名称；两种名称都可搜索" : "当前显示国际服名称，点击切换为国服名称；两种名称都可搜索");
		}
	}

	private string GetMarkerTextForCurrentMode(string source)
	{
		return _nameCatalog?.GetMarkerText(source, CurrentNameMode) ?? source;
	}

	private void NameModeButton_Click(object sender, RoutedEventArgs e)
	{
		_userState.UseNationalNames = !_userState.UseNationalNames;
		ApplyNameMode();
		SaveUserState();
		if (_currentChapter == null)
		{
			return;
		}
		GuideTask guideTask = _currentChapter.Tasks.FirstOrDefault((GuideTask task) => task.IsCurrent);
		if (guideTask != null)
		{
			ChapterNumberText.Text = $"第 {_currentChapter.Number:00} 章 · 第 {guideTask.Number:00} 节";
			ChapterTitleText.Text = guideTask.DisplayTitle;
			ChapterSubtitleText.Text = $"第 {_currentChapter.Number} 章 · 第 {guideTask.Number:00} 节";
			if (ChapterMap.HasMap)
			{
				MapViewBadgeText.Text = "当前地图 · " + guideTask.DisplayTitle;
				MapViewBadgeText.ToolTip = $"地图已切换到第 {guideTask.Number:00} 节：{guideTask.DisplayTitle}";
			}
			else
			{
				ShowMapPlaceholder(guideTask.DisplayTitle);
				MapViewBadgeText.Text = "地图待原站补齐 · " + guideTask.DisplayTitle;
			}
		}
		ApplyTaskFilter();
	}

	private void TaskSearchBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (TaskSearchPlaceholder != null)
		{
			TaskSearchPlaceholder.Visibility = ((!string.IsNullOrEmpty(TaskSearchBox.Text)) ? Visibility.Collapsed : Visibility.Visible);
		}
		if (!_suppressFilter && _currentChapter != null)
		{
			ApplyTaskFilter();
		}
	}

	private ChapterProgressControls CreateChapterButtonContent(ChapterData chapter)
	{
		TextBlock element = new TextBlock
		{
			Text = $"第 {chapter.Number} 章",
			FontSize = 12.5,
			FontWeight = FontWeights.SemiBold
		};
		TextBlock textBlock = new TextBlock
		{
			Text = "0%",
			FontSize = 10.5,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center
		};
		ProgressBar progressBar = new ProgressBar
		{
			Height = 3.0,
			Margin = new Thickness(0.0, 5.0, 0.0, 0.0),
			Minimum = 0.0,
			Maximum = 100.0,
			Value = 0.0,
			Foreground = new SolidColorBrush(Color.FromRgb(217, 185, 110)),
			Background = new SolidColorBrush(Color.FromRgb(37, 49, 57)),
			BorderThickness = new Thickness(0.0)
		};
		Grid obj = new Grid
		{
			Width = 98.0,
			Children = 
			{
				(UIElement)element,
				(UIElement)textBlock
			}
		};
		Grid element2 = new Grid
		{
			Children = { (UIElement)progressBar },
			Margin = new Thickness(0.0, 25.0, 0.0, 0.0)
		};
		obj.Children.Add(element2);
		return new ChapterProgressControls(obj, textBlock, progressBar);
	}

	private void LoadUserState()
	{
		string userStatePath = UserStatePath;
		_userState = new UserState
		{
			DataVersion = 2
		};
		if (!File.Exists(userStatePath))
		{
			return;
		}
		try
		{
			string json = File.ReadAllText(userStatePath);
			_userState = JsonSerializer.Deserialize<UserState>(json) ?? new UserState();
		}
		catch
		{
			_userState = new UserState
			{
				DataVersion = 2
			};
		}
		if (_userState.DataVersion < 2)
		{
			MigrateFifthChapterProgress();
			_userState.DataVersion = 2;
			SaveUserState();
		}
		foreach (ChapterData chapter in _chapters)
		{
			foreach (GuideTask task in chapter.Tasks)
			{
				string key = TaskKey(chapter, task);
				task.IsComplete = _userState.Completed.TryGetValue(key, out var value) && value;
				task.Note = (_userState.Notes.TryGetValue(key, out string value2) ? value2 : "");
			}
		}
	}

	private void MigrateFifthChapterProgress()
	{
		Dictionary<int, int> dictionary = new Dictionary<int, int>
		{
			[12] = 14,
			[13] = 15,
			[14] = 12,
			[15] = 16,
			[16] = 17,
			[17] = 18,
			[18] = 19,
			[19] = 20
		};
		_userState.Completed = RemapChapterTaskKeys(_userState.Completed, dictionary);
		_userState.Notes = RemapChapterTaskKeys(_userState.Notes, dictionary);
		if (_userState.CurrentByChapter.TryGetValue(5, out var value) && dictionary.TryGetValue(value, out var value2))
		{
			_userState.CurrentByChapter[5] = value2;
		}
	}

	private static Dictionary<string, T> RemapChapterTaskKeys<T>(Dictionary<string, T> source, IReadOnlyDictionary<int, int> oldToNew)
	{
		IReadOnlyDictionary<int, int> oldToNew2 = oldToNew;
		Dictionary<string, T> dictionary = source.Where<KeyValuePair<string, T>>((KeyValuePair<string, T> pair) => !IsRemappedFifthChapterKey(pair.Key, oldToNew2)).ToDictionary((KeyValuePair<string, T> pair) => pair.Key, (KeyValuePair<string, T> pair) => pair.Value);
		foreach (KeyValuePair<int, int> item in oldToNew2)
		{
			item.Deconstruct(out var key, out var value);
			int value2 = key;
			int value3 = value;
			string key2 = $"5:{value2}";
			if (source.TryGetValue(key2, out T value4))
			{
				dictionary[$"5:{value3}"] = value4;
			}
		}
		return dictionary;
	}

	private static bool IsRemappedFifthChapterKey(string key, IReadOnlyDictionary<int, int> oldToNew)
	{
		int num = key.IndexOf(':');
		if (num > 0 && int.TryParse(key.Substring(0, num), out var result) && result == 5)
		{
			int num2 = num + 1;
			if (int.TryParse(key.Substring(num2, key.Length - num2), out var result2))
			{
				return oldToNew.ContainsKey(result2);
			}
		}
		return false;
	}

	private void SaveUserState()
	{
		try
		{
			string directoryName = System.IO.Path.GetDirectoryName(UserStatePath);
			if (!string.IsNullOrWhiteSpace(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			string contents = JsonSerializer.Serialize(_userState, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			File.WriteAllText(UserStatePath, contents);
		}
		catch
		{
		}
	}

	private void RefreshAllProgress()
	{
		int num = _chapters.Sum((ChapterData chapter) => chapter.Tasks.Count);
		int num2 = _chapters.Sum((ChapterData chapter) => chapter.Tasks.Count((GuideTask task) => task.IsComplete));
		int num3 = ((num != 0) ? ((int)Math.Round((double)num2 * 100.0 / (double)num)) : 0);
		OverallProgressText.Text = $"{num2} / {num} · {num3}%";
		OverallProgressBar.Value = num3;
		foreach (ChapterData chapter in _chapters)
		{
			int count = chapter.Tasks.Count;
			int num4 = chapter.Tasks.Count((GuideTask task) => task.IsComplete);
			int num5 = ((count != 0) ? ((int)Math.Round((double)num4 * 100.0 / (double)count)) : 0);
			if (_chapterProgress.TryGetValue(chapter.Number, out ChapterProgressControls value))
			{
				value.Percent.Text = $"{num5}%";
				value.Bar.Value = num5;
			}
		}
		RefreshCurrentChapterProgress();
	}

	private void RefreshCurrentChapterProgress()
	{
		if (_currentChapter != null)
		{
			int count = _currentChapter.Tasks.Count;
			int num = _currentChapter.Tasks.Count((GuideTask task) => task.IsComplete);
			int num2 = ((count != 0) ? ((int)Math.Round((double)num * 100.0 / (double)count)) : 0);
			GuideProgressText.Text = $"进度 {num} / {count} · {num2}%";
			GuideProgressBar.Value = num2;
		}
	}

	private void SelectInitialTask(ChapterData chapter)
	{
		GuideTask guideTask = null;
		int number;
		if (App.StartupTask > 0)
		{
			guideTask = chapter.Tasks.FirstOrDefault((GuideTask task) => task.Number == App.StartupTask);
		}
		else if (_userState.CurrentByChapter.TryGetValue(chapter.Number, out number))
		{
			guideTask = chapter.Tasks.FirstOrDefault((GuideTask task) => task.Number == number);
		}
		if (guideTask == null)
		{
			guideTask = chapter.Tasks.FirstOrDefault((GuideTask task) => !task.IsComplete) ?? chapter.Tasks.FirstOrDefault();
		}
		if (guideTask != null)
		{
			SetCurrentTask(guideTask);
		}
	}

	private void SetCurrentTask(GuideTask selected)
	{
		if (_currentChapter == null)
		{
			return;
		}
		foreach (GuideTask task in _currentChapter.Tasks)
		{
			task.IsCurrent = task == selected;
		}
		_userState.CurrentByChapter[_currentChapter.Number] = selected.Number;
		ChapterNumberText.Text = $"第 {_currentChapter.Number:00} 章 · 第 {selected.Number:00} 节";
		ChapterTitleText.Text = selected.DisplayTitle;
		ChapterSubtitleText.Text = $"第 {_currentChapter.Number} 章 · 第 {selected.Number:00} 节";
		ResetMapTransform();
		bool flag = LoadTaskMap(selected);
		_autoAlign.OnTaskChanged(GetTaskSvgFullPath(selected));
		if (_cycleCandidateButton != null)
		{
			_cycleCandidateButton.IsEnabled = false;
		}
		MapViewBadgeText.Text = (flag ? ("当前地图 · " + selected.DisplayTitle) : ("地图待原站补齐 · " + selected.DisplayTitle));
		MapViewBadgeText.ToolTip = (flag ? $"地图已切换到第 {selected.Number:00} 节：{selected.DisplayTitle}" : "原站当前没有提供这个小节的地图；任务目标、奖励与提示仍可查看");
		_unmappedLiveZone = null;
		RefreshCompanionCache(refreshGeometry: true);
		SaveUserState();
	}

	private void ToggleTaskCompletion(GuideTask task, bool moveNext)
	{
		GuideTask task2 = task;
		if (_currentChapter == null)
		{
			return;
		}
		task2.IsComplete = !task2.IsComplete;
		string key = TaskKey(_currentChapter, task2);
		_userState.Completed[key] = task2.IsComplete;
		SetCurrentTask(task2);
		if (moveNext && task2.IsComplete)
		{
			GuideTask guideTask = _currentChapter.Tasks.FirstOrDefault((GuideTask candidate) => candidate.Number > task2.Number);
			if (guideTask != null)
			{
				SetCurrentTask(guideTask);
			}
		}
		RefreshAllProgress();
		ApplyTaskFilter();
		SaveUserState();
	}

	private void ScrollTaskIntoView(GuideTask task)
	{
		GuideTask task2 = task;
		Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
		{
			if (TaskList.ItemContainerGenerator.ContainerFromItem(task2) is FrameworkElement frameworkElement)
			{
				frameworkElement.BringIntoView();
			}
		}));
	}

	private void TaskCompleteButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is FrameworkElement { Tag: GuideTask tag })
		{
			ToggleTaskCompletion(tag, moveNext: false);
		}
	}

	private void TaskCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (sender is FrameworkElement { DataContext: GuideTask dataContext })
		{
			SetCurrentTask(dataContext);
			e.Handled = true;
		}
	}

	private void TaskCompleteNextButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is FrameworkElement { Tag: GuideTask tag })
		{
			ToggleTaskCompletion(tag, moveNext: true);
		}
	}

	private void TaskNoteButton_Click(object sender, RoutedEventArgs e)
	{
		if (sender is FrameworkElement { Tag: GuideTask tag })
		{
			tag.IsNoteOpen = !tag.IsNoteOpen;
			SetCurrentTask(tag);
		}
	}

	private void TaskNoteTextBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (_currentChapter != null && sender is FrameworkElement { DataContext: GuideTask dataContext })
		{
			_userState.Notes[TaskKey(_currentChapter, dataContext)] = dataContext.Note;
			SaveUserState();
		}
	}

	private void TimerToggleButton_Click(object sender, RoutedEventArgs e)
	{
		if (_timerRunning)
		{
			_elapsed = DateTime.Now - _timerStartedAt;
			_timerRunning = false;
			DispatcherTimer? guideTimer = _guideTimer;
			if (guideTimer != null)
			{
				guideTimer.Stop();
			}
			TimerToggleButton.Content = "▶";
			TimerIndicator.Fill = new SolidColorBrush(Color.FromRgb(101, 118, 128));
		}
		else
		{
			_timerStartedAt = DateTime.Now - _elapsed;
			_timerRunning = true;
			DispatcherTimer? guideTimer2 = _guideTimer;
			if (guideTimer2 != null)
			{
				guideTimer2.Start();
			}
			TimerToggleButton.Content = "Ⅱ";
			TimerIndicator.Fill = new SolidColorBrush(Color.FromRgb(104, 211, 192));
		}
	}

	private void TimerResetButton_Click(object sender, RoutedEventArgs e)
	{
		_timerRunning = false;
		DispatcherTimer? guideTimer = _guideTimer;
		if (guideTimer != null)
		{
			guideTimer.Stop();
		}
		_elapsed = TimeSpan.Zero;
		TimerText.Text = "00:00:00";
		TimerToggleButton.Content = "▶";
		TimerIndicator.Fill = new SolidColorBrush(Color.FromRgb(101, 118, 128));
	}

	private void ResetChapterProgressButton_Click(object sender, RoutedEventArgs e)
	{
		if (_currentChapter == null)
		{
			return;
		}
		GuideTask[] array = _currentChapter.Tasks.Where((GuideTask task) => task.IsComplete).ToArray();
		if (array.Length == 0)
		{
			StatusText.Text = $"第 {_currentChapter.Number} 章没有已完成的章节";
		}
		else if (MessageBox.Show(this, $"确定重设第 {_currentChapter.Number} 章的进度吗？\n\n将清除本章 {array.Length} 个小节的完成状态，任务备注会保留。", "重设进度", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
		{
			GuideTask[] array2 = array;
			foreach (GuideTask guideTask in array2)
			{
				guideTask.IsComplete = false;
				_userState.Completed.Remove(TaskKey(_currentChapter, guideTask));
			}
			RefreshAllProgress();
			ApplyTaskFilter();
			SaveUserState();
			StatusText.Text = $"第 {_currentChapter.Number} 章进度已重设，备注与当前小节已保留";
		}
	}

	private void GuideTimer_Tick(object? sender, EventArgs e)
	{
		TimeSpan timeSpan = (_timerRunning ? (DateTime.Now - _timerStartedAt) : _elapsed);
		TimerText.Text = $"{(int)timeSpan.TotalHours:00}:{timeSpan.Minutes:00}:{timeSpan.Seconds:00}";
	}

	private void MapFilterButton_Click(object sender, RoutedEventArgs e)
	{
		MapFilterPanel.Visibility = ((MapFilterPanel.Visibility == Visibility.Visible) ? Visibility.Collapsed : Visibility.Visible);
	}

	private void MapFilter_Changed(object sender, RoutedEventArgs e)
	{
		if (ChapterMap != null && ShowBossMarkers != null && ShowEntranceMarkers != null && ShowWaypointMarkers != null && ShowCheckpointMarkers != null && MapFilterButton != null)
		{
			ChapterMap.ShowBossMarkers = ShowBossMarkers.IsChecked.GetValueOrDefault();
			ChapterMap.ShowEntranceMarkers = ShowEntranceMarkers.IsChecked.GetValueOrDefault();
			ChapterMap.ShowWaypointMarkers = ShowWaypointMarkers.IsChecked.GetValueOrDefault();
			ChapterMap.ShowCheckpointMarkers = ShowCheckpointMarkers.IsChecked.GetValueOrDefault();
			int value2 = new bool[4] { ChapterMap.ShowBossMarkers, ChapterMap.ShowEntranceMarkers, ChapterMap.ShowWaypointMarkers, ChapterMap.ShowCheckpointMarkers }.Count((bool value) => value);
			MapFilterButton.Content = $"图示 {value2}/4";
		}
	}

	private void FlipHorizontalButton_Click(object sender, RoutedEventArgs e)
	{
		ChapterMap.FlipHorizontal = !ChapterMap.FlipHorizontal;
		FlipHorizontalButton.Content = (ChapterMap.FlipHorizontal ? "水平翻转 ✓" : "水平翻转");
		if (!_suppressManualTransformNotify)
		{
			_autoAlign.NotifyManualOrientationChanged(
				GetCurrentTaskSvgFullPath(),
				new MapOrientation(ChapterMap.FlipHorizontal, ChapterMap.RotationDegrees),
				GetMarkerTextForCurrentMode,
				GetSelfWindowHandles);
		}
		RefreshCompanionCache(refreshGeometry: false);
	}

	private void FlipVerticalButton_Click(object sender, RoutedEventArgs e)
	{
		ChapterMap.FlipVertical = !ChapterMap.FlipVertical;
		FlipVerticalButton.Content = (ChapterMap.FlipVertical ? "垂直翻转 ✓" : "垂直翻转");
		RefreshCompanionCache(refreshGeometry: false);
	}

	private void MapRotationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (ChapterMap != null && MapRotationText != null)
		{
			ChapterMap.RotationDegrees = e.NewValue;
			MapRotationText.Text = $"{Math.Round(e.NewValue):0}°";
			if (!_suppressManualTransformNotify && base.IsLoaded)
			{
				_autoAlign.NotifyManualOrientationChanged(
					GetCurrentTaskSvgFullPath(),
					new MapOrientation(ChapterMap.FlipHorizontal, e.NewValue),
					GetMarkerTextForCurrentMode,
					GetSelfWindowHandles);
			}
			RefreshCompanionCache(refreshGeometry: false);
		}
	}

	private void MapResetTransformButton_Click(object sender, RoutedEventArgs e)
	{
		ResetMapTransform();
		_autoAlign.NotifyManualOrientationChanged(
			GetCurrentTaskSvgFullPath(),
			new MapOrientation(false, 0.0),
			GetMarkerTextForCurrentMode,
			GetSelfWindowHandles);
	}

	private void ResetMapTransform()
	{
		if (ChapterMap != null)
		{
			_suppressManualTransformNotify = true;
			try
			{
				ChapterMap.Zoom = 1.0;
				ChapterMap.ResetPan();
				ChapterMap.FlipHorizontal = false;
				ChapterMap.FlipVertical = false;
				ChapterMap.RotationDegrees = 0.0;
				if (MapRotationSlider != null)
				{
					MapRotationSlider.Value = 0.0;
				}
				if (MapRotationText != null)
				{
					MapRotationText.Text = "0°";
				}
				if (FlipHorizontalButton != null)
				{
					FlipHorizontalButton.Content = "水平翻转";
				}
				if (FlipVerticalButton != null)
				{
					FlipVerticalButton.Content = "垂直翻转";
				}
			}
			finally
			{
				_suppressManualTransformNotify = false;
			}
		}
	}

	private static string TaskKey(ChapterData chapter, GuideTask task)
	{
		return $"{chapter.Number}:{task.Number}";
	}

	private void AtlasButton_Click(object sender, RoutedEventArgs e)
	{
		if (_atlasWindow != null)
		{
			if (_atlasWindow.WindowState == WindowState.Minimized)
			{
				_atlasWindow.WindowState = WindowState.Normal;
			}
			_atlasWindow.Show();
			_atlasWindow.Activate();
		}
		else
		{
			_atlasWindow = new MainWindow(registerGlobalHotkey: false);
			_atlasWindow.Closed += delegate
			{
				_atlasWindow = null;
			};
			_atlasWindow.Show();
		}
	}

	private void PinButton_Click(object sender, RoutedEventArgs e)
	{
		base.Topmost = !base.Topmost;
		PinButton.Content = (base.Topmost ? "已置顶" : "普通窗口");
		StatusText.Text = (base.Topmost ? "窗口已置顶" : "窗口不再置顶");
	}

	private void ZoomInButton_Click(object sender, RoutedEventArgs e)
	{
		ChapterMap.Zoom += 0.12;
	}

	private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
	{
		ChapterMap.Zoom -= 0.12;
	}

	private void ResetZoomButton_Click(object sender, RoutedEventArgs e)
	{
		ChapterMap.Zoom = 1.0;
	}

	private void ChapterMap_MouseWheel(object sender, MouseWheelEventArgs e)
	{
		ChapterMap.Zoom += ((e.Delta > 0) ? 0.1 : (-0.1));
		e.Handled = true;
	}

	private void HeaderDragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (e.ChangedButton == MouseButton.Left)
		{
			if (e.ClickCount == 2)
			{
				base.WindowState = ((base.WindowState != WindowState.Maximized) ? WindowState.Maximized : WindowState.Normal);
			}
			else
			{
				DragMove();
			}
		}
	}

	private void MinimizeButton_Click(object sender, RoutedEventArgs e)
	{
		base.WindowState = WindowState.Minimized;
	}

	private void MaximizeButton_Click(object sender, RoutedEventArgs e)
	{
		base.WindowState = ((base.WindowState != WindowState.Maximized) ? WindowState.Maximized : WindowState.Normal);
	}

	private void CloseButton_Click(object sender, RoutedEventArgs e)
	{
		Close();
	}

	private void Window_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
		{
			TaskSearchBox.Focus();
			TaskSearchBox.SelectAll();
			e.Handled = true;
		}
		else if (e.Key == Key.Escape)
		{
			base.WindowState = WindowState.Minimized;
			e.Handled = true;
		}
	}

	private nint WindowMessageHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
	{
		switch (msg)
		{
		case 36:
			ApplyMonitorWorkArea(hwnd, lParam);
			handled = true;
			return IntPtr.Zero;
		case 786:
			if (((IntPtr)wParam).ToInt32() == 20547)
			{
				if (base.WindowState == WindowState.Minimized)
				{
					base.WindowState = WindowState.Normal;
					Show();
					Activate();
					TaskSearchBox.Focus();
				}
				else
				{
					base.WindowState = WindowState.Minimized;
				}
				handled = true;
				return IntPtr.Zero;
			}
			if (((IntPtr)wParam).ToInt32() == HotkeyAlignId)
			{
				_ = TriggerManualAlignFromUiAsync();
				handled = true;
				return IntPtr.Zero;
			}
			goto default;
		default:
			return IntPtr.Zero;
		}
	}

	private void CampaignWindow_Closed(object? sender, EventArgs e)
	{
		_timerRunning = false;
		DispatcherTimer? guideTimer = _guideTimer;
		if (guideTimer != null)
		{
			guideTimer.Stop();
		}
		_guideTimer = null;
		if (_hotkeyRegistered)
		{
			UnregisterHotKey(new WindowInteropHelper(this).Handle, 20547);
			_hotkeyRegistered = false;
		}
		if (_alignHotkeyRegistered)
		{
			UnregisterHotKey(new WindowInteropHelper(this).Handle, HotkeyAlignId);
			_alignHotkeyRegistered = false;
		}
		_autoAlign.Dispose();
		_companionServer?.Dispose();
		_companionServer = null;
		_source?.RemoveHook(WindowMessageHook);
		_source = null;
	}

	private void InitializeMapOnlyHeaderButton()
	{
		if (_mapOnlyToggleButton != null || PinButton == null) return;
		if (VisualTreeHelper.GetParent(PinButton) is not Panel parent) return;

		int pinIdx = parent.Children.IndexOf(PinButton);
		if (pinIdx < 0) return;

		_mapOnlyToggleButton = CreateBarButton("显示攻略", BuildDarkPillButtonStyle(), "切换纯地图悬浮窗 / 显示右侧任务攻略面板");
		_mapOnlyToggleButton.Margin = new Thickness(0.0, 0.0, 6.0, 0.0);
		_mapOnlyToggleButton.MinHeight = 30.0;
		_mapOnlyToggleButton.Padding = new Thickness(10.0, 4.0, 10.0, 4.0);
		_mapOnlyToggleButton.Click += MapOnlyToggleButton_Click;
		parent.Children.Insert(pinIdx, _mapOnlyToggleButton);

		_phoneCastButton = CreateBarButton("手机投屏", BuildDarkPillButtonStyle(), "局域网扫码在手机或平板浏览器实时查看地图与人物位置（电脑端可最小化不占视野）");
		_phoneCastButton.Margin = new Thickness(0.0, 0.0, 6.0, 0.0);
		_phoneCastButton.MinHeight = 30.0;
		_phoneCastButton.Padding = new Thickness(10.0, 4.0, 10.0, 4.0);
		_phoneCastButton.Background = new SolidColorBrush(Color.FromRgb(25, 52, 62));
		_phoneCastButton.BorderBrush = new SolidColorBrush(Color.FromRgb(68, 134, 158));
		_phoneCastButton.Foreground = new SolidColorBrush(Color.FromRgb(166, 229, 248));
		_phoneCastButton.Click += PhoneCastButton_Click;
		parent.Children.Insert(pinIdx, _phoneCastButton);
	}

	private void InitializeCompanionServer()
	{
		RefreshCompanionCache(refreshGeometry: true);
		_companionServer = new LanCompanionServer(
			GetCompanionStateSnapshot,
			GetCompanionGeometrySnapshot,
			GetCompanionLiveMapSnapshot,
			HandleCompanionRemoteCommand);
		if (_companionServer.Start(LanCompanionServer.DefaultPort))
		{
			List<string> ips = LanCompanionServer.GetLanIPv4Addresses();
			if (_phoneCastButton != null)
			{
				_phoneCastButton.ToolTip = $"手机/平板同 Wi-Fi 浏览器打开：\nhttp://{ips[0]}:{_companionServer.Port}\n点击显示二维码";
			}
		}
	}

	private CompanionStatePayload GetCompanionStateSnapshot()
	{
		lock (_companionSync)
		{
			CompanionStatePayload s = _cachedCompanionState;
			CompanionPlayerPayload? player = s.Player;
			if (player != null && _latestPlayerLocation != null)
			{
				long ageMs = Math.Max(0, (long)(DateTime.UtcNow - _latestPlayerLocation.UpdatedAtUtc).TotalMilliseconds);
				player = new CompanionPlayerPayload
				{
					SvgX = player.SvgX,
					SvgY = player.SvgY,
					Confidence = player.Confidence,
					Source = player.Source,
					AgeMs = ageMs,
					Trail = player.Trail,
				};
			}

			CompanionLivePlayerPayload? livePlayer = null;
			long liveMapVer = 0;
			if (_latestLiveMosaic != null)
			{
				liveMapVer = _latestLiveMosaic.Version;
				long liveAgeMs = Math.Max(0, (long)(DateTime.UtcNow - _latestLiveMosaic.UpdatedAtUtc).TotalMilliseconds);
				livePlayer = new CompanionLivePlayerPayload
				{
					MosaicX = _latestLiveMosaic.PlayerX,
					MosaicY = _latestLiveMosaic.PlayerY,
					AgeMs = liveAgeMs,
					Source = _latestLiveMosaic.Source,
					ActivePixels = _latestLiveMosaic.ActivePixels,
					StitchedFrames = _latestLiveMosaic.StitchedFrames,
				};
			}

			return new CompanionStatePayload
			{
				Version = s.Version,
				ChapterNumber = s.ChapterNumber,
				TaskNumber = s.TaskNumber,
				ZoneTitle = s.ZoneTitle,
				MapFile = s.MapFile,
				HasMap = s.HasMap,
				RotationDegrees = s.RotationDegrees,
				FlipHorizontal = s.FlipHorizontal,
				FlipVertical = s.FlipVertical,
				IsoSquashY = s.IsoSquashY,
				AlignStatus = s.AlignStatus,
				AutoAlignEnabled = s.AutoAlignEnabled,
				LiveTrackEnabled = s.LiveTrackEnabled,
				HasCandidates = s.HasCandidates,
				LiveMapVersion = liveMapVer,
				TargetBearingRad = s.TargetBearingRad,
				TargetLabel = s.TargetLabel,
				Player = player,
				LivePlayer = livePlayer,
			};
		}
	}

	private CompanionLiveMapPayload? GetCompanionLiveMapSnapshot()
	{
		lock (_companionSync)
		{
			LiveMosaicExport? m = _latestLiveMosaic;
			if (m == null) return null;
			long ageMs = Math.Max(0, (long)(DateTime.UtcNow - m.UpdatedAtUtc).TotalMilliseconds);
			return new CompanionLiveMapPayload
			{
				Version = m.Version,
				Width = m.Width,
				Height = m.Height,
				ScreenPxPerCell = m.ScreenPxPerCell,
				PackedWallsBase64 = m.PackedWallsBase64,
				PlayerX = m.PlayerX,
				PlayerY = m.PlayerY,
				Trail = m.Trail,
				Icons = m.Icons.Select(ic => new CompanionLiveMapIconPayload { Kind = ic.Kind, X = ic.X, Y = ic.Y }).ToList(),
				ActivePixels = m.ActivePixels,
				StitchedFrames = m.StitchedFrames,
				AgeMs = ageMs,
				Source = m.Source,
			};
		}
	}

	private void OnLiveMosaicUpdated(LiveMosaicExport? mosaic)
	{
		lock (_companionSync)
		{
			_latestLiveMosaic = mosaic;
		}
	}

	private CompanionMapGeometryPayload? GetCompanionGeometrySnapshot()
	{
		lock (_companionSync)
		{
			return _cachedCompanionGeometry;
		}
	}

	private void RefreshCompanionCache(bool refreshGeometry)
	{
		GuideTask? curTask = _currentChapter?.Tasks.FirstOrDefault(t => t.IsCurrent);
		string mapFile = curTask?.MapFile ?? "";
		CompanionMapGeometryPayload? geom = refreshGeometry && ChapterMap != null && ChapterMap.HasMap
			? ChapterMap.ExportCompanionGeometry(mapFile)
			: null;

		CompanionPlayerPayload? playerPayload = null;
		if (_latestPlayerLocation != null)
		{
			playerPayload = new CompanionPlayerPayload
			{
				SvgX = _latestPlayerLocation.SvgX,
				SvgY = _latestPlayerLocation.SvgY,
				Confidence = _latestPlayerLocation.ConfidencePercent,
				Source = string.IsNullOrWhiteSpace(_latestPlayerLocation.SourceLabel)
					? (_latestPlayerLocation.Source == MapCaptureSource.TabOverlay ? "Tab" : "小地图")
					: _latestPlayerLocation.SourceLabel,
				AgeMs = Math.Max(0, (long)(DateTime.UtcNow - _latestPlayerLocation.UpdatedAtUtc).TotalMilliseconds),
				Trail = _latestPlayerLocation.Trail.Select(p => new[] { p.X, p.Y }).ToArray(),
			};
		}

		if (curTask != null)
		{
			// If user manually clicked a chapter/task card on PC, exit unmapped-zone display
		}
		bool inUnmappedZone = !string.IsNullOrWhiteSpace(_unmappedLiveZone);
		double? targetBearing = null;
		string? targetLabel = null;
		if (!inUnmappedZone && ChapterMap != null && ChapterMap.HasMap)
		{
			Point? playerPt = _latestPlayerLocation != null
				? new Point(_latestPlayerLocation.SvgX, _latestPlayerLocation.SvgY)
				: null;
			if (ChapterMap.TryGetObjectiveBearing(MapOrientationMatcher.PoE2IsoSquashY, playerPt, out double bRad, out string? bLabel))
			{
				targetBearing = bRad;
				targetLabel = bLabel;
			}
		}

		lock (_companionSync)
		{
			_companionVersion++;
			if (refreshGeometry)
			{
				_cachedCompanionGeometry = geom;
			}
			_cachedCompanionState = new CompanionStatePayload
			{
				Version = _companionVersion,
				ChapterNumber = _currentChapter?.Number ?? 1,
				TaskNumber = curTask?.Number ?? 1,
				ZoneTitle = inUnmappedZone ? _unmappedLiveZone! : (curTask?.DisplayTitle ?? ""),
				MapFile = inUnmappedZone ? "" : mapFile,
				HasMap = !inUnmappedZone && (ChapterMap?.HasMap ?? false),
				RotationDegrees = ChapterMap?.RotationDegrees ?? 0.0,
				FlipHorizontal = ChapterMap?.FlipHorizontal ?? false,
				FlipVertical = ChapterMap?.FlipVertical ?? false,
				IsoSquashY = MapOrientationMatcher.PoE2IsoSquashY,
				AlignStatus = _latestAlignStatus,
				AutoAlignEnabled = _autoAlign.AutoAlignEnabled,
				LiveTrackEnabled = _autoAlign.LivePositionTrackingEnabled,
				HasCandidates = !inUnmappedZone && _autoAlign.HasCandidates,
				TargetBearingRad = targetBearing,
				TargetLabel = targetLabel,
				Player = inUnmappedZone ? null : playerPayload,
			};
		}
	}

	private void HandleCompanionRemoteCommand(string cmd)
	{
		Dispatcher.BeginInvoke(async () =>
		{
			switch (cmd)
			{
				case "align":
					await TriggerManualAlignFromUiAsync(saveDebug: false);
					break;
				case "cycle":
					MapOrientation? next = _autoAlign.CycleNextCandidate();
					if (next.HasValue)
					{
						ApplyMapOrientation(next.Value);
						_autoAlign.NotifyManualOrientationChanged(GetCurrentTaskSvgFullPath(), next.Value, GetMarkerTextForCurrentMode, GetSelfWindowHandles);
					}
					break;
				case "rot45":
					if (ChapterMap != null)
					{
						double newDeg = ((ChapterMap.RotationDegrees + 45.0 + 540.0) % 360.0) - 180.0;
						MapOrientation orient = new MapOrientation(ChapterMap.FlipHorizontal, newDeg);
						ApplyMapOrientation(orient);
						_autoAlign.NotifyManualOrientationChanged(GetCurrentTaskSvgFullPath(), orient, GetMarkerTextForCurrentMode, GetSelfWindowHandles);
					}
					break;
				case "rot90":
					if (ChapterMap != null)
					{
						double newDeg = ((ChapterMap.RotationDegrees + 90.0 + 540.0) % 360.0) - 180.0;
						MapOrientation orient = new MapOrientation(ChapterMap.FlipHorizontal, newDeg);
						ApplyMapOrientation(orient);
						_autoAlign.NotifyManualOrientationChanged(GetCurrentTaskSvgFullPath(), orient, GetMarkerTextForCurrentMode, GetSelfWindowHandles);
					}
					break;
				case "rot180":
					if (ChapterMap != null)
					{
						double newDeg = ((ChapterMap.RotationDegrees + 180.0 + 540.0) % 360.0) - 180.0;
						MapOrientation orient = new MapOrientation(ChapterMap.FlipHorizontal, newDeg);
						ApplyMapOrientation(orient);
						_autoAlign.NotifyManualOrientationChanged(GetCurrentTaskSvgFullPath(), orient, GetMarkerTextForCurrentMode, GetSelfWindowHandles);
					}
					break;
				case "fliph":
					if (ChapterMap != null)
					{
						MapOrientation orient = new MapOrientation(!ChapterMap.FlipHorizontal, ChapterMap.RotationDegrees);
						ApplyMapOrientation(orient);
						_autoAlign.NotifyManualOrientationChanged(GetCurrentTaskSvgFullPath(), orient, GetMarkerTextForCurrentMode, GetSelfWindowHandles);
					}
					break;
				case "toggle-track":
					bool nextTrack = !_autoAlign.LivePositionTrackingEnabled;
					_userState.LivePositionTrackingEnabled = nextTrack;
					SaveUserState();
					_autoAlign.SetLivePositionTracking(
						nextTrack,
						GetCurrentTaskSvgFullPath(),
						new MapOrientation(ChapterMap?.FlipHorizontal ?? false, ChapterMap?.RotationDegrees ?? 0.0),
						GetMarkerTextForCurrentMode,
						GetSelfWindowHandles);
					RefreshCompanionCache(refreshGeometry: false);
					break;
			}
		});
	}

	private void PhoneCastButton_Click(object sender, RoutedEventArgs e)
	{
		if (_companionServer == null || !_companionServer.IsRunning)
		{
			MessageBox.Show(this, "局域网副屏服务启动失败，请检查端口占用后重启工具。", "手机/平板副屏", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		List<string> ips = LanCompanionServer.GetLanIPv4Addresses();
		int port = _companionServer.Port;
		string currentUrl = $"http://{ips[0]}:{port}";

		Window dlg = new Window
		{
			Title = "手机 / 平板实时副屏地图",
			Width = 400,
			Height = 520,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			Background = new SolidColorBrush(Color.FromRgb(18, 26, 33)),
			Foreground = new SolidColorBrush(Color.FromRgb(230, 238, 244)),
			Topmost = base.Topmost
		};

		Image qrImg = new Image
		{
			Width = 220,
			Height = 220,
			Stretch = Stretch.Uniform,
			Source = QrCodeGenerator.RenderToBitmapSource(currentUrl, pixelsPerModule: 7, quietModules: 3)
		};
		RenderOptions.SetBitmapScalingMode(qrImg, BitmapScalingMode.NearestNeighbor);

		Border qrFrame = new Border
		{
			Background = Brushes.White,
			CornerRadius = new CornerRadius(12),
			Padding = new Thickness(10),
			HorizontalAlignment = HorizontalAlignment.Center,
			Margin = new Thickness(0, 8, 0, 12),
			Child = qrImg
		};

		TextBox urlBox = new TextBox
		{
			Text = currentUrl,
			IsReadOnly = true,
			FontSize = 13.5,
			FontWeight = FontWeights.SemiBold,
			TextAlignment = TextAlignment.Center,
			Background = new SolidColorBrush(Color.FromRgb(26, 36, 44)),
			Foreground = new SolidColorBrush(Color.FromRgb(145, 232, 216)),
			BorderBrush = new SolidColorBrush(Color.FromRgb(54, 72, 85)),
			Padding = new Thickness(8, 6, 8, 6),
			Margin = new Thickness(0, 0, 0, 8)
		};

		ComboBox ipPicker = new ComboBox
		{
			ItemsSource = ips,
			SelectedIndex = 0,
			Margin = new Thickness(0, 0, 0, 8),
			Visibility = ips.Count > 1 ? Visibility.Visible : Visibility.Collapsed
		};
		ipPicker.SelectionChanged += (_, _) =>
		{
			if (ipPicker.SelectedItem is string selIp)
			{
				currentUrl = $"http://{selIp}:{port}";
				urlBox.Text = currentUrl;
				qrImg.Source = QrCodeGenerator.RenderToBitmapSource(currentUrl, pixelsPerModule: 7, quietModules: 3);
			}
		};

		Style pill = BuildDarkPillButtonStyle();
		Button copyBtn = CreateBarButton("复制链接", pill, "复制副屏地址到剪贴板");
		copyBtn.Click += (_, _) =>
		{
			try { Clipboard.SetText(currentUrl); copyBtn.Content = "已复制 ✓"; } catch { }
		};

		Button previewBtn = CreateBarButton("本机浏览器预览", pill, "在本机浏览器打开预览副屏效果");
		previewBtn.Click += (_, _) =>
		{
			try { Process.Start(new ProcessStartInfo(currentUrl) { UseShellExecute = true }); } catch { }
		};

		StackPanel btnRow = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Center,
			Margin = new Thickness(0, 4, 0, 10)
		};
		btnRow.Children.Add(copyBtn);
		btnRow.Children.Add(previewBtn);

		TextBlock guide = new TextBlock
		{
			Text = "使用方式：\n" +
			       "1. 手机 / 平板连接与电脑相同的 Wi-Fi，扫码或输入上方地址即可实时看图。\n" +
			       "2. 支持同步旋转、正向文字、实时人物脉冲位置与走过的轨迹线。\n" +
			       "3. 投屏后可将本电脑窗口最小化（Ctrl+Alt+M），后台照常自动切图、转方向与追踪位置。\n" +
			       "4. 如手机连不上，请在 Windows 防火墙允许本程序访问专用网络。",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12.0,
			LineHeight = 19.0,
			Foreground = new SolidColorBrush(Color.FromRgb(166, 182, 194))
		};

		StackPanel root = new StackPanel { Margin = new Thickness(20, 14, 20, 16) };
		root.Children.Add(new TextBlock
		{
			Text = "扫码在手机 / 平板查看实时地图",
			FontSize = 16,
			FontWeight = FontWeights.Bold,
			HorizontalAlignment = HorizontalAlignment.Center,
			Foreground = new SolidColorBrush(Color.FromRgb(242, 224, 164))
		});
		root.Children.Add(qrFrame);
		root.Children.Add(ipPicker);
		root.Children.Add(urlBox);
		root.Children.Add(btnRow);
		root.Children.Add(guide);

		dlg.Content = root;
		dlg.ShowDialog();
	}

	private void UpdateMapOnlyToggleVisual()
	{
		if (_mapOnlyToggleButton == null) return;
		bool mapOnly = _userState.MapOnlyMode;
		_mapOnlyToggleButton.Content = mapOnly ? "显示攻略" : "仅看地图";
		_mapOnlyToggleButton.Background = new SolidColorBrush(mapOnly ? Color.FromRgb(26, 36, 44) : Color.FromRgb(35, 68, 63));
		_mapOnlyToggleButton.BorderBrush = new SolidColorBrush(mapOnly ? Color.FromRgb(54, 72, 85) : Color.FromRgb(74, 146, 134));
		_mapOnlyToggleButton.Foreground = new SolidColorBrush(mapOnly ? Color.FromRgb(210, 222, 230) : Color.FromRgb(166, 238, 224));
	}

	private void MapOnlyToggleButton_Click(object sender, RoutedEventArgs e)
	{
		bool nextMapOnly = !_userState.MapOnlyMode;
		_userState.MapOnlyMode = nextMapOnly;
		if (base.WindowState == WindowState.Normal)
		{
			if (nextMapOnly)
			{
				if (base.Width > 760.0) _expandedWindowWidth = base.Width;
				if (base.Width > 620.0) base.Width = 560.0;
			}
			else
			{
				if (base.Width < 980.0) base.Width = Math.Max(1080.0, _expandedWindowWidth);
			}
		}
		SaveUserState();
		UpdateMapOnlyToggleVisual();
		ApplyResponsiveLayout();
	}

	private void InitializeAutoAlignBar()
	{
		if (_autoAlignBar != null || MapHeaderGrid == null || MapCanvasHost == null)
		{
			return;
		}
		if (VisualTreeHelper.GetParent(MapCanvasHost) is not Grid mapGrid)
		{
			return;
		}

		// Insert a dedicated compact auto-align bar row between MapHeaderGrid (row 0) and MapCanvasHost (row 1 -> row 2)
		if (mapGrid.RowDefinitions.Count >= 3)
		{
			mapGrid.RowDefinitions.Insert(1, new RowDefinition { Height = GridLength.Auto });
			foreach (UIElement child in mapGrid.Children)
			{
				int r = Grid.GetRow(child);
				if (r >= 1)
				{
					Grid.SetRow(child, r + 1);
				}
			}
		}

		_autoAlignDot = new Ellipse
		{
			Width = 7.0,
			Height = 7.0,
			Fill = new SolidColorBrush(Color.FromRgb(101, 118, 128)),
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0.0, 0.0, 7.0, 0.0)
		};

		_autoAlignStatusText = new TextBlock
		{
			Text = "自动方向 · 初始化中...",
			Foreground = new SolidColorBrush(Color.FromRgb(186, 200, 209)),
			FontSize = 11.5,
			VerticalAlignment = VerticalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis
		};

		Grid leftStatus = new Grid
		{
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		};
		leftStatus.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		leftStatus.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
		Grid.SetColumn(_autoAlignDot, 0);
		Grid.SetColumn(_autoAlignStatusText, 1);
		leftStatus.Children.Add(_autoAlignDot);
		leftStatus.Children.Add(_autoAlignStatusText);

		Style pillStyle = BuildDarkPillButtonStyle();

		_autoAlignToggleButton = CreateBarButton("自动:开", pillStyle, "进图自动切小节并追踪校准方向（点击开关）");
		_autoAlignToggleButton.Click += AutoAlignToggleButton_Click;

		_manualAlignButton = CreateBarButton($"校准 {_alignHotkeyLabel}", pillStyle, $"左键立即截取游戏地图并自动旋转对齐（全局快捷键：{_alignHotkeyLabel}）\n右键校准并导出识别线框诊断图到 data 目录");
		_manualAlignButton.Background = new SolidColorBrush(Color.FromRgb(56, 48, 26));
		_manualAlignButton.BorderBrush = new SolidColorBrush(Color.FromRgb(148, 121, 58));
		_manualAlignButton.Foreground = new SolidColorBrush(Color.FromRgb(245, 223, 158));
		_manualAlignButton.Click += async (_, _) => await TriggerManualAlignFromUiAsync(saveDebug: false);
		_manualAlignButton.MouseRightButtonUp += async (_, args) =>
		{
			args.Handled = true;
			await TriggerManualAlignFromUiAsync(saveDebug: true);
		};

		_cycleCandidateButton = CreateBarButton("换候选", pillStyle, "若入口对称导致方向偏差，点此切换下一个高置信度候选方向");
		_cycleCandidateButton.IsEnabled = false;
		_cycleCandidateButton.Click += CycleCandidateButton_Click;

		_logConfigButton = CreateBarButton("日志", pillStyle, "指定或切换游戏 logs\\Client.txt 路径");
		_logConfigButton.Click += LogConfigButton_Click;

		StackPanel rightButtons = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center
		};
		rightButtons.Children.Add(_autoAlignToggleButton);
		rightButtons.Children.Add(_manualAlignButton);
		rightButtons.Children.Add(_cycleCandidateButton);
		rightButtons.Children.Add(_logConfigButton);

		Grid barGrid = new Grid();
		barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
		barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(leftStatus, 0);
		Grid.SetColumn(rightButtons, 1);
		barGrid.Children.Add(leftStatus);
		barGrid.Children.Add(rightButtons);

		_autoAlignBar = new Border
		{
			Background = new SolidColorBrush(Color.FromRgb(20, 29, 36)),
			BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 68)),
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(8.0),
			Padding = new Thickness(10.0, 5.0, 8.0, 5.0),
			Margin = new Thickness(18.0, 0.0, 18.0, 8.0),
			Child = barGrid
		};
		Grid.SetRow(_autoAlignBar, 1);
		mapGrid.Children.Add(_autoAlignBar);
	}

	private static Style BuildDarkPillButtonStyle()
	{
		Style style = new Style(typeof(Button));
		style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromRgb(26, 36, 44))));
		style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(54, 72, 85))));
		style.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(Color.FromRgb(223, 232, 237))));
		style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1.0)));

		ControlTemplate template = new ControlTemplate(typeof(Button));
		FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border), "bd");
		border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6.0));
		border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

		FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
		cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
		cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
		border.AppendChild(cp);
		template.VisualTree = border;

		Trigger hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
		hoverTrigger.Setters.Add(new Setter(Border.OpacityProperty, 0.92, "bd"));
		hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(110, 146, 166)), "bd"));
		template.Triggers.Add(hoverTrigger);

		Trigger disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
		disabledTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(20, 28, 34)), "bd"));
		disabledTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(38, 50, 59)), "bd"));
		disabledTrigger.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(Color.FromRgb(94, 112, 125))));
		template.Triggers.Add(disabledTrigger);

		style.Setters.Add(new Setter(Control.TemplateProperty, template));
		return style;
	}

	private static Button CreateBarButton(string text, Style? style, string tooltip)
	{
		Button btn = new Button
		{
			Content = text,
			ToolTip = tooltip,
			Padding = new Thickness(9.0, 3.0, 9.0, 3.0),
			Margin = new Thickness(5.0, 0.0, 0.0, 0.0),
			FontSize = 11.5,
			MinHeight = 25.0,
			Cursor = Cursors.Hand
		};
		if (style != null)
		{
			btn.Style = style;
		}
		return btn;
	}

	private void InitializeAutoAlignController()
	{
		_autoAlign.AutoAlignEnabled = _userState.AutoAlignEnabled;
		_autoAlign.AutoSwitchZoneEnabled = _userState.AutoSwitchZone;
		_autoAlign.LivePositionTrackingEnabled = _userState.LivePositionTrackingEnabled;
		_autoAlign.CalibratedTabScale = _userState.CalibratedTabScale;
		_autoAlign.CalibratedCornerScale = _userState.CalibratedCornerScale;

		_autoAlign.UiStatusChanged += OnAutoAlignUiStatusChanged;
		_autoAlign.OrientationReady += OnAutoAlignOrientationReady;
		_autoAlign.ZoneDetected += OnAutoAlignZoneDetected;
		_autoAlign.PlayerLocationUpdated += OnPlayerLocationUpdated;
		_autoAlign.LiveMosaicUpdated += OnLiveMosaicUpdated;
		_autoAlign.CalibrationScaleUpdated += () =>
		{
			Dispatcher.BeginInvoke(() =>
			{
				_userState.CalibratedTabScale = _autoAlign.CalibratedTabScale;
				_userState.CalibratedCornerScale = _autoAlign.CalibratedCornerScale;
				SaveUserState();
			});
		};

		UpdateAutoToggleVisual();
		bool connected = _autoAlign.InitializeLogWatcher(_userState.ClientLogPath);
		if (connected && !string.IsNullOrWhiteSpace(_autoAlign.ClientLogPath))
		{
			if (!string.Equals(_userState.ClientLogPath, _autoAlign.ClientLogPath, StringComparison.OrdinalIgnoreCase))
			{
				_userState.ClientLogPath = _autoAlign.ClientLogPath;
				SaveUserState();
			}
			if (_logConfigButton != null)
			{
				_logConfigButton.ToolTip = "已连接游戏日志：\n" + _autoAlign.ClientLogPath + "\n点击可重新选择 Client.txt";
			}

			// Immediately sync UI & auto-align to the player's current in-game zone on startup (unless CLI --chapter/--task forced a specific map)!
			if (_autoAlign.AutoAlignEnabled && App.StartupTask <= 0)
			{
				ZoneEnteredEvent? initialZone = _autoAlign.GetInitialZoneSnapshot();
				if (initialZone != null)
				{
					SyncToDetectedZone(initialZone, startTracking: true);
				}
			}
		}
	}

	private void UpdateAutoToggleVisual()
	{
		if (_autoAlignToggleButton == null) return;
		bool on = _autoAlign.AutoAlignEnabled;
		_autoAlignToggleButton.Content = on ? "自动:开" : "自动:关";
		_autoAlignToggleButton.Background = new SolidColorBrush(on ? Color.FromRgb(35, 68, 63) : Color.FromRgb(28, 39, 48));
		_autoAlignToggleButton.BorderBrush = new SolidColorBrush(on ? Color.FromRgb(74, 146, 134) : Color.FromRgb(54, 72, 85));
		_autoAlignToggleButton.Foreground = new SolidColorBrush(on ? Color.FromRgb(166, 238, 224) : Color.FromRgb(158, 173, 183));
	}

	private void AutoAlignToggleButton_Click(object sender, RoutedEventArgs e)
	{
		_autoAlign.AutoAlignEnabled = !_autoAlign.AutoAlignEnabled;
		if (!_autoAlign.AutoAlignEnabled)
		{
			_autoAlign.CancelTracking();
		}
		_userState.AutoAlignEnabled = _autoAlign.AutoAlignEnabled;
		SaveUserState();
		UpdateAutoToggleVisual();
		OnAutoAlignUiStatusChanged(new AlignUiUpdate(
			_autoAlign.AutoAlignEnabled ? "进图自动方向追踪已开启" : "已暂停进图自动追踪（F8 手动校准仍可用）",
			AlignVisualTone.Idle,
			_autoAlign.HasCandidates));
	}

	private void CycleCandidateButton_Click(object sender, RoutedEventArgs e)
	{
		MapOrientation? next = _autoAlign.CycleNextCandidate();
		if (next.HasValue)
		{
			ApplyMapOrientation(next.Value);
			_autoAlign.NotifyManualOrientationChanged(GetCurrentTaskSvgFullPath(), next.Value, GetMarkerTextForCurrentMode, GetSelfWindowHandles);
		}
	}

	private void LogConfigButton_Click(object sender, RoutedEventArgs e)
	{
		OpenFileDialog dlg = new OpenFileDialog
		{
			Title = "选择《流放之路2》日志文件 Client.txt",
			Filter = "PoE2 日志 (Client.txt)|Client.txt|文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
			FileName = "Client.txt"
		};
		if (!string.IsNullOrWhiteSpace(_autoAlign.ClientLogPath))
		{
			string? dir = System.IO.Path.GetDirectoryName(_autoAlign.ClientLogPath);
			if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
			{
				dlg.InitialDirectory = dir;
			}
		}
		if (dlg.ShowDialog(this) == true && File.Exists(dlg.FileName))
		{
			_userState.ClientLogPath = dlg.FileName;
			SaveUserState();
			_autoAlign.InitializeLogWatcher(dlg.FileName);
			if (_logConfigButton != null)
			{
				_logConfigButton.ToolTip = "已连接游戏日志：\n" + dlg.FileName + "\n点击可重新选择 Client.txt";
			}
		}
	}

	private async Task TriggerManualAlignFromUiAsync(bool saveDebug = false)
	{
		// Flush latest Client.txt lines first so F8 / remote align ALWAYS switches to the exact map you are currently in!
		_autoAlign.PollLogNow();
		if (_autoAlign.AutoSwitchZoneEnabled)
		{
			ZoneEnteredEvent? latestZone = _autoAlign.GetInitialZoneSnapshot();
			if (latestZone != null)
			{
				SyncToDetectedZone(latestZone, startTracking: false);
			}
		}
		string? svgPath = GetCurrentTaskSvgFullPath();
		await _autoAlign.TriggerManualAlignAsync(svgPath, GetMarkerTextForCurrentMode, GetSelfWindowHandles(), saveDebug);
	}

	private void OnAutoAlignZoneDetected(ZoneEnteredEvent ev)
	{
		Dispatcher.BeginInvoke(() =>
		{
			if (!_autoAlign.AutoAlignEnabled) return;
			// Switch map immediately on [SCENE] AND schedule a 1.8s fallback auto-calibrate (in case a fast transition omits [LOADING SCREEN]).
			// When [LOADING SCREEN] arrives, it supersedes the 1.8s fallback and starts capturing immediately (0.45s)!
			SyncToDetectedZone(ev, startTracking: true, initialDelayMs: ev.IsLoadingComplete ? 450 : 1800);
		});
	}

	private void SyncToDetectedZone(ZoneEnteredEvent ev, bool startTracking, int initialDelayMs = 450)
	{
		GuideTask? matchedTask = null;
		ChapterData? matchedChapter = null;

		if (_autoAlign.AutoSwitchZoneEnabled)
		{
			(matchedChapter, matchedTask) = FindTaskForZoneName(ev.ZoneName);
			if (matchedChapter != null && matchedTask != null)
			{
				_unmappedLiveZone = null;
				SwitchToChapterAndTask(matchedChapter, matchedTask);
				RefreshCompanionCache(refreshGeometry: true);
			}
			else
			{
				// Entered a side cave / town / hideout that has no preset SVG in chapter-data.json (e.g. 泥穴, 克里费尔营地):
				// Keep live real-map mosaic stitching running so mobile still shows the live real map + zero-drift position!
				_unmappedLiveZone = ev.ZoneName;
				_autoAlign.OnEnteredUnmappedZone(ev.ZoneName, GetSelfWindowHandles);
				if (MapViewBadgeText != null)
				{
					MapViewBadgeText.Text = $"当前在：{ev.ZoneName}（实时真地图）";
				}
				RefreshCompanionCache(refreshGeometry: false);
				return;
			}
		}

		if (!startTracking)
		{
			return;
		}

		string? svgPath = matchedTask != null ? GetTaskSvgFullPath(matchedTask) : GetCurrentTaskSvgFullPath();
		if (string.IsNullOrWhiteSpace(svgPath))
		{
			return;
		}

		_autoAlign.StartAutoTrackForZone(ev, svgPath, GetMarkerTextForCurrentMode, GetSelfWindowHandles, initialDelayMs);
	}

	private void OnPlayerLocationUpdated(PlayerLocationSnapshot? snap)
	{
		Dispatcher.BeginInvoke(() =>
		{
			_latestPlayerLocation = snap;
			if (ChapterMap != null)
			{
				if (snap != null)
				{
					Point pt = new Point(snap.SvgX, snap.SvgY);
					List<Point> trail = snap.Trail.Select(p => new Point(p.X, p.Y)).ToList();
					ChapterMap.SetPlayerLocation(pt, trail);
				}
				else
				{
					ChapterMap.SetPlayerLocation(null, null);
				}
			}
			RefreshCompanionCache(refreshGeometry: false);
		});
	}

	private void OnAutoAlignOrientationReady(MapOrientation orient, AlignmentResult result, bool isLocked)
	{
		Dispatcher.BeginInvoke(() =>
		{
			ApplyMapOrientation(orient);
			StatusText.Text = result.Summary;
			RefreshCompanionCache(refreshGeometry: false);
		});
	}

	private void OnAutoAlignUiStatusChanged(AlignUiUpdate update)
	{
		Dispatcher.BeginInvoke(() =>
		{
			_latestAlignStatus = update.StatusText;
			if (_autoAlignStatusText != null)
			{
				_autoAlignStatusText.Text = update.StatusText;
				_autoAlignStatusText.ToolTip = update.StatusText;
			}
			if (_autoAlignDot != null)
			{
				_autoAlignDot.Fill = new SolidColorBrush(update.Tone switch
				{
					AlignVisualTone.Locked => Color.FromRgb(104, 211, 192),
					AlignVisualTone.Working => Color.FromRgb(235, 196, 102),
					AlignVisualTone.Warning => Color.FromRgb(227, 124, 90),
					_ => _autoAlign.IsLogConnected ? Color.FromRgb(86, 178, 165) : Color.FromRgb(101, 118, 128),
				});
			}
			if (_cycleCandidateButton != null)
			{
				_cycleCandidateButton.IsEnabled = update.HasCandidates;
				if (!string.IsNullOrWhiteSpace(update.CandidateHint))
				{
					_cycleCandidateButton.ToolTip = update.CandidateHint + " · 点击切换到下一个候选方向";
				}
			}
			RefreshCompanionCache(refreshGeometry: false);
		});
	}

	internal void ApplyMapOrientation(MapOrientation orient)
	{
		if (ChapterMap == null) return;
		_suppressManualTransformNotify = true;
		try
		{
			double deg = orient.SliderDegrees;
			ChapterMap.FlipHorizontal = orient.FlipHorizontal;
			ChapterMap.FlipVertical = false;
			ChapterMap.RotationDegrees = deg;
			if (MapRotationSlider != null)
			{
				MapRotationSlider.Value = deg;
			}
			if (MapRotationText != null)
			{
				MapRotationText.Text = $"{Math.Round(deg):0}°";
			}
			if (FlipHorizontalButton != null)
			{
				FlipHorizontalButton.Content = orient.FlipHorizontal ? "水平翻转 ✓" : "水平翻转";
			}
			if (FlipVerticalButton != null)
			{
				FlipVerticalButton.Content = "垂直翻转";
			}
		}
		finally
		{
			_suppressManualTransformNotify = false;
		}
		RefreshCompanionCache(refreshGeometry: false);
	}

	private (ChapterData? Chapter, GuideTask? Task) FindTaskForZoneName(string zoneName)
	{
		string target = ClientLogWatcher.CleanZoneName(zoneName);
		if (string.IsNullOrEmpty(target)) return (null, null);

		var matches = new List<(ChapterData Chapter, GuideTask Task, int Priority)>();
		int currentChapNum = _currentChapter?.Number ?? 1;
		int currentTaskNum = _currentChapter?.Tasks.FirstOrDefault(t => t.IsCurrent)?.Number ?? 1;

		foreach (ChapterData ch in _chapters)
		{
			foreach (GuideTask t in ch.Tasks)
			{
				if (string.IsNullOrWhiteSpace(t.MapFile)) continue;
				string cnName = _nameCatalog?.GetDisplayText(t.Title, NameDisplayMode.National) ?? t.Title;
				string twName = _nameCatalog?.GetDisplayText(t.Title, NameDisplayMode.International) ?? t.Title;

				bool exact =
					string.Equals(t.Title, target, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(t.DisplayTitle, target, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(cnName, target, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(twName, target, StringComparison.OrdinalIgnoreCase);

				// Single-character homophone/localization variant fallback for >=4-char zone names (e.g. 克里菲尔 <-> 克里费尔)
				bool nearVariant = !exact && target.Length >= 4 && (
					IsSingleCharVariant(cnName, target) ||
					IsSingleCharVariant(twName, target) ||
					IsSingleCharVariant(t.Title, target));

				if (!exact && !nearVariant) continue;

				// Rank preference: exact match > current chapter > uncompleted task > nearest task number at/after current
				int prio = exact ? 200 : 0;
				if (ch.Number == currentChapNum) prio += 100;
				if (!t.IsComplete) prio += 40;
				if (ch.Number == currentChapNum && t.Number >= currentTaskNum) prio += 20 - Math.Min(19, t.Number - currentTaskNum);
				matches.Add((ch, t, prio));
			}
		}

		if (matches.Count == 0) return (null, null);
		var best = matches.OrderByDescending(m => m.Priority).ThenBy(m => m.Chapter.Number).ThenBy(m => m.Task.Number).First();
		return (best.Chapter, best.Task);
	}

	private static bool IsSingleCharVariant(string a, string b)
	{
		if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length || a.Length < 4) return false;
		int diff = 0;
		for (int i = 0; i < a.Length; i++)
		{
			if (char.ToLowerInvariant(a[i]) != char.ToLowerInvariant(b[i]))
			{
				diff++;
				if (diff > 1) return false;
			}
		}
		return diff == 1;
	}

	private void SwitchToChapterAndTask(ChapterData targetChapter, GuideTask targetTask)
	{
		if (_currentChapter != targetChapter)
		{
			RadioButton? btn = _chapterButtons.FirstOrDefault(b => ReferenceEquals(b.Tag, targetChapter));
			if (btn != null)
			{
				btn.IsChecked = true;
			}
		}
		GuideTask? current = _currentChapter?.Tasks.FirstOrDefault(t => t.IsCurrent);
		if (!ReferenceEquals(current, targetTask))
		{
			SetCurrentTask(targetTask);
			ScrollTaskIntoView(targetTask);
		}
	}

	private string? GetCurrentTaskSvgFullPath()
	{
		GuideTask? current = _currentChapter?.Tasks.FirstOrDefault(t => t.IsCurrent);
		return current != null ? GetTaskSvgFullPath(current) : null;
	}

	private static string? GetTaskSvgFullPath(GuideTask task)
	{
		if (string.IsNullOrWhiteSpace(task.MapFile)) return null;
		string rel = task.MapFile.Replace('/', System.IO.Path.DirectorySeparatorChar);
		string full = System.IO.Path.Combine(AppContext.BaseDirectory, "data", rel);
		return File.Exists(full) ? full : null;
	}

	private List<nint> GetSelfWindowHandles()
	{
		var handles = new List<nint>(2);
		if (Dispatcher.CheckAccess())
		{
			nint mainH = new WindowInteropHelper(this).Handle;
			if (mainH != IntPtr.Zero)
			{
				_cachedSelfHandle = mainH;
				handles.Add(mainH);
			}
			if (_atlasWindow != null)
			{
				nint atlasH = new WindowInteropHelper(_atlasWindow).Handle;
				if (atlasH != IntPtr.Zero) handles.Add(atlasH);
			}
		}
		else if (_cachedSelfHandle != IntPtr.Zero)
		{
			// Thread-safe fallback when invoked from background tracking threads (never hits WPF VerifyAccess!)
			handles.Add(_cachedSelfHandle);
		}
		return handles;
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool UnregisterHotKey(nint hWnd, int id);

	[DllImport("user32.dll")]
	private static extern nint MonitorFromWindow(nint hwnd, uint flags);

	[DllImport("user32.dll", CharSet = CharSet.Auto)]
	private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

	private static void ApplyMonitorWorkArea(nint hwnd, nint lParam)
	{
		nint num = MonitorFromWindow(hwnd, 2u);
		if (num != IntPtr.Zero)
		{
			MonitorInfo monitorInfo = default(MonitorInfo);
			monitorInfo.Size = Marshal.SizeOf<MonitorInfo>();
			MonitorInfo info = monitorInfo;
			if (GetMonitorInfo(num, ref info))
			{
				MinMaxInfo structure = Marshal.PtrToStructure<MinMaxInfo>(lParam);
				NativeRect workArea = info.WorkArea;
				NativeRect monitorArea = info.MonitorArea;
				structure.MaxPosition.X = workArea.Left - monitorArea.Left;
				structure.MaxPosition.Y = workArea.Top - monitorArea.Top;
				structure.MaxSize.X = workArea.Right - workArea.Left;
				structure.MaxSize.Y = workArea.Bottom - workArea.Top;
				structure.MaxTrackSize.X = structure.MaxSize.X;
				structure.MaxTrackSize.Y = structure.MaxSize.Y;
				Marshal.StructureToPtr(structure, lParam, fDeleteOld: false);
			}
		}
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	public void InitializeComponent()
	{
		if (!_contentLoaded)
		{
			_contentLoaded = true;
			Uri resourceLocator = new Uri("/欣艺流放之路剧情工具;V1.5.6.0;component/campaignwindow.xaml", UriKind.Relative);
			Application.LoadComponent(this, resourceLocator);
		}
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	internal Delegate _CreateDelegate(Type delegateType, string handler)
	{
		return Delegate.CreateDelegate(delegateType, this, handler);
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	[EditorBrowsable(EditorBrowsableState.Never)]
	void IComponentConnector.Connect(int connectionId, object target)
	{
		switch (connectionId)
		{
		case 1:
			((CampaignWindow)target).KeyDown += Window_KeyDown;
			((CampaignWindow)target).SizeChanged += CampaignWindow_SizeChanged;
			((CampaignWindow)target).StateChanged += CampaignWindow_StateChanged;
			break;
		case 2:
			HeaderGrid = (Grid)target;
			break;
		case 3:
			HeaderDragArea = (Grid)target;
			HeaderDragArea.MouseLeftButtonDown += HeaderDragArea_MouseLeftButtonDown;
			break;
		case 4:
			TitleDetailsStack = (StackPanel)target;
			break;
		case 5:
			CompactTitleText = (TextBlock)target;
			break;
		case 6:
			CompactViewSwitch = (StackPanel)target;
			break;
		case 7:
			CompactMapButton = (Button)target;
			CompactMapButton.Click += CompactMapButton_Click;
			break;
		case 8:
			CompactGuideButton = (Button)target;
			CompactGuideButton.Click += CompactGuideButton_Click;
			break;
		case 9:
			TimerPanel = (Border)target;
			break;
		case 10:
			TimerIndicator = (Ellipse)target;
			break;
		case 11:
			TimerText = (TextBlock)target;
			break;
		case 12:
			TimerToggleButton = (Button)target;
			TimerToggleButton.Click += TimerToggleButton_Click;
			break;
		case 13:
			((Button)target).Click += TimerResetButton_Click;
			break;
		case 14:
			AtlasButton = (Button)target;
			AtlasButton.Click += AtlasButton_Click;
			break;
		case 15:
			PinButton = (Button)target;
			PinButton.Click += PinButton_Click;
			break;
		case 16:
			((Button)target).Click += MinimizeButton_Click;
			break;
		case 17:
			MaximizeButton = (Button)target;
			MaximizeButton.Click += MaximizeButton_Click;
			break;
		case 18:
			((Button)target).Click += CloseButton_Click;
			break;
		case 19:
			ChapterBarGrid = (Grid)target;
			break;
		case 20:
			ChapterNavLabel = (TextBlock)target;
			break;
		case 21:
			ChapterNavScroll = (ScrollViewer)target;
			break;
		case 22:
			ChapterNav = (StackPanel)target;
			break;
		case 23:
			OverallProgressHost = (StackPanel)target;
			break;
		case 24:
			OverallProgressText = (TextBlock)target;
			break;
		case 25:
			OverallProgressBar = (ProgressBar)target;
			break;
		case 26:
			ContentGrid = (Grid)target;
			break;
		case 27:
			MapColumn = (ColumnDefinition)target;
			break;
		case 28:
			PanelGapColumn = (ColumnDefinition)target;
			break;
		case 29:
			GuideColumn = (ColumnDefinition)target;
			break;
		case 30:
			MapPanel = (Border)target;
			break;
		case 31:
			MapHeaderGrid = (Grid)target;
			break;
		case 32:
			ChapterNumberText = (TextBlock)target;
			break;
		case 33:
			ChapterTitleText = (TextBlock)target;
			break;
		case 34:
			ChapterSubtitleText = (TextBlock)target;
			break;
		case 35:
			((Button)target).Click += ZoomOutButton_Click;
			break;
		case 36:
			((Button)target).Click += ZoomInButton_Click;
			break;
		case 37:
			((Button)target).Click += ResetZoomButton_Click;
			break;
		case 38:
			MapCanvasHost = (Border)target;
			break;
		case 39:
			ChapterMap = (ChapterMapControl)target;
			break;
		case 40:
			MapPlaceholder = (StackPanel)target;
			break;
		case 41:
			MapPlaceholderTitleText = (TextBlock)target;
			break;
		case 42:
			MapPlaceholderHintText = (TextBlock)target;
			break;
		case 43:
			MapViewBadgeText = (TextBlock)target;
			break;
		case 44:
			MapFilterButton = (Button)target;
			MapFilterButton.Click += MapFilterButton_Click;
			break;
		case 45:
			MapFilterPanel = (Border)target;
			break;
		case 46:
			ShowBossMarkers = (CheckBox)target;
			ShowBossMarkers.Checked += MapFilter_Changed;
			ShowBossMarkers.Unchecked += MapFilter_Changed;
			break;
		case 47:
			ShowEntranceMarkers = (CheckBox)target;
			ShowEntranceMarkers.Checked += MapFilter_Changed;
			ShowEntranceMarkers.Unchecked += MapFilter_Changed;
			break;
		case 48:
			ShowWaypointMarkers = (CheckBox)target;
			ShowWaypointMarkers.Checked += MapFilter_Changed;
			ShowWaypointMarkers.Unchecked += MapFilter_Changed;
			break;
		case 49:
			ShowCheckpointMarkers = (CheckBox)target;
			ShowCheckpointMarkers.Checked += MapFilter_Changed;
			ShowCheckpointMarkers.Unchecked += MapFilter_Changed;
			break;
		case 50:
			FlipHorizontalButton = (Button)target;
			FlipHorizontalButton.Click += FlipHorizontalButton_Click;
			break;
		case 51:
			FlipVerticalButton = (Button)target;
			FlipVerticalButton.Click += FlipVerticalButton_Click;
			break;
		case 52:
			MapRotationSlider = (Slider)target;
			MapRotationSlider.ValueChanged += MapRotationSlider_ValueChanged;
			break;
		case 53:
			MapRotationText = (TextBlock)target;
			break;
		case 54:
			((Button)target).Click += MapResetTransformButton_Click;
			break;
		case 55:
			MapLegendRow = (Grid)target;
			break;
		case 56:
			GuidePanel = (Border)target;
			break;
		case 57:
			GuideProgressText = (TextBlock)target;
			break;
		case 58:
			ResetChapterProgressButton = (Button)target;
			ResetChapterProgressButton.Click += ResetChapterProgressButton_Click;
			break;
		case 59:
			GuideProgressBar = (ProgressBar)target;
			break;
		case 60:
			TaskSearchBox = (TextBox)target;
			TaskSearchBox.TextChanged += TaskSearchBox_TextChanged;
			break;
		case 61:
			TaskSearchPlaceholder = (TextBlock)target;
			break;
		case 62:
			TaskCountText = (TextBlock)target;
			break;
		case 63:
			TaskScrollViewer = (ScrollViewer)target;
			break;
		case 64:
			TaskList = (ItemsControl)target;
			break;
		case 70:
			StatusGrid = (Grid)target;
			break;
		case 71:
			StatusText = (TextBlock)target;
			break;
		case 72:
			NameModeButton = (Button)target;
			NameModeButton.Click += NameModeButton_Click;
			break;
		case 73:
			OpacityPanel = (StackPanel)target;
			break;
		case 74:
			WindowOpacitySlider = (Slider)target;
			WindowOpacitySlider.ValueChanged += WindowOpacitySlider_ValueChanged;
			break;
		case 75:
			WindowOpacityText = (TextBlock)target;
			break;
		case 76:
			ShortcutHint = (TextBlock)target;
			break;
		default:
			_contentLoaded = true;
			break;
		}
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	[EditorBrowsable(EditorBrowsableState.Never)]
	void IStyleConnector.Connect(int connectionId, object target)
	{
		switch (connectionId)
		{
		case 65:
			((Border)target).MouseLeftButtonUp += TaskCard_MouseLeftButtonUp;
			break;
		case 66:
			((Button)target).Click += TaskCompleteButton_Click;
			break;
		case 67:
			((Button)target).Click += TaskNoteButton_Click;
			break;
		case 68:
			((TextBox)target).TextChanged += TaskNoteTextBox_TextChanged;
			break;
		case 69:
			((Button)target).Click += TaskCompleteNextButton_Click;
			break;
		}
	}
}
