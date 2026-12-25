using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AtlasDesktop.AutoAlign;

internal sealed class CapturedFrame
{
	public required byte[] Bgra { get; init; }
	public required int Width { get; init; }
	public required int Height { get; init; }
	public required nint GameWindowHandle { get; init; }
	public required string WindowTitle { get; init; }
	public required bool UsedPrintWindow { get; init; }
	public required List<PixelRect> ExclusionRects { get; init; }
}

internal static class GameScreenCapture
{
	private const uint PwClientOnly = 0x1;
	private const uint PwRenderFullContent = 0x2;
	private const uint Srccopy = 0x00CC0020;
	private const uint CaptureBlt = 0x40000000;
	private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);

	private static nint EnterPhysicalDpiContext()
	{
		try { return SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2); }
		catch { return IntPtr.Zero; }
	}

	private static void ExitPhysicalDpiContext(nint prev)
	{
		if (prev != IntPtr.Zero)
		{
			try { SetThreadDpiAwarenessContext(prev); }
			catch { }
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct RECT
	{
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct POINT
	{
		public int X;
		public int Y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BITMAPINFOHEADER
	{
		public uint biSize;
		public int biWidth;
		public int biHeight;
		public ushort biPlanes;
		public ushort biBitCount;
		public uint biCompression;
		public uint biSizeImage;
		public int biXPelsPerMeter;
		public int biYPelsPerMeter;
		public uint biClrUsed;
		public uint biClrImportant;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BITMAPINFO
	{
		public BITMAPINFOHEADER bmiHeader;
	}

	private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

	private static readonly string[] KnownPoeProcesses =
	{
		"PathOfExile",
		"PathOfExileSteam",
		"PathOfExile_x64",
		"PathOfExile_x64Steam",
		"PathOfExile_KG",
		"PathOfExileClient",
		"PathOfExile2",
		"PathOfExile2_x64",
	};

	private static readonly string[] ExcludedNonGameProcesses =
	{
		"antigravity",
		"code",
		"chrome",
		"msedge",
		"firefox",
		"brave",
		"opera",
		"wegame",
		"tgp_daemon",
		"rail",
		"explorer",
		"notepad",
		"windowsterminal",
		"powershell",
		"pwsh",
		"cmd",
		"dotnet",
	};

	/// <summary>
	/// Finds the REAL PoE2 game window handle by strict priority (never hijacked by browser/IDE/launcher windows
	/// whose titles happen to contain "Path of Exile" or "流放之路"!).
	/// Priority 1: Exact window class "POEWindowClass"
	/// Priority 2: Known PathOfExile* game executable process with >= 640x480 client area
	/// Priority 3: Exact game title ("Path of Exile 2" / "流放之路：降临") from non-excluded process
	/// </summary>
	public static nint FindGameWindow(out string title)
	{
		nint bestHwnd = IntPtr.Zero;
		string bestTitle = "";
		int bestPriority = 99;
		int bestArea = 0;
		int myPid = Environment.ProcessId;

		EnumWindows((hwnd, _) =>
		{
			if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

			GetWindowThreadProcessId(hwnd, out uint pid);
			if ((int)pid == myPid) return true;

			string cls = GetWindowClass(hwnd);
			string winTitle = GetWindowTitle(hwnd);

			if (!GetClientRect(hwnd, out RECT rc)) return true;
			int cw = rc.Right - rc.Left;
			int ch = rc.Bottom - rc.Top;
			if (cw < 640 || ch < 480) return true;
			int area = cw * ch;

			if (string.Equals(cls, "POEWindowClass", StringComparison.OrdinalIgnoreCase))
			{
				bestHwnd = hwnd;
				bestTitle = winTitle;
				bestPriority = 1;
				bestArea = area;
				return false; // Exact GGG engine class -> immediate highest-priority match!
			}

			string pname = "";
			try
			{
				using Process proc = Process.GetProcessById((int)pid);
				pname = proc.ProcessName;
			}
			catch
			{
			}

			foreach (string excluded in ExcludedNonGameProcesses)
			{
				if (pname.Contains(excluded, StringComparison.OrdinalIgnoreCase)) return true;
			}

			foreach (string known in KnownPoeProcesses)
			{
				if (pname.StartsWith(known, StringComparison.OrdinalIgnoreCase))
				{
					if (bestPriority > 2 || (bestPriority == 2 && area > bestArea))
					{
						bestHwnd = hwnd;
						bestTitle = winTitle;
						bestPriority = 2;
						bestArea = area;
					}
					return true;
				}
			}

			if (bestPriority > 3 &&
			    (string.Equals(winTitle, "Path of Exile 2", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(winTitle, "Path of Exile", StringComparison.OrdinalIgnoreCase) ||
			     winTitle.StartsWith("流放之路：降临", StringComparison.Ordinal) ||
			     winTitle.StartsWith("流放之路2", StringComparison.Ordinal)))
			{
				bestHwnd = hwnd;
				bestTitle = winTitle;
				bestPriority = 3;
				bestArea = area;
			}

			return true;
		}, IntPtr.Zero);

		title = bestTitle;
		return bestHwnd;
	}

	public static bool IsGameForeground(nint gameHwnd)
	{
		if (gameHwnd == IntPtr.Zero) return false;
		return GetForegroundWindow() == gameHwnd;
	}

	/// <summary>
	/// Captures the PoE2 client area cleanly. Tries PrintWindow first (completely unaffected by our floating overlay),
	/// and automatically falls back to desktop BitBlt + self-window exclusion mask if DX12/Vulkan returns a blank frame.
	/// </summary>
	public static CapturedFrame? CaptureGameWindow(IReadOnlyList<nint>? selfWindowHandles = null, bool allowDesktopFallback = false)
	{
		nint prevDpi = EnterPhysicalDpiContext();
		try
		{
			return CaptureGameWindowCore(selfWindowHandles, allowDesktopFallback);
		}
		finally
		{
			ExitPhysicalDpiContext(prevDpi);
		}
	}

	private static CapturedFrame? CaptureGameWindowCore(IReadOnlyList<nint>? selfWindowHandles, bool allowDesktopFallback)
	{
		nint gameHwnd = FindGameWindow(out string title);
		if (gameHwnd == IntPtr.Zero)
		{
			if (!allowDesktopFallback) return null;
			return CapturePrimaryScreen(selfWindowHandles);
		}

		if (!GetClientRect(gameHwnd, out RECT clientRc)) return null;
		int width = clientRc.Right - clientRc.Left;
		int height = clientRc.Bottom - clientRc.Top;
		if (width < 320 || height < 240) return null;

		POINT origin = new POINT { X = 0, Y = 0 };
		ClientToScreen(gameHwnd, ref origin);

		var exclusions = BuildExclusionRects(origin.X, origin.Y, width, height, selfWindowHandles);

		// Strategy 1: PrintWindow with PW_CLIENTONLY | PW_RENDERFULLCONTENT (zero overlay occlusion!)
		byte[]? buf = TryCaptureViaPrintWindow(gameHwnd, width, height);
		if (buf != null && HasNonBlankContent(buf, width, height))
		{
			return new CapturedFrame
			{
				Bgra = buf,
				Width = width,
				Height = height,
				GameWindowHandle = gameHwnd,
				WindowTitle = title,
				UsedPrintWindow = true,
				ExclusionRects = new List<PixelRect>(), // PrintWindow captures ONLY game window without topmost overlay!
			};
		}

		// Strategy 2: Desktop DC BitBlt at the exact game client screen coordinates, masking out our own overlay windows!
		buf = TryCaptureScreenRegion(origin.X, origin.Y, width, height);
		if (buf == null) return null;

		return new CapturedFrame
		{
			Bgra = buf,
			Width = width,
			Height = height,
			GameWindowHandle = gameHwnd,
			WindowTitle = title,
			UsedPrintWindow = false,
			ExclusionRects = exclusions,
		};
	}

	private static CapturedFrame? CapturePrimaryScreen(IReadOnlyList<nint>? selfWindowHandles)
	{
		int w = GetSystemMetrics(0);
		int h = GetSystemMetrics(1);
		if (w < 320 || h < 240) return null;
		byte[]? buf = TryCaptureScreenRegion(0, 0, w, h);
		if (buf == null) return null;
		return new CapturedFrame
		{
			Bgra = buf,
			Width = w,
			Height = h,
			GameWindowHandle = IntPtr.Zero,
			WindowTitle = "主屏幕",
			UsedPrintWindow = false,
			ExclusionRects = BuildExclusionRects(0, 0, w, h, selfWindowHandles),
		};
	}

	private static List<PixelRect> BuildExclusionRects(int originX, int originY, int width, int height, IReadOnlyList<nint>? handles)
	{
		var list = new List<PixelRect>();
		if (handles == null) return list;
		foreach (nint hwnd in handles)
		{
			if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)) continue;
			if (!GetWindowRect(hwnd, out RECT rc)) continue;
			int x0 = Math.Clamp(rc.Left - originX - 4, 0, width);
			int y0 = Math.Clamp(rc.Top - originY - 4, 0, height);
			int x1 = Math.Clamp(rc.Right - originX + 4, 0, width);
			int y1 = Math.Clamp(rc.Bottom - originY + 4, 0, height);
			if (x1 > x0 && y1 > y0)
			{
				list.Add(new PixelRect(x0, y0, x1 - x0, y1 - y0));
			}
		}
		return list;
	}

	private static byte[]? TryCaptureViaPrintWindow(nint hwnd, int width, int height)
	{
		nint hdcScreen = IntPtr.Zero;
		nint hdcMem = IntPtr.Zero;
		nint hBitmap = IntPtr.Zero;
		nint hOld = IntPtr.Zero;
		try
		{
			hdcScreen = GetDC(IntPtr.Zero);
			if (hdcScreen == IntPtr.Zero) return null;
			hdcMem = CreateCompatibleDC(hdcScreen);
			if (hdcMem == IntPtr.Zero) return null;

			BITMAPINFO bmi = CreateTopDownBgraInfo(width, height);
			hBitmap = CreateDIBSection(hdcMem, ref bmi, 0, out nint pBits, IntPtr.Zero, 0);
			if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero) return null;

			hOld = SelectObject(hdcMem, hBitmap);
			bool ok = PrintWindow(hwnd, hdcMem, PwClientOnly | PwRenderFullContent);
			if (!ok) return null;

			byte[] data = new byte[width * height * 4];
			Marshal.Copy(pBits, data, 0, data.Length);
			return data;
		}
		catch
		{
			return null;
		}
		finally
		{
			if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOld);
			if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
			if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
			if (hdcScreen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdcScreen);
		}
	}

	private static byte[]? TryCaptureScreenRegion(int screenX, int screenY, int width, int height)
	{
		nint hdcScreen = IntPtr.Zero;
		nint hdcMem = IntPtr.Zero;
		nint hBitmap = IntPtr.Zero;
		nint hOld = IntPtr.Zero;
		try
		{
			hdcScreen = GetDC(IntPtr.Zero);
			if (hdcScreen == IntPtr.Zero) return null;
			hdcMem = CreateCompatibleDC(hdcScreen);
			if (hdcMem == IntPtr.Zero) return null;

			BITMAPINFO bmi = CreateTopDownBgraInfo(width, height);
			hBitmap = CreateDIBSection(hdcMem, ref bmi, 0, out nint pBits, IntPtr.Zero, 0);
			if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero) return null;

			hOld = SelectObject(hdcMem, hBitmap);
			if (!BitBlt(hdcMem, 0, 0, width, height, hdcScreen, screenX, screenY, Srccopy | CaptureBlt))
			{
				return null;
			}

			byte[] data = new byte[width * height * 4];
			Marshal.Copy(pBits, data, 0, data.Length);
			return data;
		}
		catch
		{
			return null;
		}
		finally
		{
			if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOld);
			if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
			if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
			if (hdcScreen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdcScreen);
		}
	}

	private static bool HasNonBlankContent(byte[] bgra, int width, int height)
	{
		int stepX = Math.Max(1, width / 24);
		int stepY = Math.Max(1, height / 16);
		int nonBlack = 0;
		for (int y = stepY; y < height - stepY; y += stepY)
		{
			for (int x = stepX; x < width - stepX; x += stepX)
			{
				int p = (y * width + x) * 4;
				if (bgra[p] > 6 || bgra[p + 1] > 6 || bgra[p + 2] > 6)
				{
					nonBlack++;
					if (nonBlack >= 12) return true;
				}
			}
		}
		return false;
	}

	private static BITMAPINFO CreateTopDownBgraInfo(int width, int height) => new()
	{
		bmiHeader = new BITMAPINFOHEADER
		{
			biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
			biWidth = width,
			biHeight = -height, // top-down DIB
			biPlanes = 1,
			biBitCount = 32,
			biCompression = 0, // BI_RGB
		}
	};

	public static (byte[] Bgra, int Width, int Height) LoadImageFileAsBgra(string imagePath)
	{
		using FileStream fs = File.OpenRead(imagePath);
		BitmapDecoder decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
		BitmapSource src = decoder.Frames[0];
		if (src.Format != PixelFormats.Bgra32)
		{
			src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
		}
		int w = src.PixelWidth;
		int h = src.PixelHeight;
		byte[] bgra = new byte[w * h * 4];
		src.CopyPixels(bgra, w * 4, 0);
		return (bgra, w, h);
	}

	public static void SaveWireframeDebugPng(ExtractedWireframe wf, string path)
	{
		if (wf.Width <= 0 || wf.Height <= 0) return;
		byte[] bgra = new byte[wf.Width * wf.Height * 4];
		for (int i = 0; i < wf.Edge.Length; i++)
		{
			float e = wf.Edge[i];
			if (e <= 0f) continue;
			byte b = (byte)Math.Clamp((int)(e * 255f), 0, 255);
			byte g = (byte)Math.Clamp((int)(e * 220f), 0, 255);
			byte r = (byte)Math.Clamp((int)(e * 120f), 0, 255);
			bgra[i * 4] = b;
			bgra[i * 4 + 1] = g;
			bgra[i * 4 + 2] = r;
			bgra[i * 4 + 3] = 255;
		}
		BitmapSource bmp = BitmapSource.Create(wf.Width, wf.Height, 96, 96, PixelFormats.Bgra32, null, bgra, wf.Width * 4);
		PngBitmapEncoder enc = new PngBitmapEncoder();
		enc.Frames.Add(BitmapFrame.Create(bmp));
		string? dir = Path.GetDirectoryName(path);
		if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
		using FileStream fs = File.Create(path);
		enc.Save(fs);
	}

	private static string GetWindowTitle(nint hwnd)
	{
		int len = GetWindowTextLength(hwnd);
		if (len <= 0) return "";
		var sb = new StringBuilder(len + 1);
		GetWindowText(hwnd, sb, sb.Capacity);
		return sb.ToString();
	}

	private static string GetWindowClass(nint hwnd)
	{
		var sb = new StringBuilder(128);
		GetClassName(hwnd, sb, sb.Capacity);
		return sb.ToString();
	}

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(nint hWnd);

	[DllImport("user32.dll")]
	private static extern bool IsIconic(nint hWnd);

	[DllImport("user32.dll")]
	private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetWindowTextLength(nint hWnd);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

	[DllImport("user32.dll")]
	private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

	[DllImport("user32.dll")]
	private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

	[DllImport("user32.dll")]
	private static extern nint GetDC(nint hWnd);

	[DllImport("user32.dll")]
	private static extern int ReleaseDC(nint hWnd, nint hDC);

	[DllImport("user32.dll")]
	private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

	[DllImport("user32.dll")]
	private static extern int GetSystemMetrics(int nIndex);

	[DllImport("gdi32.dll")]
	private static extern nint CreateCompatibleDC(nint hdc);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteDC(nint hdc);

	[DllImport("gdi32.dll")]
	private static extern nint SelectObject(nint hdc, nint hgdiobj);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteObject(nint hObject);

	[DllImport("gdi32.dll")]
	private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint iUsage, out nint ppvBits, nint hSection, uint dwOffset);

	[DllImport("gdi32.dll")]
	private static extern bool BitBlt(nint hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, nint hdcSrc, int nXSrc, int nYSrc, uint dwRop);
}
