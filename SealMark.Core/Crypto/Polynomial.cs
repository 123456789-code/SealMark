namespace SealMark.Core.Crypto;

public static partial class MlDsa65 {
	private const int N = 256;
	private const int Q = 8380417;
	private const int K = 6;
	private const int L = 5;
	private const int ETA = 4;
	private const int TAU = 49;
	private const int BETA = TAU * ETA;
	private const int GAMMA1 = 1 << 19;
	private const int GAMMA2 = (Q - 1) / 32;
	private const int OMEGA = 55;
	private static readonly int[] ROOTS = MakeRoots();

	private static int Mod(long value) {
		int r = (int)(value % Q);
		return r + ((r >> 31) & Q);
	}

	private static int Center(int value) {
		return Mod(value + Q / 2) - Q / 2;
	}

	// 1753 的幂按八位倒序排列。所有乘积用 64 位普通剩余系计算。
	private static int[] MakeRoots() {
		int[] roots = new int[N];
		int power = 1;
		for (int i = 0; i < N; i++) {
			int reverse = 0;
			for (int j = 0; j < 8; j++) {
				reverse = 2 * reverse + ((i >> j) & 1);
			}
			roots[reverse] = power;
			power = Mod(1753L * power);
		}
		return roots;
	}

	private static int[] Ntt(int[] input, bool inverse = false) {
		int[] a = [.. input];
		int root = inverse ? 255 : 1;
		for (int stage = 0; stage < 8; stage++) {
			int len = 1 << (inverse ? stage : 7 - stage);
			for (int start = 0; start < N; start += 2 * len) {
				long zeta = inverse ? -ROOTS[root--] : ROOTS[root++];
				for (int j = start; j < start + len; j++) {
					int x = a[j];
					int y = a[j + len];
					if (inverse) {
						a[j] = Mod(x + y);
						a[j + len] = Mod(zeta * (x - y));
					}
					else {
						int t = Mod(zeta * y);
						a[j] = Mod(x + t);
						a[j + len] = Mod(x - t);
					}
				}
			}
		}
		if (inverse) {
			for (int i = 0; i < N; i++) {
				a[i] = Mod(8347681L * a[i]);
			}
		}
		return a;
	}

	private static int[][] ExpandA(byte[] rho) {
		int[][] matrix = new int[K * L][];
		for (int i = 0; i < matrix.Length; i++) {
			var xof = new Keccak(168).Absorb(rho).Absorb([(byte)(i % L), (byte)(i / L)]);
			int[] row = matrix[i] = new int[N];
			for (int j = 0; j < N;) {
				int value = xof.Next() | (xof.Next() << 8) | ((xof.Next() & 127) << 16);
				if (value < Q) {
					row[j++] = value;
				}
			}
		}
		return matrix;
	}

	private static int[][] Multiply(int[][] matrix, int[][] vector) {
		int[][] transformed = vector.Select(p => Ntt(p)).ToArray();
		int[][] result = new int[K][];
		for (int i = 0; i < K; i++) {
			int[] row = new int[N];
			for (int j = 0; j < N; j++) {
				long sum = 0;
				for (int k = 0; k < L; k++) {
					sum += (long)matrix[i * L + k][j] * transformed[k][j];
				}
				row[j] = Mod(sum);
			}
			result[i] = Ntt(row, true);
		}
		return result;
	}

	private static int[] Product(int[] challenge_ntt, int[] poly) {
		int[] result = Ntt(poly);
		for (int i = 0; i < N; i++) {
			result[i] = Mod((long)challenge_ntt[i] * result[i]);
		}
		return Ntt(result, true);
	}

	private static int[] Challenge(byte[] seed) {
		var xof = new Keccak().Absorb(seed);
		byte[] signs = xof.Read(8);
		int[] poly = new int[N];
		for (int i = N - TAU; i < N; i++) {
			int j;
			do {
				j = xof.Next();
			} while (j > i);
			poly[i] = poly[j];
			int bit = i - (N - TAU);
			poly[j] = 1 - 2 * ((signs[bit / 8] >> (bit % 8)) & 1);
		}
		return Ntt(poly);
	}

	private static int[] SampleSecret(byte[] seed, int nonce) {
		var xof = new Keccak().Absorb(seed).Absorb([(byte)nonce, 0]);
		int[] p = new int[N];
		int value = 0;
		for (int i = 0, j = 0; j < N; i++) {
			value = ((i & 1) == 0) ? xof.Next() : value >> 4;
			if ((value & 15) <= 2 * ETA) {
				p[j++] = ETA - (value & 15);
			}
		}
		return p;
	}

	private static int High(int r) {
		return ((r + GAMMA2 - 1) / (2 * GAMMA2)) & 15;
	}

	private static int Low(int r) {
		return Center(r - 2 * GAMMA2 * High(r));
	}

	// 位打包按每个系数的低位在前。带符号向量编码为 upper - coefficient。
	private static byte[] Pack(int[][] vector, int bits, int? upper = null) {
		byte[] bytes = new byte[vector.Length * N * bits / 8];
		int pos = 0;
		int count = 0;
		uint buffer = 0;
		foreach (int[] poly in vector) {
			foreach (int x in poly) {
				buffer |= (uint)(upper.HasValue ? upper.Value - x : x) << count;
				count += bits;
				while (count >= 8) {
					bytes[pos++] = (byte)buffer;
					buffer >>= 8;
					count -= 8;
				}
			}
		}
		return bytes;
	}

	private static int[][] Unpack(ReadOnlySpan<byte> bytes, int size, int bits, int? upper = null) {
		int[][] vector = new int[size][];
		int pos = 0;
		int count = 0;
		uint buffer = 0;
		for (int i = 0; i < size; i++) {
			vector[i] = new int[N];
			for (int j = 0; j < N; j++) {
				while (count < bits) {
					buffer |= (uint)bytes[pos++] << count;
					count += 8;
				}
				int value = (int)buffer & ((1 << bits) - 1);
				vector[i][j] = upper.HasValue ? upper.Value - value : value;
				buffer >>= bits;
				count -= bits;
			}
		}
		return vector;
	}
}
