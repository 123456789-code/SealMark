using System.Buffers.Binary;
using System.IO.Compression;

namespace SealMark.Core.Pdf;

internal static class Flate {
	private const int MAX_BYTES = 256 * 1024 * 1024;

	public static byte[] Encode(byte[] raw) {
		using var buffer = new MemoryStream();
		using (var stream = new ZLibStream(buffer, CompressionLevel.Optimal, true)) {
			stream.Write(raw);
		}
		return buffer.ToArray();
	}

	public static byte[] Decode(byte[] compressed, int expected = 0) {
		using var input = new MemoryStream(compressed);
		using var stream = new ZLibStream(input, CompressionMode.Decompress);
		using var buffer = new MemoryStream();
		byte[] block = new byte[32768];
		int count;
		while ((count = stream.Read(block)) > 0) {
			if ((buffer.Length + count > MAX_BYTES) || ((expected > 0) && (buffer.Length + count > expected))) {
				throw new InvalidDataException("解压数据超出限制");
			}
			buffer.Write(block, 0, count);
		}
		if ((expected > 0) && (buffer.Length != expected)) {
			throw new InvalidDataException("解压长度不符");
		}
		return buffer.ToArray();
	}

	private static int Paeth(int a, int b, int c) {
		int pa = Math.Abs(b - c);
		int pb = Math.Abs(a - c);
		int pc = Math.Abs(a + b - 2 * c);
		return ((pa <= pb) && (pa <= pc)) ? a : (pb <= pc ? b : c);
	}

	private static byte[] Unfilter(byte[] bytes, int stride, int step, bool tiff = false) {
		int row = checked(stride + (tiff ? 0 : 1));
		if ((stride <= 0) || (step <= 0) || (bytes.Length % row != 0)) {
			throw new InvalidDataException("预测器行宽错误");
		}
		int offset = 0;
		for (int start = 0; start < bytes.Length; start += row) {
			int filter = tiff ? 1 : bytes[start];
			for (int i = 0; i < stride; i++) {
				int a = i < step ? 0 : bytes[offset - step];
				int b = start == 0 ? 0 : bytes[offset - stride];
				int c = ((i < step) || (start == 0)) ? 0 : bytes[offset - stride - step];
				int delta = filter switch {
					0 => 0,
					1 => a,
					2 => b,
					3 => (a + b) / 2,
					4 => Paeth(a, b, c),
					_ => throw new InvalidDataException("未知 PNG 滤波器")
				};
				bytes[offset++] = (byte)(bytes[start + row - stride + i] + delta);
			}
		}
		Array.Resize(ref bytes, offset);
		return bytes;
	}

	public static bool IsFlate(Dictionary<string, string> dict) {
		string filter = dict.GetValueOrDefault("/Filter", "");
		if (filter.StartsWith('[')) {
			var filters = PdfSyntax.Items(filter);
			filter = filters.Count == 1 ? filters[0] : "";
		}
		return filter is "/FlateDecode" or "/Fl";
	}

	public static byte[] Stream(PdfObject obj) {
		var dict = obj.Dictionary;
		byte[] bytes = obj.Data ?? throw new InvalidDataException("缺少 PDF 流");
		if (!dict.ContainsKey("/Filter")) {
			return bytes;
		}
		if (!IsFlate(dict)) {
			throw new NotSupportedException("结构流或印章需要 FlateDecode");
		}
		bytes = Decode(bytes);
		string parameters = dict.GetValueOrDefault("/DecodeParms", "null");
		if (parameters.StartsWith('[')) {
			parameters = PdfSyntax.Items(parameters).Single();
		}
		if (parameters == "null") {
			return bytes;
		}
		var options = PdfSyntax.Dict(parameters);
		int predictor = int.Parse(options.GetValueOrDefault("/Predictor", "1"));
		if (predictor == 1) {
			return bytes;
		}
		int colors = int.Parse(options.GetValueOrDefault("/Colors", "1"));
		int columns = int.Parse(options.GetValueOrDefault("/Columns", "1"));
		int bits = int.Parse(options.GetValueOrDefault("/BitsPerComponent", "8"));
		if ((bits != 8) || ((predictor != 2) && ((predictor < 10) || (predictor > 15)))) {
			throw new NotSupportedException("不支持的 PDF 预测器");
		}
		return Unfilter(bytes, checked(colors * columns), colors, predictor == 2);
	}

	public static SealImage ReadPng(ReadOnlySpan<byte> png) {
		if (!png.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) {
			throw new InvalidDataException("PNG 文件头无效");
		}
		png = png[8..];
		using var data = new MemoryStream();
		int width = 0, height = 0;
		bool end = false;
		while (png.Length >= 12) {
			int length = BinaryPrimitives.ReadInt32BigEndian(png);
			ReadOnlySpan<byte> type = png[4..8];
			ReadOnlySpan<byte> value = png.Slice(8, length);
			if (Crc32.Compute(png.Slice(4, length + 4)) != BinaryPrimitives.ReadUInt32BigEndian(png[(8 + length)..])) {
				throw new InvalidDataException("PNG CRC 错误");
			}
			if (type.SequenceEqual("IHDR"u8)) {
				if ((width != 0) || (length != 13) || !value[8..].SequenceEqual(new byte[] { 8, 6, 0, 0, 0 })) {
					throw new NotSupportedException("请使用非交错 8 位 RGBA PNG");
				}
				width = BinaryPrimitives.ReadInt32BigEndian(value);
				height = BinaryPrimitives.ReadInt32BigEndian(value[4..]);
			}
			else if (type.SequenceEqual("IDAT"u8)) {
				data.Write(value);
			}
			else if (type.SequenceEqual("IEND"u8)) {
				end = true;
				break;
			}
			png = png[(12 + length)..];
		}
		if (!end || (width <= 0) || (height <= 0)) {
			throw new InvalidDataException("PNG 结构错误");
		}
		int stride = checked(width * 4);
		byte[] rgba = Unfilter(Decode(data.ToArray(), checked((stride + 1) * height)), stride, 4);
		byte[] rgb = new byte[width * height * 3];
		byte[] alpha = new byte[width * height];
		for (int i = 0; i < alpha.Length; i++) {
			rgba.AsSpan(4 * i, 3).CopyTo(rgb.AsSpan(3 * i));
			alpha[i] = rgba[4 * i + 3];
		}
		return new SealImage(width, height, rgb, alpha);
	}
}
