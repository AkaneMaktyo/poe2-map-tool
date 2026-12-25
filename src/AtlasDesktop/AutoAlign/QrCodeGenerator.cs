using System;
using System.Collections.Generic;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AtlasDesktop.AutoAlign;

/// <summary>
/// Self-contained ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level L, Versions 1..6, supports up to 134 UTF-8 bytes)
/// with zero third-party dependencies so users can scan the LAN URL directly from the PC tool on any phone or tablet!
/// </summary>
internal static class QrCodeGenerator
{
	// (Version, TotalCodewords, EccCodewordsPerBlock, NumBlocks, AlignmentPatternCenter)
	private static readonly (int Ver, int TotalCw, int EccPerBlock, int Blocks, int AlignPos)[] VersionTable =
	{
		(1,  26,  7, 1,  0), // cap 17 bytes
		(2,  44, 10, 1, 18), // cap 32 bytes
		(3,  70, 15, 1, 22), // cap 53 bytes
		(4, 100, 20, 1, 26), // cap 78 bytes
		(5, 134, 26, 1, 30), // cap 106 bytes
		(6, 172, 18, 2, 34), // cap 134 bytes
	};

	public static bool[,] Encode(string text)
	{
		byte[] payload = Encoding.UTF8.GetBytes(text);
		var spec = PickVersion(payload.Length);
		int ver = spec.Ver;
		int size = ver * 4 + 17;
		int dataCwCount = spec.TotalCw - spec.EccPerBlock * spec.Blocks;

		// 1. Encode data bits: Mode=0100 (Byte), 8-bit length, payload bytes, terminator, pad bytes
		var bits = new List<int>(dataCwCount * 8);
		AppendBits(bits, 0b0100, 4);
		AppendBits(bits, payload.Length, 8);
		foreach (byte b in payload) AppendBits(bits, b, 8);

		int capBits = dataCwCount * 8;
		int term = Math.Min(4, capBits - bits.Count);
		AppendBits(bits, 0, term);
		while (bits.Count % 8 != 0) bits.Add(0);

		byte[] padBytes = { 0xEC, 0x11 };
		int padIdx = 0;
		while (bits.Count < capBits)
		{
			AppendBits(bits, padBytes[padIdx++ & 1], 8);
		}

		byte[] dataCw = new byte[dataCwCount];
		for (int i = 0; i < dataCwCount; i++)
		{
			int val = 0;
			for (int b = 0; b < 8; b++) val = (val << 1) | bits[i * 8 + b];
			dataCw[i] = (byte)val;
		}

		// 2. Reed-Solomon ECC & interleaving
		byte[] finalCw = AddEccAndInterleave(dataCw, spec.Blocks, spec.EccPerBlock);

		// 3. Draw function patterns
		bool[,] isFunc = new bool[size, size];
		bool[,] modules = new bool[size, size];
		DrawFunctionPatterns(modules, isFunc, size, spec.AlignPos);
		PlaceDataBits(modules, isFunc, size, finalCw);

		// 4. Evaluate all 8 standard masks and pick lowest penalty
		int bestMask = 0;
		int bestPenalty = int.MaxValue;
		bool[,]? bestGrid = null;
		for (int mask = 0; mask < 8; mask++)
		{
			bool[,] trial = (bool[,])modules.Clone();
			ApplyMask(trial, isFunc, size, mask);
			DrawFormatBits(trial, size, mask);
			int pen = ComputePenalty(trial, size);
			if (pen < bestPenalty)
			{
				bestPenalty = pen;
				bestMask = mask;
				bestGrid = trial;
			}
		}

		return bestGrid ?? modules;
	}

	public static BitmapSource RenderToBitmapSource(string text, int pixelsPerModule = 7, int quietModules = 3)
	{
		bool[,] qr = Encode(text);
		int n = qr.GetLength(0);
		int totalMod = n + quietModules * 2;
		int imgSize = totalMod * pixelsPerModule;
		byte[] bgra = new byte[imgSize * imgSize * 4];

		for (int y = 0; y < imgSize; y++)
		{
			int my = y / pixelsPerModule - quietModules;
			int row = y * imgSize;
			for (int x = 0; x < imgSize; x++)
			{
				int mx = x / pixelsPerModule - quietModules;
				bool dark = mx >= 0 && mx < n && my >= 0 && my < n && qr[my, mx];
				byte c = dark ? (byte)16 : (byte)255;
				int idx = (row + x) * 4;
				bgra[idx] = c;
				bgra[idx + 1] = c;
				bgra[idx + 2] = c;
				bgra[idx + 3] = 255;
			}
		}

		BitmapSource bmp = BitmapSource.Create(imgSize, imgSize, 96, 96, PixelFormats.Bgra32, null, bgra, imgSize * 4);
		bmp.Freeze();
		return bmp;
	}

	private static (int Ver, int TotalCw, int EccPerBlock, int Blocks, int AlignPos) PickVersion(int byteLen)
	{
		foreach (var spec in VersionTable)
		{
			int dataCw = spec.TotalCw - spec.EccPerBlock * spec.Blocks;
			if (byteLen + 2 <= dataCw) return spec;
		}
		throw new ArgumentException("QR payload too long (max 134 bytes)");
	}

	private static void AppendBits(List<int> bits, int val, int count)
	{
		for (int i = count - 1; i >= 0; i--) bits.Add((val >> i) & 1);
	}

	private static byte[] AddEccAndInterleave(byte[] data, int blocks, int eccLen)
	{
		byte[] gen = RsGenerator(eccLen);
		int blockDataLen = data.Length / blocks;
		byte[][] dataBlocks = new byte[blocks][];
		byte[][] eccBlocks = new byte[blocks][];
		for (int b = 0; b < blocks; b++)
		{
			dataBlocks[b] = new byte[blockDataLen];
			Array.Copy(data, b * blockDataLen, dataBlocks[b], 0, blockDataLen);
			eccBlocks[b] = RsRemainder(dataBlocks[b], gen);
		}

		var res = new List<byte>(data.Length + blocks * eccLen);
		for (int i = 0; i < blockDataLen; i++)
			for (int b = 0; b < blocks; b++) res.Add(dataBlocks[b][i]);
		for (int i = 0; i < eccLen; i++)
			for (int b = 0; b < blocks; b++) res.Add(eccBlocks[b][i]);
		return res.ToArray();
	}

	private static byte[] RsGenerator(int degree)
	{
		byte[] poly = new byte[degree];
		poly[degree - 1] = 1;
		byte root = 1;
		for (int i = 0; i < degree; i++)
		{
			for (int j = 0; j < degree; j++)
			{
				poly[j] = GfMul(poly[j], root);
				if (j + 1 < degree) poly[j] ^= poly[j + 1];
			}
			root = GfMul(root, 0x02);
		}
		return poly;
	}

	private static byte[] RsRemainder(byte[] data, byte[] gen)
	{
		byte[] rem = new byte[gen.Length];
		foreach (byte b in data)
		{
			byte factor = (byte)(b ^ rem[0]);
			Array.Copy(rem, 1, rem, 0, rem.Length - 1);
			rem[^1] = 0;
			for (int j = 0; j < gen.Length; j++)
			{
				rem[j] ^= GfMul(gen[j], factor);
			}
		}
		return rem;
	}

	private static byte GfMul(byte x, byte y)
	{
		int z = 0;
		for (int i = 7; i >= 0; i--)
		{
			z = (z << 1) ^ ((z >> 7) * 0x11D);
			z ^= ((y >> i) & 1) * x;
		}
		return (byte)z;
	}

	private static void DrawFunctionPatterns(bool[,] m, bool[,] f, int size, int alignPos)
	{
		// Timing patterns
		for (int i = 0; i < size; i++)
		{
			SetFunc(m, f, 6, i, i % 2 == 0);
			SetFunc(m, f, i, 6, i % 2 == 0);
		}
		// Three finder patterns + separators
		DrawFinder(m, f, size, 3, 3);
		DrawFinder(m, f, size, size - 4, 3);
		DrawFinder(m, f, size, 3, size - 4);

		// Alignment pattern (Versions 2..6 have single center at (alignPos, alignPos))
		if (alignPos > 0)
		{
			for (int dy = -2; dy <= 2; dy++)
				for (int dx = -2; dx <= 2; dx++)
					SetFunc(m, f, alignPos + dx, alignPos + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
		}

		// Reserve format info areas (will be filled per mask)
		for (int i = 0; i <= 8; i++)
		{
			if (i != 6) { f[8, i] = true; f[i, 8] = true; }
		}
		for (int i = 0; i < 8; i++) f[8, size - 1 - i] = true;
		for (int i = 0; i < 7; i++) f[size - 1 - i, 8] = true;
		// Dark module
		SetFunc(m, f, 8, size - 8, true);
	}

	private static void DrawFinder(bool[,] m, bool[,] f, int size, int cx, int cy)
	{
		for (int dy = -4; dy <= 4; dy++)
		{
			for (int dx = -4; dx <= 4; dx++)
			{
				int x = cx + dx, y = cy + dy;
				if (x < 0 || x >= size || y < 0 || y >= size) continue;
				int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
				SetFunc(m, f, x, y, dist != 2 && dist != 4);
			}
		}
	}

	private static void SetFunc(bool[,] m, bool[,] f, int x, int y, bool dark)
	{
		m[y, x] = dark;
		f[y, x] = true;
	}

	private static void PlaceDataBits(bool[,] m, bool[,] f, int size, byte[] data)
	{
		int bitIdx = 0;
		int totalBits = data.Length * 8;
		for (int right = size - 1; right >= 1; right -= 2)
		{
			if (right == 6) right = 5;
			bool upward = ((right + 1) & 2) == 0;
			for (int vert = 0; vert < size; vert++)
			{
				int y = upward ? (size - 1 - vert) : vert;
				for (int j = 0; j < 2; j++)
				{
					int x = right - j;
					if (!f[y, x] && bitIdx < totalBits)
					{
						m[y, x] = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
						bitIdx++;
					}
				}
			}
		}
	}

	private static void ApplyMask(bool[,] m, bool[,] f, int size, int mask)
	{
		for (int y = 0; y < size; y++)
		{
			for (int x = 0; x < size; x++)
			{
				if (f[y, x]) continue;
				bool inv = mask switch
				{
					0 => (x + y) % 2 == 0,
					1 => y % 2 == 0,
					2 => x % 3 == 0,
					3 => (x + y) % 3 == 0,
					4 => (x / 3 + y / 2) % 2 == 0,
					5 => (x * y) % 2 + (x * y) % 3 == 0,
					6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
					_ => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
				};
				if (inv) m[y, x] = !m[y, x];
			}
		}
	}

	private static void DrawFormatBits(bool[,] m, int size, int mask)
	{
		// ECC Level L = 01
		int data = (0b01 << 3) | mask;
		int rem = data;
		for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
		int bits = ((data << 10) | rem) ^ 0x5412;

		for (int i = 0; i <= 5; i++) m[i, 8] = GetBit(bits, i);
		m[7, 8] = GetBit(bits, 6);
		m[8, 8] = GetBit(bits, 7);
		m[8, 7] = GetBit(bits, 8);
		for (int i = 9; i < 15; i++) m[8, 14 - i] = GetBit(bits, i);

		for (int i = 0; i < 8; i++) m[8, size - 1 - i] = GetBit(bits, i);
		for (int i = 8; i < 15; i++) m[size - 15 + i, 8] = GetBit(bits, i);
	}

	private static bool GetBit(int val, int idx) => ((val >> idx) & 1) != 0;

	private static int ComputePenalty(bool[,] m, int size)
	{
		int penalty = 0;
		for (int y = 0; y < size; y++)
		{
			int run = 1;
			for (int x = 1; x < size; x++)
			{
				if (m[y, x] == m[y, x - 1]) { run++; if (run == 5) penalty += 3; else if (run > 5) penalty++; }
				else run = 1;
			}
		}
		for (int x = 0; x < size; x++)
		{
			int run = 1;
			for (int y = 1; y < size; y++)
			{
				if (m[y, x] == m[y - 1, x]) { run++; if (run == 5) penalty += 3; else if (run > 5) penalty++; }
				else run = 1;
			}
		}
		for (int y = 0; y < size - 1; y++)
			for (int x = 0; x < size - 1; x++)
				if (m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1]) penalty += 3;
		return penalty;
	}
}
