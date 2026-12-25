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

namespace AtlasDesktop;

public class MainWindow : Window, IComponentConnector
{
	private const int HotkeyId = 20549;

	private const int WmHotkey = 786;

	private const uint ModAlt = 1u;

	private const uint ModControl = 2u;

	private const uint ModShift = 4u;

	private const uint VirtualKeyM = 77u;

	private readonly ObservableCollection<MapEntry> _filteredMaps = new ObservableCollection<MapEntry>();

	private List<MapEntry> _allMaps = new List<MapEntry>();

	private MapEntry? _selectedMap;

	private HwndSource? _source;

	private bool _loadingFilters;

	private bool _hotkeyRegistered;

	private readonly bool _registerGlobalHotkey;

	internal Grid HeaderDragArea;

	internal Button PinButton;

	internal TextBox SearchBox;

	internal TextBlock SearchPlaceholder;

	internal ComboBox LayoutFilter;

	internal ComboBox BiomeFilter;

	internal TextBlock MapCountText;

	internal DataGrid MapGrid;

	internal Grid DetailRoot;

	internal Grid EmptyDetail;

	internal ScrollViewer MapDetail;

	internal TextBlock DetailName;

	internal Border DetailLayoutTag;

	internal TextBlock DetailLayout;

	internal Border ImageStatusTag;

	internal TextBlock DetailImageStatus;

	internal TextBlock DetailBiomes;

	internal TextBlock DetailBoss;

	internal Button CopyButton;

	internal TextBlock QuickHotkeyText;

	internal TextBlock QuickHotkeyDescriptionText;

	internal TextBlock StatusText;

	internal TextBlock FooterHotkeyText;

	private bool _contentLoaded;

	public MainWindow()
		: this(registerGlobalHotkey: true)
	{
	}

	public MainWindow(bool registerGlobalHotkey)
	{
		_registerGlobalHotkey = registerGlobalHotkey;
		InitializeComponent();
		MapGrid.ItemsSource = _filteredMaps;
		base.Loaded += MainWindow_Loaded;
		base.SourceInitialized += MainWindow_SourceInitialized;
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

	private void MainWindow_Loaded(object sender, RoutedEventArgs e)
	{
		LoadMaps();
		if (_registerGlobalHotkey)
		{
			RegisterHotkey();
		}
		else
		{
			FooterHotkeyText.Text = "剧情地图窗口负责全局显隐";
		}
		SearchBox.Focus();
	}

	private void MainWindow_SourceInitialized(object? sender, EventArgs e)
	{
		nint handle = new WindowInteropHelper(this).Handle;
		_source = HwndSource.FromHwnd(handle);
		if (_registerGlobalHotkey)
		{
			_source?.AddHook(WindowMessageHook);
		}
	}

	private void RegisterHotkey()
	{
		nint handle = new WindowInteropHelper(this).Handle;
		_hotkeyRegistered = RegisterHotKey(handle, 20549, 3u, 77u);
		if (_hotkeyRegistered)
		{
			SetHotkeyLabels("Ctrl + Alt + M", canHide: true);
			StatusText.Text = $"已加载 {_allMaps.Count} 张地图 · 离线";
			return;
		}
		_hotkeyRegistered = RegisterHotKey(handle, 20549, 6u, 77u);
		if (_hotkeyRegistered)
		{
			SetHotkeyLabels("Ctrl + Shift + M", canHide: true);
			StatusText.Text = $"已加载 {_allMaps.Count} 张地图 · Ctrl+Alt+M 被占用，已改用 Ctrl+Shift+M";
		}
		else
		{
			SetHotkeyLabels("Esc（窗口最小化）", canHide: false);
			FooterHotkeyText.Text = "全局快捷键被占用";
			StatusText.Text = $"已加载 {_allMaps.Count} 张地图 · 可用右上角按钮控制窗口";
		}
	}

	private void SetHotkeyLabels(string label, bool canHide)
	{
		QuickHotkeyText.Text = label;
		QuickHotkeyDescriptionText.Text = (canHide ? "显示或隐藏速查窗口" : "暂时最小化窗口");
		FooterHotkeyText.Text = (canHide ? (label + "  显示/隐藏") : "快捷键被占用");
	}

	private void LoadMaps()
	{
		string text = Path.Combine(AppContext.BaseDirectory, "data", "maps.json");
		try
		{
			if (!File.Exists(text))
			{
				throw new FileNotFoundException("缺少地图数据文件", text);
			}
			string json = File.ReadAllText(text);
			_allMaps = JsonSerializer.Deserialize<List<MapEntry>>(json) ?? new List<MapEntry>();
			if (_allMaps.Count == 0)
			{
				throw new InvalidDataException("地图数据为空");
			}
			PopulateFilters();
			ApplyFilters();
			StatusText.Text = $"已加载 {_allMaps.Count} 张地图 · 离线";
		}
		catch (Exception ex)
		{
			EmptyDetail.Visibility = Visibility.Visible;
			MapDetail.Visibility = Visibility.Collapsed;
			StatusText.Text = "地图数据加载失败";
			MessageBox.Show(this, "地图数据加载失败。\n\n" + ex.Message + "\n\n数据文件：" + text, "POE2WAY 地图速查", MessageBoxButton.OK, MessageBoxImage.Hand);
		}
	}

	private void PopulateFilters()
	{
		_loadingFilters = true;
		try
		{
			LayoutFilter.Items.Add("全部布局");
			foreach (string item in (from map in _allMaps
				select map.Layout into value
				where !string.IsNullOrWhiteSpace(value)
				select value).Distinct().OrderBy<string, string>((string value) => value, StringComparer.CurrentCulture))
			{
				LayoutFilter.Items.Add(item);
			}
			BiomeFilter.Items.Add("全部生态");
			foreach (string item2 in (from value in _allMaps.SelectMany((MapEntry map) => map.Biomes)
				where !string.IsNullOrWhiteSpace(value)
				select value).Distinct().OrderBy<string, string>((string value) => value, StringComparer.CurrentCulture))
			{
				BiomeFilter.Items.Add(item2);
			}
			LayoutFilter.SelectedIndex = 0;
			BiomeFilter.SelectedIndex = 0;
		}
		finally
		{
			_loadingFilters = false;
		}
	}

	private void ApplyFilters()
	{
		string query = SearchBox.Text.Trim();
		string layout = (LayoutFilter.SelectedItem as string) ?? "全部布局";
		string biome = (BiomeFilter.SelectedItem as string) ?? "全部生态";
		IEnumerable<MapEntry> enumerable = _allMaps;
		if (query.Length > 0)
		{
			enumerable = enumerable.Where((MapEntry map) => map.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) || map.Boss.Contains(query, StringComparison.CurrentCultureIgnoreCase) || map.Layout.Contains(query, StringComparison.CurrentCultureIgnoreCase) || map.Biomes.Any((string value) => value.Contains(query, StringComparison.CurrentCultureIgnoreCase)));
		}
		if (layout != "全部布局")
		{
			enumerable = enumerable.Where((MapEntry map) => string.Equals(map.Layout, layout, StringComparison.CurrentCulture));
		}
		if (biome != "全部生态")
		{
			enumerable = enumerable.Where((MapEntry map) => map.Biomes.Any((string value) => string.Equals(value, biome, StringComparison.CurrentCulture)));
		}
		string previousName = _selectedMap?.Name;
		_filteredMaps.Clear();
		foreach (MapEntry item in enumerable)
		{
			_filteredMaps.Add(item);
		}
		MapCountText.Text = $"显示 {_filteredMaps.Count} / {_allMaps.Count}";
		MapEntry mapEntry = ((previousName != null) ? _filteredMaps.FirstOrDefault((MapEntry map) => map.Name == previousName) : null);
		MapGrid.SelectedItem = mapEntry ?? _filteredMaps.FirstOrDefault();
		if (_filteredMaps.Count == 0)
		{
			ShowDetails(null);
		}
	}

	private void ShowDetails(MapEntry? map)
	{
		_selectedMap = map;
		if (map == null)
		{
			EmptyDetail.Visibility = Visibility.Visible;
			MapDetail.Visibility = Visibility.Collapsed;
			return;
		}
		EmptyDetail.Visibility = Visibility.Collapsed;
		MapDetail.Visibility = Visibility.Visible;
		DetailName.Text = map.Name;
		DetailLayout.Text = map.Layout;
		DetailImageStatus.Text = map.ImageStatus;
		DetailBiomes.Text = map.BiomesText;
		DetailBoss.Text = map.BossText;
		ImageStatusTag.BorderBrush = (map.HasSourceImage ? new SolidColorBrush(Color.FromRgb(62, 98, 89)) : new SolidColorBrush(Color.FromRgb(58, 69, 77)));
		DetailImageStatus.Foreground = (map.HasSourceImage ? new SolidColorBrush(Color.FromRgb(141, 228, 210)) : new SolidColorBrush(Color.FromRgb(158, 173, 183)));
	}

	private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		if (SearchPlaceholder != null)
		{
			SearchPlaceholder.Visibility = ((!string.IsNullOrEmpty(SearchBox.Text)) ? Visibility.Collapsed : Visibility.Visible);
		}
		if (!_loadingFilters && _allMaps.Count > 0)
		{
			ApplyFilters();
		}
	}

	private void Filters_Changed(object sender, SelectionChangedEventArgs e)
	{
		if (!_loadingFilters && _allMaps.Count > 0)
		{
			ApplyFilters();
		}
	}

	private void MapGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		ShowDetails(MapGrid.SelectedItem as MapEntry);
	}

	private async void CopyButton_Click(object sender, RoutedEventArgs e)
	{
		if (_selectedMap == null)
		{
			return;
		}
		try
		{
			Clipboard.SetText(_selectedMap.Name);
			CopyButton.Content = "已复制";
			StatusText.Text = "已复制：" + _selectedMap.Name;
			await Task.Delay(1100);
			CopyButton.Content = "复制地图名";
		}
		catch (Exception ex)
		{
			StatusText.Text = "复制失败：" + ex.Message;
		}
	}

	private void MapGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
	{
		if (MapGrid.SelectedItem is MapEntry mapEntry)
		{
			try
			{
				Clipboard.SetText(mapEntry.Name);
				StatusText.Text = "已复制：" + mapEntry.Name;
			}
			catch (Exception ex)
			{
				StatusText.Text = "复制失败：" + ex.Message;
			}
		}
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

	private void PinButton_Click(object sender, RoutedEventArgs e)
	{
		base.Topmost = !base.Topmost;
		PinButton.Content = (base.Topmost ? "已置顶" : "普通窗口");
		StatusText.Text = (base.Topmost ? "窗口已置顶" : "窗口不再置顶");
	}

	private void MinimizeButton_Click(object sender, RoutedEventArgs e)
	{
		base.WindowState = WindowState.Minimized;
	}

	private void CloseButton_Click(object sender, RoutedEventArgs e)
	{
		Close();
	}

	private void Window_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
		{
			SearchBox.Focus();
			SearchBox.SelectAll();
			e.Handled = true;
		}
		else if (e.Key == Key.Escape)
		{
			if (_hotkeyRegistered)
			{
				Hide();
			}
			else
			{
				base.WindowState = WindowState.Minimized;
			}
			e.Handled = true;
		}
		else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _selectedMap != null)
		{
			Clipboard.SetText(_selectedMap.Name);
			StatusText.Text = "已复制：" + _selectedMap.Name;
			e.Handled = true;
		}
	}

	private nint WindowMessageHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
	{
		if (msg != 786 || ((IntPtr)wParam).ToInt32() != 20549)
		{
			return IntPtr.Zero;
		}
		if (base.IsVisible)
		{
			Hide();
		}
		else
		{
			Show();
			if (base.WindowState == WindowState.Minimized)
			{
				base.WindowState = WindowState.Normal;
			}
			Activate();
			SearchBox.Focus();
		}
		handled = true;
		return IntPtr.Zero;
	}

	private void Window_Closed(object? sender, EventArgs e)
	{
		if (_hotkeyRegistered)
		{
			UnregisterHotKey(new WindowInteropHelper(this).Handle, 20549);
			_hotkeyRegistered = false;
		}
		_source?.RemoveHook(WindowMessageHook);
		_source = null;
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool UnregisterHotKey(nint hWnd, int id);

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	public void InitializeComponent()
	{
		if (!_contentLoaded)
		{
			_contentLoaded = true;
			Uri resourceLocator = new Uri("/欣艺流放之路剧情工具;V1.5.6.0;component/mainwindow.xaml", UriKind.Relative);
			Application.LoadComponent(this, resourceLocator);
		}
	}

	[DebuggerNonUserCode]
	[GeneratedCode("PresentationBuildTasks", "8.0.6.0")]
	[EditorBrowsable(EditorBrowsableState.Never)]
	void IComponentConnector.Connect(int connectionId, object target)
	{
		switch (connectionId)
		{
		case 1:
			((MainWindow)target).KeyDown += Window_KeyDown;
			((MainWindow)target).Closed += Window_Closed;
			break;
		case 2:
			HeaderDragArea = (Grid)target;
			HeaderDragArea.MouseLeftButtonDown += HeaderDragArea_MouseLeftButtonDown;
			break;
		case 3:
			PinButton = (Button)target;
			PinButton.Click += PinButton_Click;
			break;
		case 4:
			((Button)target).Click += MinimizeButton_Click;
			break;
		case 5:
			((Button)target).Click += CloseButton_Click;
			break;
		case 6:
			SearchBox = (TextBox)target;
			SearchBox.TextChanged += SearchBox_TextChanged;
			break;
		case 7:
			SearchPlaceholder = (TextBlock)target;
			break;
		case 8:
			LayoutFilter = (ComboBox)target;
			LayoutFilter.SelectionChanged += Filters_Changed;
			break;
		case 9:
			BiomeFilter = (ComboBox)target;
			BiomeFilter.SelectionChanged += Filters_Changed;
			break;
		case 10:
			MapCountText = (TextBlock)target;
			break;
		case 11:
			MapGrid = (DataGrid)target;
			MapGrid.SelectionChanged += MapGrid_SelectionChanged;
			MapGrid.MouseDoubleClick += MapGrid_MouseDoubleClick;
			break;
		case 12:
			DetailRoot = (Grid)target;
			break;
		case 13:
			EmptyDetail = (Grid)target;
			break;
		case 14:
			MapDetail = (ScrollViewer)target;
			break;
		case 15:
			DetailName = (TextBlock)target;
			break;
		case 16:
			DetailLayoutTag = (Border)target;
			break;
		case 17:
			DetailLayout = (TextBlock)target;
			break;
		case 18:
			ImageStatusTag = (Border)target;
			break;
		case 19:
			DetailImageStatus = (TextBlock)target;
			break;
		case 20:
			DetailBiomes = (TextBlock)target;
			break;
		case 21:
			DetailBoss = (TextBlock)target;
			break;
		case 22:
			CopyButton = (Button)target;
			CopyButton.Click += CopyButton_Click;
			break;
		case 23:
			QuickHotkeyText = (TextBlock)target;
			break;
		case 24:
			QuickHotkeyDescriptionText = (TextBlock)target;
			break;
		case 25:
			StatusText = (TextBlock)target;
			break;
		case 26:
			FooterHotkeyText = (TextBlock)target;
			break;
		default:
			_contentLoaded = true;
			break;
		}
	}
}
