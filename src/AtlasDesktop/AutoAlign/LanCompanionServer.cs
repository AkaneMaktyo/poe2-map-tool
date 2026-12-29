using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AtlasDesktop.AutoAlign;

internal sealed class CompanionStatePayload
{
	public long Version { get; init; }
	public int ChapterNumber { get; init; }
	public int TaskNumber { get; init; }
	public string ZoneTitle { get; init; } = "";
	public string MapFile { get; init; } = "";
	public bool HasMap { get; init; }
	public double RotationDegrees { get; init; }
	public bool FlipHorizontal { get; init; }
	public bool FlipVertical { get; init; }
	public double IsoSquashY { get; init; } = MapOrientationMatcher.PoE2IsoSquashY;
	public string AlignStatus { get; init; } = "";
	public bool AutoAlignEnabled { get; init; }
	public bool LiveTrackEnabled { get; init; }
	public bool HasCandidates { get; init; }
	public long LiveMapVersion { get; init; }
	public double? TargetBearingRad { get; init; }
	public string? TargetLabel { get; init; }
	public CompanionPlayerPayload? Player { get; init; }
	public CompanionLivePlayerPayload? LivePlayer { get; init; }
}

internal sealed class CompanionPlayerPayload
{
	public float SvgX { get; init; }
	public float SvgY { get; init; }
	public int Confidence { get; init; }
	public string Source { get; init; } = "";
	public long AgeMs { get; init; }
	public float[][] Trail { get; init; } = Array.Empty<float[]>();
}

internal sealed class CompanionLivePlayerPayload
{
	public float MosaicX { get; init; }
	public float MosaicY { get; init; }
	public long AgeMs { get; init; }
	public string Source { get; init; } = "小地图";
	public int ActivePixels { get; init; }
	public int StitchedFrames { get; init; }
}

internal sealed class CompanionLiveMapIconPayload
{
	public string Kind { get; init; } = "";
	public float X { get; init; }
	public float Y { get; init; }
}

internal sealed class CompanionLiveMapPayload
{
	public long Version { get; init; }
	public int Width { get; init; }
	public int Height { get; init; }
	public float ScreenPxPerCell { get; init; }
	public string PackedWallsBase64 { get; init; } = "";
	public float PlayerX { get; init; }
	public float PlayerY { get; init; }
	public float[][] Trail { get; init; } = Array.Empty<float[]>();
	public List<CompanionLiveMapIconPayload> Icons { get; init; } = new();
	public int ActivePixels { get; init; }
	public int StitchedFrames { get; init; }
	public long AgeMs { get; init; }
	public string Source { get; init; } = "小地图";
}

internal sealed class CompanionMapGeometryPayload
{
	public string MapFile { get; init; } = "";
	public double[] ViewBox { get; init; } = { 0, 0, 1000, 1000 };
	public string PathData { get; init; } = "";
	public List<CompanionMarkerPayload> Markers { get; init; } = new();
}

internal sealed class CompanionMarkerPayload
{
	public double X { get; init; }
	public double Y { get; init; }
	public string Label { get; init; } = "";
	public string Kind { get; init; } = "area";
	public string IconDataUri { get; init; } = "";
	public bool IsCurrent { get; init; }
}

/// <summary>
/// Zero-admin-privilege LAN HTTP companion server built on raw TcpListener (never hits Windows HttpListener URLACL errors!).
/// Streams:
/// 1) Real-time stitched instance map (/api/live-map, packed binary &lt;12 KB) with zero-drift live player position
/// 2) 2.5D Isometric Guide Compass (/api/geometry + /api/state) with upright non-squashed labels and gold objective bearing
/// </summary>
internal sealed class LanCompanionServer : IDisposable
{
	public const int DefaultPort = 23548;

	private readonly Func<CompanionStatePayload> _stateProvider;
	private readonly Func<CompanionMapGeometryPayload?> _geometryProvider;
	private readonly Func<CompanionLiveMapPayload?> _liveMapProvider;
	private readonly Action<string> _remoteCommandHandler;

	private TcpListener? _listener;
	private CancellationTokenSource? _cts;
	private int _port = DefaultPort;

	public bool IsRunning => _listener != null;
	public int Port => _port;

	public LanCompanionServer(
		Func<CompanionStatePayload> stateProvider,
		Func<CompanionMapGeometryPayload?> geometryProvider,
		Func<CompanionLiveMapPayload?> liveMapProvider,
		Action<string> remoteCommandHandler)
	{
		_stateProvider = stateProvider;
		_geometryProvider = geometryProvider;
		_liveMapProvider = liveMapProvider;
		_remoteCommandHandler = remoteCommandHandler;
	}

	public bool Start(int preferredPort = DefaultPort)
	{
		Stop();
		for (int attempt = 0; attempt < 6; attempt++)
		{
			int port = preferredPort + attempt;
			try
			{
				var listener = new TcpListener(IPAddress.Any, port);
				listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
				listener.Start();
				_listener = listener;
				_port = port;
				_cts = new CancellationTokenSource();
				_ = AcceptLoopAsync(listener, _cts.Token);
				return true;
			}
			catch
			{
			}
		}
		return false;
	}

	public void Stop()
	{
		try { _cts?.Cancel(); } catch { }
		_cts?.Dispose();
		_cts = null;
		try { _listener?.Stop(); } catch { }
		_listener = null;
	}

	public static List<string> GetLanIPv4Addresses()
	{
		var ranked = new List<(string Ip, int Priority)>();
		try
		{
			foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (ni.OperationalStatus != OperationalStatus.Up) continue;
				if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
				    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

				string name = (ni.Name + " " + ni.Description).ToLowerInvariant();
				bool isVirtual = name.Contains("vethernet") || name.Contains("wsl") || name.Contains("hyper-v") ||
				                 name.Contains("vmware") || name.Contains("virtualbox") || name.Contains("docker") ||
				                 name.Contains("loopback") || name.Contains("tailscale") || name.Contains("zerotier") ||
				                 name.Contains("clash") || name.Contains("mihomo") || name.Contains("tun") || name.Contains("tap");

				IPInterfaceProperties props = ni.GetIPProperties();
				bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));

				foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
				{
					if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
					string ip = ua.Address.ToString();
					if (ip.StartsWith("127.", StringComparison.Ordinal) || ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;

					int prio = 0;
					if (!isVirtual) prio += 100;
					if (hasGateway) prio += 50;
					if (ip.StartsWith("192.168.", StringComparison.Ordinal)) prio += 30;
					else if (ip.StartsWith("10.", StringComparison.Ordinal)) prio += 20;
					else if (ip.StartsWith("172.", StringComparison.Ordinal)) prio += 10;
					if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
					    ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) prio += 15;

					ranked.Add((ip, prio));
				}
			}
		}
		catch
		{
		}

		var result = ranked
			.OrderByDescending(x => x.Priority)
			.Select(x => x.Ip)
			.Distinct()
			.ToList();

		if (result.Count == 0) result.Add("127.0.0.1");
		return result;
	}

	private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
	{
		while (!ct.IsCancellationRequested)
		{
			TcpClient? client = null;
			try
			{
				client = await listener.AcceptTcpClientAsync(ct);
				_ = HandleClientAsync(client, ct);
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch
			{
				client?.Dispose();
			}
		}
	}

	private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
	{
		using (client)
		{
			client.ReceiveTimeout = 4000;
			client.SendTimeout = 6000;
			try
			{
				using NetworkStream stream = client.GetStream();
				string? requestLine = await ReadRequestLineAsync(stream, ct);
				if (string.IsNullOrWhiteSpace(requestLine)) return;

				string[] parts = requestLine.Split(' ');
				if (parts.Length < 2) return;
				string method = parts[0].ToUpperInvariant();
				string rawTarget = parts[1];
				int qIdx = rawTarget.IndexOf('?');
				string path = qIdx >= 0 ? rawTarget.Substring(0, qIdx) : rawTarget;

				if (method == "OPTIONS")
				{
					await WriteResponseAsync(stream, "204 No Content", "text/plain", Array.Empty<byte>(), ct);
					return;
				}

				if (path == "/" || path == "/index.html")
				{
					await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", MobileHtmlBytes, ct);
					return;
				}

				if (path == "/api/state")
				{
					var state = _stateProvider();
					byte[] json = JsonSerializer.SerializeToUtf8Bytes(state, JsonOpts);
					await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct);
					return;
				}

				if (path == "/api/geometry")
				{
					var geom = _geometryProvider();
					byte[] json = geom != null
						? JsonSerializer.SerializeToUtf8Bytes(geom, JsonOpts)
						: Encoding.UTF8.GetBytes("{}");
					await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct);
					return;
				}

				if (path == "/api/live-map")
				{
					var live = _liveMapProvider();
					byte[] json = live != null
						? JsonSerializer.SerializeToUtf8Bytes(live, JsonOpts)
						: Encoding.UTF8.GetBytes("{}");
					await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct);
					return;
				}

				if (method == "POST" && path.StartsWith("/api/cmd/", StringComparison.OrdinalIgnoreCase))
				{
					string cmd = path.Substring("/api/cmd/".Length).Trim('/').ToLowerInvariant();
					_remoteCommandHandler(cmd);
					await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":true}"), ct);
					return;
				}

				await WriteResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), ct);
			}
			catch
			{
			}
		}
	}

	private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
	{
		byte[] buf = new byte[4096];
		int total = 0;
		while (total < buf.Length)
		{
			int read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
			if (read <= 0) break;
			total += read;
			string soFar = Encoding.ASCII.GetString(buf, 0, total);
			if (soFar.Contains("\r\n\r\n", StringComparison.Ordinal))
			{
				int nl = soFar.IndexOf("\r\n", StringComparison.Ordinal);
				return nl > 0 ? soFar.Substring(0, nl) : null;
			}
		}
		if (total == 0) return null;
		string all = Encoding.ASCII.GetString(buf, 0, total);
		int eol = all.IndexOf('\n');
		return (eol >= 0 ? all.Substring(0, eol) : all).TrimEnd('\r');
	}

	private static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, byte[] body, CancellationToken ct)
	{
		string header =
			$"HTTP/1.1 {status}\r\n" +
			$"Content-Type: {contentType}\r\n" +
			$"Content-Length: {body.Length}\r\n" +
			"Cache-Control: no-store, no-cache, must-revalidate\r\n" +
			"Access-Control-Allow-Origin: *\r\n" +
			"Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
			"Connection: close\r\n\r\n";
		byte[] hdrBytes = Encoding.ASCII.GetBytes(header);
		await stream.WriteAsync(hdrBytes, ct);
		if (body.Length > 0) await stream.WriteAsync(body, ct);
		await stream.FlushAsync(ct);
	}

	private static readonly JsonSerializerOptions JsonOpts = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase
	};

	public void Dispose()
	{
		Stop();
	}

	private static readonly byte[] MobileHtmlBytes = Encoding.UTF8.GetBytes("""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover" />
<meta name="apple-mobile-web-app-capable" content="yes" />
<meta name="theme-color" content="#0d1318" />
<title>PoE2 剧情攻略副屏</title>
<style>
  :root {
    --bg: #0d1318;
    --panel: #141d25;
    --border: #273846;
    --text: #e8f0f6;
    --muted: #8da3b4;
    --gold: #ebc974;
    --teal: #5ae8d2;
    --warn: #e57b58;
  }
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  html, body {
    margin: 0; padding: 0; width: 100%; height: 100%;
    background: var(--bg); color: var(--text);
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Microsoft YaHei", sans-serif;
    overflow: hidden; touch-action: none;
  }
  .app { display: flex; flex-direction: column; width: 100%; height: 100%; }
  .topbar {
    display: flex; align-items: center; justify-content: space-between; gap: 8px;
    padding: max(8px, env(safe-area-inset-top)) 12px 8px 12px;
    background: var(--panel); border-bottom: 1px solid var(--border);
    flex-shrink: 0;
  }
  .title-block { min-width: 0; }
  .zone-row { display: flex; align-items: center; gap: 8px; }
  .chapter-pill {
    font-size: 11px; color: var(--gold); background: rgba(235,201,116,0.12);
    border: 1px solid rgba(235,201,116,0.35); border-radius: 6px; padding: 2px 6px; white-space: nowrap;
  }
  .zone-name { font-size: 17px; font-weight: 700; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .status-line {
    display: flex; align-items: center; gap: 6px; margin-top: 3px;
    font-size: 12px; color: var(--muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  }
  .dot { width: 8px; height: 8px; border-radius: 50%; background: var(--teal); flex-shrink: 0; }
  .dot.offline { background: var(--warn); }
  .orient-badge {
    font-size: 12px; color: var(--gold); background: #232016;
    border: 1px solid #6b5829; border-radius: 7px; padding: 4px 8px; white-space: nowrap; flex-shrink: 0;
  }
  .stage { position: relative; flex: 1; overflow: hidden; background: radial-gradient(circle at 50% 48%, #141f29, #090e13); }
  #mapCanvas { display: block; width: 100%; height: 100%; }
  .empty-tip {
    position: absolute; inset: 0; display: none; align-items: center; justify-content: center;
    text-align: center; padding: 24px; color: var(--muted); font-size: 15px; line-height: 1.85;
    white-space: pre-line; pointer-events: none;
  }
  .hud-left {
    position: absolute; left: 10px; top: 10px; display: flex; flex-direction: column; gap: 6px;
    pointer-events: none; max-width: 78%;
  }
  .hud-pill {
    background: rgba(14,22,29,0.86); border: 1px solid var(--border);
    border-radius: 8px; padding: 5px 9px; font-size: 12px; color: #c7f2ea;
    backdrop-filter: blur(6px); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  }
  .hud-pill.gold {
    border-color: rgba(235,201,116,0.48); color: #f6df9e; background: rgba(34,28,15,0.88);
  }
  .controls {
    display: flex; align-items: center; justify-content: space-between; gap: 6px;
    padding: 8px 10px max(10px, env(safe-area-inset-bottom)) 10px;
    background: var(--panel); border-top: 1px solid var(--border);
    flex-shrink: 0; overflow-x: auto;
  }
  .btn-group { display: flex; gap: 6px; flex-wrap: nowrap; }
  button {
    appearance: none; border: 1px solid #354959; background: #1c2832; color: var(--text);
    border-radius: 8px; padding: 8px 10px; font-size: 13px; font-weight: 600;
    white-space: nowrap; cursor: pointer;
  }
  button:active { transform: scale(0.96); opacity: 0.88; }
  button.primary { background: #3b321a; border-color: #9e803c; color: #f7df9d; }
  button.active { background: #1f4740; border-color: #4a9e8f; color: #aaf4e6; }
  button:disabled { opacity: 0.42; }
</style>
</head>
<body>
<div class="app">
  <div class="topbar">
    <div class="title-block">
      <div class="zone-row">
        <span class="chapter-pill" id="chapterPill">第 1 章</span>
        <span class="zone-name" id="zoneName">等待连接电脑端...</span>
      </div>
      <div class="status-line">
        <span class="dot" id="connDot"></span>
        <span id="statusText">正在同步</span>
      </div>
    </div>
    <div class="orient-badge" id="orientBadge">0°</div>
  </div>

  <div class="stage" id="stage">
    <canvas id="mapCanvas"></canvas>
    <div class="hud-left">
      <div class="hud-pill" id="playerBadge" style="display:none;">定位中...</div>
      <div class="hud-pill gold" id="targetBadge" style="display:none;">↗ 方向指引</div>
    </div>
    <div class="empty-tip" id="emptyTip">当前小节暂无预设攻略图</div>
  </div>

  <div class="controls">
    <div class="btn-group">
      <button class="primary" onclick="sendCmd('align')">校准方向</button>
      <button onclick="sendCmd('rot180')">掉头180°</button>
      <button onclick="sendCmd('fliph')">镜像</button>
      <button id="btnCand" onclick="sendCmd('cycle')" disabled>换候选</button>
      <button onclick="sendCmd('rot90')">+90°</button>
    </div>
    <div class="btn-group">
      <button id="btnFollow" onclick="toggleFollow()">居中</button>
      <button onclick="resetView()">复位</button>
    </div>
  </div>
</div>

<script>
const canvas = document.getElementById('mapCanvas');
const ctx = canvas.getContext('2d');
const stage = document.getElementById('stage');

let state = null;
let geom = null;
let loadedMapFile = null;
let path2d = null;
const iconImages = new Map();

let userZoom = 1.0;
let panX = 0, panY = 0;
let followPlayer = false;
let lastPollOk = false;

// Pointer pinch-zoom & drag state
const pointers = new Map();
let dragStart = null;
let pinchStartDist = 0;
let pinchStartZoom = 1.0;

function resizeCanvas() {
  const dpr = window.devicePixelRatio || 1;
  const r = stage.getBoundingClientRect();
  canvas.width = Math.max(1, Math.round(r.width * dpr));
  canvas.height = Math.max(1, Math.round(r.height * dpr));
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  render();
}
window.addEventListener('resize', resizeCanvas);

stage.addEventListener('pointerdown', e => {
  stage.setPointerCapture(e.pointerId);
  pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
  if (pointers.size === 1) {
    dragStart = { x: e.clientX, y: e.clientY, panX, panY };
  } else if (pointers.size === 2) {
    const pts = [...pointers.values()];
    pinchStartDist = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
    pinchStartZoom = userZoom;
    dragStart = null;
  }
});
stage.addEventListener('pointermove', e => {
  if (!pointers.has(e.pointerId)) return;
  pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
  if (pointers.size === 1 && dragStart) {
    followPlayer = false;
    document.getElementById('btnFollow').classList.remove('active');
    panX = dragStart.panX + (e.clientX - dragStart.x);
    panY = dragStart.panY + (e.clientY - dragStart.y);
    render();
  } else if (pointers.size === 2 && pinchStartDist > 10) {
    const pts = [...pointers.values()];
    const d = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
    userZoom = Math.max(0.55, Math.min(4.8, pinchStartZoom * (d / pinchStartDist)));
    render();
  }
});
function endPtr(e) {
  pointers.delete(e.pointerId);
  if (pointers.size === 1) {
    const pt = [...pointers.values()][0];
    dragStart = { x: pt.x, y: pt.y, panX, panY };
  } else {
    dragStart = null;
  }
}
stage.addEventListener('pointerup', endPtr);
stage.addEventListener('pointercancel', endPtr);
stage.addEventListener('wheel', e => {
  e.preventDefault();
  userZoom = Math.max(0.55, Math.min(4.8, userZoom * (e.deltaY < 0 ? 1.12 : 0.89)));
  render();
}, { passive: false });

function resetView() {
  userZoom = 1.0; panX = 0; panY = 0; followPlayer = false;
  document.getElementById('btnFollow').classList.remove('active');
  render();
}
function toggleFollow() {
  followPlayer = !followPlayer;
  document.getElementById('btnFollow').classList.toggle('active', followPlayer);
  if (followPlayer) {
    panX = 0; panY = 0;
    if (userZoom < 1.35) userZoom = 1.45;
  }
  render();
}

async function sendCmd(cmd) {
  try {
    await fetch('/api/cmd/' + encodeURIComponent(cmd), { method: 'POST' });
    setTimeout(pollState, 160);
  } catch {}
}

// Transform canonical SVG point (x, y) into 2.5D isometric screen coordinates
function svgToScreen(x, y, vb, flipH, flipV, deg, isoY, baseScale, offX, offY) {
  const cx = vb[0] + vb[2] * 0.5;
  const cy = vb[1] + vb[3] * 0.5;
  const u = (x - cx) * (flipH ? -1 : 1);
  const v = (y - cy) * (flipV ? -1 : 1);
  const rad = deg * Math.PI / 180;
  const c = Math.cos(rad), s = Math.sin(rad);
  const rx = (u * c - v * s) + cx;
  const ry = (u * s + v * c) * isoY + cy;
  return [rx * baseScale + offX, ry * baseScale + offY];
}

function render() {
  const r = stage.getBoundingClientRect();
  const W = r.width, H = r.height;
  ctx.clearRect(0, 0, W, H);

  const emptyTip = document.getElementById('emptyTip');
  if (!state || !state.hasMap || !geom || !path2d) {
    emptyTip.style.display = 'flex';
    if (state && !state.hasMap && state.zoneTitle) {
      emptyTip.textContent = `当前已进入「${state.zoneTitle}」\n原工具暂无此支线 / 城镇的预设攻略图\n返回剧情主图后会自动切回并恢复定位`;
    } else {
      emptyTip.textContent = '当前小节暂无预设攻略图';
    }
    return;
  }
  emptyTip.style.display = 'none';

  const vb = geom.viewBox;
  const isoY = state.isoSquashY || 0.78;
  const fitScale = Math.min(W / vb[2], H / (vb[3] * Math.max(0.82, isoY))) * 0.92 * userZoom;
  const cx = vb[0] + vb[2] * 0.5;
  const cy = vb[1] + vb[3] * 0.5;

  let curPanX = panX, curPanY = panY;
  if (followPlayer && state.player) {
    const baseOffX = (W - vb[2] * fitScale) * 0.5 - vb[0] * fitScale;
    const baseOffY = (H - vb[3] * fitScale) * 0.5 - vb[1] * fitScale;
    const [psx, psy] = svgToScreen(state.player.svgX, state.player.svgY, vb, state.flipHorizontal, state.flipVertical, state.rotationDegrees, isoY, fitScale, baseOffX, baseOffY);
    curPanX = W * 0.5 - psx;
    curPanY = H * 0.5 - psy;
  }

  const offX = (W - vb[2] * fitScale) * 0.5 - vb[0] * fitScale + curPanX;
  const offY = (H - vb[3] * fitScale) * 0.5 - vb[1] * fitScale + curPanY;

  // 1. 2.5D Isometric terrain silhouette
  ctx.save();
  ctx.translate(offX, offY);
  ctx.scale(fitScale, fitScale);
  ctx.translate(cx, cy);
  ctx.scale(1, isoY);
  ctx.rotate(state.rotationDegrees * Math.PI / 180);
  ctx.scale(state.flipHorizontal ? -1 : 1, state.flipVertical ? -1 : 1);
  ctx.translate(-cx, -cy);

  ctx.fillStyle = '#31373b';
  ctx.fill(path2d, 'evenodd');
  ctx.strokeStyle = '#c8ced2';
  ctx.lineWidth = Math.max(1.8, 2.2 / Math.max(0.28, fitScale));
  ctx.stroke(path2d);
  ctx.restore();

  // 2. Walked breadcrumb trail
  if (state.player && state.player.trail && state.player.trail.length > 1) {
    ctx.save();
    ctx.beginPath();
    for (let i = 0; i < state.player.trail.length; i++) {
      const [tx, ty] = svgToScreen(state.player.trail[i][0], state.player.trail[i][1], vb, state.flipHorizontal, state.flipVertical, state.rotationDegrees, isoY, fitScale, offX, offY);
      if (i === 0) ctx.moveTo(tx, ty); else ctx.lineTo(tx, ty);
    }
    ctx.strokeStyle = 'rgba(78, 232, 208, 0.58)';
    ctx.lineWidth = 3;
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';
    ctx.stroke();
    ctx.restore();
  }

  // 3. 100% upright non-squashed markers & Chinese labels
  const mScale = Math.max(0.28, Math.min(0.85, fitScale));
  const iconSz = Math.round(50 * mScale);
  const fontSize = Math.max(11, Math.round(24 * mScale));
  ctx.font = `600 ${fontSize}px -apple-system, BlinkMacSystemFont, "PingFang SC", "Microsoft YaHei", sans-serif`;
  ctx.textBaseline = 'middle';

  for (const m of (geom.markers || [])) {
    const [sx, sy] = svgToScreen(m.x, m.y, vb, state.flipHorizontal, state.flipVertical, state.rotationDegrees, isoY, fitScale, offX, offY);

    ctx.beginPath();
    ctx.arc(sx, sy, m.isCurrent ? 14 : 10.5, 0, Math.PI * 2);
    ctx.fillStyle = m.kind === 'boss' ? 'rgba(227,90,78,0.48)' : m.kind === 'waypoint' ? 'rgba(67,203,232,0.42)' : 'rgba(229,150,69,0.44)';
    ctx.fill();

    if (m.iconDataUri) {
      let img = iconImages.get(m.iconDataUri);
      if (!img) {
        img = new Image();
        img.onload = render;
        img.src = m.iconDataUri;
        iconImages.set(m.iconDataUri, img);
      }
      if (img.complete && img.naturalWidth > 0) {
        ctx.drawImage(img, sx - iconSz / 2, sy - iconSz / 2, iconSz, iconSz);
      }
    }

    if (m.label && m.kind !== 'checkpoint') {
      const tw = ctx.measureText(m.label).width;
      const lx = sx + iconSz * 0.42 + 4;
      const ly = sy;
      const padX = 6, boxH = fontSize + 8;
      ctx.fillStyle = m.isCurrent ? 'rgba(106,81,23,0.94)' : m.kind === 'boss' ? 'rgba(84,30,27,0.90)' : m.kind === 'waypoint' ? 'rgba(19,52,61,0.88)' : 'rgba(46,35,22,0.88)';
      roundRect(ctx, lx - padX, ly - boxH / 2, tw + padX * 2, boxH, 5);
      ctx.fill();
      ctx.fillStyle = '#f4ebd7';
      ctx.fillText(m.label, lx, ly + 0.5);
    }
  }

  // 4. Live pulsing player position dot
  if (state.player) {
    const [px, py] = svgToScreen(state.player.svgX, state.player.svgY, vb, state.flipHorizontal, state.flipVertical, state.rotationDegrees, isoY, fitScale, offX, offY);
    const pulse = (Date.now() % 1600) / 1600;
    const stale = state.player.ageMs > 6000;

    ctx.beginPath();
    ctx.arc(px, py, 10 + pulse * 24, 0, Math.PI * 2);
    ctx.strokeStyle = stale ? `rgba(230,198,117,${(1 - pulse) * 0.55})` : `rgba(72,245,216,${(1 - pulse) * 0.85})`;
    ctx.lineWidth = 2.5;
    ctx.stroke();

    ctx.beginPath();
    ctx.arc(px, py, 14, 0, Math.PI * 2);
    ctx.fillStyle = stale ? 'rgba(230,198,117,0.22)' : 'rgba(72,245,216,0.28)';
    ctx.fill();

    ctx.beginPath();
    ctx.arc(px, py, 6.5, 0, Math.PI * 2);
    ctx.fillStyle = stale ? '#f0cf78' : '#52ffe2';
    ctx.fill();
    ctx.strokeStyle = '#071418';
    ctx.lineWidth = 2.2;
    ctx.stroke();
  }
}

function roundRect(c, x, y, w, h, r) {
  c.beginPath();
  c.moveTo(x + r, y);
  c.lineTo(x + w - r, y);
  c.quadraticCurveTo(x + w, y, x + w, y + r);
  c.lineTo(x + w, y + h - r);
  c.quadraticCurveTo(x + w, y + h, x + w - r, y + h);
  c.lineTo(x + r, y + h);
  c.quadraticCurveTo(x, y + h, x, y + h - r);
  c.lineTo(x, y + r);
  c.quadraticCurveTo(x, y, x + r, y);
  c.closePath();
}

async function fetchGeometry(mapFile) {
  try {
    const r = await fetch('/api/geometry?m=' + encodeURIComponent(mapFile));
    if (!r.ok) return;
    const data = await r.json();
    if (data && data.pathData) {
      geom = data;
      path2d = new Path2D(data.pathData);
      loadedMapFile = data.mapFile;
      resetView();
    }
  } catch {}
}

async function pollState() {
  try {
    const r = await fetch('/api/state', { cache: 'no-store' });
    if (!r.ok) throw new Error('http ' + r.status);
    state = await r.json();
    lastPollOk = true;

    document.getElementById('connDot').classList.remove('offline');
    document.getElementById('chapterPill').textContent = state.hasMap
      ? `第 ${state.chapterNumber} 章 · ${String(state.taskNumber).padStart(2,'0')}`
      : '无预设图';
    document.getElementById('zoneName').textContent = state.zoneTitle || '未知区域';
    document.getElementById('statusText').textContent = state.alignStatus || '已同步';

    const normDeg = (((Math.round(state.rotationDegrees) % 360) + 540) % 360) - 180;
    document.getElementById('orientBadge').textContent = (state.flipHorizontal ? '镜像 ' : '') + normDeg + '°';
    document.getElementById('btnCand').disabled = !state.hasCandidates;

    const pb = document.getElementById('playerBadge');
    const tb = document.getElementById('targetBadge');
    if (state.hasMap && state.player) {
      pb.style.display = 'block';
      const sec = Math.max(0, Math.round(state.player.ageMs / 1000));
      const src = state.player.source || '拼图联动';
      pb.textContent = `当前位置 · ${src} ${state.player.confidence}%${sec > 4 ? ` (${sec}秒前)` : ''}`;
    } else if (state.hasMap && state.liveTrackEnabled) {
      pb.style.display = 'block';
      pb.textContent = '定位中（按 Tab 露出轮廓即可秒锁）';
    } else {
      pb.style.display = 'none';
    }

    if (state.hasMap && state.targetLabel && typeof state.targetBearingRad === 'number') {
      tb.style.display = 'block';
      tb.textContent = `↗ ${state.targetLabel}`;
    } else {
      tb.style.display = 'none';
    }

    if (state.hasMap && state.mapFile && state.mapFile !== loadedMapFile) {
      await fetchGeometry(state.mapFile);
    } else if (!state.hasMap) {
      geom = null; path2d = null; loadedMapFile = null;
    }

    render();
  } catch {
    if (lastPollOk) {
      document.getElementById('connDot').classList.add('offline');
      document.getElementById('statusText').textContent = '连接中断，正在重连电脑端...';
      lastPollOk = false;
    }
  }
}

async function requestWakeLock() {
  try { if ('wakeLock' in navigator) await navigator.wakeLock.request('screen'); } catch {}
}
document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') requestWakeLock(); });
requestWakeLock();

resizeCanvas();
pollState();
setInterval(pollState, 360);
setInterval(() => { if (state && state.player) render(); }, 66);
</script>
</body>
</html>
""");
}
