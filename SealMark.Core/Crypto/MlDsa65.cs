using System.Security.Cryptography;

namespace SealMark.Core.Crypto;

public sealed class SigningKey : IDisposable {
	internal readonly byte[]? Seed;
	internal readonly byte[] Expanded;
	private readonly byte[] Public;
	internal bool Disposed { get; private set; }
	public byte[] PublicKey => [.. Public];

	internal SigningKey(byte[]? seed, byte[] expanded, byte[] public_key) {
		Seed = seed;
		Expanded = expanded;
		Public = public_key;
	}

	public void Dispose() {
		Disposed = true;
		CryptographicOperations.ZeroMemory(Expanded);
		if (Seed != null) {
			CryptographicOperations.ZeroMemory(Seed);
		}
	}
}

public static partial class MlDsa65 {
	public const int PUBLIC_BYTES = 1952;
	public const int PRIVATE_BYTES = 4032;
	public const int SIGNATURE_BYTES = 3309;

	public static SigningKey GenerateKey() {
		Span<byte> seed = stackalloc byte[32];
		RandomNumberGenerator.Fill(seed);
		try {
			return FromSeed(seed);
		}
		finally {
			CryptographicOperations.ZeroMemory(seed);
		}
	}

	public static SigningKey FromSeed(ReadOnlySpan<byte> seed) {
		if (seed.Length != 32) {
			throw new ArgumentException("种子必须为 32 字节");
		}
		byte[] entropy = new Keccak().Absorb(seed).Absorb([K, L]).Read(128);
		byte[] rho = entropy[..32];
		byte[] sigma = entropy[32..96];
		using var clear = new SecretBuffers(entropy, sigma);
		int[][] s = Enumerable.Range(0, L + K).Select(i => SampleSecret(sigma, i)).ToArray();
		(byte[] pk, byte[] low) = Derive(rho, s);
		byte[] sk = [.. rho, .. entropy[96..], .. Keccak.Shake256(pk, 64), .. Pack(s, 4, ETA), .. low];
		return new SigningKey(seed.ToArray(), sk, pk);
	}

	private static (byte[], byte[]) Derive(byte[] rho, int[][] s) {
		int[][] t = Multiply(ExpandA(rho), s[..L]);
		int[][] t0 = new int[K][];
		for (int i = 0; i < K; i++) {
			t0[i] = new int[N];
			for (int j = 0; j < N; j++) {
				int v = Mod(t[i][j] + s[i + L][j]);
				t[i][j] = (v + 4095) >> 13;
				t0[i][j] = v - (t[i][j] << 13);
			}
		}
		return ([.. rho, .. Pack(t, 10)], Pack(t0, 13, 4096));
	}

	internal static SigningKey FromExpanded(byte[] sk) {
		if (sk.Length != PRIVATE_BYTES) {
			throw new CryptographicException("私钥长度错误");
		}
		int[][] s = Unpack(sk.AsSpan(128), K + L, 4, ETA);
		if (s.Any(p => p.Any(x => x < -ETA))) {
			throw new CryptographicException("私钥系数越界");
		}
		(byte[] pk, byte[] low) = Derive(sk[..32], s);
		if (!CryptographicOperations.FixedTimeEquals(low, sk.AsSpan(1536)) ||
			!CryptographicOperations.FixedTimeEquals(Keccak.Shake256(pk, 64), sk.AsSpan(64, 64))) {
			throw new CryptographicException("私钥一致性检查失败");
		}
		return new SigningKey(null, sk, pk);
	}

	private static byte[] Representative(ReadOnlySpan<byte> tr, ReadOnlySpan<byte> message, ReadOnlySpan<byte> ctx) {
		ArgumentOutOfRangeException.ThrowIfGreaterThan(ctx.Length, 255);
		return new Keccak().Absorb(tr).Absorb([0, (byte)ctx.Length]).Absorb(ctx).Absorb(message).Read(64);
	}

	public static byte[] Sign(SigningKey key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> ctx = default) {
		ObjectDisposedException.ThrowIf(key.Disposed, key);
		byte[] sk = key.Expanded;
		int[][] matrix = ExpandA(sk[..32]);
		int[][] s = Unpack(sk.AsSpan(128), K + L, 4, ETA);
		int[][] t0 = Unpack(sk.AsSpan(1536), K, 13, 4096);
		byte[] mu = Representative(sk.AsSpan(64, 64), message, ctx);
		byte[] seed = new Keccak().Absorb(sk.AsSpan(32, 32)).Absorb(RandomNumberGenerator.GetBytes(32)).Absorb(mu).Read(64);

		using var clear = new SecretBuffers(seed);
		for (int nonce = 0; nonce <= ushort.MaxValue - L + 1; nonce += L) {
			int[][] z = new int[L][];
			for (int i = 0; i < L; i++) {
				int r = nonce + i;
				byte[] mask = new Keccak().Absorb(seed).Absorb([(byte)r, (byte)(r >> 8)]).Read(640);
				z[i] = Unpack(mask, 1, 20, GAMMA1)[0];
			}
			int[][] w = Multiply(matrix, z);
			int[][] w1 = w.Select(p => p.Select(High).ToArray()).ToArray();
			byte[] digest = new Keccak().Absorb(mu).Absorb(Pack(w1, 4)).Read(48);
			int[] c = Challenge(digest);
			bool reject = false;
			for (int i = 0; i < L; i++) {
				int[] cs = Product(c, s[i]);
				for (int j = 0; j < N; j++) {
					z[i][j] = Center(z[i][j] + cs[j]);
					reject |= Math.Abs(z[i][j]) >= GAMMA1 - BETA;
				}
			}
			if (reject) {
				continue;
			}

			byte[] hint = new byte[OMEGA + K];
			int count = 0;
			for (int i = 0; i < K; i++) {
				int[] cs = Product(c, s[L + i]);
				int[] ct = Product(c, t0[i]);
				for (int j = 0; j < N; j++) {
					int r = Mod(w[i][j] - cs[j]);
					reject |= Math.Abs(Low(r)) >= GAMMA2 - BETA;
					reject |= Math.Abs(Center(ct[j])) >= GAMMA2;
					// MakeHint(-ct0, w - cs2 + ct0)
					if (High(Mod(r + ct[j])) != High(r)) {
						if (count < OMEGA) {
							hint[count] = (byte)j;
						}
						count++;
					}
				}
				hint[OMEGA + i] = (byte)count;
			}
			if (!reject && (count <= OMEGA)) {
				return [.. digest, .. Pack(z, 20, GAMMA1), .. hint];
			}
		}
		throw new CryptographicException("掩码计数器耗尽");
	}

	public static bool Verify(ReadOnlySpan<byte> public_key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> ctx = default) {
		if ((public_key.Length != PUBLIC_BYTES) || (signature.Length != SIGNATURE_BYTES) || (ctx.Length > 255)) {
			return false;
		}
		byte[] digest = signature[..48].ToArray();
		int[][] z = Unpack(signature[48..], L, 20, GAMMA1);
		if (z.Any(p => p.Any(x => Math.Abs(x) >= GAMMA1 - BETA))) {
			return false;
		}
		int[] c = Challenge(digest);
		int[][] w = Multiply(ExpandA(public_key[..32].ToArray()), z);
		int[][] t = Unpack(public_key[32..], K, 10);
		ReadOnlySpan<byte> hint = signature[3248..];
		int count = 0;
		for (int i = 0; i < K; i++) {
			int end = hint[OMEGA + i];
			if ((end < count) || (end > OMEGA)) {
				return false;
			}
			int[] ct = Product(c, t[i]);
			for (int j = 0; j < N; j++) {
				int r = Mod(w[i][j] - ((long)ct[j] << 13));
				int high = High(r);
				if ((count < end) && (hint[count] == j)) {
					high = (high + ((Low(r) > 0) ? 1 : -1)) & 15;
					count++;
				}
				w[i][j] = high;
			}
			if (count != end) {
				return false;
			}
		}
		if (hint[count..OMEGA].ContainsAnyExcept((byte)0)) {
			return false;
		}
		byte[] mu = Representative(Keccak.Shake256(public_key, 64), message, ctx);
		byte[] expected = new Keccak().Absorb(mu).Absorb(Pack(w, 4)).Read(48);
		return CryptographicOperations.FixedTimeEquals(expected, digest);
	}
}
