using System.Globalization;
using System.Text;
using SealMark.Core;
using SealMark.Core.Crypto;
using SealMark.Core.Pdf;

Console.OutputEncoding = Encoding.UTF8;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const string HELP = """
	SealMark / IMSL-v1
	  keygen --out <dir> [--alg ml-dsa-65]
	  sign --pdf <file> --key <private.pem> [--out <file>] [--image-object <N>]
	  stamp --pdf <file> --seal <rgba.png> --key <private.pem> --out <file>
	        [--page last|N] [--size-mm 34] [--x-mm X] [--y-mm Y] [--angle-deg -6]
	        [--margin-right-mm 15] [--margin-bottom-mm 18]
	        [--watermark true|false] [--watermark-opacity 0.06] [--watermark-size-mm 85] [--watermark-angle-deg -18]
	  sign / stamp 可选参数  [--doc-id ID] [--doc-type TYPE] [--issuer NAME] [--claim k=v]...
	  verify --pdf <file> (--pub <public.pem> | --trust-dir <dir>)
	  inspect --pdf <file>
	""";

if ((args.Length == 0) || (args[0] is "--help" or "-h")) {
	Console.WriteLine(HELP);
	return args.Length == 0 ? 2 : 0;
}

var options = new Dictionary<string, string>();
var claims = new Dictionary<string, string>();

string Required(string name) {
	return options.TryGetValue(name, out string? value) ? value : throw new ArgumentException($"需要 --{name}");
}

double? Number(string name) {
	return options.TryGetValue(name, out string? raw) ? double.Parse(raw, NumberStyles.Float) : null;
}

void Print(SealInspection info) {
	Console.WriteLine($"{info.Algorithm}  kid={info.Kid}");
	Console.WriteLine(Encoding.UTF8.GetString(info.Metadata.CanonicalJson()));
	Console.WriteLine($"SHA3-512  {info.Sha3}");
	Console.WriteLine($"{info.Image.Width}×{info.Image.Height}  LSB {info.Payload.Data.Length * 8}/{info.Payload.Capacity} ({info.Payload.Utilization:P2})  {(info.Payload.FullCanvas ? "全画布" : "可见像素")}");
}

void SavePem(string path, string pem) {
	using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
	using var writer = new StreamWriter(stream);
	writer.WriteLine(pem);
}

try {
	string command = args[0];
	string allowed = command switch {
		"keygen" => "out alg",
		"sign" => "pdf key out doc-id doc-type issuer claim image-object",
		"stamp" => "pdf key out doc-id doc-type issuer claim seal page size-mm x-mm y-mm angle-deg margin-right-mm margin-bottom-mm watermark watermark-opacity watermark-size-mm watermark-angle-deg",
		"verify" => "pdf pub trust-dir",
		"inspect" => "pdf",
		_ => throw new ArgumentException(HELP)
	};
	for (int i = 1; i < args.Length; i += 2) {
		if ((i + 1 >= args.Length) || !args[i].StartsWith("--", StringComparison.Ordinal) || !allowed.Split(' ').Contains(args[i][2..])) {
			throw new ArgumentException($"参数错误 {args[i]}");
		}
		string name = args[i][2..], value = args[i + 1];
		if (name == "claim") {
			int separator = value.IndexOf('=');
			if ((separator <= 0) || !claims.TryAdd(value[..separator], value[(separator + 1)..])) {
				throw new ArgumentException("claim 需要不重复的 k=v");
			}
		}
		else if (!options.TryAdd(name, value)) {
			throw new ArgumentException($"参数重复 --{name}");
		}
	}
	if (command == "keygen") {
		if (!string.Equals(options.GetValueOrDefault("alg", "ml-dsa-65"), "ml-dsa-65", StringComparison.OrdinalIgnoreCase)) {
			throw new ArgumentException("仅支持 ML-DSA-65");
		}
		string dir = Directory.CreateDirectory(Required("out")).FullName;
		string priv = Path.Combine(dir, "private_key.pem"), pub = Path.Combine(dir, "public_key.pem");
		if (File.Exists(pub) || File.Exists(priv)) {
			throw new IOException("密钥文件已存在，请选择新目录");
		}
		using var key = MlDsa65.GenerateKey();
		SavePem(priv, MlDsa65.ExportPrivatePem(key));
		SavePem(pub, MlDsa65.ExportPublicPem(key.PublicKey));
		Console.WriteLine($"ML-DSA-65  kid={new TrustStore().Add(key.PublicKey)}  {dir}");
		return 0;
	}

	string input = Required("pdf");
	byte[] pdf = File.ReadAllBytes(input);
	var engine = new SealEngine();
	if (command is "sign" or "stamp") {
		string output = command == "stamp" ? Required("out") : options.GetValueOrDefault("out", Path.ChangeExtension(input, "signed.pdf"));
		using var key = MlDsa65.ImportPrivatePem(File.ReadAllText(Required("key")));
		var meta = new SealMetadata(options.GetValueOrDefault("doc-id", Guid.NewGuid().ToString("D")),
			options.GetValueOrDefault("doc-type", "pdf"), options.GetValueOrDefault("issuer", ""),
			DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), claims);
		byte[] signed;
		if (command == "stamp") {
			string page = options.GetValueOrDefault("page", "last");
			var position = new StampOptions {
				Page = page == "last" ? null : int.Parse(page),
				SizeMm = Number("size-mm") ?? 34, AngleDeg = Number("angle-deg") ?? -6,
				MarginRightMm = Number("margin-right-mm") ?? 15, MarginBottomMm = Number("margin-bottom-mm") ?? 18,
				Xmm = Number("x-mm"), Ymm = Number("y-mm"),
				EnableWatermark = string.Equals(options.GetValueOrDefault("watermark", "false"), "true", StringComparison.OrdinalIgnoreCase),
				WatermarkOpacity = Number("watermark-opacity") ?? 0.06,
				WatermarkSizeMm = Number("watermark-size-mm") ?? 85,
				WatermarkAngleDeg = Number("watermark-angle-deg") ?? -18
			};
			signed = engine.StampPdf(pdf, File.ReadAllBytes(Required("seal")), key, meta, position);
		}
		else {
			int? image = options.TryGetValue("image-object", out var id) ? int.Parse(id) : null;
			signed = engine.SignInPlace(pdf, key, meta, image);
		}
		var self = new TrustStore();
		self.Add(key.PublicKey);
		var check = engine.VerifyPdf(signed, self);
		if (!check.Valid) {
			throw new InvalidDataException($"签章自检失败，{check.Reason}");
		}
		string destination = Path.GetFullPath(output);
		foreach (string source in new[] { Required("key"), options.GetValueOrDefault("seal", input) }) {
			if (destination.Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase) && (source != input)) {
				throw new IOException("输出不得覆盖输入密钥或印章");
			}
		}
		string temp = $"{destination}.{Guid.NewGuid():N}.tmp";
		try {
			File.WriteAllBytes(temp, signed);
			File.Move(temp, destination, true);
		}
		finally {
			File.Delete(temp);
		}
		Console.WriteLine($"已签章  {destination}");
		Print(check.Seal!);
		return 0;
	}
	if (command == "inspect") {
		Console.WriteLine("仅提取，尚未验签");
		Print(engine.InspectPdf(pdf));
		return 0;
	}
	if (options.ContainsKey("pub") == options.ContainsKey("trust-dir")) {
		throw new ArgumentException("请指定 --pub 或 --trust-dir 其中之一");
	}
	var trust = new TrustStore();
	if (options.TryGetValue("pub", out var public_path)) {
		trust.AddPem(File.ReadAllText(public_path));
	}
	else {
		foreach (string path in Directory.EnumerateFiles(Required("trust-dir"), "*.pem")) {
			string pem = File.ReadAllText(path);
			if (pem.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal)) {
				trust.AddPem(pem);
			}
		}
	}
	var result = engine.VerifyPdf(pdf, trust);
	Console.WriteLine($"{(result.Valid ? "VALID" : "INVALID")}  {result.Reason}");
	if (result.Valid) {
		Print(result.Seal!);
	}
	return result.Valid ? 0 : 1;
}
catch (Exception error) {
	Console.Error.WriteLine($"错误  {error.Message}");
	return 2;
}
