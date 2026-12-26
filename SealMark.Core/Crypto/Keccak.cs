using System.Numerics;

namespace SealMark.Core.Crypto;

public sealed class Keccak {
	private static readonly ulong[] ROUND_CONSTANTS = [
		0x0000000000000001, 0x0000000000008082, 0x800000000000808a, 0x8000000080008000,
		0x000000000000808b, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
		0x000000000000008a, 0x0000000000000088, 0x0000000080008009, 0x000000008000000a,
		0x000000008000808b, 0x800000000000008b, 0x8000000000008089, 0x8000000000008003,
		0x8000000000008002, 0x8000000000000080, 0x000000000000800a, 0x800000008000000a,
		0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008
	];
	private static readonly int[] ROTATION = [
		0, 1, 62, 28, 27, 36, 44, 6, 55, 20, 3, 10, 43, 25, 39, 41, 45, 15, 21, 8, 18, 2, 61, 56, 14
	];
	private readonly ulong[] State = new ulong[25];
	private readonly int Rate;
	private readonly byte Suffix;
	private int Position;
	private bool Reading;

	internal Keccak(int rate = 136, byte suffix = 31) {
		Rate = rate;
		Suffix = suffix;
	}

	private void Permute() {
		Span<ulong> b = stackalloc ulong[25];
		Span<ulong> c = stackalloc ulong[5];
		ulong[] a = State;
		foreach (ulong rc in ROUND_CONSTANTS) {
			for (int x = 0; x < 5; x++) {
				c[x] = a[x] ^ a[x + 5] ^ a[x + 10] ^ a[x + 15] ^ a[x + 20];
			}
			for (int x = 0; x < 5; x++) {
				ulong d = c[(x + 4) % 5] ^ BitOperations.RotateLeft(c[(x + 1) % 5], 1);
				for (int y = 0; y < 5; y++) {
					int i = x + 5 * y;
					b[y + 5 * ((2 * x + 3 * y) % 5)] = BitOperations.RotateLeft(a[i] ^ d, ROTATION[i]);
				}
			}
			for (int y = 0; y < 25; y += 5) {
				for (int x = 0; x < 5; x++) {
					a[y + x] = b[y + x] ^ (~b[y + (x + 1) % 5] & b[y + (x + 2) % 5]);
				}
			}
			a[0] ^= rc;
		}
		Position = 0;
	}

	internal Keccak Absorb(ReadOnlySpan<byte> data) {
		if (Reading) {
			throw new InvalidOperationException();
		}
		foreach (byte value in data) {
			State[Position / 8] ^= (ulong)value << (8 * (Position % 8));
			Position++;
			if (Position == Rate) {
				Permute();
			}
		}
		return this;
	}

	internal byte Next() {
		if (!Reading) {
			State[Position / 8] ^= (ulong)Suffix << (8 * (Position % 8));
			State[Rate / 8 - 1] ^= 1UL << 63;
			Reading = true;
			Permute();
		}
		if (Position == Rate) {
			Permute();
		}
		int i = Position++;
		return (byte)(State[i / 8] >> (8 * (i % 8)));
	}

	internal byte[] Read(int count) {
		byte[] bytes = new byte[count];
		for (int i = 0; i < count; i++) {
			bytes[i] = Next();
		}
		return bytes;
	}

	public static byte[] Sha3_512(ReadOnlySpan<byte> data) {
		return new Keccak(72, 6).Absorb(data).Read(64);
	}

	public static byte[] Shake128(ReadOnlySpan<byte> data, int length) {
		return new Keccak(168).Absorb(data).Read(length);
	}

	public static byte[] Shake256(ReadOnlySpan<byte> data, int length) {
		return new Keccak().Absorb(data).Read(length);
	}
}
