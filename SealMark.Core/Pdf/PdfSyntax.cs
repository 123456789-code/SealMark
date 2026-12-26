using System.Globalization;
using System.Text;

namespace SealMark.Core.Pdf;

internal sealed class PdfSyntax(string text, int position = 0) {
	public int Position { get; private set; } = position;

	private static bool White(char c) {
		return c is '\0' or '\t' or '\n' or '\f' or '\r' or ' ';
	}

	private static bool Delimiter(char c) {
		return White(c) || "()<>[]/%".Contains(c);
	}

	public void Skip() {
		while (Position < text.Length) {
			if (text[Position] == '%') {
				while ((Position < text.Length) && (text[Position] is not '\r' and not '\n')) {
					Position++;
				}
			}
			else if (White(text[Position])) {
				Position++;
			}
			else {
				break;
			}
		}
	}

	public string Token() {
		Skip();
		if (Position == text.Length) {
			throw new InvalidDataException("PDF 对象意外结束");
		}
		int start = Position;
		char c = text[Position++];
		if (c == '(') {
			int level = 1;
			while ((Position < text.Length) && (level > 0)) {
				char ch = text[Position++];
				if ((ch == '\\') && (Position < text.Length)) {
					Position++;
				}
				else if (ch == '(') {
					level++;
				}
				else if (ch == ')') {
					level--;
				}
			}
			if (level != 0) {
				throw new InvalidDataException("PDF 字符串未闭合");
			}
		}
		else if (((c == '<') || (c == '>')) && (Position < text.Length) && (text[Position] == c)) {
			Position++;
		}
		else if (c == '<') {
			int end = text.IndexOf('>', Position);
			if (end < 0) {
				throw new InvalidDataException("PDF 十六进制串未闭合");
			}
			Position = end + 1;
		}
		else if ((c == '/') || !Delimiter(c)) {
			while ((Position < text.Length) && !Delimiter(text[Position])) {
				Position++;
			}
		}
		return text[start..Position];
	}

	public void Expect(string value) {
		if (Token() != value) {
			throw new InvalidDataException($"PDF 偏移 {Position} 处应为 {value}");
		}
	}

	public int Number() {
		return int.Parse(Token(), NumberStyles.None, CultureInfo.InvariantCulture);
	}

	public int StreamStart() {
		if ((Position < text.Length) && (text[Position] == '\r')) {
			Position++;
		}
		if ((Position >= text.Length) || (text[Position++] != '\n')) {
			throw new InvalidDataException("流头缺少换行");
		}
		return Position;
	}

	public string Value(int depth = 0) {
		if (depth > 128) {
			throw new InvalidDataException("PDF 嵌套过深");
		}
		Skip();
		int start = Position;
		string first = Token();
		if (first is "<<" or "[") {
			string closing = first == "[" ? "]" : ">>";
			while (true) {
				Skip();
				if (text.AsSpan(Position).StartsWith(closing, StringComparison.Ordinal)) {
					Position += closing.Length;
					break;
				}
				Value(depth + 1);
			}
			return text[start..Position];
		}
		if (char.IsAsciiDigit(first[0])) {
			int after = Position;
			Skip();
			if ((Position < text.Length) && char.IsAsciiDigit(text[Position])) {
				string second = Token();
				Skip();
				if ((Position < text.Length) && (text[Position] == 'R') && (Token() == "R")) {
					return $"{first} {second} R";
				}
			}
			Position = after;
		}
		return first;
	}

	public static string Name(string key) {
		if (!key.Contains('#')) {
			return key;
		}
		var result = new StringBuilder();
		for (int i = 0; i < key.Length; i++) {
			if (key[i] == '#') {
				result.Append((char)Convert.ToByte(key.Substring(i + 1, 2), 16));
				i += 2;
			}
			else {
				result.Append(key[i]);
			}
		}
		return result.ToString();
	}

	public static Dictionary<string, string> Dict(string raw) {
		var parser = new PdfSyntax(raw);
		parser.Expect("<<");
		Dictionary<string, string> dict = [];
		while (true) {
			string key = parser.Token();
			if (key == ">>") {
				return dict;
			}
			if (!key.StartsWith('/') || !dict.TryAdd(Name(key), parser.Value())) {
				throw new InvalidDataException("PDF 字典键无效或重复");
			}
		}
	}

	public static string Format(Dictionary<string, string> dict) {
		var result = new StringBuilder("<<");
		foreach (var (key, value) in dict) {
			result.Append(" /");
			foreach (char c in key.AsSpan(1)) {
				if ((c < 33) || (c > 126) || Delimiter(c) || (c == '#')) {
					result.Append($"#{(int)c:X2}");
				}
				else {
					result.Append(c);
				}
			}
			result.Append(' ').Append(value);
		}
		return result.Append(" >>").ToString();
	}

	public static List<string> Items(string raw) {
		var parser = new PdfSyntax(raw);
		parser.Expect("[");
		List<string> values = [];
		while (true) {
			string value = parser.Value();
			if (value == "]") {
				return values;
			}
			values.Add(value);
		}
	}
}

internal sealed class PdfObject(int number, int generation, string body, byte[]? data = null) {
	public int Number { get; } = number;
	public int Generation { get; } = generation;
	public string Reference => $"{Number} {Generation} R";
	public string Body { get; set; } = body;
	public byte[]? Data { get; set; } = data;
	public Dictionary<string, string> Dictionary => PdfSyntax.Dict(Body);

	public void SetStream(Dictionary<string, string> dict, byte[] bytes) {
		dict.Remove("/Length");
		Dictionary<string, string> header = new() { ["/Length"] = bytes.Length.ToString(CultureInfo.InvariantCulture) };
		foreach (var item in dict) {
			header.Add(item.Key, item.Value);
		}
		Body = PdfSyntax.Format(header);
		Data = bytes;
	}
}
