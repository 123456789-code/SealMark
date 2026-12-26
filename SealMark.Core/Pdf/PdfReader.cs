using System.Text;

namespace SealMark.Core.Pdf;

internal sealed class PdfReader(byte[] file) {
	private readonly record struct Entry(int Kind, int Offset, int Field);
	private readonly string Text = Encoding.Latin1.GetString(file);
	private readonly Dictionary<int, Entry> Entries = [];
	private readonly Dictionary<int, PdfObject> Objects = [];
	private readonly Dictionary<int, (int Id, string Value)[]> Packed = [];
	private readonly HashSet<int> Active = [];
	private readonly HashSet<int> Sections = [];
	private readonly Dictionary<string, string> Trailer = [];
	private const int MAX_OBJECTS = 2_000_000;

	public PdfDocument Read() {
		if (!Text.StartsWith("%PDF-", StringComparison.Ordinal)) {
			throw new InvalidDataException("缺少 PDF 头");
		}
		int start = Text.LastIndexOf("startxref", StringComparison.Ordinal);
		if (start < 0) {
			throw new InvalidDataException("缺少 startxref");
		}
		var parser = new PdfSyntax(Text, start + 9);
		int offset = parser.Number();
		if (!Text.AsSpan(parser.Position).Trim().SequenceEqual("%%EOF")) {
			throw new InvalidDataException("PDF 末尾有异常数据");
		}
		while (true) {
			var section = Section(offset);
			foreach (var item in section) {
				Trailer.TryAdd(item.Key, item.Value);
			}
			if (!section.TryGetValue("/Prev", out string? previous)) {
				break;
			}
			offset = int.Parse(previous);
		}
		if (Trailer.ContainsKey("/Encrypt")) {
			throw new NotSupportedException("需要未加密的 PDF");
		}
		foreach (var (id, entry) in Entries) {
			if ((entry.Kind != 0) && (id != 0)) {
				Load(id);
			}
		}
		foreach (string key in new[] { "/Prev", "/XRefStm", "/Index", "/W", "/Type", "/Length", "/Filter", "/DecodeParms", "/Size" }) {
			Trailer.Remove(key);
		}
		foreach (var obj in Objects.Values.ToArray()) {
			if ((obj.Data != null) && (obj.Dictionary.GetValueOrDefault("/Type") is "/ObjStm" or "/XRef")) {
				Objects.Remove(obj.Number);
			}
			else if (obj.Body.StartsWith("<<", StringComparison.Ordinal) && obj.Dictionary.ContainsKey("/Linearized")) {
				Objects.Remove(obj.Number);
			}
		}
		return new PdfDocument(Objects, Trailer, Text[..8]);
	}

	private Dictionary<string, string> Section(int offset) {
		if (((uint)offset >= file.Length) || !Sections.Add(offset)) {
			throw new InvalidDataException("xref 偏移错误或循环引用");
		}
		Dictionary<int, Entry> local = [];
		Dictionary<string, string> trailer;
		var parser = new PdfSyntax(Text, offset);
		if (parser.Token() == "xref") {
			while (true) {
				string token = parser.Token();
				if (token == "trailer") {
					break;
				}
				int first = int.Parse(token);
				int count = parser.Number();
				ValidateRange(first, count);
				for (int i = 0; i < count; i++) {
					int location = parser.Number();
					int generation = parser.Number();
					int kind = parser.Token() switch {
						"f" => 0,
						"n" => 1,
						_ => throw new InvalidDataException("xref 项类型错误")
					};
					local.Add(first + i, new Entry(kind, location, generation));
				}
			}
			trailer = PdfSyntax.Dict(parser.Value());
			if (trailer.TryGetValue("/XRefStm", out string? hybrid)) {
				ReadXrefStream(int.Parse(hybrid), local);
			}
		}
		else {
			trailer = ReadXrefStream(offset, local);
		}
		foreach (var item in local) {
			Entries.TryAdd(item.Key, item.Value);
		}
		return trailer;
	}

	private static void ValidateRange(int first, int count) {
		if ((first < 0) || (count < 0) || (first > MAX_OBJECTS - count)) {
			throw new InvalidDataException("PDF 对象编号超出限制");
		}
	}

	private Dictionary<string, string> ReadXrefStream(int offset, Dictionary<int, Entry> local) {
		PdfObject obj = Indirect(offset);
		var trailer = obj.Dictionary;
		if (trailer["/Type"] != "/XRef") {
			throw new InvalidDataException("预期 XRef 流");
		}
		byte[] bytes = Flate.Stream(obj);
		int[] widths = PdfSyntax.Items(trailer["/W"]).Select(int.Parse).ToArray();
		if ((widths.Length != 3) || widths.Any(w => (w < 0) || (w > 8))) {
			throw new InvalidDataException("XRef /W 错误");
		}
		int[] ranges = trailer.TryGetValue("/Index", out string? index) ?
			PdfSyntax.Items(index).Select(int.Parse).ToArray() : [0, int.Parse(trailer["/Size"])];
		int pos = 0;
		int Field(int width, int fallback = 0) {
			int value = 0;
			for (int b = 0; b < width; b++) {
				value = checked(value * 256 + bytes[pos++]);
			}
			return width == 0 ? fallback : value;
		}

		for (int i = 0; i < ranges.Length; i += 2) {
			int first = ranges[i], count = ranges[i + 1];
			ValidateRange(first, count);
			for (int j = 0; j < count; j++) {
				int kind = Field(widths[0], 1);
				if (kind > 2) {
					throw new InvalidDataException("未知 XRef 项类型");
				}
				local[first + j] = new Entry(kind, Field(widths[1]), Field(widths[2]));
			}
		}
		if (pos != bytes.Length) {
			throw new InvalidDataException("XRef 长度不符");
		}
		return trailer;
	}

	private PdfObject Indirect(int offset) {
		var parser = new PdfSyntax(Text, offset);
		int id = parser.Number(), generation = parser.Number();
		parser.Expect("obj");
		string body = parser.Value();
		string next = parser.Token();
		if (next == "endobj") {
			return new PdfObject(id, generation, body);
		}
		if (next != "stream") {
			throw new InvalidDataException($"对象 {id} 结构错误");
		}
		int start = parser.StreamStart();
		string length = PdfSyntax.Dict(body)["/Length"];
		if (length.EndsWith(" R", StringComparison.Ordinal)) {
			length = Load(new PdfSyntax(length).Number()).Body;
		}
		byte[] data = file.AsSpan(start, int.Parse(length)).ToArray();
		parser = new PdfSyntax(Text, start + data.Length);
		parser.Expect("endstream");
		parser.Expect("endobj");
		return new PdfObject(id, generation, body, data);
	}

	private PdfObject Load(int id) {
		if (Objects.TryGetValue(id, out var obj)) {
			return obj;
		}
		if ((Active.Count > 128) || !Active.Add(id) || !Entries.TryGetValue(id, out var entry) || (entry.Kind == 0)) {
			throw new InvalidDataException($"无效 PDF 引用 {id}");
		}
		if (entry.Kind == 1) {
			obj = Indirect(entry.Offset);
			if ((obj.Number != id) || (obj.Generation != entry.Field) || (obj.Generation > 65535)) {
				throw new InvalidDataException("xref 与对象头不一致");
			}
		}
		else {
			if (!Packed.TryGetValue(entry.Offset, out var objects)) {
				objects = Unpack(Load(entry.Offset));
				Packed.Add(entry.Offset, objects);
			}
			var item = objects[entry.Field];
			if (item.Id != id) {
				throw new InvalidDataException("ObjStm 索引不匹配");
			}
			obj = new PdfObject(id, 0, item.Value);
		}
		Active.Remove(id);
		Objects.Add(id, obj);
		return obj;
	}

	private static (int, string)[] Unpack(PdfObject obj) {
		var dict = obj.Dictionary;
		if (dict["/Type"] != "/ObjStm") {
			throw new InvalidDataException("预期 ObjStm");
		}
		int count = int.Parse(dict["/N"]), first = int.Parse(dict["/First"]);
		ValidateRange(0, count);
		string raw = Encoding.Latin1.GetString(Flate.Stream(obj));
		var parser = new PdfSyntax(raw);
		var result = new (int, string)[count];
		for (int i = 0; i < count; i++) {
			int id = parser.Number();
			int start = checked(first + parser.Number());
			result[i] = (id, new PdfSyntax(raw, start).Value());
		}
		return result;
	}
}
