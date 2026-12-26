using System.Globalization;
using System.Text;

namespace SealMark.Core.Pdf;

internal sealed partial class PdfDocument(Dictionary<int, PdfObject> objects, Dictionary<string, string> trailer, string version) {
	private int Next = objects.Keys.Max() + 1;

	private PdfObject Add(string body, byte[]? data = null) {
		var obj = new PdfObject(Next++, 0, body, data);
		objects.Add(obj.Number, obj);
		return obj;
	}

	private PdfObject Get(string reference) {
		var parser = new PdfSyntax(reference);
		PdfObject obj = objects[parser.Number()];
		if (parser.Number() != obj.Generation) {
			throw new InvalidDataException("PDF 引用代号不匹配");
		}
		parser.Expect("R");
		return obj;
	}

	private string Resolve(string value) {
		return value.EndsWith(" R", StringComparison.Ordinal) ? Get(value).Body : value;
	}

	private static Dictionary<string, string> ImageFields(int width, int height, string color) {
		return new() {
			["/Type"] = "/XObject", ["/Subtype"] = "/Image",
			["/Width"] = width.ToString(CultureInfo.InvariantCulture),
			["/Height"] = height.ToString(CultureInfo.InvariantCulture),
			["/BitsPerComponent"] = "8", ["/Filter"] = "/FlateDecode", ["/ColorSpace"] = color
		};
	}

	private PdfObject NewImage(SealImage image) {
		var obj = Add("<< >>");
		Prepare(obj, image, "/DeviceRGB");
		return obj;
	}

	private void Prepare(PdfObject obj, SealImage image, string color) {
		var fields = ImageFields(image.Width, image.Height, color);
		if (image.Alpha != null) {
			var mask = Add("");
			mask.SetStream(ImageFields(image.Width, image.Height, "/DeviceGray"), Flate.Encode(image.Alpha));
			fields.Add("/SMask", mask.Reference);
		}
		foreach (var item in obj.Dictionary) {
			if (item.Key is not ("/Length" or "/DecodeParms" or "/SMask")) {
				fields.TryAdd(item.Key, item.Value);
			}
		}
		obj.SetStream(fields, []);
	}

	private bool IsRgb(Dictionary<string, string> dict) {
		string color = Resolve(dict.GetValueOrDefault("/ColorSpace", ""));
		if (color == "/DeviceRGB") {
			return true;
		}
		if (!color.StartsWith('[')) {
			return false;
		}
		var items = PdfSyntax.Items(color);
		return (items.Count == 2) && ((items[0] == "/CalRGB") ||
			((items[0] == "/ICCBased") && (Get(items[1]).Dictionary.GetValueOrDefault("/N") == "3")));
	}

	private SealImage Pixels(PdfObject obj) {
		var fields = obj.Dictionary;
		if ((fields["/Subtype"] != "/Image") || (fields["/BitsPerComponent"] != "8") || !IsRgb(fields) || !Flate.IsFlate(fields)) {
			throw new InvalidDataException("需要 8 位 Flate RGB 图像");
		}
		int width = int.Parse(Resolve(fields["/Width"])), height = int.Parse(Resolve(fields["/Height"]));
		int length = checked(width * height);
		byte[] rgb = Flate.Stream(obj);
		if ((width <= 0) || (height <= 0) || (rgb.Length != checked(length * 3))) {
			throw new InvalidDataException("印章 RGB 长度不符");
		}
		byte[]? alpha = null;
		if (fields.TryGetValue("/SMask", out string? reference) && (reference != "/None")) {
			var mask = Get(reference);
			var dict = mask.Dictionary;
			if ((int.Parse(Resolve(dict["/Width"])) != width) || (int.Parse(Resolve(dict["/Height"])) != height) ||
				(dict["/ColorSpace"] != "/DeviceGray") || (dict["/BitsPerComponent"] != "8") ||
				dict.ContainsKey("/Matte") || dict.ContainsKey("/Decode")) {
				throw new NotSupportedException("需要同尺寸标准灰度透明蒙版");
			}
			alpha = Flate.Stream(mask);
			if (alpha.Length != length) {
				throw new InvalidDataException("透明蒙版长度错误");
			}
		}
		return new SealImage(width, height, rgb, alpha);
	}

	public List<(int ObjectNumber, SealImage Image, bool HasMask)> Candidates() {
		var found = new List<(PdfObject Obj, bool Mask, bool Square, long Area)>();
		foreach (var obj in objects.Values) {
			if (obj.Data == null) {
				continue;
			}
			var dict = obj.Dictionary;
			if ((dict.GetValueOrDefault("/Subtype") != "/Image") || (dict.GetValueOrDefault("/BitsPerComponent") != "8") ||
				!Flate.IsFlate(dict) || !IsRgb(dict)) {
				continue;
			}
			int w = int.Parse(Resolve(dict["/Width"])), h = int.Parse(Resolve(dict["/Height"]));
			if ((long)w * h * 3 >= Protocol.FIXED_SIZE * 8) {
				found.Add((obj, dict.ContainsKey("/SMask"), w == h, (long)w * h));
			}
		}
		var result = new List<(int ObjectNumber, SealImage Image, bool HasMask)>();
		foreach (var item in found.OrderByDescending(c => c.Mask).ThenByDescending(c => c.Square).ThenByDescending(c => c.Area).ThenBy(c => c.Obj.Number)) {
			try {
				result.Add((item.Obj.Number, Pixels(item.Obj), item.Mask));
			}
			catch {
				// 跳过非标准蒙版或畸形图像对象
			}
		}
		return result;
	}

	public (PdfObject, SealImage) Existing(int? number) {
		var candidates = new List<(PdfObject Obj, bool Mask, bool Square, long Area)>();
		foreach (var obj in objects.Values) {
			if ((obj.Data == null) || (number.HasValue && (obj.Number != number))) {
				continue;
			}
			var dict = obj.Dictionary;
			if ((dict.GetValueOrDefault("/Subtype") != "/Image") || (dict.GetValueOrDefault("/BitsPerComponent") != "8") ||
				!Flate.IsFlate(dict) || !IsRgb(dict)) {
				continue;
			}
			int w = int.Parse(Resolve(dict["/Width"])), h = int.Parse(Resolve(dict["/Height"]));
			if ((long)w * h * 3 >= Protocol.FIXED_SIZE * 8) {
				candidates.Add((obj, dict.ContainsKey("/SMask"), w == h, (long)w * h));
			}
		}
		var selected = candidates.OrderByDescending(c => c.Mask).ThenByDescending(c => c.Square).ThenByDescending(c => c.Area)
			.ThenBy(c => c.Obj.Number).FirstOrDefault().Obj ?? throw new InvalidDataException("未找到足够大的 Flate RGB 印章");
		var image = Pixels(selected);
		Prepare(selected, image, selected.Dictionary["/ColorSpace"]);
		return (selected, image);
	}

	public (PdfObject, SealImage) Signed(byte[] file) {
		string prefix = Encoding.Latin1.GetString(file, 0, Math.Min(128, file.Length));
		const string MARKER = "\n%IMSL-v1 ";
		int start = prefix.IndexOf(MARKER, StringComparison.Ordinal);
		if (start < 0) {
			throw new InvalidDataException("缺少 SealMark 标识");
		}
		var parser = new PdfSyntax(prefix, start + MARKER.Length);
		var obj = objects[parser.Number()];
		if (!file.AsSpan().SequenceEqual(Write(obj, obj.Data!))) {
			throw new InvalidDataException("非规范签章 PDF，存在增量更新、尾随数据或结构改动");
		}
		return (obj, Pixels(obj));
	}

	// 最后一个对象始终是印章，只有它的长度、流数据和 startxref 随嵌入改变。
	public byte[] Write(PdfObject seal, byte[] payload) {
		using var output = new MemoryStream();
		void Put(string text) {
			output.Write(Encoding.Latin1.GetBytes(text));
		}

		string header = version.StartsWith("%PDF-2.", StringComparison.Ordinal) ? version : "%PDF-1.7";
		var fields = seal.Dictionary;
		int mask = fields.TryGetValue("/SMask", out string? reference) ? Get(reference).Number : 0;
		Put($"{header}\n%âãÏÓ\n%IMSL-v1 {seal.Number} {mask}\n");
		int size = objects.Keys.Max() + 1;
		long[] offsets = new long[size];
		foreach (var obj in objects.Values.Where(o => o != seal).OrderBy(o => o.Number).Append(seal)) {
			offsets[obj.Number] = output.Position;
			string body = obj.Body;
			byte[]? data = obj.Data;
			if (obj == seal) {
				fields["/Length"] = payload.Length.ToString(CultureInfo.InvariantCulture);
				body = PdfSyntax.Format(fields);
				data = payload;
			}
			Put($"{obj.Number} {obj.Generation} obj\n{body}\n");
			if (data != null) {
				Put("stream\n");
				output.Write(data);
				Put("\nendstream\n");
			}
			Put("endobj\n");
		}
		long xref = output.Position;
		Put($"xref\n0 {size}\n");
		int free = 0;
		for (int i = size - 1; i >= 0; i--) {
			if (offsets[i] == 0) {
				offsets[i] = -free;
				free = i;
			}
		}
		for (int i = 0; i < size; i++) {
			if (offsets[i] > 0) {
				Put($"{offsets[i]:D10} {objects[i].Generation:D5} n \n");
			}
			else {
				Put($"{-offsets[i]:D10} {(i == 0 ? 65535 : 0):D5} f \n");
			}
		}
		var tail = new Dictionary<string, string> { ["/Size"] = size.ToString(CultureInfo.InvariantCulture) };
		foreach (var item in trailer.OrderBy(p => p.Key, StringComparer.Ordinal)) {
			tail.Add(item.Key, item.Value);
		}
		Put($"trailer\n{PdfSyntax.Format(tail)}\nstartxref\n{xref}\n%%EOF\n");
		return output.ToArray();
	}
}
