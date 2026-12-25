using System;
using System.Collections.Concurrent;

namespace AtlasDesktop.AutoAlign;

internal static class Fft2D
{
	private sealed class TwiddleTable
	{
		public readonly int N;
		public readonly int[] BitRev;
		public readonly float[] CosFwd;
		public readonly float[] SinFwd;
		public readonly float[] CosInv;
		public readonly float[] SinInv;

		public TwiddleTable(int n)
		{
			N = n;
			int bits = 0;
			for (int t = n; t > 1; t >>= 1) bits++;

			BitRev = new int[n];
			for (int i = 0; i < n; i++)
			{
				int x = i;
				int rev = 0;
				for (int b = 0; b < bits; b++)
				{
					rev = (rev << 1) | (x & 1);
					x >>= 1;
				}
				BitRev[i] = rev;
			}

			int half = n >> 1;
			CosFwd = new float[half];
			SinFwd = new float[half];
			CosInv = new float[half];
			SinInv = new float[half];
			double step = 2.0 * Math.PI / n;
			for (int k = 0; k < half; k++)
			{
				double ang = step * k;
				float c = (float)Math.Cos(ang);
				float s = (float)Math.Sin(ang);
				CosFwd[k] = c;
				SinFwd[k] = -s;
				CosInv[k] = c;
				SinInv[k] = s;
			}
		}
	}

	private static readonly ConcurrentDictionary<int, TwiddleTable> Tables = new();

	private static TwiddleTable GetTable(int n) => Tables.GetOrAdd(n, static size => new TwiddleTable(size));

	public static void Fft1D(float[] re, float[] im, int offset, int stride, int n, bool inverse)
	{
		TwiddleTable tbl = GetTable(n);
		int[] bitRev = tbl.BitRev;

		for (int i = 0; i < n; i++)
		{
			int j = bitRev[i];
			if (j > i)
			{
				int idxI = offset + i * stride;
				int idxJ = offset + j * stride;
				(re[idxI], re[idxJ]) = (re[idxJ], re[idxI]);
				(im[idxI], im[idxJ]) = (im[idxJ], im[idxI]);
			}
		}

		float[] cosTbl = inverse ? tbl.CosInv : tbl.CosFwd;
		float[] sinTbl = inverse ? tbl.SinInv : tbl.SinFwd;

		for (int len = 2; len <= n; len <<= 1)
		{
			int half = len >> 1;
			int twStep = n / len;
			for (int start = 0; start < n; start += len)
			{
				int tw = 0;
				for (int k = 0; k < half; k++)
				{
					int idxEven = offset + (start + k) * stride;
					int idxOdd = offset + (start + k + half) * stride;
					float wr = cosTbl[tw];
					float wi = sinTbl[tw];
					tw += twStep;

					float or = re[idxOdd];
					float oi = im[idxOdd];
					float tr = wr * or - wi * oi;
					float ti = wr * oi + wi * or;

					float er = re[idxEven];
					float ei = im[idxEven];
					re[idxEven] = er + tr;
					im[idxEven] = ei + ti;
					re[idxOdd] = er - tr;
					im[idxOdd] = ei - ti;
				}
			}
		}

		if (inverse)
		{
			float invN = 1f / n;
			for (int i = 0; i < n; i++)
			{
				int idx = offset + i * stride;
				re[idx] *= invN;
				im[idx] *= invN;
			}
		}
	}

	public static void Transform2D(float[] re, float[] im, int n, bool inverse)
	{
		// Rows
		for (int y = 0; y < n; y++)
		{
			Fft1D(re, im, y * n, 1, n, inverse);
		}
		// Columns
		for (int x = 0; x < n; x++)
		{
			Fft1D(re, im, x, n, n, inverse);
		}
	}

	/// <summary>
	/// Computes circular cross-correlation:
	///   Corr(tx, ty) = Re( sum_{x,y} Tpl(x + tx, y + ty) * Conj(Obs(x, y)) )
	/// Wait: in FFT terms, IFFT( FFT(Tpl) * Conj(FFT(Obs)) ) at index (tx, ty) equals:
	///   sum_{x,y} Tpl(x, y) * Conj(Obs(x - tx, y - ty))
	/// Shifting (x, y) -> (x + tx, y + ty) gives:
	///   sum_{x,y} Tpl(x + tx, y + ty) * Conj(Obs(x, y))!
	/// When Obs is centered at (cx, cy) in its N x N buffer, peak at (tx, ty) means
	/// the center of Obs aligns with template pixel ((tx + cx) mod N, (ty + cy) mod N).
	/// </summary>
	public static void CrossCorrelateSpectral(
		float[] tplRe, float[] tplIm,
		float[] obsRe, float[] obsIm,
		float[] outRe, float[] outIm,
		int n)
	{
		int total = n * n;
		for (int i = 0; i < total; i++)
		{
			float ar = tplRe[i];
			float ai = tplIm[i];
			float br = obsRe[i];
			float bi = -obsIm[i]; // Conjugate of Obs
			outRe[i] = ar * br - ai * bi;
			outIm[i] = ar * bi + ai * br;
		}
		Transform2D(outRe, outIm, n, inverse: true);
	}
}
