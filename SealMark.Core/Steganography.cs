using System.Buffers.Binary;
using SealMark.Core.Crypto;

namespace SealMark.Core;

public sealed record SealImage(int Width, int Height, byte[] Rgb, byte[]? Alpha) {
	internal byte[] Masked() {
		byte[] masked = new byte[Rgb.Length];
		for (int i = 0; i < Rgb.Length; i++) {
			masked[i] = (byte)(Rgb[i] & 254);
		}
		return masked;
	}
}

public sealed record StegoPayload(byte[] Data, int Capacity, bool FullCanvas) {
	public double Utilization => Data.Length * 8.0 / Capacity;
}

public interface IStegoCodec {
	StegoPayload Embed(SealImage image, byte[] data);
	StegoPayload Extract(SealImage image);
}

public sealed class AlphaMaskedScatteredLsbCodec : IStegoCodec {
	private static int Visible(SealImage image) {
		int pixels = checked(image.Width * image.Height);
		if ((image.Width <= 0) || (image.Height <= 0) || (image.Rgb.Length != checked(pixels * 3)) ||
			((image.Alpha != null) && (image.Alpha.Length != pixels))) {
			throw new ArgumentException("图像尺寸错误");
		}
		return image.Alpha == null ? image.Rgb.Length : image.Alpha.Count(a => a >= 16) * 3;
	}

	private sealed class Permutation {
		private readonly Keccak Random;
		private readonly int[] Channels;
		private int Index;

		public Permutation(SealImage image, int capacity) {
			Span<byte> dimensions = stackalloc byte[8];
			BinaryPrimitives.WriteInt32BigEndian(dimensions, image.Width);
			BinaryPrimitives.WriteInt32BigEndian(dimensions[4..], image.Height);
			Random = new Keccak().Absorb("IMSL-SCATTER-V1"u8).Absorb(dimensions).Absorb(image.Alpha).Absorb(image.Masked());
			Channels = new int[capacity];
			int pos = 0;
			for (int i = 0; i < image.Rgb.Length; i++) {
				if ((capacity == image.Rgb.Length) || (image.Alpha![i / 3] >= 16)) {
					Channels[pos++] = i;
				}
			}
		}

		// Fisher-Yates 的前缀，拒绝采样消除取模偏差。
		public int Next() {
			uint range = (uint)(Channels.Length - Index);
			uint limit = unchecked(0u - range) % range;
			uint word;
			do {
				word = (uint)(Random.Next() | (Random.Next() << 8) | (Random.Next() << 16) | (Random.Next() << 24));
			} while (word < limit);
			int j = Index + (int)(word % range);
			int result = Channels[j];
			Channels[j] = Channels[Index++];
			return result;
		}
	}

	public StegoPayload Embed(SealImage image, byte[] data) {
		int visible = Visible(image);
		int bits = checked(data.Length * 8);
		if (bits > image.Rgb.Length) {
			throw new InvalidDataException($"印章容量不足，需要 {bits} 个通道");
		}
		int capacity = bits <= visible ? visible : image.Rgb.Length;
		var permutation = new Permutation(image, capacity);
		for (int i = 0; i < bits; i++) {
			int pos = permutation.Next();
			int bit = (data[i / 8] >> (7 - i % 8)) & 1;
			image.Rgb[pos] = (byte)((image.Rgb[pos] & 254) | bit);
		}
		return new StegoPayload(data, capacity, bits > visible);
	}

	public StegoPayload Extract(SealImage image) {
		int visible = Visible(image);
		foreach (int capacity in new[] { visible, image.Rgb.Length }.Distinct()) {
			if (capacity < Protocol.FIXED_SIZE * 8) {
				continue;
			}
			var permutation = new Permutation(image, capacity);
			byte[] data = new byte[Protocol.HEADER];
			for (int i = 0; i < data.Length; i++) {
				for (int j = 0; j < 8; j++) {
					data[i] = (byte)((data[i] << 1) | (image.Rgb[permutation.Next()] & 1));
				}
				if (i == Protocol.HEADER - 1) {
					int length = Protocol.Length(data);
					if ((length == 0) || (length * 8 > capacity) || ((capacity != visible) && (length * 8 <= visible))) {
						break;
					}
					Array.Resize(ref data, length);
				}
			}
			if (Protocol.Check(data)) {
				return new StegoPayload(data, capacity, capacity != visible);
			}
		}
		throw new InvalidDataException("IMSL 载荷缺失或校验失败");
	}
}
